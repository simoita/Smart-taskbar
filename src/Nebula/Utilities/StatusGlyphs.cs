namespace Nebula.Utilities;

/// <summary>
/// Glifi Fluent delle icone di stato (batteria, rete, Wi-Fi, Bluetooth, audio).
/// Le mappe sono pure funzioni: il selftest le verifica per ogni stato senza
/// dipendere dall'hardware del PC.
/// </summary>
public static class StatusGlyphs
{
    public const string BatteryAc = "\uE7E8";
    public const string BatteryFull = "\uE83F";
    public const string BatteryCharging9 = "\uE83E";
    public const string BatteryCharging10 = "\uEA93";

    public const string Wifi = "\uE701";
    public const string WifiNotConnected = "\uE871";
    public const string Ethernet = "\uE839";
    public const string Globe = "\uE774";
    public const string NetworkOffline = "\uF384";

    public const string Bluetooth = "\uE702";
    public const string Volume = "\uE767";
    public const string Mute = "\uE74F";
    public const string Play = "\uE768";
    public const string Pause = "\uE769";

    /// <summary>Glifo della batteria per livello e stato di carica.</summary>
    public static string BatteryGlyph(bool hasBattery, bool charging, int percent)
    {
        if (!hasBattery)
            return BatteryAc;

        int level = Math.Clamp(percent, 0, 100) / 10;
        if (level > 10)
            level = 10;

        if (!charging)
            return level >= 10 ? BatteryFull : ((char)(0xE850 + level)).ToString();

        return level switch
        {
            0 => "\uE85A",
            1 => "\uE85B",
            2 => "\uE85C",
            3 => "\uE85D",
            4 => "\uE85E",
            5 => "\uE85F",
            6 => "\uE860",
            7 => "\uE861",
            8 => "\uE862",
            9 => BatteryCharging9,
            _ => BatteryCharging10
        };
    }

    /// <summary>Glifo del widget Wi-Fi: connesso, attivo ma non connesso, spento.</summary>
    public static string WifiGlyph(bool supported, bool on, bool connected)
    {
        if (!supported || !on)
            return Wifi;

        return connected ? Wifi : WifiNotConnected;
    }

    /// <summary>Glifo del widget Rete in base all'adattatore attivo.</summary>
    public static string NetworkGlyph(string? kind) => kind switch
    {
        "wifi" => Wifi,
        "ethernet" => Ethernet,
        "other" => Globe,
        _ => NetworkOffline
    };

    /// <summary>Glifo del widget Bluetooth (connesso e attivo usano lo stesso segno, cambia il tono).</summary>
    public static string BluetoothGlyph() => Bluetooth;

    /// <summary>Tono del glifo per un widget di stato.</summary>
    public static string BatteryTone(bool hasBattery, bool charging, bool pluggedIn, int percent)
    {
        if (!hasBattery)
            return "Faint";
        if (charging)
            return "Success";
        if (pluggedIn && percent < 100)
            return "Warn";
        if (percent <= 20)
            return "Danger";
        if (percent <= 40)
            return "Warn";
        return "Default";
    }

    public static string WifiTone(bool supported, bool on, bool connected)
    {
        if (!supported || !on)
            return "Faint";
        return connected ? "Accent" : "Warn";
    }

    public static string BluetoothTone(bool supported, bool on, bool connected)
    {
        if (!supported || !on)
            return "Faint";
        return connected ? "Accent" : "Default";
    }

    public static string NetworkTone(bool available)
    {
        return available ? "Accent" : "Faint";
    }
}
