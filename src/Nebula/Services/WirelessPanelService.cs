using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;
using Windows.Devices.Radios;

namespace Nebula.Services;

public sealed record WifiNetworkItem(
    string Name,
    int Signal,
    string Detail,
    string ActionLabel,
    bool IsConnected,
    bool IsSaved,
    bool IsSecure,
    string Auth = "",
    string Encryption = "");

public sealed record BluetoothDeviceItem(string Name, string Detail, bool IsConnected);

public readonly record struct RadioStateInfo(bool Supported, bool On);

public readonly record struct WifiConnectResult(bool Ok, string Message);

/// <summary>
/// Quick Wi-Fi and Bluetooth surface. Radios are switched through the WinRT
/// Radio API (no elevation) and Wi-Fi scanning/connection uses the built-in
/// netsh client, which is the same mechanism Windows' own flyout drives.
/// Every call is defensive: a missing adapter, a denied radio or a localized
/// netsh output must only leave the panel without data, never break the app.
/// </summary>
public sealed class WirelessPanelService
{
    private static readonly Regex SsidLine = new(
        @"^\s*SSID\s+\d+\s*:\s*(?<name>.*?)\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex InterfaceSsidLine = new(
        @"^\s*SSID\s*:\s*(?<name>.+?)\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex PercentLine = new(
        @"(?<value>\d{1,3})\s*%",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly Dictionary<string, WifiNetworkItem> _lastScan = new(StringComparer.OrdinalIgnoreCase);
    private Radio? _wifiRadio;
    private Radio? _bluetoothRadio;
    private bool _wifiAccessLogged;
    private bool _bluetoothAccessLogged;

    public string LastMessage { get; private set; } = "";

    public async Task<RadioStateInfo> GetWifiStateAsync()
    {
        Radio? radio = await GetRadioAsync(RadioKind.WiFi);
        if (radio is null)
        {
            // The Radio API may not expose a radio even when the adapter is
            // present. Try the scan anyway: netsh reports the real state and
            // the panel can still list networks.
            bool adapter = HasWifiAdapter();
            return new RadioStateInfo(adapter, adapter);
        }

        try
        {
            return new RadioStateInfo(true, radio.State != RadioState.Off);
        }
        catch (Exception ex)
        {
            Log.Write("Wi-Fi radio state failed: " + ex.Message);
            return new RadioStateInfo(true, false);
        }
    }

    public async Task<RadioStateInfo> GetBluetoothStateAsync()
    {
        Radio? radio = await GetRadioAsync(RadioKind.Bluetooth);
        if (radio is null)
            return new RadioStateInfo(false, false);

        try
        {
            return new RadioStateInfo(true, radio.State != RadioState.Off);
        }
        catch (Exception ex)
        {
            Log.Write("Bluetooth radio state failed: " + ex.Message);
            return new RadioStateInfo(true, false);
        }
    }

    public async Task<bool> SetWifiAsync(bool on)
    {
        Radio? radio = await GetRadioAsync(RadioKind.WiFi);
        if (radio is null)
        {
            LastMessage = "Wi-Fi non controllabile da qui: nessuna radio rilevata.";
            return false;
        }

        return await SetRadioAsync(radio, on, "Wi-Fi");
    }

    public async Task<bool> SetBluetoothAsync(bool on)
    {
        Radio? radio = await GetRadioAsync(RadioKind.Bluetooth);
        if (radio is null)
        {
            LastMessage = "Bluetooth non controllabile da qui: nessuna radio rilevata.";
            return false;
        }

        return await SetRadioAsync(radio, on, "Bluetooth");
    }

    /// <summary>
    /// Legge reti, profili salvati e interfaccia in parallelo: tre processi
    /// netsh in fila rendevano l'apertura del pannello lenta il triplo.
    /// </summary>
    public async Task<IReadOnlyList<WifiNetworkItem>> ScanWifiAsync()
    {
        Task<NetshResult> scanTask = RunNetshAsync("wlan show networks mode=bssid");
        Task<NetshResult> profilesTask = RunNetshAsync("wlan show profiles");
        Task<NetshResult> interfacesTask = RunNetshAsync("wlan show interfaces");
        await Task.WhenAll(scanTask, profilesTask, interfacesTask);

        NetshResult scan = scanTask.Result;
        NetshResult profiles = profilesTask.Result;
        NetshResult interfaces = interfacesTask.Result;

        var saved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string line in profiles.Output.Split('\n'))
        {
            int colon = line.IndexOf(':');
            if (colon < 0 || line.TrimStart().StartsWith("Gruppo", StringComparison.OrdinalIgnoreCase))
                continue;

            string name = line[(colon + 1)..].Trim();
            if (name.Length > 0 &&
                !name.StartsWith("http", StringComparison.OrdinalIgnoreCase) &&
                !int.TryParse(name, out _))
            {
                saved.Add(name);
            }
        }

        string current = ReadCurrentSsid(interfaces.Output);
        List<WifiNetworkItem> networks = ParseNetworks(scan.Output, saved, current);
        _lastScan.Clear();
        foreach (WifiNetworkItem network in networks)
            _lastScan[network.Name] = network;

        if (networks.Count > 0)
        {
            LastMessage = "";
        }
        else
        {
            if (scan.Output.Contains("wlansvc", StringComparison.OrdinalIgnoreCase) ||
                scan.Output.Contains("non è in esecuzione", StringComparison.OrdinalIgnoreCase) ||
                scan.Output.Contains("not running", StringComparison.OrdinalIgnoreCase))
            {
                LastMessage = "Il servizio Wi-Fi di Windows non è attivo. Avvialo o riavvia il PC.";
            }
            else if (scan.ExitCode != 0)
            {
                LastMessage = "Windows non ha restituito reti Wi-Fi. Controlla che il Wi-Fi sia attivo.";
            }
            else
            {
                LastMessage = "Nessuna rete Wi-Fi trovata nelle vicinanze.";
            }
        }

        return networks;
    }

    /// <summary>
    /// Connette una rete. Le reti già salvate e quelle aperte si collegano
    /// subito; per una rete protetta nuova serve la password, che il pannello
    /// chiede inline e con cui crea il profilo dell'utente corrente. Se Windows
    /// rifiuta il profilo o l'associazione, il profilo appena creato viene
    /// rimosso, così un errore di battitura non lascia una rete salvata rotta.
    /// </summary>
    public async Task<WifiConnectResult> ConnectWifiAsync(WifiNetworkItem network, string? password = null)
    {
        LastMessage = "";
        if (network.IsConnected)
            return new WifiConnectResult(true, $"Sei già connesso a {network.Name}.");

        string ssid = CleanNetshName(network.Name);

        if (network.IsSaved)
        {
            NetshResult result = await RunNetshAsync($"wlan connect name=\"{ssid}\" ssid=\"{ssid}\"");
            if (result.ExitCode != 0)
                return new WifiConnectResult(false,
                    $"Windows non ha accettato la connessione a {network.Name}: apri le Impostazioni Wi-Fi.");

            bool ok = await WaitForAssociationAsync(network.Name, 4000);
            return ok
                ? new WifiConnectResult(true, $"Connesso a {network.Name}.")
                : new WifiConnectResult(false,
                    $"Windows non è riuscito a connettersi a {network.Name}. Controlla la password salvata o riprova.");
        }

        bool open = !network.IsSecure;
        bool wep = !open && IsWepSecurity(network.Auth, network.Encryption);
        if (!open)
        {
            if (string.IsNullOrEmpty(password))
                return new WifiConnectResult(false, $"Inserisci la password di «{network.Name}».");

            if (!wep && password.Length < 8)
                return new WifiConnectResult(false, "La password WPA deve avere almeno 8 caratteri.");
        }

        string profilePath = Path.Combine(Path.GetTempPath(),
            "nebula-wifi-" + Guid.NewGuid().ToString("N") + ".xml");
        bool addedProfile = false;
        try
        {
            string xml = BuildWifiProfile(network.Name, open ? null : password, wep);
            await File.WriteAllTextAsync(profilePath, xml, Encoding.UTF8);
            NetshResult added = await RunNetshAsync(
                $"wlan add profile filename=\"{profilePath}\" user=current");
            addedProfile = added.ExitCode == 0;
            if (!addedProfile)
                return new WifiConnectResult(false,
                    $"Windows non ha accettato il profilo per «{network.Name}». Controlla la password o apri le Impostazioni Wi-Fi.");

            NetshResult connected = await RunNetshAsync(
                $"wlan connect name=\"{ssid}\" ssid=\"{ssid}\"");
            if (connected.ExitCode != 0)
            {
                await DeleteProfileAsync(network.Name);
                return new WifiConnectResult(false,
                    $"Windows non ha accettato la connessione a {network.Name}: apri le Impostazioni Wi-Fi.");
            }

            bool associated = await WaitForAssociationAsync(network.Name, 4000);
            if (associated)
                return new WifiConnectResult(true, $"Connesso a {network.Name}.");

            await DeleteProfileAsync(network.Name);
            return new WifiConnectResult(false, open
                ? $"Windows non è riuscito a connettersi a {network.Name}. Riprova o apri le Impostazioni Wi-Fi."
                : "Password non corretta o connessione rifiutata. Riprova o apri le Impostazioni Wi-Fi.");
        }
        catch (Exception ex)
        {
            Log.Write("Wi-Fi connect failed: " + ex.Message);
            if (addedProfile)
                await DeleteProfileAsync(network.Name);
            return new WifiConnectResult(false, "Connessione non riuscita: apri le Impostazioni Wi-Fi di Windows.");
        }
        finally
        {
            try
            {
                if (File.Exists(profilePath))
                    File.Delete(profilePath);
            }
            catch
            {
                // Best effort temp cleanup.
            }
        }
    }

    /// <summary>
    /// Paired classic Bluetooth devices with their current connection state.
    /// Windows has no generic "connect this device" API for every profile, so
    /// the panel shows the state and hands pairing/management to the system.
    /// </summary>
    public async Task<IReadOnlyList<BluetoothDeviceItem>> GetBluetoothDevicesAsync()
    {
        var result = new List<BluetoothDeviceItem>();
        try
        {
            string selector = BluetoothDevice.GetDeviceSelectorFromPairingState(true);
            DeviceInformationCollection devices = await DeviceInformation.FindAllAsync(selector);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (DeviceInformation device in devices)
            {
                string name = device.Name?.Trim() ?? "";
                if (name.Length == 0 || !seen.Add(name))
                    continue;

                bool connected = false;
                if (device.Properties.TryGetValue("System.Devices.Aep.IsConnected", out object? value))
                    connected = value is bool boolean && boolean;

                result.Add(new BluetoothDeviceItem(name, connected ? "Connesso" : "Associato", connected));
            }
        }
        catch (Exception ex)
        {
            Log.Write("Bluetooth device list failed: " + ex.Message);
            LastMessage = "Elenco Bluetooth non disponibile: apri le impostazioni di Windows.";
        }

        return result
            .OrderByDescending(device => device.IsConnected)
            .ThenBy(device => device.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public static bool OpenWifiSettings()
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:network-wifi") { UseShellExecute = true });
            return true;
        }
        catch (Exception ex)
        {
            Log.Write("Wi-Fi settings could not open: " + ex.Message);
            return false;
        }
    }

    public static bool OpenBluetoothSettings()
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true });
            return true;
        }
        catch (Exception ex)
        {
            Log.Write("Bluetooth settings could not open: " + ex.Message);
            return false;
        }
    }

    private async Task<Radio?> GetRadioAsync(RadioKind kind)
    {
        Radio? cached = kind == RadioKind.WiFi ? _wifiRadio : _bluetoothRadio;
        if (cached is not null)
            return cached;

        try
        {
            RadioAccessStatus access = await Radio.RequestAccessAsync();
            bool logged = kind == RadioKind.WiFi ? _wifiAccessLogged : _bluetoothAccessLogged;
            if (!logged)
            {
                Log.Write($"Wireless radio access ({kind}): {access}.");
                if (kind == RadioKind.WiFi)
                    _wifiAccessLogged = true;
                else
                    _bluetoothAccessLogged = true;
            }
            if (access != RadioAccessStatus.Allowed)
            {
                LastMessage = "Windows non consente a questa app di cambiare la radio; usa le impostazioni di sistema.";
                return null;
            }

            IReadOnlyList<Radio> radios = await Radio.GetRadiosAsync();
            Radio? radio = radios.FirstOrDefault(candidate => candidate.Kind == kind);
            if (radio is null)
                return null;

            if (kind == RadioKind.WiFi)
                _wifiRadio = radio;
            else
                _bluetoothRadio = radio;

            return radio;
        }
        catch (Exception ex)
        {
            Log.Write("Wireless radio access failed: " + ex.Message);
            return null;
        }
    }

    private async Task<bool> SetRadioAsync(Radio radio, bool on, string label)
    {
        try
        {
            RadioAccessStatus status = await radio.SetStateAsync(on ? RadioState.On : RadioState.Off);
            if (status != RadioAccessStatus.Allowed)
            {
                LastMessage = $"Windows ha rifiutato il cambio di stato {label}.";
                return false;
            }

            LastMessage = on ? $"{label} attivato." : $"{label} disattivato.";
            return true;
        }
        catch (Exception ex)
        {
            LastMessage = $"Impossibile cambiare lo stato {label}: " + ex.Message;
            Log.Write($"{label} state change failed: " + ex.Message);
            return false;
        }
    }

    private static bool HasWifiAdapter()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces().Any(nic =>
                nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211);
        }
        catch
        {
            return false;
        }
    }

    internal static bool IsOpenSecurity(string auth, string encryption) =>
        auth.Contains("open", StringComparison.OrdinalIgnoreCase) ||
        auth.Contains("apri", StringComparison.OrdinalIgnoreCase) ||
        auth.Contains("aperta", StringComparison.OrdinalIgnoreCase) ||
        auth.Contains("nessuna", StringComparison.OrdinalIgnoreCase) ||
        auth.Contains("none", StringComparison.OrdinalIgnoreCase) ||
        encryption.Contains("nessuna", StringComparison.OrdinalIgnoreCase) ||
        encryption.Contains("none", StringComparison.OrdinalIgnoreCase);

    internal static bool IsWepSecurity(string auth, string encryption) =>
        auth.Contains("wep", StringComparison.OrdinalIgnoreCase) ||
        encryption.Contains("wep", StringComparison.OrdinalIgnoreCase);

    internal static List<WifiNetworkItem> ParseNetworks(
        string output, HashSet<string> saved, string current)
    {
        var networks = new Dictionary<string, WifiNetworkItem>(StringComparer.OrdinalIgnoreCase);
        string? ssid = null;
        string auth = "";
        string encryption = "";
        int signal = 0;

        void Flush()
        {
            if (string.IsNullOrWhiteSpace(ssid))
                return;

            bool open = IsOpenSecurity(auth, encryption);
            bool isSaved = saved.Contains(ssid);
            bool connected = string.Equals(ssid, current, StringComparison.OrdinalIgnoreCase);
            int clamped = Math.Clamp(signal, 0, 100);
            string action = connected ? "Connesso" : "Connetti";
            string detail = connected
                ? $"{clamped}% · Connessa"
                : isSaved
                    ? $"{clamped}% · Salvata"
                    : open
                        ? $"{clamped}% · Aperta"
                        : $"{clamped}% · Protetta";

            var item = new WifiNetworkItem(ssid.Trim(), clamped,
                detail, action, connected, isSaved, !open, auth, encryption);

            if (!networks.TryGetValue(ssid, out WifiNetworkItem? existing) ||
                item.Signal > existing.Signal)
                networks[ssid] = item;
        }

        foreach (string rawLine in output.Split('\n'))
        {
            string line = rawLine.TrimEnd('\r');
            Match match = SsidLine.Match(line);
            if (match.Success)
            {
                Flush();
                ssid = match.Groups["name"].Value;
                auth = "";
                encryption = "";
                signal = 0;
                continue;
            }

            if (ssid is null)
                continue;

            if (line.Contains("Autenticazione", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("Authentication", StringComparison.OrdinalIgnoreCase))
            {
                int colon = line.IndexOf(':');
                if (colon >= 0)
                    auth = line[(colon + 1)..].Trim();
                continue;
            }

            if (line.Contains("Crittografia", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("Encryption", StringComparison.OrdinalIgnoreCase))
            {
                int colon = line.IndexOf(':');
                if (colon >= 0)
                    encryption = line[(colon + 1)..].Trim();
                continue;
            }

            Match percent = PercentLine.Match(line);
            if (percent.Success && int.TryParse(percent.Groups["value"].Value, out int value))
                signal = Math.Max(signal, Math.Min(100, value));
        }

        Flush();
        return networks.Values
            .OrderByDescending(network => network.IsConnected)
            .ThenByDescending(network => network.Signal)
            .ThenBy(network => network.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    private static string ReadCurrentSsid(string interfacesOutput)
    {
        foreach (string line in interfacesOutput.Split('\n'))
        {
            Match match = InterfaceSsidLine.Match(line);
            if (match.Success)
                return match.Groups["name"].Value.Trim();
        }

        return "";
    }

    /// <summary>
    /// Profilo WLAN per l'utente corrente: aperto, WPA2-PSK/AES (vale anche per
    /// le reti WPA2/WPA3 di transizione) o WEP. I caratteri speciali della
    /// password vengono codificati per l'XML.
    /// </summary>
    internal static string BuildWifiProfile(string ssid, string? password, bool wep = false)
    {
        string name = SecurityElement.Escape(ssid) ?? "";
        string auth = password is null || wep ? "open" : "WPA2PSK";
        string encryption = password is null ? "none" : wep ? "WEP" : "AES";

        var builder = new StringBuilder();
        builder.AppendLine("<?xml version=\"1.0\" encoding=\"utf-8\"?>");
        builder.AppendLine("<WLANProfile xmlns=\"http://www.microsoft.com/networking/WLAN/profile/v1\">");
        builder.AppendLine($"  <name>{name}</name>");
        builder.AppendLine("  <SSIDConfig>");
        builder.AppendLine("    <SSID>");
        builder.AppendLine($"      <name>{name}</name>");
        builder.AppendLine("    </SSID>");
        builder.AppendLine("  </SSIDConfig>");
        builder.AppendLine("  <connectionType>ESS</connectionType>");
        builder.AppendLine("  <connectionMode>auto</connectionMode>");
        builder.AppendLine("  <MSM>");
        builder.AppendLine("    <security>");
        builder.AppendLine("      <authEncryption>");
        builder.AppendLine($"        <authentication>{auth}</authentication>");
        builder.AppendLine($"        <encryption>{encryption}</encryption>");
        builder.AppendLine("        <useOneX>false</useOneX>");
        builder.AppendLine("      </authEncryption>");
        if (password is not null)
        {
            builder.AppendLine("      <sharedKey>");
            builder.AppendLine($"        <keyType>{(wep ? "networkKey" : "passPhrase")}</keyType>");
            builder.AppendLine("        <protected>false</protected>");
            builder.AppendLine($"        <keyMaterial>{SecurityElement.Escape(password) ?? ""}</keyMaterial>");
            builder.AppendLine("      </sharedKey>");
        }
        builder.AppendLine("    </security>");
        builder.AppendLine("  </MSM>");
        builder.AppendLine("</WLANProfile>");
        return builder.ToString();
    }

    private static async Task<bool> WaitForAssociationAsync(string ssid, int timeoutMs)
    {
        int waited = 0;
        while (waited < timeoutMs)
        {
            await Task.Delay(450);
            waited += 450;
            NetshResult interfaces = await RunNetshAsync("wlan show interfaces");
            if (string.Equals(ReadCurrentSsid(interfaces.Output), ssid, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static Task DeleteProfileAsync(string ssid) =>
        RunNetshAsync($"wlan delete profile name=\"{CleanNetshName(ssid)}\"");

    private static string CleanNetshName(string name) => name.Replace("\"", "").Trim();

    private static Task<NetshResult> RunNetshAsync(string arguments) => Task.Run(() =>
    {
        try
        {
            var start = new ProcessStartInfo("netsh", arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using Process? process = Process.Start(start);
            if (process is null)
                return new NetshResult(-1, "");

            string output = process.StandardOutput.ReadToEnd();
            string error = process.StandardError.ReadToEnd();
            process.WaitForExit(6000);
            return new NetshResult(process.HasExited ? process.ExitCode : -1, output + error);
        }
        catch (Exception ex)
        {
            Log.Write("netsh failed: " + ex.Message);
            return new NetshResult(-1, "");
        }
    });

    private readonly record struct NetshResult(int ExitCode, string Output);
}
