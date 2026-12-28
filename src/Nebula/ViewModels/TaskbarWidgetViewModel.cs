using System.Windows;
using Nebula.Models;
using Nebula.Services;
using Nebula.Utilities;

namespace Nebula.ViewModels;

public enum TaskbarWidgetKind
{
    Clock,
    Metric,
    Text,
    Icon,
    Media,
    Separator
}

/// <summary>
/// One entry of the taskbar strip. A single template renders every kind, so
/// users can freely reorder clock, metrics, shortcuts and separators.
/// </summary>
public sealed class TaskbarWidgetViewModel : ObservableObject
{
    private string _primaryText = "";
    private string _glyph = "";
    private string _glyphTone = "Default";
    private string _statusText = "";
    private string _secondaryText = "";
    private string _label = "";
    private string _label2 = "";
    private string _value2Text = "";
    private double _value;
    private double _value2;
    private bool _hasSecondBar;
    private bool _faulted;

    public TaskbarWidgetViewModel(TaskbarWidgetDefinition definition, string? mode = null)
    {
        Id = definition.Id;
        SupportsExpanded = definition.Expandable;
        // An icon-only widget has no rich layout: it stays an icon even when an
        // older profile saved "expanded" for it, so it is never treated (or
        // magnified) as an expanded widget.
        Mode = SupportsExpanded && !string.Equals(mode, "icon", StringComparison.OrdinalIgnoreCase)
            ? "expanded"
            : "icon";
        Name = definition.Name;
        Description = definition.Description;
        _glyph = definition.Glyph;

        Kind = definition.Id switch
        {
            "clock" => TaskbarWidgetKind.Clock,
            "cpu" or "ram" or "stats" or "disk" or "volume" or "brightness" => TaskbarWidgetKind.Metric,
            "battery" or "network" or "date" or "uptime" or "ramdetail" => TaskbarWidgetKind.Text,
            "media" => TaskbarWidgetKind.Media,
            "separator" => TaskbarWidgetKind.Separator,
            _ => TaskbarWidgetKind.Icon
        };

        _label = definition.Id switch
        {
            "cpu" => "CPU",
            "ram" => "RAM",
            "stats" => "CPU",
            "disk" => "DISCO",
            "volume" => "VOL",
            "brightness" => "LUM",
            _ => ""
        };
        _label2 = "RAM";
        IsMetric = Kind == TaskbarWidgetKind.Metric;
        IsText = Kind == TaskbarWidgetKind.Text;
        IsIcon = Kind == TaskbarWidgetKind.Icon;
        IsClock = Kind == TaskbarWidgetKind.Clock;
        IsMedia = Kind == TaskbarWidgetKind.Media;
        IsSeparator = Kind == TaskbarWidgetKind.Separator;
    }

    public string Id { get; }
    public string Name { get; }
    public string Description { get; }
    /// <summary>Glifo corrente: cambia con lo stato (batteria in carica, rete, Wi-Fi, Bluetooth…).</summary>
    public string Glyph
    {
        get => _glyph;
        private set => SetProperty(ref _glyph, value);
    }

    /// <summary>Tono del glifo: Default, Text, Accent, Success, Warn, Danger, Faint.</summary>
    public string GlyphTone
    {
        get => _glyphTone;
        private set => SetProperty(ref _glyphTone, value);
    }

    private void SetState(string? glyph, string tone, string status)
    {
        if (!string.IsNullOrEmpty(glyph))
            Glyph = glyph;
        GlyphTone = tone;
        StatusText = status;
    }

    private string StatusText
    {
        get => _statusText;
        set
        {
            if (SetProperty(ref _statusText, value))
                OnPropertyChanged(nameof(Tooltip));
        }
    }

    public string Mode { get; }
    public TaskbarWidgetKind Kind { get; }
    public string KindKey => Kind.ToString();
    public bool SupportsExpanded { get; }
    public bool IsIconMode => !SupportsExpanded || string.Equals(Mode, "icon", StringComparison.OrdinalIgnoreCase);
    public bool IsExpandedMode => SupportsExpanded && !IsIconMode;
    public string ModeKey => IsIconMode ? "Icon" : "Expanded";

    public bool IsClock { get; }
    public bool IsMetric { get; }
    public bool IsText { get; }
    public bool IsIcon { get; }
    public bool IsMedia { get; }
    public bool IsSeparator { get; }

    public string PrimaryText
    {
        get => _primaryText;
        set => SetProperty(ref _primaryText, value);
    }

    public string SecondaryText
    {
        get => _secondaryText;
        set
        {
            if (SetProperty(ref _secondaryText, value))
                OnPropertyChanged(nameof(HasSecondaryText));
        }
    }

    public bool HasSecondaryText => !string.IsNullOrWhiteSpace(_secondaryText);

    public string Label
    {
        get => _label;
        set => SetProperty(ref _label, value);
    }

    public string Label2
    {
        get => _label2;
        set => SetProperty(ref _label2, value);
    }

    public string Value2Text
    {
        get => _value2Text;
        set => SetProperty(ref _value2Text, value);
    }

    public double Value
    {
        get => _value;
        set => SetProperty(ref _value, value);
    }

    public double Value2
    {
        get => _value2;
        set => SetProperty(ref _value2, value);
    }

    public bool HasSecondBar
    {
        get => _hasSecondBar;
        set => SetProperty(ref _hasSecondBar, value);
    }

    private bool _mediaActive;
    private string _mediaTitle = "";
    private string _mediaArtist = "";
    private string _mediaGlyph = "\uE768";

    /// <summary>A session is playing or paused: the widget grows to show the track.</summary>
    public bool MediaActive
    {
        get => _mediaActive;
        set
        {
            if (!SetProperty(ref _mediaActive, value))
                return;

            OnPropertyChanged(nameof(MediaTextVisibility));
            OnPropertyChanged(nameof(Tooltip));
        }
    }

    public Visibility MediaTextVisibility => MediaActive ? Visibility.Visible : Visibility.Collapsed;

    public string MediaTitle
    {
        get => _mediaTitle;
        set
        {
            if (SetProperty(ref _mediaTitle, value))
                OnPropertyChanged(nameof(Tooltip));
        }
    }

    public string MediaArtist
    {
        get => _mediaArtist;
        set
        {
            if (!SetProperty(ref _mediaArtist, value))
                return;

            OnPropertyChanged(nameof(HasMediaArtist));
            OnPropertyChanged(nameof(Tooltip));
        }
    }

    public bool HasMediaArtist => !string.IsNullOrWhiteSpace(_mediaArtist);

    public string MediaGlyph
    {
        get => _mediaGlyph;
        set => SetProperty(ref _mediaGlyph, value);
    }

    public string Tooltip => IsMedia
        ? MediaActive
            ? HasMediaArtist ? $"{MediaTitle} — {MediaArtist}" : MediaTitle
            : "Nessun contenuto in riproduzione. Clic per play/pausa."
        : string.IsNullOrWhiteSpace(StatusText)
            ? Description
            : StatusText;

    /// <summary>
    /// Pulls fresh values from the dock. A sensor that fails (no battery, no
    /// brightness endpoint, a COM hiccup) must never break the other widgets or
    /// the bar refresh loop, so every update is isolated.
    /// </summary>
    public void Apply(DockViewModel dock)
    {
        try
        {
            ApplyCore(dock);
            _faulted = false;
        }
        catch (Exception ex)
        {
            if (_faulted)
                return;

            _faulted = true;
            PrimaryText = "—";
            Value = 0;
            Value2 = 0;
            Log.Write($"Taskbar widget '{Id}' update failed: {ex.Message}");
        }
    }

    private void ApplyCore(DockViewModel dock)
    {
        AppSettings settings = dock.Settings;
        StatusText = "";

        switch (Id)
        {
            case "clock":
                PrimaryText = dock.TimeText;
                SecondaryText = settings.ShowDate ? dock.DateText : "";
                break;

            case "date":
                PrimaryText = dock.DateText;
                break;

            case "cpu":
                Label = "CPU";
                PrimaryText = dock.Monitor.CpuText;
                Value = dock.Monitor.Cpu;
                HasSecondBar = false;
                break;

            case "ram":
                Label = "RAM";
                PrimaryText = dock.Monitor.RamText;
                Value = dock.Monitor.Ram;
                HasSecondBar = false;
                break;

            case "stats":
                Label = "CPU";
                PrimaryText = dock.Monitor.CpuText;
                Value = dock.Monitor.Cpu;
                Label2 = "RAM";
                Value2Text = dock.Monitor.RamText;
                Value2 = dock.Monitor.Ram;
                HasSecondBar = true;
                break;

            case "ramdetail":
                PrimaryText = dock.Monitor.RamDetail;
                break;

            case "disk":
                Label = "DISCO";
                PrimaryText = string.IsNullOrWhiteSpace(dock.Monitor.DiskFreeText)
                    ? "—"
                    : dock.Monitor.DiskFreeText;
                Value = dock.Monitor.DiskUsage;
                HasSecondBar = false;
                break;

            case "uptime":
                PrimaryText = dock.Monitor.Uptime;
                break;

            case "battery":
            {
                SystemMonitor monitor = dock.Monitor;
                bool charging = monitor.BatteryCharging || monitor.BatteryState == "charging";
                PrimaryText = monitor.HasBattery ? monitor.BatteryText : "AC";
                SetState(
                    StatusGlyphs.BatteryGlyph(monitor.HasBattery, charging, monitor.BatteryPercent),
                    StatusGlyphs.BatteryTone(monitor.HasBattery, charging, monitor.BatteryPlugged, monitor.BatteryPercent),
                    !monitor.HasBattery
                        ? "Alimentazione AC · nessuna batteria"
                        : monitor.BatteryState switch
                        {
                            "charging" => $"Batteria {monitor.BatteryText} · in carica",
                            "plugged" => $"Batteria {monitor.BatteryText} · alimentazione collegata, non in carica",
                            "full" => $"Batteria {monitor.BatteryText} · carica",
                            "low" => $"Batteria {monitor.BatteryText} · scarica, livello basso",
                            _ => $"Batteria {monitor.BatteryText} · scarica"
                        });
                break;
            }

            case "network":
            {
                SystemMonitor monitor = dock.Monitor;
                PrimaryText = monitor.NetworkText;
                string tone = StatusGlyphs.NetworkTone(monitor.NetworkAvailable);
                string status = !monitor.NetworkAvailable
                    ? "Nessuna connessione di rete"
                    : monitor.NetworkKind == "wifi" && !string.IsNullOrWhiteSpace(dock.ConnectedSsid)
                        ? $"Wi-Fi connesso a {dock.ConnectedSsid}"
                        : monitor.NetworkKind == "ethernet"
                            ? "Connessione Ethernet attiva"
                            : $"Rete connessa · {monitor.NetworkText}";
                SetState(StatusGlyphs.NetworkGlyph(monitor.NetworkKind), tone, status);
                break;
            }

            case "wifi":
            {
                bool connected = dock.WifiOn &&
                                 (dock.WifiConnected ||
                                  (dock.Monitor.NetworkAvailable && dock.Monitor.NetworkKind == "wifi"));
                SetState(
                    StatusGlyphs.WifiGlyph(dock.WifiSupported, dock.WifiOn, connected),
                    StatusGlyphs.WifiTone(dock.WifiSupported, dock.WifiOn, connected),
                    !dock.WifiSupported
                        ? "Wi-Fi non disponibile su questo PC"
                        : !dock.WifiOn
                            ? "Wi-Fi disattivato"
                            : connected
                                ? string.IsNullOrWhiteSpace(dock.ConnectedSsid)
                                    ? "Wi-Fi connesso"
                                    : $"Wi-Fi connesso a {dock.ConnectedSsid}"
                                : "Wi-Fi attivo · non connesso");
                break;
            }

            case "bluetooth":
            {
                bool connected = dock.BluetoothOn && dock.BluetoothConnectedCount > 0;
                SetState(
                    StatusGlyphs.BluetoothGlyph(),
                    StatusGlyphs.BluetoothTone(dock.BluetoothSupported, dock.BluetoothOn, connected),
                    !dock.BluetoothSupported
                        ? "Bluetooth non disponibile su questo PC"
                        : !dock.BluetoothOn
                            ? "Bluetooth disattivato"
                            : connected
                                ? dock.BluetoothConnectedCount == 1
                                    ? "Bluetooth connesso · 1 dispositivo"
                                    : $"Bluetooth connesso · {dock.BluetoothConnectedCount} dispositivi"
                                : "Bluetooth attivo · nessun dispositivo connesso");
                break;
            }

            case "volume":
                Label = "VOL";
                PrimaryText = dock.Controls.VolumeSupported
                    ? dock.Controls.Muted ? "Muto" : $"{dock.Controls.VolumePercent}%"
                    : "—";
                Value = dock.Controls.VolumeSupported ? dock.Controls.VolumePercent : 0;
                HasSecondBar = false;
                SetState(
                    dock.Controls.VolumeSupported && dock.Controls.Muted ? StatusGlyphs.Mute : StatusGlyphs.Volume,
                    !dock.Controls.VolumeSupported ? "Faint" : dock.Controls.Muted ? "Warn" : "Default",
                    !dock.Controls.VolumeSupported
                        ? "Volume non disponibile"
                        : dock.Controls.Muted
                            ? "Audio disattivato · clic per riattivare"
                            : $"Volume {dock.Controls.VolumePercent}% · clic per disattivare");
                break;

            case "brightness":
                Label = "LUM";
                PrimaryText = dock.Controls.BrightnessSupported
                    ? $"{dock.Controls.BrightnessPercent}%"
                    : "—";
                Value = dock.Controls.BrightnessSupported
                    ? Math.Max(0, dock.Controls.BrightnessPercent)
                    : 0;
                HasSecondBar = false;
                SetState(null, dock.Controls.BrightnessSupported ? "Default" : "Faint",
                    dock.Controls.BrightnessSupported
                        ? $"Luminosità {dock.Controls.BrightnessPercent}%"
                        : "Luminosità non controllabile su questo monitor");
                break;

            case "media":
            {
                MediaSessionInfo? media = dock.Media.Current;
                MediaActive = media is not null;
                MediaTitle = media?.Title ?? "";
                MediaArtist = media?.Artist ?? "";
                bool playing = media?.IsPlaying == true;
                MediaGlyph = playing ? StatusGlyphs.Pause : StatusGlyphs.Play;
                SetState(MediaGlyph, media is null ? "Default" : playing ? "Accent" : "Warn", "");
                break;
            }
        }
    }
}
