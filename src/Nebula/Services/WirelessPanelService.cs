using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;
using Windows.Devices.Radios;
using Windows.Networking.Connectivity;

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
    string Encryption = "",
    bool SignalKnown = true);

/// <summary>
/// Esito della ricerca reti. Da Windows 11 24H2 la posizione è obbligatoria
/// per vedere le reti vicine: in quel caso NeedsLocation è vero e Networks
/// contiene almeno i profili salvati, così il pannello resta utilizzabile.
/// </summary>
public sealed record WifiScanOutcome(
    IReadOnlyList<WifiNetworkItem> Networks,
    bool NeedsLocation,
    string Message);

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
    public async Task<WifiScanOutcome> ScanWifiAsync()
    {
        Task<NetshResult> scanTask = RunNetshAsync("wlan show networks mode=bssid");
        Task<NetshResult> profilesTask = RunNetshAsync("wlan show profiles");
        Task<NetshResult> interfacesTask = RunNetshAsync("wlan show interfaces");
        await Task.WhenAll(scanTask, profilesTask, interfacesTask);

        NetshResult scan = scanTask.Result;
        NetshResult profiles = profilesTask.Result;
        NetshResult interfaces = interfacesTask.Result;
        string? winrtSsid = TryGetConnectedSsid();
        return BuildScanOutcome(scan, profiles, interfaces, winrtSsid);
    }

    /// <summary>
    /// Compone l'esito della ricerca dagli output già letti. È separato da
    /// <see cref="ScanWifiAsync"/> per poter provare il blocco Posizione di
    /// Windows 11 24H2 e i profili salvati senza eseguire netsh.
    /// </summary>
    internal WifiScanOutcome BuildScanOutcome(
        NetshResult scan, NetshResult profiles, NetshResult interfaces, string? winrtSsid)
    {
        List<string> savedList = ParseSavedProfiles(profiles.Output);
        var saved = new HashSet<string>(savedList, StringComparer.OrdinalIgnoreCase);
        string current = !string.IsNullOrWhiteSpace(winrtSsid)
            ? winrtSsid!
            : ReadCurrentSsid(interfaces.Output);

        bool needsLocation = IsLocationBlocked(scan.Output) || IsLocationBlocked(interfaces.Output);
        List<WifiNetworkItem> networks = needsLocation
            ? new List<WifiNetworkItem>()
            : ParseNetworks(scan.Output, saved, current);

        // Se la ricerca è bloccata (o non restituisce nulla ma ci sono profili
        // salvati) i profili diventano l'elenco: ci si può comunque collegare e
        // cambiare rete, con un avviso chiaro sul perché manchino le altre.
        if (needsLocation || networks.Count == 0 && savedList.Count > 0)
        {
            var fallback = new List<WifiNetworkItem>();
            foreach (string name in savedList)
            {
                bool connected = string.Equals(name, current, StringComparison.OrdinalIgnoreCase);
                fallback.Add(new WifiNetworkItem(
                    name,
                    0,
                    connected ? "Connessa · reti vicine non visibili" : "Salvata · rete vicina non visibile",
                    connected ? "Connesso" : "Connetti",
                    connected,
                    true,
                    false,
                    "",
                    "",
                    SignalKnown: false));
            }

            networks = fallback
                .OrderByDescending(network => network.IsConnected)
                .ThenBy(network => network.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }

        _lastScan.Clear();
        foreach (WifiNetworkItem network in networks)
            _lastScan[network.Name] = network;

        string message = "";
        if (needsLocation)
        {
            message = "Windows richiede il servizio Posizione per mostrare le reti Wi-Fi vicine. Attivalo per vedere tutte le reti; nel frattempo puoi collegarti a quelle salvate.";
        }
        else if (networks.Count == 0)
        {
            if (scan.Output.Contains("wlansvc", StringComparison.OrdinalIgnoreCase) ||
                scan.Output.Contains("non è in esecuzione", StringComparison.OrdinalIgnoreCase) ||
                scan.Output.Contains("not running", StringComparison.OrdinalIgnoreCase))
            {
                message = "Il servizio Wi-Fi di Windows non è attivo. Avvialo o riavvia il PC.";
            }
            else if (scan.ExitCode != 0)
            {
                message = "Windows non ha restituito reti Wi-Fi. Controlla che il Wi-Fi sia attivo.";
            }
            else
            {
                message = "Nessuna rete Wi-Fi trovata nelle vicinanze.";
            }
        }

        LastMessage = message;
        return new WifiScanOutcome(networks, needsLocation, message);
    }

    internal static List<string> ParseSavedProfiles(string output)
    {
        var saved = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string rawLine in output.Split('\n'))
        {
            string line = rawLine.TrimEnd('\r');
            int colon = line.IndexOf(':');
            if (colon < 0 || line.TrimStart().StartsWith("Gruppo", StringComparison.OrdinalIgnoreCase) ||
                line.TrimStart().StartsWith("Group policy", StringComparison.OrdinalIgnoreCase))
                continue;

            string name = line[(colon + 1)..].Trim();
            if (name.Length > 0 &&
                !name.StartsWith("http", StringComparison.OrdinalIgnoreCase) &&
                !name.StartsWith("<", StringComparison.Ordinal) &&
                !int.TryParse(name, out _) &&
                seen.Add(name))
            {
                saved.Add(name);
            }
        }

        return saved;
    }

    /// <summary>
    /// Riconosce il messaggio con cui Windows 11 24H2+ nega l'elenco reti
    /// quando il servizio Posizione è spento ("...need location permission...",
    /// "Access is denied" / "...autorizzazione per la posizione... Accesso negato").
    /// </summary>
    internal static bool IsLocationBlocked(string output)
    {
        if (string.IsNullOrWhiteSpace(output))
            return false;

        string text = output.ToLowerInvariant();
        if (text.Contains("access is denied", StringComparison.Ordinal) ||
            text.Contains("accesso negato", StringComparison.Ordinal))
            return true;

        bool location = text.Contains("location", StringComparison.Ordinal) ||
                        text.Contains("posizione", StringComparison.Ordinal) ||
                        text.Contains("geolocal", StringComparison.Ordinal) ||
                        text.Contains("localisation", StringComparison.Ordinal) ||
                        text.Contains("ubicaci", StringComparison.Ordinal) ||
                        text.Contains("standort", StringComparison.Ordinal) ||
                        text.Contains("位置情報", StringComparison.Ordinal);
        bool permission = text.Contains("permission", StringComparison.Ordinal) ||
                          text.Contains("consent", StringComparison.Ordinal) ||
                          text.Contains("servizi", StringComparison.Ordinal) ||
                          text.Contains("services", StringComparison.Ordinal) ||
                          text.Contains("autorizzazione", StringComparison.Ordinal) ||
                          text.Contains("negato", StringComparison.Ordinal) ||
                          text.Contains("denied", StringComparison.Ordinal);
        return location && permission;
    }

    /// <summary>
    /// SSID connesso letto dall'API di connettività (non richiede la posizione,
    /// a differenza di netsh show interfaces su Windows 11 24H2+). Restituisce
    /// stringa vuota se non c'è una connessione Wi-Fi, null se l'API non risponde.
    /// </summary>
    public static string? TryGetConnectedSsid()
    {
        try
        {
            ConnectionProfile? profile = NetworkInformation.GetInternetConnectionProfile();
            if (profile?.IsWlanConnectionProfile == true)
            {
                string? ssid = profile.WlanConnectionProfileDetails?.GetConnectedSsid();
                if (!string.IsNullOrWhiteSpace(ssid))
                    return ssid;
            }

            foreach (ConnectionProfile candidate in NetworkInformation.GetConnectionProfiles())
            {
                if (candidate.IsWlanConnectionProfile &&
                    candidate.GetNetworkConnectivityLevel() != NetworkConnectivityLevel.None)
                {
                    string? ssid = candidate.WlanConnectionProfileDetails?.GetConnectedSsid();
                    if (!string.IsNullOrWhiteSpace(ssid))
                        return ssid;
                }
            }

            return "";
        }
        catch (Exception ex)
        {
            Log.Write("Connected SSID read failed: " + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Connette una rete. Le reti già salvate e quelle aperte si collegano
    /// subito; per una rete protetta nuova serve la password, che il pannello
    /// chiede inline e con cui crea il profilo dell'utente corrente. Se Windows
    /// rifiuta il profilo o l'associazione, il profilo appena creato viene
    /// rimosso, così un errore di battitura non lascia una rete salvata rotta.
    /// </summary>
    /// <summary>Scollega la rete Wi-Fi corrente senza cancellare il profilo.</summary>
    public async Task<WifiConnectResult> DisconnectWifiAsync()
    {
        LastMessage = "";
        NetshResult result = await RunNetshAsync("wlan disconnect");
        if (result.ExitCode != 0)
        {
            string message = IsLocationBlocked(result.Output)
                ? "Windows non consente la disconnessione senza il servizio Posizione."
                : "Windows non ha disconnesso il Wi-Fi. Riprova.";
            LastMessage = message;
            return new WifiConnectResult(false, message);
        }

        return new WifiConnectResult(true, "Wi-Fi disconnesso.");
    }

    /// <summary>Dimentica un profilo Wi-Fi salvato (rete e password).</summary>
    public async Task<WifiConnectResult> ForgetWifiAsync(string ssid)
    {
        LastMessage = "";
        NetshResult result = await DeleteProfileAsync(ssid);
        if (result.ExitCode != 0)
        {
            return new WifiConnectResult(false,
                $"Windows non ha rimosso il profilo di «{ssid}». Potrebbe essere gestito dal sistema.");
        }

        _lastScan.Remove(ssid);
        return new WifiConnectResult(true, $"Profilo di «{ssid}» rimosso.");
    }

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
        bool wpa3 = !open && !wep && IsWpa3Security(network.Auth) &&
                    !network.Auth.Contains("WPA2", StringComparison.OrdinalIgnoreCase);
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
            string xml = BuildWifiProfile(network.Name, open ? null : password, wep, wpa3);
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
    /// <summary>Numero di dispositivi Bluetooth attualmente connessi (per l'icona di stato).</summary>
    public async Task<int> GetConnectedBluetoothCountAsync()
    {
        try
        {
            string selector = BluetoothDevice.GetDeviceSelectorFromConnectionStatus(
                BluetoothConnectionStatus.Connected);
            DeviceInformationCollection devices = await DeviceInformation.FindAllAsync(selector);
            return devices.Count(device => !string.IsNullOrWhiteSpace(device.Name));
        }
        catch (Exception ex)
        {
            Log.Write("Bluetooth connected count failed: " + ex.Message);
            return 0;
        }
    }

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

    /// <summary>Apre la pagina Posizione di Windows, necessaria a netsh su Windows 11 24H2+.</summary>
    public static bool OpenLocationSettings()
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:privacy-location") { UseShellExecute = true });
            return true;
        }
        catch (Exception ex)
        {
            Log.Write("Location settings could not open: " + ex.Message);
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

    internal static bool IsWpa3Security(string auth) =>
        auth.Contains("WPA3", StringComparison.OrdinalIgnoreCase) ||
        auth.Contains("SAE", StringComparison.OrdinalIgnoreCase);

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
    internal static string BuildWifiProfile(string ssid, string? password, bool wep = false, bool wpa3 = false)
    {
        string name = SecurityElement.Escape(ssid) ?? "";
        string auth = password is null || wep ? "open" : wpa3 ? "WPA3SAE" : "WPA2PSK";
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
            await Task.Delay(350);
            waited += 350;

            // Prima l'API di connettività (funziona anche con la Posizione
            // spenta), poi netsh come conferma dove è disponibile.
            string? quick = TryGetConnectedSsid();
            if (!string.IsNullOrEmpty(quick) &&
                string.Equals(quick, ssid, StringComparison.OrdinalIgnoreCase))
                return true;

            NetshResult interfaces = await RunNetshAsync("wlan show interfaces");
            if (string.Equals(ReadCurrentSsid(interfaces.Output), ssid, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static Task<NetshResult> DeleteProfileAsync(string ssid) =>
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

    internal readonly record struct NetshResult(int ExitCode, string Output);
}
