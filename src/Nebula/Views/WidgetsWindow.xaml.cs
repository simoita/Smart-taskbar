using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Nebula.Models;
using Nebula.Services;
using Nebula.Utilities;
using Nebula.ViewModels;

namespace Nebula.Views;

public enum WidgetsPanel
{
    Widget,
    Controls,
    Network
}

public partial class WidgetsWindow : Window
{
    private static readonly CultureInfo Culture = CultureInfo.GetCultureInfo("it-IT");
    private static readonly string[] Weekdays = { "lun", "mar", "mer", "gio", "ven", "sab", "dom" };
    private const double WifiListMaxHeight = 236;
    private const double BluetoothListMaxHeight = 146;

    private readonly DockViewModel _dock;
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _networkTimer;
    private readonly DispatcherTimer _transientTimer;
    private readonly QuickControls _controls = new();
    private readonly WirelessPanelService _wireless = new();
    private readonly ObservableCollection<WifiNetworkItem> _wifiNetworks = new();
    private readonly ObservableCollection<BluetoothDeviceItem> _bluetoothDevices = new();

    private bool _wifiBusy;
    private bool _bluetoothBusy;
    private bool _wifiToggleBusy;
    private bool _bluetoothToggleBusy;
    private bool _wifiConnectBusy;
    private int _wifiVersion;
    private int _bluetoothVersion;
    private bool _wifiKnown;
    private bool _wifiSupported;
    private bool _wifiOn;
    private bool _wifiNeedsLocation;
    private string _wifiScanMessage = "";
    private string _wifiConnectedSsid = "";
    private bool _passwordRevealed;
    private bool _bluetoothKnown;
    private bool _bluetoothSupported;
    private bool _bluetoothOn;
    private bool _networkOpenedOnce;
    private bool _suppressWirelessEvents;
    private DateTime _lastWifiScan = DateTime.MinValue;
    private DateTime _lastBluetoothScan = DateTime.MinValue;
    private WifiNetworkItem? _pendingWifi;
    private DateTime _lastControlsRefresh = DateTime.MinValue;
    private int _liveTick;
    private TextBlock? _transientTarget;
    private DateTime _month = new(DateTime.Today.Year, DateTime.Today.Month, 1);
    private WidgetsPanel _panel = WidgetsPanel.Widget;
    private bool _suppressControlEvents;
    private bool _userMoved;
    private double _preferredWidth = 461;
    private readonly Dictionary<string, TextBlock> _widgetValues = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TextBlock> _widgetGlyphs = new(StringComparer.OrdinalIgnoreCase);

    public WidgetsWindow(DockViewModel dock)
    {
        _dock = dock;
        InitializeComponent();
        TitleBarTheme.Apply(this);
        ZOrder.KeepAboveBars(this);
        DataContext = dock;

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) =>
        {
            if (_panel == WidgetsPanel.Widget)
            {
                CpuSpark.Values = dock.Monitor.CpuHistory;
                UpdateWidgetStripValues();
                UpdateBatteryVisual();
            }
            else if (_panel == WidgetsPanel.Controls)
            {
                RefreshControlsLive();
                UpdateNetworkCardVisual();
            }
        };
        _timer.Start();

        // Lo stato delle radio e dei dispositivi si aggiorna da solo, ma con
        // calma: le reti Wi-Fi si rileggono solo se l'ultima scansione è vecchia.
        _networkTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(7) };
        _networkTimer.Tick += (_, _) => _ = TickWirelessAsync();

        _transientTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _transientTimer.Tick += (_, _) =>
        {
            _transientTimer.Stop();
            if (_transientTarget is not null)
            {
                _transientTarget.Visibility = Visibility.Collapsed;
                _transientTarget = null;
            }
        };

        WifiList.ItemsSource = _wifiNetworks;
        BluetoothList.ItemsSource = _bluetoothDevices;

        _dock.Settings.PropertyChanged += OnSettingsChanged;
        _dock.Theme.Changed += OnThemeChanged;
        Loaded += OnLoaded;
        Closed += OnClosed;
    }

    public WidgetsPanel CurrentPanel => _panel;

    /// <summary>Vero mentre una ricerca Wi-Fi o Bluetooth è in corso (usato dal selftest).</summary>
    internal bool IsNetworkLoadingForTest => _wifiBusy || _bluetoothBusy;

    /// <summary>Switches the shared panel without creating another WPF surface.</summary>
    public void ShowPanel(WidgetsPanel panel)
    {
        if (panel == WidgetsPanel.Widget && !_dock.Settings.ShowWidgets)
            return;
        if (panel == WidgetsPanel.Controls && !_dock.Settings.ShowQuickControls)
            return;

        _panel = panel;
        ApplyPanel();

        if (IsLoaded)
            AnimateIn();
    }

    /// <summary>Keeps the shared panel in sync with the Studio switches.</summary>
    public void ApplyAvailability()
    {
        bool widgets = _dock.Settings.ShowWidgets;
        bool controls = _dock.Settings.ShowQuickControls;

        WidgetTab.Visibility = widgets ? Visibility.Visible : Visibility.Collapsed;
        ControlsTab.Visibility = controls ? Visibility.Visible : Visibility.Collapsed;
        NetworkTab.Visibility = Visibility.Visible;

        if (!widgets && !controls && _panel != WidgetsPanel.Network)
        {
            if (IsVisible)
                Close();
            return;
        }

        if (_panel == WidgetsPanel.Widget && !widgets)
            _panel = controls ? WidgetsPanel.Controls : WidgetsPanel.Network;
        if (_panel == WidgetsPanel.Controls && !controls)
            _panel = widgets ? WidgetsPanel.Widget : WidgetsPanel.Network;

        ApplyPanel();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        CpuSpark.Values = _dock.Monitor.CpuHistory;
        CpuSpark.Stroke = (Brush)FindResource("C.Accent");
        RefreshWidgetStrip();

        _dock.Monitor.Update();
        ApplyAvailability();
        RefreshControls();
        Dispatcher.InvokeAsync(PositionPanel, DispatcherPriority.Loaded);

        // The first placement is the one next to the dock; after that the panel
        // is a classic window and keeps wherever the user dragged it.
        Dispatcher.InvokeAsync(() => _userMoved = true, DispatcherPriority.ApplicationIdle);
        AnimateIn();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _timer.Stop();
        _networkTimer.Stop();
        _transientTimer.Stop();
        _wifiVersion++;
        _bluetoothVersion++;
        StopMotion();
        _dock.Settings.PropertyChanged -= OnSettingsChanged;
        _dock.Theme.Changed -= OnThemeChanged;
        CalendarGrid.Children.Clear();
        WidgetStrip.Children.Clear();
        _widgetValues.Clear();
        _widgetGlyphs.Clear();
        _controls.Dispose();
        DataContext = null;
        Content = null;
    }

    private void OnThemeChanged()
    {
        if (!IsLoaded)
            return;

        Dispatcher.InvokeAsync(() =>
        {
            CpuSpark.Stroke = (Brush)FindResource("C.Accent");
            UpdateBatteryVisual();
            UpdateNetworkCardVisual();
            UpdateWifiVisuals();
            UpdateBluetoothVisuals();
            StyleTab(WidgetTab, _panel == WidgetsPanel.Widget);
            StyleTab(ControlsTab, _panel == WidgetsPanel.Controls);
            StyleTab(NetworkTab, _panel == WidgetsPanel.Network);

            if (_panel == WidgetsPanel.Widget)
                BuildCalendar();
        }, DispatcherPriority.Background);
    }

    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AppSettings.MonitorIndex) && IsLoaded)
            Dispatcher.InvokeAsync(PositionPanel, DispatcherPriority.Background);

        if (e.PropertyName == nameof(AppSettings.PanelWidgets))
        {
            RefreshWidgetStrip();
            Dispatcher.InvokeAsync(PositionPanel, DispatcherPriority.Background);
        }

        if (e.PropertyName is nameof(AppSettings.ShowWidgets)
            or nameof(AppSettings.ShowQuickControls)
            or nameof(AppSettings.QuickControlsCompact))
        {
            ApplyAvailability();
            Dispatcher.InvokeAsync(PositionPanel, DispatcherPriority.Background);
        }

        if (e.PropertyName is nameof(AppSettings.AnimationsEnabled)
            or nameof(AppSettings.AnimationSpeed))
        {
            if (_dock.Settings.AnimationsEnabled && IsLoaded)
                AnimateIn();
            else
                StopMotion();
        }
    }

    private void ApplyPanel()
    {
        if (WidgetPage is null || ControlsPage is null)
            return;

        WidgetPage.Visibility = _panel == WidgetsPanel.Widget ? Visibility.Visible : Visibility.Collapsed;
        ControlsPage.Visibility = _panel == WidgetsPanel.Controls ? Visibility.Visible : Visibility.Collapsed;
        NetworkPage.Visibility = _panel == WidgetsPanel.Network ? Visibility.Visible : Visibility.Collapsed;

        PanelTitle.Text = _panel switch
        {
            WidgetsPanel.Widget => "Widget",
            WidgetsPanel.Controls => "Controlli rapidi",
            _ => "Wi-Fi e Bluetooth"
        };
        PanelSubtitle.Text = _panel switch
        {
            WidgetsPanel.Widget => "Calendario, sistema e widget",
            WidgetsPanel.Controls => "Volume, media, rete e luminosità",
            _ => "Reti e dispositivi, senza aprire Windows"
        };
        // La Card riempie la finestra: la larghezza del pannello è quella del
        // contenuto, senza cornice scura né pixel sprecati.
        Width = _panel switch
        {
            WidgetsPanel.Controls when _dock.Settings.QuickControlsCompact => 400,
            WidgetsPanel.Controls => 450,
            WidgetsPanel.Network => 470,
            _ => 440
        };
        _preferredWidth = Width;

        StyleTab(WidgetTab, _panel == WidgetsPanel.Widget);
        StyleTab(ControlsTab, _panel == WidgetsPanel.Controls);
        StyleTab(NetworkTab, _panel == WidgetsPanel.Network);

        if (_panel == WidgetsPanel.Network)
        {
            _timer.Stop();
            _networkTimer.Start();
            _ = OpenWirelessAsync();
        }
        else if (_panel == WidgetsPanel.Controls)
        {
            _timer.Start();
            _networkTimer.Stop();
            if (CalendarGrid.Children.Count > 0)
                CalendarGrid.Children.Clear();
            if (DateTime.UtcNow - _lastControlsRefresh > TimeSpan.FromSeconds(2))
                RefreshControls();
            else
                RefreshControlsLive();
        }
        else
        {
            _networkTimer.Stop();
            RefreshWidgetStrip();
            if (CalendarGrid.Children.Count == 0)
                BuildCalendar();
            _timer.Start();
        }

        if (IsLoaded)
            Dispatcher.InvokeAsync(PositionPanel, DispatcherPriority.Background);
    }

    private void AnimateIn()
    {
        StopMotion();

        if (!_dock.Settings.AnimationsEnabled)
            return;

        double seconds = 0.2 / Math.Clamp(_dock.Settings.AnimationSpeed, 0.5, 2);
        Card.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromSeconds(seconds))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
        PanelShift.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(18, 0, TimeSpan.FromSeconds(seconds + 0.06))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
    }

    private void StopMotion()
    {
        Card.BeginAnimation(OpacityProperty, null);
        PanelShift.BeginAnimation(TranslateTransform.YProperty, null);
        Card.Opacity = 1;
        PanelShift.Y = 0;
    }

    private void StyleTab(Button button, bool selected)
    {
        button.Background = selected
            ? (Brush)FindResource("C.PrimaryContainer")
            : Brushes.Transparent;
        button.Foreground = selected
            ? (Brush)FindResource("C.OnPrimaryContainer")
            : (Brush)FindResource("C.TextMuted");
    }

    private void PositionPanel()
    {
        // Widgets and quick controls open on the screen the user is working on,
        // like the Start panel.
        Rect work = ScreenGeometry.WorkAreaDip(ScreenGeometry.PanelTarget(
            _dock.Settings.MonitorIndex, _dock.Settings.PanelsFollowDock));
        MaxWidth = Math.Max(300, work.Width - 16);
        MaxHeight = Math.Max(180, work.Height - 32);
        // La larghezza torna ogni volta a quella del pannello scelto: senza
        // questo, dopo uno schermo stretto restava stretta anche su uno grande.
        Width = Math.Min(_preferredWidth, MaxWidth);
        UpdateLayout();

        // Once the panel was dragged by the mouse it keeps the position the
        // user chose; a size change only clamps it back on the screen.
        if (_userMoved)
        {
            Left = Math.Clamp(Left, work.Left + 8,
                Math.Max(work.Left + 8, work.Right - ActualWidth - 8));
            Top = Math.Clamp(Top, work.Top + 8,
                Math.Max(work.Top + 8, work.Bottom - ActualHeight - 8));
            return;
        }

        Left = Math.Max(work.Left + 12, work.Right - ActualWidth - 34);
        Top = Math.Max(work.Top + 24, work.Bottom - ActualHeight - 92);
    }

    private void OnPanelHeaderDrag(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (PanelDrag.MoveWindow(this, e))
            _userMoved = true;
    }

    // =====================================================================
    //  Controlli rapidi
    // =====================================================================

    private void RefreshControls()
    {
        _controls.Refresh();
        _lastControlsRefresh = DateTime.UtcNow;
        _suppressControlEvents = true;

        VolumeSlider.IsEnabled = _controls.VolumeSupported;
        VolumeSlider.Value = _controls.VolumeSupported ? Math.Clamp(_controls.VolumePercent, 0, 100) : 0;
        VolumeValue.Text = _controls.VolumeSupported ? $"{Math.Clamp(_controls.VolumePercent, 0, 100)}%" : "—";
        VolumeHint.Text = _controls.VolumeSupported ? "" : "Volume non disponibile: usa i tasti di sistema.";
        VolumeHint.Visibility = _controls.VolumeSupported ? Visibility.Collapsed : Visibility.Visible;
        UpdateMuteVisual();

        BrightnessSlider.IsEnabled = _controls.BrightnessSupported;
        BrightnessSlider.Value = _controls.BrightnessSupported ? Math.Clamp(_controls.BrightnessPercent, 0, 100) : 0;
        BrightnessValue.Text = _controls.BrightnessSupported ? $"{Math.Clamp(_controls.BrightnessPercent, 0, 100)}%" : "—";
        BrightnessHint.Text = _controls.BrightnessSupported ? "" : "Questo display non espone la luminosità.";
        BrightnessHint.Visibility = _controls.BrightnessSupported ? Visibility.Collapsed : Visibility.Visible;

        UpdateNetworkCardVisual();
        UpdateBatteryVisual();
        SetControlStatus("");

        _suppressControlEvents = false;
    }

    private Brush BrushForTone(string tone) => (Brush)FindResource(tone switch
    {
        "Accent" => "C.AccentText",
        "Success" => "C.Success",
        "Warn" => "C.Warn",
        "Danger" => "C.Danger",
        "Faint" => "C.TextFaint",
        "Text" => "C.Text",
        _ => "C.TextMuted"
    });

    private void UpdateBatteryVisual()
    {
        if (BatteryGlyph is null)
            return;

        SystemMonitor monitor = _dock.Monitor;
        bool charging = monitor.BatteryCharging || monitor.BatteryState == "charging";
        BatteryGlyph.Text = StatusGlyphs.BatteryGlyph(monitor.HasBattery, charging, monitor.BatteryPercent);
        BatteryGlyph.Foreground = BrushForTone(StatusGlyphs.BatteryTone(
            monitor.HasBattery, charging, monitor.BatteryPlugged, monitor.BatteryPercent));
        BatteryStateLabel.Text = !monitor.HasBattery
            ? "Alimentazione AC"
            : monitor.BatteryState switch
            {
                "charging" => "In carica",
                "plugged" => "Alimentazione collegata, non in carica",
                "full" => "Carica",
                "low" => "Scarica · livello basso",
                _ => "In scarica"
            };
    }

    private void UpdateNetworkCardVisual()
    {
        if (NetworkCardGlyph is null)
            return;

        SystemMonitor monitor = _dock.Monitor;
        bool available = monitor.NetworkAvailable;
        NetworkCardGlyph.Text = StatusGlyphs.NetworkGlyph(monitor.NetworkKind);
        NetworkCardGlyph.Foreground = BrushForTone(StatusGlyphs.NetworkTone(available));
        NetworkDot.Fill = (Brush)FindResource(available ? "C.Success" : "C.TextFaint");

        string text = _controls.NetworkText;
        if (!available)
            text = "Nessuna connessione attiva";
        else if (string.IsNullOrWhiteSpace(text) ||
                 text.StartsWith("Rilevatore", StringComparison.Ordinal) ||
                 text.StartsWith("Nessuna", StringComparison.Ordinal) ||
                 text.StartsWith("Stato rete", StringComparison.Ordinal))
            text = monitor.NetworkKind == "wifi" && !string.IsNullOrWhiteSpace(_dock.ConnectedSsid)
                ? $"Wi-Fi · {_dock.ConnectedSsid}"
                : monitor.NetworkText;

        if (NetworkText.Text != text)
        {
            NetworkText.Text = text;
            NetworkText.ToolTip = text;
        }
    }

    /// <summary>
    /// Aggiornamento leggero mentre il pannello è aperto: volume (e ogni tanto
    /// la luminosità) riletti dal sistema, senza toccare i cursori che l'utente
    /// sta trascinando.
    /// </summary>
    private void RefreshControlsLive()
    {
        if (!IsLoaded || _suppressControlEvents)
            return;

        _controls.RefreshVolumeOnly();
        _liveTick++;
        if (_liveTick % 4 == 0)
            _controls.RefreshBrightnessOnly();

        _suppressControlEvents = true;
        if (_controls.VolumeSupported &&
            !VolumeSlider.IsMouseCaptureWithin && !VolumeSlider.IsKeyboardFocusWithin)
        {
            int volume = Math.Clamp(_controls.VolumePercent, 0, 100);
            if (Math.Abs(VolumeSlider.Value - volume) > 0.5)
                VolumeSlider.Value = volume;
            string text = $"{volume}%";
            if (VolumeValue.Text != text)
                VolumeValue.Text = text;
            UpdateMuteVisual();
        }

        if (_controls.BrightnessSupported &&
            !BrightnessSlider.IsMouseCaptureWithin && !BrightnessSlider.IsKeyboardFocusWithin)
        {
            int brightness = Math.Clamp(_controls.BrightnessPercent, 0, 100);
            if (Math.Abs(BrightnessSlider.Value - brightness) > 0.5)
                BrightnessSlider.Value = brightness;
            string text = $"{brightness}%";
            if (BrightnessValue.Text != text)
                BrightnessValue.Text = text;
        }
        _suppressControlEvents = false;
    }

    private void UpdateMuteVisual()
    {
        MuteGlyph.Text = _controls.Muted ? "\uE74F" : "\uE767";
        MuteButton.ToolTip = _controls.Muted ? "Riattiva audio" : "Muto";
    }

    private void SetControlStatus(string text)
    {
        ControlStatus.Text = text;
        ControlStatus.Visibility = string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>Messaggio breve che sparisce da solo dopo qualche secondo.</summary>
    private void ShowTransient(TextBlock target, string text)
    {
        _transientTimer.Stop();
        if (_transientTarget is not null && !ReferenceEquals(_transientTarget, target))
            _transientTarget.Visibility = Visibility.Collapsed;
        _transientTarget = target;
        target.Text = text;
        target.Visibility = Visibility.Visible;
        _transientTimer.Start();
    }

    private void OnWidgetTab(object sender, RoutedEventArgs e) => ShowPanel(WidgetsPanel.Widget);

    private void OnControlsTab(object sender, RoutedEventArgs e) => ShowPanel(WidgetsPanel.Controls);

    private void OnNetworkTab(object sender, RoutedEventArgs e) => ShowPanel(WidgetsPanel.Network);

    private void OnOpenWirelessFromControls(object sender, RoutedEventArgs e) => ShowPanel(WidgetsPanel.Network);

    private void OnVolumeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressControlEvents || !IsLoaded)
            return;

        if (!_controls.SetVolume((int)Math.Round(e.NewValue), out string? error))
        {
            SetControlStatus(error ?? "Volume non disponibile.");
            return;
        }

        VolumeValue.Text = $"{Math.Clamp(_controls.VolumePercent, 0, 100)}%";
        UpdateMuteVisual();
        SetControlStatus("");
    }

    private void OnMuteClick(object sender, RoutedEventArgs e)
    {
        if (!_controls.ToggleMute(out bool muted, out string? error))
        {
            SetControlStatus(error ?? "Mute non disponibile.");
            return;
        }

        UpdateMuteVisual();
        SetControlStatus("");
    }

    private void OnPreviousMedia(object sender, RoutedEventArgs e) => SendMedia(MediaCommand.Previous);

    private void OnPlayPauseMedia(object sender, RoutedEventArgs e) => SendMedia(MediaCommand.PlayPause);

    private void OnNextMedia(object sender, RoutedEventArgs e) => SendMedia(MediaCommand.Next);

    private void SendMedia(MediaCommand command)
    {
        if (!_controls.SendMedia(command))
        {
            SetControlStatus("Il comando multimediale non è stato accettato da Windows.");
            return;
        }

        SetControlStatus("");
        ShowTransient(MediaHint, command switch
        {
            MediaCommand.Previous => "Precedente inviato",
            MediaCommand.Next => "Successiva inviata",
            _ => "Play/Pausa inviato"
        });
    }

    private void OnOpenNetwork(object sender, RoutedEventArgs e)
    {
        if (!_controls.OpenNetworkSettings(out string? error))
        {
            SetControlStatus(error ?? "Impossibile aprire le impostazioni di rete.");
            return;
        }

        ShowTransient(ControlStatus, "Impostazioni di rete aperte.");
    }

    private void OnBrightnessChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressControlEvents || !IsLoaded)
            return;

        if (!_controls.SetBrightness((int)Math.Round(e.NewValue), out string? error))
        {
            BrightnessValue.Text = "—";
            BrightnessHint.Text = error ?? "Luminosità non disponibile.";
            BrightnessHint.Visibility = Visibility.Visible;
            SetControlStatus("Luminosità non controllabile su questo monitor.");
            return;
        }

        BrightnessValue.Text = $"{Math.Clamp(_controls.BrightnessPercent, 0, 100)}%";
        SetControlStatus("");
    }

    // =====================================================================
    //  Widget
    // =====================================================================

    private void BuildCalendar()
    {
        CalendarGrid.Children.Clear();
        MonthLabel.Text = char.ToUpper(_month.ToString("MMMM yyyy", Culture)[0], Culture) +
                          _month.ToString("MMMM yyyy", Culture)[1..];

        foreach (string day in Weekdays)
        {
            CalendarGrid.Children.Add(new TextBlock
            {
                Text = day,
                FontSize = 9.5,
                Foreground = (Brush)FindResource("C.TextFaint"),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 2, 0, 6)
            });
        }

        int offset = ((int)_month.DayOfWeek + 6) % 7;
        for (int i = 0; i < offset; i++)
            CalendarGrid.Children.Add(new Border { Height = 30 });

        int days = DateTime.DaysInMonth(_month.Year, _month.Month);
        CornerRadius cellRadius = TryFindResource("S.ControlRadius") is CornerRadius radius
            ? radius
            : new CornerRadius(8);
        for (int day = 1; day <= days; day++)
        {
            bool today = _month.Year == DateTime.Today.Year &&
                         _month.Month == DateTime.Today.Month &&
                         day == DateTime.Today.Day;

            var label = new TextBlock
            {
                Text = day.ToString(Culture),
                FontSize = 11.5,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                FontWeight = today ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = today
                    ? (Brush)FindResource("C.OnPrimaryContainer")
                    : (Brush)FindResource("C.Text")
            };

            var cell = new Border
            {
                Height = 30,
                Margin = new Thickness(1),
                CornerRadius = cellRadius,
                Background = today ? (Brush)FindResource("C.PrimaryContainer") : Brushes.Transparent,
                Child = label
            };

            CalendarGrid.Children.Add(cell);
        }
    }

    private void RefreshWidgetStrip()
    {
        if (WidgetStrip is null)
            return;

        WidgetStrip.Children.Clear();
        _widgetValues.Clear();
        _widgetGlyphs.Clear();

        var selected = new HashSet<string>(
            _dock.Settings.PanelWidgets ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
        foreach (WidgetDefinition definition in WidgetCatalog.All)
        {
            if (!selected.Contains(definition.Id))
                continue;

            var tile = new Border
            {
                Width = 172,
                Margin = new Thickness(0, 0, 8, 8),
                Padding = new Thickness(10, 8, 10, 8),
                Cursor = System.Windows.Input.Cursors.Hand,
                ToolTip = definition.Description
            };
            tile.SetResourceReference(Border.BackgroundProperty, "S.InnerBg");
            tile.SetResourceReference(Border.BorderBrushProperty, "S.InnerBorder");
            tile.SetResourceReference(Border.BorderThicknessProperty, "S.BorderThickness");
            tile.SetResourceReference(Border.CornerRadiusProperty, "S.ControlRadius");

            var content = new StackPanel();
            var header = new Grid();
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var glyph = new TextBlock
            {
                Text = definition.Glyph,
                FontFamily = new FontFamily("Segoe Fluent Icons"),
                FontSize = 12,
                Margin = new Thickness(0, 0, 7, 0)
            };
            glyph.SetResourceReference(TextBlock.ForegroundProperty, "C.AccentText");
            header.Children.Add(glyph);

            var title = new TextBlock
            {
                Text = definition.Name,
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold
            };
            title.SetResourceReference(TextBlock.ForegroundProperty, "C.Text");
            Grid.SetColumn(title, 1);
            header.Children.Add(title);
            content.Children.Add(header);

            var value = new TextBlock
            {
                FontSize = 11.5,
                Margin = new Thickness(0, 5, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = TextWrapping.NoWrap
            };
            value.SetResourceReference(TextBlock.ForegroundProperty, "C.TextMuted");
            content.Children.Add(value);

            tile.Child = content;
            tile.MouseLeftButtonUp += (_, _) => OnWidgetTileClick(definition.Id);
            WidgetStrip.Children.Add(tile);
            _widgetValues[definition.Id] = value;
            _widgetGlyphs[definition.Id] = glyph;
        }

        WidgetStrip.Visibility = _widgetValues.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        UpdateWidgetStripValues();
    }

    private void UpdateWidgetStripValues()
    {
        if (_widgetValues.Count == 0)
            return;

        SystemMonitor monitor = _dock.Monitor;
        foreach ((string id, TextBlock value) in _widgetValues)
        {
            value.Text = id switch
            {
                "clock" => $"{_dock.TimeText}  ·  {_dock.DateText}",
                "date" => _dock.DateText,
                "calendar" => FirstUpper(DateTime.Today.ToString("dddd d MMMM", Culture)),
                "stats" => $"{monitor.CpuText} CPU  ·  {monitor.RamText} RAM",
                "battery" => monitor.HasBattery ? monitor.BatteryText : "AC",
                "network" => _controls.NetworkText,
                "uptime" => monitor.Uptime,
                "disk" => monitor.DiskText,
                "media" => "Play / Pausa",
                "search" => "Apri ricerca",
                "controls" => "Apri controlli rapidi",
                _ => ""
            };
        }

        // Anche i riquadri della striscia widget seguono lo stato reale.
        bool charging = monitor.BatteryCharging || monitor.BatteryState == "charging";
        bool playing = _dock.Media.Current?.IsPlaying == true;
        foreach ((string id, TextBlock glyph) in _widgetGlyphs)
        {
            (string text, string tone) = id switch
            {
                "battery" => (
                    StatusGlyphs.BatteryGlyph(monitor.HasBattery, charging, monitor.BatteryPercent),
                    StatusGlyphs.BatteryTone(monitor.HasBattery, charging, monitor.BatteryPlugged, monitor.BatteryPercent)),
                "network" => (
                    StatusGlyphs.NetworkGlyph(monitor.NetworkKind),
                    StatusGlyphs.NetworkTone(monitor.NetworkAvailable)),
                "media" => (
                    playing ? StatusGlyphs.Pause : StatusGlyphs.Play,
                    _dock.Media.Current is null ? "Default" : playing ? "Accent" : "Warn"),
                _ => ("", "")
            };
            if (text.Length > 0 && glyph.Text != text)
                glyph.Text = text;
            if (tone.Length > 0)
                glyph.Foreground = BrushForTone(tone);
        }
    }

    private void OnWidgetTileClick(string id)
    {
        switch (id)
        {
            case "search":
                App.Instance?.ShowLauncher();
                break;
            case "controls":
                App.Instance?.ShowControls();
                break;
            case "media":
                _controls.SendMedia(MediaCommand.PlayPause);
                break;
        }
    }

    private static string FirstUpper(string value) =>
        value.Length > 1 ? char.ToUpper(value[0], Culture) + value[1..] : value;

    private void OnPreviousMonth(object sender, RoutedEventArgs e)
    {
        _month = _month.AddMonths(-1);
        BuildCalendar();
    }

    private void OnNextMonth(object sender, RoutedEventArgs e)
    {
        _month = _month.AddMonths(1);
        BuildCalendar();
    }

    // =====================================================================
    //  Wi-Fi e Bluetooth
    // =====================================================================

    private void SetWirelessStatus(string text)
    {
        WirelessStatus.Text = text ?? "";
        WirelessStatus.Visibility = string.IsNullOrWhiteSpace(text)
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    /// <summary>
    /// Prima apertura: Wi-Fi e Bluetooth partono insieme, senza mettersi in
    /// fila. Dopo, basta un aggiornamento leggero dello stato delle radio e
    /// delle liste solo se sono vecchie.
    /// </summary>
    private async Task OpenWirelessAsync()
    {
        if (_networkOpenedOnce)
        {
            bool staleWifi = _wifiOn && DateTime.UtcNow - _lastWifiScan > TimeSpan.FromSeconds(20);
            bool staleBluetooth = _bluetoothOn &&
                                  DateTime.UtcNow - _lastBluetoothScan > TimeSpan.FromSeconds(20);
            _ = RefreshWifiAsync(forceScan: staleWifi);
            _ = RefreshBluetoothAsync(forceDevices: staleBluetooth);
            return;
        }

        _networkOpenedOnce = true;
        Task wifiTask = RefreshWifiAsync(forceScan: true);
        Task bluetoothTask = RefreshBluetoothAsync(forceDevices: true);
        await Task.WhenAll(wifiTask, bluetoothTask);
    }

    private async Task TickWirelessAsync()
    {
        if (_panel != WidgetsPanel.Network)
            return;

        if (!_wifiBusy && !_wifiToggleBusy)
        {
            bool stale = _wifiOn && DateTime.UtcNow - _lastWifiScan > TimeSpan.FromSeconds(30);
            _ = RefreshWifiAsync(forceScan: stale);
        }

        if (!_bluetoothBusy && !_bluetoothToggleBusy)
        {
            bool stale = _bluetoothOn && DateTime.UtcNow - _lastBluetoothScan > TimeSpan.FromSeconds(30);
            _ = RefreshBluetoothAsync(forceDevices: stale);
        }

        await Task.CompletedTask;
    }

    private async Task RefreshWifiAsync(bool forceScan)
    {
        if (_wifiToggleBusy || _wifiBusy)
            return;

        int version = ++_wifiVersion;
        _wifiBusy = true;
        WifiRefreshButton.IsEnabled = false;
        UpdateWifiVisuals();
        try
        {
            RadioStateInfo wifi = await _wireless.GetWifiStateAsync();
            if (version != _wifiVersion)
                return;

            _wifiKnown = true;
            _wifiSupported = wifi.Supported;
            _wifiOn = wifi.On;
            SetSwitchSilently(WifiSwitch, wifi.On);
            WifiSwitch.IsEnabled = wifi.Supported && !_wifiToggleBusy;

            if (!wifi.Supported || !wifi.On)
            {
                _wifiNetworks.Clear();
                _wifiNeedsLocation = false;
                _wifiScanMessage = "";
                _wifiConnectedSsid = "";
                _lastWifiScan = DateTime.MinValue;
                return;
            }

            if (!forceScan && _wifiNetworks.Count > 0 &&
                DateTime.UtcNow - _lastWifiScan < TimeSpan.FromSeconds(8))
                return;

            WifiScanOutcome outcome = await _wireless.ScanWifiAsync();
            if (version != _wifiVersion)
                return;

            _wifiNeedsLocation = outcome.NeedsLocation;
            _wifiScanMessage = outcome.Message ?? "";
            _wifiConnectedSsid = WirelessPanelService.TryGetConnectedSsid() ?? "";
            // Se manca la Posizione si riprova a ogni giro: appena l'utente
            // l'attiva le reti compaiono senza dover riaprire il pannello.
            _lastWifiScan = outcome.NeedsLocation ? DateTime.MinValue : DateTime.UtcNow;
            MergeInto(_wifiNetworks, outcome.Networks);
            if (string.IsNullOrWhiteSpace(_wifiConnectedSsid))
            {
                WifiNetworkItem? connected = outcome.Networks.FirstOrDefault(n => n.IsConnected);
                if (connected is not null)
                    _wifiConnectedSsid = connected.Name;
            }

            if (outcome.NeedsLocation && !string.IsNullOrWhiteSpace(outcome.Message))
                SetWirelessStatus(outcome.Message);
            else if (outcome.Networks.Count == 0 && !string.IsNullOrWhiteSpace(outcome.Message))
                SetWirelessStatus(outcome.Message);
            else if (WirelessStatus.Text.StartsWith("Aggiornamento", StringComparison.Ordinal))
                SetWirelessStatus("");
        }
        catch (Exception ex)
        {
            if (version == _wifiVersion)
            {
                SetWirelessStatus("Aggiornamento Wi-Fi non riuscito: " + ex.Message);
                Log.Write("Wi-Fi panel refresh failed: " + ex.Message);
            }
        }
        finally
        {
            if (version == _wifiVersion)
            {
                _wifiBusy = false;
                WifiRefreshButton.IsEnabled = true;
                UpdateWifiVisuals();
            }
        }
    }

    private async Task RefreshBluetoothAsync(bool forceDevices)
    {
        if (_bluetoothToggleBusy || _bluetoothBusy)
            return;

        int version = ++_bluetoothVersion;
        _bluetoothBusy = true;
        BluetoothRefreshButton.IsEnabled = false;
        UpdateBluetoothVisuals();
        try
        {
            RadioStateInfo bluetooth = await _wireless.GetBluetoothStateAsync();
            if (version != _bluetoothVersion)
                return;

            _bluetoothKnown = true;
            _bluetoothSupported = bluetooth.Supported;
            _bluetoothOn = bluetooth.On;
            SetSwitchSilently(BluetoothSwitch, bluetooth.On);
            BluetoothSwitch.IsEnabled = bluetooth.Supported && !_bluetoothToggleBusy;

            if (!bluetooth.Supported || !bluetooth.On)
            {
                _bluetoothDevices.Clear();
                _lastBluetoothScan = DateTime.MinValue;
                return;
            }

            if (!forceDevices && _bluetoothDevices.Count > 0 &&
                DateTime.UtcNow - _lastBluetoothScan < TimeSpan.FromSeconds(8))
                return;

            IReadOnlyList<BluetoothDeviceItem> devices = await _wireless.GetBluetoothDevicesAsync();
            if (version != _bluetoothVersion)
                return;

            _lastBluetoothScan = DateTime.UtcNow;
            MergeInto(_bluetoothDevices, devices);
        }
        catch (Exception ex)
        {
            if (version == _bluetoothVersion)
                Log.Write("Bluetooth panel refresh failed: " + ex.Message);
        }
        finally
        {
            if (version == _bluetoothVersion)
            {
                _bluetoothBusy = false;
                BluetoothRefreshButton.IsEnabled = true;
                UpdateBluetoothVisuals();
            }
        }
    }

    private static void MergeInto<T>(ObservableCollection<T> target, IReadOnlyList<T> fresh)
    {
        for (int i = 0; i < fresh.Count; i++)
        {
            if (i < target.Count)
            {
                if (!EqualityComparer<T>.Default.Equals(target[i], fresh[i]))
                    target[i] = fresh[i];
            }
            else
            {
                target.Add(fresh[i]);
            }
        }

        while (target.Count > fresh.Count)
            target.RemoveAt(target.Count - 1);
    }

    private void UpdateWifiVisuals()
    {
        if (WifiStateText is null)
            return;

        int count = _wifiNetworks.Count;
        WifiNetworkItem? current = _wifiNetworks.FirstOrDefault(network => network.IsConnected);
        string connectedName = current?.Name ?? _wifiConnectedSsid;
        bool connected = _wifiKnown && _wifiSupported && _wifiOn &&
                         (!string.IsNullOrWhiteSpace(connectedName) || current is not null);

        WifiHeaderGlyph.Text = StatusGlyphs.WifiGlyph(
            _wifiKnown && _wifiSupported, _wifiOn, connected);
        WifiHeaderGlyph.Foreground = BrushForTone(!_wifiKnown
            ? "Default"
            : StatusGlyphs.WifiTone(_wifiSupported, _wifiOn, connected));

        WifiStateText.Text = !_wifiKnown
            ? "Controllo Wi-Fi…"
            : !_wifiSupported
                ? "Nessuna scheda Wi-Fi"
                : !_wifiOn
                    ? "Wi-Fi disattivato"
                    : connected
                        ? current is not null
                            ? $"Connesso a {current.Name} · {current.Signal}%"
                            : $"Connesso a {connectedName}"
                        : _wifiBusy
                            ? count == 0 ? "Ricerca reti…" : "Wi-Fi attivo · aggiorno…"
                            : count > 0
                                ? count == 1 ? "Wi-Fi attivo · 1 rete" : $"Wi-Fi attivo · {count} reti"
                                : _wifiNeedsLocation
                                    ? "Wi-Fi attivo · Posizione necessaria"
                                    : "Wi-Fi attivo · non connesso";

        string empty = !_wifiKnown
            ? ""
            : !_wifiSupported
                ? "Collega una scheda Wi-Fi per vedere le reti."
                : !_wifiOn
                    ? "Attiva il Wi-Fi per vedere le reti disponibili."
                    : _wifiBusy && count == 0
                        ? "Ricerca reti in corso…"
                        : count == 0
                            ? _wifiNeedsLocation
                                ? "Nessuna rete salvata. Attiva la Posizione per vedere le reti vicine."
                                : !string.IsNullOrWhiteSpace(_wifiScanMessage)
                                    ? _wifiScanMessage
                                    : "Nessuna rete trovata. Premi Aggiorna per cercare di nuovo."
                            : "";

        WifiEmptyText.Text = empty;
        WifiEmptyText.Visibility = empty.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        WifiListScroller.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        WifiListScroller.MaxHeight = WifiListMaxHeight;

        bool showLocation = _wifiKnown && _wifiSupported && _wifiOn && _wifiNeedsLocation;
        WifiLocationNotice.Visibility = showLocation ? Visibility.Visible : Visibility.Collapsed;
        WifiDisconnectButton.Visibility = connected && !_wifiBusy
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (_pendingWifi is not null && _wifiKnown && (!_wifiOn || !_wifiSupported))
            HideWifiPasswordPrompt();
    }

    private void UpdateBluetoothVisuals()
    {
        if (BluetoothStateText is null)
            return;

        int count = _bluetoothDevices.Count;
        int connected = _bluetoothDevices.Count(device => device.IsConnected);

        BluetoothStateText.Text = !_bluetoothKnown
            ? "Controllo Bluetooth…"
            : !_bluetoothSupported
                ? "Nessuna radio Bluetooth"
                : !_bluetoothOn
                    ? "Bluetooth disattivato"
                    : connected > 0
                        ? connected == 1 ? "1 dispositivo connesso" : $"{connected} dispositivi connessi"
                        : _bluetoothBusy
                            ? count == 0 ? "Ricerca dispositivi…" : "Bluetooth attivo · aggiorno…"
                            : count > 0
                                ? count == 1 ? "1 dispositivo associato" : $"{count} dispositivi associati"
                                : "Bluetooth attivo · nessun dispositivo";

        string empty = !_bluetoothKnown
            ? ""
            : !_bluetoothSupported
                ? "Nessuna radio Bluetooth su questo PC."
                : !_bluetoothOn
                    ? "Attiva il Bluetooth per vedere i dispositivi associati."
                    : _bluetoothBusy && count == 0
                        ? "Ricerca dispositivi in corso…"
                        : count == 0
                            ? "Nessun dispositivo associato. Usa Gestisci per associarne uno."
                            : "";

        BluetoothEmptyText.Text = empty;
        BluetoothEmptyText.Visibility = empty.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        BluetoothListScroller.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        BluetoothListScroller.MaxHeight = BluetoothListMaxHeight;

        BluetoothHeaderGlyph.Foreground = BrushForTone(!_bluetoothKnown
            ? "Default"
            : StatusGlyphs.BluetoothTone(_bluetoothSupported, _bluetoothOn, connected > 0));
    }

    private void SetSwitchSilently(CheckBox box, bool value)
    {
        _suppressWirelessEvents = true;
        box.IsChecked = value;
        _suppressWirelessEvents = false;
    }

    private async void OnWifiToggle(object sender, RoutedEventArgs e)
    {
        if (_suppressWirelessEvents || _wifiToggleBusy || _wifiConnectBusy)
            return;

        bool target = WifiSwitch.IsChecked == true;
        _wifiToggleBusy = true;
        _wifiVersion++; // eventuali ricerche in corso non devono più toccare la UI
        _wifiBusy = false;
        WifiRefreshButton.IsEnabled = true;
        WifiSwitch.IsEnabled = false;
        UpdateWifiVisuals();

        try
        {
            await _wireless.SetWifiAsync(target);
            SetWirelessStatus(_wireless.LastMessage);

            // La radio impiega qualche istante a cambiare stato: si aspetta che
            // il sistema riporti lo stato richiesto, invece di un ritardo fisso.
            RadioStateInfo state = default;
            for (int i = 0; i < 12; i++)
            {
                await Task.Delay(220);
                state = await _wireless.GetWifiStateAsync();
                if (!state.Supported || state.On == target)
                    break;
            }

            if (!state.Supported)
                state = await _wireless.GetWifiStateAsync();

            _wifiKnown = true;
            _wifiSupported = state.Supported;
            _wifiOn = state.On;
            SetSwitchSilently(WifiSwitch, state.On);
            if (!state.On)
            {
                HideWifiPasswordPrompt();
                _wifiNetworks.Clear();
                _wifiNeedsLocation = false;
                _wifiConnectedSsid = "";
                _wifiScanMessage = "";
                _lastWifiScan = DateTime.MinValue;
            }
        }
        finally
        {
            _wifiToggleBusy = false;
            WifiSwitch.IsEnabled = _wifiSupported;
            UpdateWifiVisuals();
            _dock.RefreshWirelessStatus();
        }

        if (_wifiOn)
            _ = RefreshWifiAsync(forceScan: true);
    }

    private async void OnBluetoothToggle(object sender, RoutedEventArgs e)
    {
        if (_suppressWirelessEvents || _bluetoothToggleBusy)
            return;

        bool target = BluetoothSwitch.IsChecked == true;
        _bluetoothToggleBusy = true;
        _bluetoothVersion++;
        _bluetoothBusy = false;
        BluetoothRefreshButton.IsEnabled = true;
        BluetoothSwitch.IsEnabled = false;
        UpdateBluetoothVisuals();

        try
        {
            await _wireless.SetBluetoothAsync(target);
            SetWirelessStatus(_wireless.LastMessage);

            RadioStateInfo state = default;
            for (int i = 0; i < 12; i++)
            {
                await Task.Delay(200);
                state = await _wireless.GetBluetoothStateAsync();
                if (!state.Supported || state.On == target)
                    break;
            }

            if (!state.Supported)
                state = await _wireless.GetBluetoothStateAsync();

            _bluetoothKnown = true;
            _bluetoothSupported = state.Supported;
            _bluetoothOn = state.On;
            SetSwitchSilently(BluetoothSwitch, state.On);
            if (!state.On)
            {
                _bluetoothDevices.Clear();
                _lastBluetoothScan = DateTime.MinValue;
            }
        }
        finally
        {
            _bluetoothToggleBusy = false;
            BluetoothSwitch.IsEnabled = _bluetoothSupported;
            UpdateBluetoothVisuals();
            _dock.RefreshWirelessStatus();
        }

        if (_bluetoothOn)
            _ = RefreshBluetoothAsync(forceDevices: true);
    }

    private async void OnRefreshWireless(object sender, RoutedEventArgs e)
    {
        SetWirelessStatus("Aggiornamento…");
        await RefreshWifiAsync(forceScan: true);
        if (_wifiNetworks.Count > 0)
            SetWirelessStatus("");
    }

    private async void OnRefreshBluetooth(object sender, RoutedEventArgs e)
    {
        SetWirelessStatus("Aggiornamento…");
        await RefreshBluetoothAsync(forceDevices: true);
        if (_bluetoothDevices.Count > 0)
            SetWirelessStatus("");
    }

    private async void OnWifiNetworkClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: WifiNetworkItem network })
            return;

        HideWifiPasswordPrompt();
        if (network.IsConnected)
            return;

        if (network.IsSecure && !network.IsSaved)
        {
            ShowWifiPasswordPrompt(network);
            return;
        }

        await ConnectWifiAsync(network);
    }

    /// <summary>Connessione a una rete salvata o aperta (senza chiedere password).</summary>
    private async Task ConnectWifiAsync(WifiNetworkItem network)
    {
        if (_wifiConnectBusy)
            return;

        _wifiConnectBusy = true;
        SetWirelessStatus($"Connessione a {network.Name}…");
        try
        {
            WifiConnectResult result = await _wireless.ConnectWifiAsync(network);
            SetWirelessStatus(result.Message);
            if (result.Ok)
            {
                _wifiConnectedSsid = network.Name;
                _wifiNeedsLocation = false;
                _lastWifiScan = DateTime.MinValue;
                _dock.RefreshWirelessStatus();
                UpdateWifiVisuals();
                _ = RefreshWifiAsync(forceScan: true);
            }
        }
        finally
        {
            _wifiConnectBusy = false;
        }
    }

    private void OnWifiNetworkRightClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: WifiNetworkItem network } row)
            return;

        e.Handled = true;
        var menu = new ContextMenu();
        if (network.IsConnected)
        {
            menu.Items.Add(MenuFactory.Item("Disconnetti", StatusGlyphs.WifiNotConnected,
                () => _ = DisconnectWifiAsync()));
        }
        else
        {
            menu.Items.Add(MenuFactory.Item("Connetti", StatusGlyphs.Wifi,
                () => _ = ConnectFromMenuAsync(network)));
        }

        if (network.IsSaved)
        {
            menu.Items.Add(MenuFactory.Item("Dimentica rete", "\uE74D",
                () => _ = ForgetWifiWithConfirmAsync(network)));
        }

        menu.Items.Add(new Separator());
        menu.Items.Add(MenuFactory.Item("Impostazioni Wi-Fi", "\uE713", () => WirelessPanelService.OpenWifiSettings()));
        menu.PlacementTarget = row;
        menu.IsOpen = true;
    }

    private Task ConnectFromMenuAsync(WifiNetworkItem network)
    {
        if (network.IsConnected)
            return Task.CompletedTask;
        if (network.IsSecure && !network.IsSaved)
        {
            ShowWifiPasswordPrompt(network);
            return Task.CompletedTask;
        }

        return ConnectWifiAsync(network);
    }

    private async void OnDisconnectWifi(object sender, RoutedEventArgs e) => await DisconnectWifiAsync();

    private async Task DisconnectWifiAsync()
    {
        if (_wifiConnectBusy)
            return;

        _wifiConnectBusy = true;
        WifiDisconnectButton.IsEnabled = false;
        SetWirelessStatus("Disconnessione…");
        try
        {
            WifiConnectResult result = await _wireless.DisconnectWifiAsync();
            if (result.Ok)
            {
                HideWifiPasswordPrompt();
                _wifiConnectedSsid = "";
                _lastWifiScan = DateTime.MinValue;
                SetWirelessStatus("Wi-Fi disconnesso. Le reti restano disponibili per riconnetterti.");
                _dock.RefreshWirelessStatus();
                _ = RefreshWifiAsync(forceScan: true);
            }
            else
            {
                SetWirelessStatus(result.Message);
            }
        }
        finally
        {
            _wifiConnectBusy = false;
            WifiDisconnectButton.IsEnabled = true;
            UpdateWifiVisuals();
        }
    }

    private async Task ForgetWifiWithConfirmAsync(WifiNetworkItem network)
    {
        MessageBoxResult answer = MessageBox.Show(
            this,
            $"Dimenticare la rete “{network.Name}”?\n\nLa password salvata verrà rimossa: per riconnetterti servirà inserirla di nuovo.",
            "Nebula",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question,
            MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes)
            return;

        await ForgetWifiAsync(network);
    }

    private async Task ForgetWifiAsync(WifiNetworkItem network)
    {
        if (_wifiConnectBusy)
            return;

        _wifiConnectBusy = true;
        SetWirelessStatus($"Rimozione di {network.Name}…");
        try
        {
            WifiConnectResult result = await _wireless.ForgetWifiAsync(network.Name);
            SetWirelessStatus(result.Message);
            if (result.Ok)
            {
                if (string.Equals(_wifiConnectedSsid, network.Name, StringComparison.OrdinalIgnoreCase))
                    _wifiConnectedSsid = "";
                _lastWifiScan = DateTime.MinValue;
                _dock.RefreshWirelessStatus();
                _ = RefreshWifiAsync(forceScan: true);
            }
        }
        finally
        {
            _wifiConnectBusy = false;
        }
    }

    private void OnOpenLocationSettings(object sender, RoutedEventArgs e)
    {
        WirelessPanelService.OpenLocationSettings();
        SetWirelessStatus("Attiva «Accesso alla posizione» in Impostazioni di Windows; poi torna qui: le reti si aggiornano da sole.");
    }

    private void ShowWifiPasswordPrompt(WifiNetworkItem network)
    {
        _pendingWifi = network;
        _passwordRevealed = false;
        WifiPasswordTitle.Text = $"Password per «{network.Name}»";
        WifiPasswordSubtitle.Text = string.IsNullOrWhiteSpace(network.Auth)
            ? "Rete protetta · inserisci la password di Windows"
            : $"Protezione {network.Auth} · inserisci la password di Windows";
        WifiPasswordBox.Password = "";
        WifiPasswordVisible.Text = "";
        WifiPasswordBox.Visibility = Visibility.Visible;
        WifiPasswordVisible.Visibility = Visibility.Collapsed;
        WifiPasswordRevealButton.Content = "Mostra";
        HideWifiPasswordError();
        WifiPasswordPanel.Visibility = Visibility.Visible;
        Dispatcher.InvokeAsync(() =>
        {
            WifiPasswordPanel.BringIntoView();
            FocusPasswordField();
        }, DispatcherPriority.Loaded);
    }

    private void HideWifiPasswordPrompt()
    {
        _pendingWifi = null;
        _passwordRevealed = false;
        WifiPasswordPanel.Visibility = Visibility.Collapsed;
        WifiPasswordBox.Visibility = Visibility.Visible;
        WifiPasswordVisible.Visibility = Visibility.Collapsed;
        WifiPasswordRevealButton.Content = "Mostra";
        HideWifiPasswordError();
    }

    private void OnWifiPasswordReveal(object sender, RoutedEventArgs e)
    {
        _passwordRevealed = !_passwordRevealed;
        if (_passwordRevealed)
        {
            WifiPasswordVisible.Text = WifiPasswordBox.Password;
            WifiPasswordBox.Visibility = Visibility.Collapsed;
            WifiPasswordVisible.Visibility = Visibility.Visible;
            WifiPasswordRevealButton.Content = "Nascondi";
        }
        else
        {
            WifiPasswordBox.Password = WifiPasswordVisible.Text;
            WifiPasswordVisible.Visibility = Visibility.Collapsed;
            WifiPasswordBox.Visibility = Visibility.Visible;
            WifiPasswordRevealButton.Content = "Mostra";
        }

        FocusPasswordField();
    }

    private void FocusPasswordField()
    {
        if (_passwordRevealed)
        {
            WifiPasswordVisible.Focus();
            Keyboard.Focus(WifiPasswordVisible);
            WifiPasswordVisible.CaretIndex = WifiPasswordVisible.Text.Length;
        }
        else
        {
            WifiPasswordBox.Focus();
            Keyboard.Focus(WifiPasswordBox);
        }
    }

    private string CurrentPasswordText =>
        _passwordRevealed ? WifiPasswordVisible.Text : WifiPasswordBox.Password;

    private void SelectCurrentPassword()
    {
        if (_passwordRevealed)
            WifiPasswordVisible.SelectAll();
        else
            WifiPasswordBox.SelectAll();
    }

    private void ShowWifiPasswordError(string message)
    {
        WifiPasswordError.Text = message;
        WifiPasswordError.Visibility = Visibility.Visible;
    }

    private void HideWifiPasswordError()
    {
        WifiPasswordError.Text = "";
        WifiPasswordError.Visibility = Visibility.Collapsed;
    }

    private void OnWifiPasswordCancel(object sender, RoutedEventArgs e) => HideWifiPasswordPrompt();

    private void OnWifiPasswordConnect(object sender, RoutedEventArgs e) => _ = SubmitWifiPasswordAsync();

    private void OnWifiPasswordKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            _ = SubmitWifiPasswordAsync();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            HideWifiPasswordPrompt();
        }
    }

    private async Task SubmitWifiPasswordAsync()
    {
        if (_pendingWifi is not { } network || _wifiConnectBusy)
            return;

        string password = CurrentPasswordText;
        if (password.Length == 0)
        {
            ShowWifiPasswordError("Inserisci la password.");
            FocusPasswordField();
            return;
        }

        bool wep = WirelessPanelService.IsWepSecurity(network.Auth, network.Encryption);
        if (!wep && password.Length < 8)
        {
            ShowWifiPasswordError("La password WPA deve avere almeno 8 caratteri.");
            FocusPasswordField();
            return;
        }

        HideWifiPasswordError();
        _wifiConnectBusy = true;
        WifiPasswordConnectButton.IsEnabled = false;
        WifiPasswordConnectButton.Content = "Connessione…";
        try
        {
            WifiConnectResult result = await _wireless.ConnectWifiAsync(network, password);
            if (result.Ok)
            {
                string joined = network.Name;
                HideWifiPasswordPrompt();
                _wifiConnectedSsid = joined;
                _wifiNeedsLocation = false;
                SetWirelessStatus(result.Message);
                _lastWifiScan = DateTime.MinValue;
                _dock.RefreshWirelessStatus();
                UpdateWifiVisuals();
                _ = RefreshWifiAsync(forceScan: true);
            }
            else
            {
                ShowWifiPasswordError(result.Message);
                FocusPasswordField();
                SelectCurrentPassword();
            }
        }
        finally
        {
            _wifiConnectBusy = false;
            WifiPasswordConnectButton.IsEnabled = true;
            WifiPasswordConnectButton.Content = "Connetti";
        }
    }

    private void OnBluetoothDeviceClick(object sender, RoutedEventArgs e)
    {
        WirelessPanelService.OpenBluetoothSettings();
        SetWirelessStatus("Gestisci il dispositivo dalle impostazioni Bluetooth di Windows.");
    }

    private void OnOpenWifiSettings(object sender, RoutedEventArgs e)
    {
        WirelessPanelService.OpenWifiSettings();
        SetWirelessStatus("Impostazioni Wi-Fi di Windows aperte.");
    }

    /// <summary>Ricerca reti su richiesta anche dopo un blocco Posizione (selftest/uso diretto).</summary>
    internal Task RetryWifiScanForTestAsync()
    {
        _lastWifiScan = DateTime.MinValue;
        return RefreshWifiAsync(forceScan: true);
    }

    private void OnOpenBluetoothSettings(object sender, RoutedEventArgs e)
    {
        WirelessPanelService.OpenBluetoothSettings();
        SetWirelessStatus("Impostazioni Bluetooth di Windows aperte.");
    }

}
