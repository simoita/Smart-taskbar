using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Nebula.Interop;
using Nebula.Models;
using Nebula.Services;
using Nebula.Utilities;


namespace Nebula.ViewModels;

public sealed class DockViewModel : ObservableObject
{
    private static readonly CultureInfo Culture = CultureInfo.GetCultureInfo("it-IT");

    private readonly DispatcherTimer _clockTimer;
    private readonly DispatcherTimer _monitorTimer;
    private readonly Dictionary<string, ImageSource> _iconCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _iconsLoading = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _iconMisses = new(StringComparer.OrdinalIgnoreCase);
    // Running apps keep the order in which they first appeared. EnumWindows
    // returns windows in Z-order, which used to reshuffle the dock whenever an
    // app was opened or focused.
    private readonly List<string> _runningOrder = new();
    private string _timeText = "";
    private string _dateText = "";
    private ImageBrush? _backdrop;
    private double _lastAspect;
    private Brush _tintBrush = Brushes.Transparent;
    private Brush _strokeBrush = Brushes.Transparent;
    private Brush _glowBrush = Brushes.Transparent;
    private int _widgetSensorTick;
    private WirelessPanelService? _wireless;
    private MediaSessionMonitor? _media;
    private bool _wirelessRefreshing;
    private int _wirelessTick;
    private bool _wifiSupported;
    private bool _wifiOn;
    private bool _wifiConnected;
    private string _connectedSsid = "";
    private bool _bluetoothSupported;
    private bool _bluetoothOn;
    private int _bluetoothConnectedCount;
    private bool _compactApps;
    private double _appCompactScale = 1.0;

    public DockViewModel(AppSettings settings, ThemeEngine theme, WindowTracker tracker, SystemMonitor monitor)
    {
        Settings = settings;
        Theme = theme;
        Tracker = tracker;
        Monitor = monitor;
        // Volume and brightness are read lazily: only a bar that actually has
        // those widgets pays for the COM/DDC calls.
        Controls = new QuickControls(false);

        _clockTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        _clockTimer.Tick += (_, _) => UpdateClock();

        _monitorTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(2) };
        _monitorTimer.Tick += (_, _) =>
        {
            Monitor.Update();
            RefreshWidgetSensors();
            UpdateTaskbarWidgetValues();
            if (NeedsWirelessStatus && ++_wirelessTick % 3 == 0)
                _ = RefreshWirelessStatusAsync();
        };

        Settings.PropertyChanged += OnSettingsChanged;
        Theme.Changed += RefreshTheme;
        Tracker.Updated += RefreshItems;
        Tracker.ActiveChanged += RefreshActiveState;

        RefreshTheme();
        UpdateClock();
        RefreshTaskbarWidgets();
        RefreshDockButtons();
        _clockTimer.Start();
        _monitorTimer.Start();
        EnsureWirelessStatus();
    }

    public AppSettings Settings { get; }
    public ThemeEngine Theme { get; }
    public WindowTracker Tracker { get; }
    public SystemMonitor Monitor { get; }

    /// <summary>
    /// La sessione multimediale (WinRT) si apre alla prima lettura: un widget
    /// media o i controlli rapidi la chiedono davvero, una barra senza di loro
    /// non paga il caricamento delle proiezioni WinRT all'avvio.
    /// </summary>
    public MediaSessionMonitor Media
    {
        get
        {
            if (_media is null)
            {
                _media = new MediaSessionMonitor();
                _media.Changed += UpdateTaskbarWidgetValues;
            }

            _media.Start();
            return _media;
        }
    }

    public QuickControls Controls { get; }

    public ObservableCollection<DockItemViewModel> Items { get; } = new();

    // Stato wireless condiviso con i widget e i pulsanti della barra: le icone
    // mostrano connesso / attivo non connesso / spento senza aprire il pannello.
    public bool WifiSupported => _wifiSupported;
    public bool WifiOn => _wifiOn;
    public bool WifiConnected => _wifiConnected;
    public string ConnectedSsid => _connectedSsid;
    public bool BluetoothSupported => _bluetoothSupported;
    public bool BluetoothOn => _bluetoothOn;
    public int BluetoothConnectedCount => _bluetoothConnectedCount;

    /// <summary>Rilegge subito radio e connessioni (dopo un cambio dal pannello Rete).</summary>
    public void RefreshWirelessStatus() => _ = RefreshWirelessStatusAsync();

    /// <summary>I widget o i pulsanti wireless chiedono lo stato WinRT: senza di loro non serve.</summary>
    private bool NeedsWirelessStatus =>
        HasWidget("wifi") || HasWidget("bluetooth") || HasWidget("network") ||
        DockButtons.Any(button => button.Id is "wifi" or "bluetooth" or "network");

    private void EnsureWirelessStatus()
    {
        if (NeedsWirelessStatus)
            _ = RefreshWirelessStatusAsync();
    }

    private async Task RefreshWirelessStatusAsync()
    {
        if (_wirelessRefreshing)
            return;

        _wirelessRefreshing = true;
        try
        {
            WirelessPanelService wireless = _wireless ??= new WirelessPanelService();
            RadioStateInfo wifi = await wireless.GetWifiStateAsync().ConfigureAwait(true);
            RadioStateInfo bluetooth = await wireless.GetBluetoothStateAsync().ConfigureAwait(true);
            string? ssid = WirelessPanelService.TryGetConnectedSsid();
            bool wifiConnected = wifi.Supported && wifi.On &&
                                 (!string.IsNullOrWhiteSpace(ssid) ||
                                  (Monitor.NetworkAvailable && Monitor.NetworkKind == "wifi"));
            int bluetoothConnected = bluetooth.Supported && bluetooth.On
                ? await wireless.GetConnectedBluetoothCountAsync().ConfigureAwait(true)
                : 0;

            _wifiSupported = wifi.Supported;
            _wifiOn = wifi.On;
            _wifiConnected = wifiConnected;
            _connectedSsid = ssid ?? "";
            _bluetoothSupported = bluetooth.Supported;
            _bluetoothOn = bluetooth.On;
            _bluetoothConnectedCount = bluetoothConnected;
            UpdateTaskbarWidgetValues();
        }
        catch (Exception ex)
        {
            Log.Write("Wireless status refresh failed: " + ex.Message);
        }
        finally
        {
            _wirelessRefreshing = false;
        }
    }

    /// <summary>Widgets rendered directly in the taskbar, in user order.</summary>
    public ObservableCollection<TaskbarWidgetViewModel> TaskbarWidgetItems { get; } = new();

    /// <summary>Pulsanti extra della zona azioni, nell'ordine scelto.</summary>
    public ObservableCollection<DockButtonViewModel> DockButtons { get; } = new();

    public Visibility DockButtonsVisibility =>
        DockButtons.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    private const int MaxTrayIconsInBar = 8;

    /// <summary>Notification-area icons hosted by Nebula while it replaces the taskbar.</summary>
    public ObservableCollection<TrayIconViewModel> TrayIcons { get; } = new();

    /// <summary>Icons not shown in the strip: they live behind the chevron.</summary>
    public ObservableCollection<TrayIconViewModel> TrayOverflowIcons { get; } = new();

    public bool HasTrayIcons => TrayIcons.Count > 0 || TrayOverflowIcons.Count > 0;

    public Visibility TrayZoneVisibility => HasTrayIcons ? Visibility.Visible : Visibility.Collapsed;

    public Visibility TrayOverflowVisibility =>
        TrayOverflowIcons.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    public event Action? TrayIconsChanged;

    /// <summary>
    /// Applies the notification-area snapshot coming from the taskbar host.
    /// Promoted icons go in the strip (at most eight); everything else with a
    /// picture stays reachable behind the chevron, as in Windows 11.
    /// </summary>
    public void UpdateTrayIcons(IReadOnlyList<TrayIconSnapshot> icons)
    {
        Dispatcher? dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => UpdateTrayIcons(icons)));
            return;
        }

        var visible = icons.Where(icon => !icon.Hidden && icon.Icon is not null).ToList();
        var inBar = visible.Where(icon => icon.Promoted).Take(MaxTrayIconsInBar).ToList();
        var inBarIds = new HashSet<string>(inBar.Select(icon => icon.Id), StringComparer.Ordinal);
        var overflow = visible.Where(icon => !inBarIds.Contains(icon.Id)).ToList();

        // Molte app aggiornano solo il tooltip dell'icona di notifica (stato,
        // download, ora…). Ricostruire le collezioni e la barra a ogni modifica
        // faceva sparire e ricomparire la taskbar: qui si aggiornano solo i testi
        // in place e si avvisa la vista solo se cambia davvero la struttura.
        static bool SameStructure(ObservableCollection<TrayIconViewModel> current, List<TrayIconSnapshot> wanted)
        {
            if (current.Count != wanted.Count)
                return false;
            for (int i = 0; i < wanted.Count; i++)
            {
                if (!string.Equals(current[i].Id, wanted[i].Id, StringComparison.Ordinal) ||
                    !ReferenceEquals(current[i].Icon, wanted[i].Icon))
                    return false;
            }
            return true;
        }

        static void SyncTooltips(ObservableCollection<TrayIconViewModel> current, List<TrayIconSnapshot> wanted)
        {
            for (int i = 0; i < wanted.Count; i++)
            {
                if (!string.Equals(current[i].Tooltip, wanted[i].Tooltip, StringComparison.Ordinal))
                    current[i].Tooltip = wanted[i].Tooltip;
            }
        }

        bool inBarSame = SameStructure(TrayIcons, inBar);
        bool overflowSame = SameStructure(TrayOverflowIcons, overflow);
        if (inBarSame && overflowSame)
        {
            SyncTooltips(TrayIcons, inBar);
            SyncTooltips(TrayOverflowIcons, overflow);
            return;
        }

        if (!inBarSame)
        {
            TrayIcons.Clear();
            foreach (TrayIconSnapshot icon in inBar)
                TrayIcons.Add(new TrayIconViewModel(icon.Id, icon.Tooltip, icon.Icon!));
        }
        else
        {
            SyncTooltips(TrayIcons, inBar);
        }

        if (!overflowSame)
        {
            TrayOverflowIcons.Clear();
            foreach (TrayIconSnapshot icon in overflow)
                TrayOverflowIcons.Add(new TrayIconViewModel(icon.Id, icon.Tooltip, icon.Icon!));
        }
        else
        {
            SyncTooltips(TrayOverflowIcons, overflow);
        }

        OnPropertyChanged(nameof(HasTrayIcons));
        OnPropertyChanged(nameof(TrayZoneVisibility));
        OnPropertyChanged(nameof(TrayOverflowVisibility));
        TrayIconsChanged?.Invoke();
    }

    public string TimeText
    {
        get => _timeText;
        private set => SetProperty(ref _timeText, value);
    }

    public string DateText
    {
        get => _dateText;
        private set => SetProperty(ref _dateText, value);
    }

    public Brush TintBrush
    {
        get => _tintBrush;
        private set => SetProperty(ref _tintBrush, value);
    }

    public Brush StrokeBrush
    {
        get => _strokeBrush;
        private set => SetProperty(ref _strokeBrush, value);
    }

    public Brush GlowBrush
    {
        get => _glowBrush;
        private set => SetProperty(ref _glowBrush, value);
    }

    public ImageBrush? Backdrop
    {
        get => _backdrop;
        private set
        {
            if (SetProperty(ref _backdrop, value))
                OnPropertyChanged(nameof(BackdropVisibility));
        }
    }

    /// <summary>Lo sfondo del desktop traspare solo nella finitura Vetro: la lastra materiale è piena.</summary>
    public Visibility BackdropVisibility =>
        _backdrop is not null && DockFinish == "glass" ? Visibility.Visible : Visibility.Collapsed;

    public Visibility TintVisibility =>
        DockFinish == "glass" ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>studio, glass, flat or outline.</summary>
    public string DockFinish =>
        Settings.DockFinish is "studio" or "glass" or "flat" or "outline"
            ? Settings.DockFinish
            : "studio";

    public bool IsSimpleFinish => DockFinish is "flat" or "outline";

    /// <summary>Flat monochrome fill used by the simple finishes.</summary>
    public Brush FlatFillBrush
    {
        get
        {
            try
            {
                Color color = (Color)ColorConverter.ConvertFromString(Theme.Preset.GlassBottom);
                color.A = 0xFF;
                var brush = new SolidColorBrush(color);
                brush.Freeze();
                return brush;
            }
            catch
            {
                return Brushes.Black;
            }
        }
    }

    public Visibility FlatFillVisibility => IsSimpleFinish ? Visibility.Visible : Visibility.Collapsed;

    public Visibility ChromeGlowVisibility =>
        !IsSimpleFinish && Settings.ShowGlow ? Visibility.Visible : Visibility.Collapsed;

    public Visibility ChromeGrainVisibility =>
        !IsSimpleFinish && Settings.ShowGrain ? Visibility.Visible : Visibility.Collapsed;

    public Visibility ChromeShimmerVisibility =>
        !IsSimpleFinish && Settings.ShowShimmer ? Visibility.Visible : Visibility.Collapsed;

    public Visibility ChromeSheenVisibility =>
        !IsSimpleFinish && Settings.LiquidSheen ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Layers that belong to the textured surfaces (Studio and Vetro).</summary>
    public Visibility ChromeMaterialVisibility =>
        IsSimpleFinish ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>Only the outline finish keeps a border; flat is a clean solid bar.</summary>
    public Visibility ChromeBorderVisibility =>
        DockFinish == "flat" ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>
    /// The dockbar is a separate window drawn over the bar. When it is docked
    /// inside the bar the layout reserves exactly its compact width, so the
    /// capsule sits next to Start without covering an icon.
    /// </summary>
    public bool IslandInBar =>
        Settings.ShowIsland &&
        Settings.IslandPlacement == "taskbar" &&
        Settings.ReplaceWindowsTaskbar &&
        Settings.TaskbarFullWidth;

    public double IslandSlotWidth => IslandInBar ? CapsuleCompactWidth : 0;

    public Thickness IslandSlotMargin
    {
        get
        {
            // Same gutter on both sides of the capsule, tied to the bar's corners.
            double side = Math.Round(Math.Clamp(ShellInset * 0.75, 5, 8));
            return IslandInBar ? new Thickness(side, 0, side, 0) : new Thickness(0);
        }
    }

    public Visibility IslandSlotVisibility => IslandInBar
        ? Visibility.Visible
        : Visibility.Collapsed;

    // Scala delle misure della barra (DIP), studiata perché ogni valore resti
    // intero:
    //   altezza barra 44–92 (predefinita 62)
    //   slot icona   = icona + 12, tra 32 e altezza - 6   → 42 con icona 30
    //   corsia indicatore = 5, icona utile = slot - 7     → 30
    //   raggio slot  = 28% dello slot, max 12             → 12
    //   pulsante azione = 78% dello slot, 28–34           → 33
    //   area Start   = 40% dello slot, 14–18              → 17
    // Tutti i valori sono arrotondati: un bordo o un raggio frazionario si
    // legge come un bordo sporco a certe scale DPI.
    public double ItemSize =>
        Math.Round(Math.Clamp(Settings.IconSize + 12, 32, Math.Max(32, Settings.DockHeight - 6)));

    /// <summary>Corsia sotto le icone che ospita l'indicatore di stato.</summary>
    public double IndicatorLane => 5;
    public GridLength IndicatorLaneLength => new(IndicatorLane);

    // Il glifo lascia sempre la corsia dell'indicatore e 2 px di margine nel
    // proprio slot, così un'icona da 36 px non copre l'indicatore né tocca la
    // vicina.
    public double IconSize =>
        Math.Round(Math.Min(Settings.IconSize, Math.Max(16, ItemSize - IndicatorLane - 2)));

    public Thickness ItemMargin
    {
        get
        {
            double half = Math.Round(Settings.ItemSpacing / 2);
            return new Thickness(half, 0, half, 0);
        }
    }

    /// <summary>Vero quando la barra stringe le app e nasconde le icone fissate chiuse per lasciare spazio alle app aperte.</summary>
    public bool CompactApps => _compactApps;

    /// <summary>Scala applicata solo a slot e icona delle app quando la barra è stretta (1 = misure normali).</summary>
    public double AppCompactScale => _appCompactScale;

    /// <summary>Slot delle app nella barra, ridotto solo quando lo spazio non basta.</summary>
    public double AppItemSize => Math.Round(Math.Max(23, ItemSize * _appCompactScale));

    /// <summary>Icona delle app, sempre dentro il proprio slot e mai sotto 16 px.</summary>
    public double AppIconSize =>
        Math.Round(Math.Min(IconSize, Math.Max(16, AppItemSize - IndicatorLane - 2)));

    public Thickness AppItemMargin
    {
        get
        {
            double total = Math.Max(0, Math.Round(Settings.ItemSpacing * _appCompactScale));
            double left = Math.Round(total / 2);
            return new Thickness(left, 0, total - left, 0);
        }
    }

    public double AppItemRadiusValue => Math.Round(Math.Min(AppItemSize * 0.28, 12));
    public CornerRadius AppItemRadius => new(AppItemRadiusValue);

    /// <summary>
    /// La barra decide quando stringere le app: qui si aggiornano in un colpo
    /// solo modalità e scala, così il layout viene rimisurato con le misure vere.
    /// </summary>
    public void SetAppCompactLayout(bool compact, double scale)
    {
        scale = Math.Clamp(scale, 0.5, 1.0);
        if (Math.Abs(scale - 1.0) < 0.01)
            scale = 1.0;

        bool compactChanged = _compactApps != compact;
        bool scaleChanged = Math.Abs(_appCompactScale - scale) > 0.005;
        if (!compactChanged && !scaleChanged)
            return;

        _compactApps = compact;
        _appCompactScale = scale;
        if (scaleChanged)
            RaiseAppMetrics();
        if (compactChanged)
            RefreshItems();
    }

    private void RaiseAppMetrics()
    {
        OnPropertyChanged(nameof(CompactApps));
        OnPropertyChanged(nameof(AppCompactScale));
        OnPropertyChanged(nameof(AppItemSize));
        OnPropertyChanged(nameof(AppIconSize));
        OnPropertyChanged(nameof(AppItemMargin));
        OnPropertyChanged(nameof(AppItemRadiusValue));
        OnPropertyChanged(nameof(AppItemRadius));
        double icon = AppIconSize;
        foreach (DockItemViewModel item in Items)
            item.SetVisualIconSize(icon);
    }

    /// <summary>App di prova per il selftest: non entrano mai nel tracker reale.</summary>
    internal List<AppGroup> SyntheticGroupsForTest { get; } = new();

    /// <summary>
    /// Raggio della lastra. Una taskbar a tutta larghezza usa gli angoli di
    /// Windows 11 (16 px, 18 con le finiture semplici); una dock flottante
    /// segue il cursore "Angoli" scelto dall'utente, senza mai superare metà
    /// altezza (una pillola degenere) né un massimo di 30 px.
    /// </summary>
    public double ShellRadiusValue
    {
        get
        {
            // La barra acrilica è ritagliata dalla finestra stessa: un guscio
            // arrotondato dentro una finestra quadrata mostrerebbe lo sfondo.
            if (Settings.DockSystemMaterial && Settings.TaskbarFullWidth && SystemMaterial.IsSupported)
                return 0;

            double radius;
            if (Settings.ReplaceWindowsTaskbar && Settings.TaskbarFullWidth)
                radius = Settings.DockFinish == "studio" ? 16 : 18;
            else
                radius = Math.Min(
                    Settings.CornerRadius * Theme.Preset.RadiusBias,
                    Settings.DockHeight / 2.0);

            return Math.Round(Math.Clamp(radius, 8, 30));
        }
    }

    public CornerRadius ShellRadius => new(ShellRadiusValue);

    /// <summary>
    /// La barra che sostituisce la taskbar a tutta larghezza appoggia sul bordo
    /// basso del monitor: parte dal bordo dello schermo senza cornice sotto e
    /// conserva l'arrotondamento solo in alto. Con un margine dal bordo scelto
    /// dall'utente la barra resta staccata e arrotondata anche sotto.
    /// </summary>
    public bool IsFlushTaskbar =>
        Settings.ReplaceWindowsTaskbar &&
        Settings.TaskbarFullWidth &&
        !Settings.DockOnTop &&
        Settings.EdgeMargin <= 0.5;

    /// <summary>Stessa regola sul bordo superiore quando la barra è in alto.</summary>
    public bool IsFlushTop =>
        Settings.ReplaceWindowsTaskbar &&
        Settings.TaskbarFullWidth &&
        Settings.DockOnTop &&
        Settings.EdgeMargin <= 0.5;

    /// <summary>Angoli della barra: arrotondati verso il desktop, squadrati sul bordo schermo.</summary>
    public CornerRadius ShellCornerRadius => IsFlushTaskbar
        ? new CornerRadius(ShellRadiusValue, ShellRadiusValue, 0, 0)
        : IsFlushTop
            ? new CornerRadius(0, 0, ShellRadiusValue, ShellRadiusValue)
            : new CornerRadius(ShellRadiusValue);

    /// <summary>Raggio concentrico per tutto ciò che sta dentro il bordo da 1 px.</summary>
    public CornerRadius InnerRadius => new(Math.Max(0, ShellRadiusValue - 1));

    /// <summary>Il bisello disegnerebbe una riga sul bordo dello schermo.</summary>
    public Visibility ChromeBottomLineVisibility =>
        IsFlushTaskbar || IsFlushTop ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>
    /// Gutter between the shell edge and the first control. It follows the
    /// corner, so a bar with wide corners never shows icons squeezed into them.
    /// </summary>
    public double ShellInset => Math.Round(Math.Clamp(ShellRadiusValue * 0.40, 8, 12));
    public Thickness ZoneHostMargin => new(ShellInset, 0, ShellInset, 0);

    public double ItemRadiusValue => Math.Round(Math.Min(ItemSize * 0.28, 12));
    public CornerRadius ItemRadius => new(ItemRadiusValue);

    public double SeparatorHeight => Math.Round(Math.Clamp(ItemSize * 0.50, 18, 28));

    public Thickness SeparatorMargin
    {
        get
        {
            double side = Math.Round(Math.Clamp(Settings.ItemSpacing + 5, 6, 12));
            return new Thickness(side, 0, side, 0);
        }
    }

    public double ActionButtonSize => Math.Round(Math.Clamp(ItemSize * 0.78, 28, 34));
    public double StartGlyphSize => Math.Round(Math.Clamp(ItemSize * 0.40, 14, 18));

    /// <summary>Larghezza del campo "Cerca o chiedi" nella zona azioni.</summary>
    public double SearchButtonMinWidth => Math.Round(Math.Clamp(ActionButtonSize * 4.6, 140, 164));

    // La dockbar agganciata nella barra usa le stesse misure: diventa la riga
    // delle icone stessa, non una pillola più corta con proporzioni proprie.
    public double CapsuleHeight => Math.Max(28, Math.Round(ItemSize));

    public double CapsuleCompactWidth =>
        Math.Max(208, Math.Round(212 * Math.Clamp(Settings.IslandScale, 0.8, 1.3)));

    public double CapsuleRadiusValue =>
        Math.Round(Math.Min(ItemRadiusValue, CapsuleHeight / 2));

    public bool ShowPinned => Settings.ShowPinned;
    public bool ShowRunning => Settings.ShowRunning;

    public event Action? ItemsChanged;

    public void RefreshTheme()
    {
        TintBrush = Theme.TintBrush;
        StrokeBrush = Theme.DockStrokeBrush;
        GlowBrush = Theme.GlowBrush;
        OnPropertyChanged(nameof(FlatFillBrush));
        OnPropertyChanged(nameof(BackdropVisibility));
        OnPropertyChanged(nameof(TintVisibility));
        RaiseBarMetrics();
        if (_lastAspect > 0.1)
            Backdrop = BackdropFactory.Get(_lastAspect);
    }

    /// <summary>
    /// Pushes every derived metric at once. The bar and the dockbar read the
    /// same values, so a change of height, icon size or corner cannot leave one
    /// surface with the geometry of the previous setting.
    /// </summary>
    private void RaiseBarMetrics()
    {
        OnPropertyChanged(nameof(ShellRadiusValue));
        OnPropertyChanged(nameof(ShellRadius));
        OnPropertyChanged(nameof(IsFlushTaskbar));
        OnPropertyChanged(nameof(IsFlushTop));
        OnPropertyChanged(nameof(ShellCornerRadius));
        OnPropertyChanged(nameof(InnerRadius));
        OnPropertyChanged(nameof(ChromeBottomLineVisibility));
        OnPropertyChanged(nameof(ShellInset));
        OnPropertyChanged(nameof(ZoneHostMargin));
        OnPropertyChanged(nameof(ItemSize));
        OnPropertyChanged(nameof(IndicatorLane));
        OnPropertyChanged(nameof(IndicatorLaneLength));
        OnPropertyChanged(nameof(IconSize));
        OnPropertyChanged(nameof(ItemMargin));
        OnPropertyChanged(nameof(ItemRadiusValue));
        OnPropertyChanged(nameof(ItemRadius));
        OnPropertyChanged(nameof(CompactApps));
        OnPropertyChanged(nameof(AppCompactScale));
        OnPropertyChanged(nameof(AppItemSize));
        OnPropertyChanged(nameof(AppIconSize));
        OnPropertyChanged(nameof(AppItemMargin));
        OnPropertyChanged(nameof(AppItemRadiusValue));
        OnPropertyChanged(nameof(AppItemRadius));
        OnPropertyChanged(nameof(SeparatorHeight));
        OnPropertyChanged(nameof(SeparatorMargin));
        OnPropertyChanged(nameof(ActionButtonSize));
        OnPropertyChanged(nameof(SearchButtonMinWidth));
        OnPropertyChanged(nameof(StartGlyphSize));
        OnPropertyChanged(nameof(CapsuleHeight));
        OnPropertyChanged(nameof(CapsuleCompactWidth));
        OnPropertyChanged(nameof(CapsuleRadiusValue));
        OnPropertyChanged(nameof(IslandSlotWidth));
        OnPropertyChanged(nameof(IslandSlotMargin));

        double icon = AppIconSize;
        foreach (DockItemViewModel item in Items)
            item.SetVisualIconSize(icon);
    }

    /// <summary>Re-reads the wallpaper after Windows changed it.</summary>
    public void RefreshBackdrop()
    {
        if (_lastAspect > 0.1)
            Backdrop = BackdropFactory.Get(_lastAspect);
    }

    public void SetDockSize(double width, double height)
    {
        if (width < 2 || height < 2)
            return;

        double aspect = width / height;
        if (Math.Abs(aspect - _lastAspect) < 0.01)
            return;

        _lastAspect = aspect;
        Backdrop = BackdropFactory.Get(aspect);
    }

    public void UpdateClock()
    {
        DateTime now = DateTime.Now;
        string format = Settings.Clock24Hour
            ? (Settings.ShowSeconds ? "HH:mm:ss" : "HH:mm")
            : (Settings.ShowSeconds ? "h:mm:ss tt" : "h:mm tt");

        TimeText = now.ToString(format, Culture);

        string date = now.ToString("ddd d MMM", Culture);
        DateText = date.Length > 1
            ? char.ToUpper(date[0], Culture) + date[1..]
            : date;

        // Wake every widget only when the text they show can actually change.
        // Without seconds the clock changes once a minute, so the 2 s sensor
        // tick keeps it current; refreshing all widgets every second was pure
        // property churn on the UI thread.
        if (Settings.ShowSeconds && TaskbarWidgetItems.Any(widget => widget.IsClock))
            UpdateTaskbarWidgetValues();
    }

    public void RefreshTaskbarWidgets()
    {
        TaskbarWidgetItems.Clear();
        foreach (string id in Settings.TaskbarWidgets ?? new List<string>())
        {
            TaskbarWidgetDefinition? definition = TaskbarWidgetCatalog.Find(id);
            if (definition is null)
                continue;

            string mode = Settings.TaskbarWidgetModes is { } modes &&
                          modes.TryGetValue(definition.Id, out string? configured)
                ? configured
                : "expanded";
            var widget = new TaskbarWidgetViewModel(definition, mode);
            TaskbarWidgetItems.Add(widget);
        }

        UpdateTaskbarWidgetValues();
        RefreshWidgetSensors(force: true);
        EnsureWirelessStatus();
    }

    /// <summary>
    /// Rebuilds the extra dock buttons in the configured order. Unknown ids and
    /// duplicates (a hand-edited settings file) are ignored here too, so the dock
    /// never shows a button that does nothing.
    /// </summary>
    public void RefreshDockButtons()
    {
        DockButtons.Clear();

        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string id in Settings.DockButtons ?? new List<string>())
        {
            TaskbarWidgetDefinition? definition = DockButtonCatalog.Find(id);
            if (definition is null || !used.Add(definition.Id))
                continue;

            DockButtons.Add(new DockButtonViewModel(definition));
        }

        OnPropertyChanged(nameof(DockButtonsVisibility));
        EnsureWirelessStatus();
    }

    /// <summary>
    /// Reorders the bar by dragging one widget onto another. The dragged widget
    /// lands in front of the target, which matches the direction of the drag.
    /// </summary>
    public void MoveTaskbarWidget(string fromId, string toId)
    {
        var widgets = new List<string>(Settings.TaskbarWidgets ?? new List<string>());
        int from = widgets.FindIndex(id => string.Equals(id, fromId, StringComparison.OrdinalIgnoreCase));
        int to = widgets.FindIndex(id => string.Equals(id, toId, StringComparison.OrdinalIgnoreCase));
        if (from < 0 || to < 0 || from == to)
            return;

        string moved = widgets[from];
        widgets.RemoveAt(from);
        to = widgets.FindIndex(id => string.Equals(id, toId, StringComparison.OrdinalIgnoreCase));
        widgets.Insert(to < 0 ? widgets.Count : to, moved);
        Settings.TaskbarWidgets = widgets;
    }

    /// <summary>
    /// Keeps the volume and brightness widgets current without polling the
    /// expensive endpoints when those widgets are not on the bar.
    /// </summary>
    private void RefreshWidgetSensors(bool force = false)
    {
        _widgetSensorTick++;
        try
        {
            if (HasWidget("volume") && (force || _widgetSensorTick % 3 == 0))
                Controls.RefreshVolumeOnly();
            if (HasWidget("brightness") && (force || _widgetSensorTick % 15 == 0))
                Controls.RefreshBrightnessOnly();
        }
        catch (Exception ex)
        {
            // A missing audio/brightness endpoint only blanks that widget.
            Log.Write("Widget sensor refresh failed: " + ex.Message);
        }
    }

    private bool HasWidget(string id) =>
        TaskbarWidgetItems.Any(widget =>
            string.Equals(widget.Id, id, StringComparison.OrdinalIgnoreCase));

    public void UpdateTaskbarWidgetValues()
    {
        foreach (TaskbarWidgetViewModel widget in TaskbarWidgetItems)
            widget.Apply(this);
        UpdateDockButtonStates();
    }

    /// <summary>Allinea i pulsanti extra della dockbar agli stessi stati dei widget.</summary>
    private void UpdateDockButtonStates()
    {
        if (DockButtons.Count == 0)
            return;

        bool wifiConnected = WifiOn &&
                             (WifiConnected ||
                              (Monitor.NetworkAvailable && Monitor.NetworkKind == "wifi"));
        bool bluetoothConnected = BluetoothOn && BluetoothConnectedCount > 0;

        foreach (DockButtonViewModel button in DockButtons)
        {
            switch (button.Id)
            {
                case "wifi":
                    button.SetState(
                        StatusGlyphs.WifiGlyph(WifiSupported, WifiOn, wifiConnected),
                        StatusGlyphs.WifiTone(WifiSupported, WifiOn, wifiConnected));
                    break;
                case "bluetooth":
                    button.SetState(
                        StatusGlyphs.BluetoothGlyph(),
                        StatusGlyphs.BluetoothTone(BluetoothSupported, BluetoothOn, bluetoothConnected));
                    break;
                case "network":
                    button.SetState(
                        StatusGlyphs.NetworkGlyph(Monitor.NetworkKind),
                        StatusGlyphs.NetworkTone(Monitor.NetworkAvailable));
                    break;
                case "volume":
                    button.SetState(
                        Controls.VolumeSupported && Controls.Muted ? StatusGlyphs.Mute : StatusGlyphs.Volume,
                        !Controls.VolumeSupported ? "Faint" : Controls.Muted ? "Warn" : "Default");
                    break;
                case "media":
                    bool playing = Media.Current?.IsPlaying == true;
                    button.SetState(playing ? StatusGlyphs.Pause : StatusGlyphs.Play,
                        Media.Current is null ? "Default" : playing ? "Accent" : "Warn");
                    break;
            }
        }
    }

    /// <summary>
    /// Moves the active highlight after an Alt+Tab. The tracker already knows
    /// that only the foreground changed, so this must not rebuild the list.
    /// </summary>
    private void RefreshActiveState()
    {
        foreach (DockItemViewModel item in Items)
            item.RaiseActiveChanged();
    }

    public void RefreshItems()
    {
        List<AppGroup> groups = Tracker.Groups.ToList();
        foreach (AppGroup extra in SyntheticGroupsForTest)
        {
            if (!groups.Any(g => string.Equals(g.ExePath, extra.ExePath, StringComparison.OrdinalIgnoreCase)))
                groups.Add(extra);
        }
        var usedGroups = new HashSet<AppGroup>();
        var specs = new List<(string Key, DockItemViewModel? Existing, PinSpec? Pin, AppGroup? Group)>();

        if (Settings.ShowPinned)
        {
            var seenTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (PinSpec pin in BuildPins())
            {
                if (pin.Target is not null && !seenTargets.Add(pin.Target))
                    continue;

                AppGroup? match = groups.FirstOrDefault(g =>
                    !usedGroups.Contains(g) &&
                    pin.Target is not null &&
                    string.Equals(g.ExePath, pin.Target, StringComparison.OrdinalIgnoreCase));

                match ??= groups.FirstOrDefault(g =>
                    !usedGroups.Contains(g) &&
                    string.Equals(g.Name, pin.Name, StringComparison.OrdinalIgnoreCase));

                if (match is not null)
                    usedGroups.Add(match);

                // Su barre strette le app aperte hanno la precedenza: le
                // fissate chiuse spariscono finché c'è almeno un'app aperta e
                // tornano appena la barra ha di nuovo spazio.
                if (_compactApps && Settings.ShowRunning && match is null && groups.Count > 0)
                    continue;

                specs.Add(("pin:" + pin.Path, Items.FirstOrDefault(i => i.Key == "pin:" + pin.Path), pin, match));
            }
        }

        if (Settings.ShowRunning)
        {
            var byPath = groups.ToDictionary(group => group.ExePath, StringComparer.OrdinalIgnoreCase);
            var ordered = new List<AppGroup>();

            // Existing running entries keep their position even if Windows
            // reports the windows in a different Z-order now.
            foreach (string key in _runningOrder.ToList())
            {
                if (byPath.TryGetValue(key, out AppGroup? group) && !usedGroups.Contains(group))
                {
                    ordered.Add(group);
                    usedGroups.Add(group);
                }
            }

            // Brand-new apps append to the right instead of reordering the bar.
            foreach (AppGroup group in groups.OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                if (usedGroups.Contains(group))
                    continue;

                ordered.Add(group);
                usedGroups.Add(group);
                _runningOrder.Add(group.ExePath);
            }

            var live = new HashSet<string>(groups.Select(group => group.ExePath), StringComparer.OrdinalIgnoreCase);
            _runningOrder.RemoveAll(path => !live.Contains(path));

            foreach (AppGroup group in ordered)
                specs.Add(("run:" + group.ExePath, Items.FirstOrDefault(i => i.Key == "run:" + group.ExePath), null, group));
        }
        else
        {
            // Lo Studio di Nebula deve comparire come app aperta anche quando
            // le altre app in esecuzione sono nascoste: è la finestra da cui si
            // torna alle impostazioni.
            string ownExe = Path.Combine(AppContext.BaseDirectory, "Nebula.exe");
            foreach (AppGroup group in groups)
            {
                bool isOwnStudio =
                    string.Equals(group.ExePath, ownExe, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(group.ExePath, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase);
                if (!isOwnStudio || usedGroups.Contains(group))
                    continue;

                usedGroups.Add(group);
                specs.Add(("run:" + group.ExePath,
                    Items.FirstOrDefault(i => i.Key == "run:" + group.ExePath), null, group));
            }
        }

        // The order the user set by dragging wins over the automatic one; keys
        // that were never dragged keep the order computed above.
        if (Settings.DockItemOrder is { Count: > 0 } preferred)
        {
            var rank = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int index = 0; index < preferred.Count; index++)
                rank.TryAdd(preferred[index], index);

            specs = specs
                .Select((spec, index) => (spec, index))
                .OrderBy(pair => rank.TryGetValue(pair.spec.Key, out int position) ? position : int.MaxValue)
                .ThenBy(pair => pair.index)
                .Select(pair => pair.spec)
                .ToList();
        }

        // Riusa i DockItemViewModel già esistenti anche quando l'elenco cambia:
        // prima ogni app aperta o chiusa svuotava e ricreava tutte le icone,
        // facendo lampeggiare la barra quando gli elementi erano tanti. Ora si
        // inseriscono, spostano o rimuovono solo le voci cambiate.
        var existingByKey = new Dictionary<string, DockItemViewModel>(StringComparer.OrdinalIgnoreCase);
        foreach (DockItemViewModel item in Items)
            existingByKey[item.Key] = item;

        var desired = new List<DockItemViewModel>(specs.Count);
        foreach (var spec in specs)
        {
            if (existingByKey.TryGetValue(spec.Key, out DockItemViewModel? existing))
            {
                desired.Add(existing);
                continue;
            }

            DockItemViewModel item = spec.Pin is not null
                ? DockItemViewModel.CreatePinned(
                    Settings,
                    spec.Pin.Path, spec.Pin.Name, spec.Pin.Target, spec.Group, spec.Existing?.Icon)
                : DockItemViewModel.CreateRunning(Settings, spec.Group!);
            item.SetVisualIconSize(AppIconSize);
            desired.Add(item);
        }

        bool structureChanged = desired.Count != Items.Count;
        if (!structureChanged)
        {
            for (int i = 0; i < desired.Count; i++)
            {
                if (!ReferenceEquals(Items[i], desired[i]))
                {
                    structureChanged = true;
                    break;
                }
            }
        }

        if (structureChanged)
        {
            for (int i = 0; i < desired.Count; i++)
            {
                DockItemViewModel wanted = desired[i];
                if (i < Items.Count && ReferenceEquals(Items[i], wanted))
                    continue;

                int current = -1;
                for (int j = i + 1; j < Items.Count; j++)
                {
                    if (ReferenceEquals(Items[j], wanted))
                    {
                        current = j;
                        break;
                    }
                }

                if (current >= 0)
                    Items.Move(current, i);
                else
                    Items.Insert(i, wanted);
            }

            while (Items.Count > desired.Count)
                Items.RemoveAt(Items.Count - 1);
        }

        for (int i = 0; i < specs.Count; i++)
        {
            DockItemViewModel item = Items[i];
            item.UpdateGroup(specs[i].Group);
            item.SetVisualIconSize(AppIconSize);
            if (item.Icon is null)
                item.Icon = FindCachedIcon(item);
            if (item.Icon is null)
                _ = LoadIconAsync(item);
        }

        if (structureChanged)
            ItemsChanged?.Invoke();
    }

    /// <summary>
    /// Moves a dock icon where the user dropped it and saves the result, so the
    /// order survives restarts, app launches and the tracker refreshing items.
    /// </summary>
    public void MoveItem(string fromKey, string toKey)
    {
        if (string.IsNullOrWhiteSpace(fromKey) || string.IsNullOrWhiteSpace(toKey) ||
            string.Equals(fromKey, toKey, StringComparison.OrdinalIgnoreCase))
            return;

        int from = Items.ToList().FindIndex(item =>
            string.Equals(item.Key, fromKey, StringComparison.OrdinalIgnoreCase));
        if (from < 0)
            return;

        List<string> order = Items.Select(item => item.Key).ToList();
        string moved = order[from];
        order.RemoveAt(from);

        int target = order.FindIndex(key =>
            string.Equals(key, toKey, StringComparison.OrdinalIgnoreCase));
        if (target < 0)
            target = order.Count;

        order.Insert(target, moved);

        Settings.DockItemOrder = order;
        ReorderPins(order);
        RefreshItems();
    }

    /// <summary>Keeps the Start panel pins in the same order as the bar.</summary>
    private void ReorderPins(IReadOnlyList<string> order)
    {
        var pinned = order
            .Where(key => key.StartsWith("pin:", StringComparison.Ordinal))
            .Select(key => key[4..])
            .Where(path => Settings.PinnedPaths.Contains(path, StringComparer.OrdinalIgnoreCase))
            .ToList();
        if (pinned.Count == 0)
            return;

        var rest = Settings.PinnedPaths
            .Where(path => !pinned.Contains(path, StringComparer.OrdinalIgnoreCase))
            .ToList();
        Settings.PinnedPaths.Clear();
        Settings.PinnedPaths.AddRange(pinned);
        Settings.PinnedPaths.AddRange(rest);
    }

    private async Task LoadIconAsync(DockItemViewModel item)
    {
        if (item.Icon is not null)
            return;

        List<string> candidates = IconCandidates(item)
            .Where(path => !_iconMisses.Contains(path))
            .ToList();
        if (candidates.Count == 0)
            return;

        if (!_iconsLoading.Add(candidates[0]))
            return;

        try
        {
            foreach (string path in candidates)
            {
                ImageSource? icon = await Task.Run(() => IconExtractor.FromPath(path)).ConfigureAwait(true);
                if (icon is null)
                {
                    // The shell cannot resolve this icon: remember the miss so
                    // the next tracker tick does not retry it forever.
                    _iconMisses.Add(path);
                    Log.Write("Icon unavailable: " + path);
                    continue;
                }

                _iconCache[path] = icon;
                foreach (DockItemViewModel current in Items.Where(i => i.Key == item.Key))
                    current.Icon = icon;
                return;
            }
        }
        finally
        {
            _iconsLoading.Remove(candidates[0]);
        }
    }

    private ImageSource? FindCachedIcon(DockItemViewModel item)
    {
        foreach (string path in IconCandidates(item))
        {
            if (_iconCache.TryGetValue(path, out ImageSource? icon))
                return icon;
        }

        return null;
    }

    private List<string> IconCandidates(DockItemViewModel item)
    {
        var candidates = new List<string>();
        foreach (KeyValuePair<string, string> pair in Settings.CustomIcons)
        {
            if (string.Equals(pair.Key, item.Key, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(pair.Key, item.LaunchPath, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(pair.Key, item.TargetPath, StringComparison.OrdinalIgnoreCase))
            {
                candidates.Add(pair.Value);
                break;
            }
        }
        if (!string.IsNullOrWhiteSpace(item.TargetPath))
            candidates.Add(item.TargetPath);

        if (item.IsPinned)
        {
            string? iconLocation = ShortcutResolver.ResolveIconLocation(item.LaunchPath);
            if (!string.IsNullOrWhiteSpace(iconLocation))
                candidates.Add(iconLocation);
        }

        if (!string.IsNullOrWhiteSpace(item.IconPath))
            candidates.Add(item.IconPath);

        return candidates.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public void RefreshIconOverrides()
    {
        _iconCache.Clear();
        _iconsLoading.Clear();
        _iconMisses.Clear();
        foreach (DockItemViewModel item in Items)
            item.Icon = null;
        RefreshItems();
    }

    private List<PinSpec> BuildPins()
    {
        var pins = new List<PinSpec>();
        foreach (string path in Settings.PinnedPaths)
        {
            if (string.IsNullOrWhiteSpace(path))
                continue;

            string name = Path.GetFileNameWithoutExtension(path);
            string? target = ShortcutResolver.ResolveExecutable(path);

            pins.Add(new PinSpec(path, name, target));
        }

        return pins;
    }

    public void RefreshFinish()
    {
        OnPropertyChanged(nameof(DockFinish));
        OnPropertyChanged(nameof(IsSimpleFinish));
        OnPropertyChanged(nameof(FlatFillBrush));
        OnPropertyChanged(nameof(FlatFillVisibility));
        OnPropertyChanged(nameof(ChromeGlowVisibility));
        OnPropertyChanged(nameof(ChromeGrainVisibility));
        OnPropertyChanged(nameof(ChromeShimmerVisibility));
        OnPropertyChanged(nameof(ChromeSheenVisibility));
        OnPropertyChanged(nameof(ChromeMaterialVisibility));
        OnPropertyChanged(nameof(ChromeBorderVisibility));
        OnPropertyChanged(nameof(BackdropVisibility));
        OnPropertyChanged(nameof(TintVisibility));
    }

    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(AppSettings.DockHeight):
            case nameof(AppSettings.CornerRadius):
            case nameof(AppSettings.IconSize):
            case nameof(AppSettings.ItemSpacing):
                RaiseBarMetrics();
                ItemsChanged?.Invoke();
                break;
            case nameof(AppSettings.TaskbarFullWidth):
            case nameof(AppSettings.ReserveTaskbarSpace):
            case nameof(AppSettings.ReplaceWindowsTaskbar):
            case nameof(AppSettings.DockOnTop):
            case nameof(AppSettings.EdgeMargin):
                RaiseBarMetrics();
                OnPropertyChanged(nameof(IslandInBar));
                OnPropertyChanged(nameof(IslandSlotVisibility));
                RefreshFinish();
                break;
            case nameof(AppSettings.IslandPlacement):
            case nameof(AppSettings.ShowIsland):
            case nameof(AppSettings.IslandScale):
                OnPropertyChanged(nameof(IslandInBar));
                OnPropertyChanged(nameof(CapsuleCompactWidth));
                OnPropertyChanged(nameof(IslandSlotWidth));
                OnPropertyChanged(nameof(IslandSlotMargin));
                OnPropertyChanged(nameof(IslandSlotVisibility));
                break;
            case nameof(AppSettings.ShowPinned):
            case nameof(AppSettings.ShowRunning):
                RefreshItems();
                break;
            case nameof(AppSettings.ShowOpenIndicator):
            case nameof(AppSettings.ShowMinimizedIndicator):
            case nameof(AppSettings.ShowClosedIndicator):
            case nameof(AppSettings.DockIndicatorStyle):
            case nameof(AppSettings.MinimizedIconOpacity):
            case nameof(AppSettings.ClosedIconOpacity):
                foreach (DockItemViewModel item in Items)
                    item.RefreshPresentation();
                break;
            case nameof(AppSettings.IconStyle):
            case nameof(AppSettings.IconShape):
            case nameof(AppSettings.CustomIconStyles):
                foreach (DockItemViewModel item in Items)
                    item.RefreshPresentation();
                break;
            case nameof(AppSettings.CustomIcons):
                RefreshIconOverrides();
                break;
            case nameof(AppSettings.ShowSeconds):
            case nameof(AppSettings.Clock24Hour):
                UpdateClock();
                break;
            case nameof(AppSettings.ShowDate):
                UpdateTaskbarWidgetValues();
                break;
            case nameof(AppSettings.DockButtons):
                RefreshDockButtons();
                break;
            case nameof(AppSettings.TaskbarWidgets):
            case nameof(AppSettings.TaskbarWidgetModes):
                RefreshTaskbarWidgets();
                break;
            case nameof(AppSettings.ShowGlow):
            case nameof(AppSettings.ShowGrain):
                OnPropertyChanged(nameof(Settings));
                RefreshFinish();
                break;
            case nameof(AppSettings.ShowShimmer):
            case nameof(AppSettings.LiquidSheen):
            case nameof(AppSettings.DockFinish):
                RefreshFinish();
                break;
        }
    }
}

internal sealed record PinSpec(string Path, string Name, string? Target);

/// <summary>One icon of the Windows notification area shown in the bar.</summary>
public sealed class TrayIconViewModel : ObservableObject
{
    private string _tooltip;

    public TrayIconViewModel(string id, string tooltip, ImageSource icon)
    {
        Id = id;
        _tooltip = tooltip;
        Icon = icon;
    }

    public string Id { get; }

    public string Tooltip
    {
        get => _tooltip;
        set => SetProperty(ref _tooltip, value);
    }

    public ImageSource Icon { get; }
}
