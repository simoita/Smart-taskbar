using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Nebula.Interop;
using Nebula.Models;
using Nebula.Services;
using Nebula.Utilities;

namespace Nebula.Views;

public sealed class StartTile : INotifyPropertyChanged
{
    private ImageSource? _icon;

    public string Name { get; init; } = "";
    public string Path { get; init; } = "";
    public string Glyph { get; init; } = "\uE71D";

    /// <summary>Icons load in the background: the tile refreshes when one arrives.</summary>
    public ImageSource? Icon
    {
        get => _icon;
        set
        {
            if (ReferenceEquals(_icon, value))
                return;

            _icon = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Icon)));
        }
    }

    /// <summary>Right-click menu with open, run as admin, open with, pin and uninstall.</summary>
    public ContextMenu? Menu { get; init; }

    public event PropertyChangedEventHandler? PropertyChanged;
}

public partial class StartPanelWindow : Window
{
    private readonly ObservableCollection<StartTile> _pinned = new();
    private readonly ObservableCollection<StartTile> _recent = new();

    /// <summary>Raised when the panel hides, so the host can release its surfaces.</summary>
    public event Action? Dismissed;
    private readonly ObservableCollection<AppEntry> _results = new();
    private readonly DispatcherTimer _searchTimer;
    private readonly DispatcherTimer _introTimer;
    private readonly List<AppEntry> _quick = new();
    private string _quickQuery = "\u0000";
    private int _searchVersion;
    private bool _closing;
    private bool _introPending = true;

    public StartPanelWindow()
    {
        InitializeComponent();
        TitleBarTheme.Apply(this);

        DataContext = App.Instance?.Dock;
        PinnedItems.ItemTemplate = (DataTemplate)FindResource("StartTileTemplate");
        RecentItems.ItemTemplate = (DataTemplate)FindResource("StartRecentTemplate");
        PinnedItems.ItemsSource = _pinned;
        RecentItems.ItemsSource = _recent;
        ResultList.ItemsSource = _results;
        UserText.Text = Environment.UserName;

        // Typing must never wait for a search: keystrokes are coalesced and the
        // expensive work (files, icons) happens off the UI thread.
        _searchTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(110)
        };
        _searchTimer.Tick += (_, _) =>
        {
            _searchTimer.Stop();
            RefreshResults();
        };

        // Rete di sicurezza: se la finestra non riceve OnActivated (per esempio
        // perché un'altra app è in primo piano), l'ingresso parte lo stesso e il
        // pannello non resta trasparente dietro le altre finestre.
        _introTimer = new DispatcherTimer(DispatcherPriority.Input)
        {
            Interval = TimeSpan.FromMilliseconds(70)
        };
        _introTimer.Tick += (_, _) =>
        {
            _introTimer.Stop();
            if (!IsVisible)
                return;

            BringToFront();
            BeginIntro();
        };

        Loaded += OnLoaded;
        Closed += OnClosed;

        if (App.Instance is { } app)
        {
            // Il self-test costruisce il pannello prima che il catalogo sia
            // pronto: senza queste guardie la finestra non si potrebbe provare.
            if (app.Catalog is not null)
            {
                app.Catalog.Loaded += OnCatalogLoaded;
                // Il catalogo parte alla prima apertura del pannello, non all'avvio
                // della barra: chi non apre Start non ne paga la memoria.
                app.Catalog.LoadAsync();
            }
            if (app.Files is not null)
                app.Files.IndexReady += OnFilesReady;
        }

        PanelDrag.AttachCard(HeaderDragArea, Panel, PanelDragShift);
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _searchTimer.Stop();
        _introTimer.Stop();
        if (App.Instance is { } app)
        {
            if (app.Catalog is not null)
                app.Catalog.Loaded -= OnCatalogLoaded;
            if (app.Files is not null)
                app.Files.IndexReady -= OnFilesReady;
        }

        DataContext = null;
    }

    private void OnCatalogLoaded() => Dispatcher.InvokeAsync(() =>
    {
        _quickQuery = "\u0000";
        RefreshContent();
        if (!string.IsNullOrWhiteSpace(SearchBox.Text))
            RefreshResults();
    });

    private void OnFilesReady() => Dispatcher.InvokeAsync(() =>
    {
        _quickQuery = "\u0000";
        if (!string.IsNullOrWhiteSpace(SearchBox.Text))
            RefreshResults();
    });

    public void RefreshContent()
    {
        App app = App.Instance;
        if (app is null)
            return;

        _pinned.Clear();
        _recent.Clear();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AppCatalog? catalog = app.Catalog;

        foreach (string path in app.Settings.PinnedPaths.Take(18))
        {
            if (string.IsNullOrWhiteSpace(path))
                continue;

            StartTile? tile = BuildTile(path, app);
            if (tile is null || !used.Add(tile.Path))
                continue;
            _pinned.Add(tile);
        }

        // A fresh installation has a small pin set; fill the grid with the
        // first useful applications instead of showing an empty panel.
        if (_pinned.Count < 6 && catalog is not null)
        {
            foreach (AppEntry entry in catalog.Apps
                         .Where(entry => entry.Kind == AppEntryKind.Application &&
                                         !string.IsNullOrWhiteSpace(entry.Path))
                         .Take(12))
            {
                if (!used.Add(entry.Path))
                    continue;

                _pinned.Add(CreateCatalogTile(entry));

                if (_pinned.Count >= 10)
                    break;
            }
        }

        foreach (string path in app.Settings.RecentApps.Take(8))
        {
            StartTile? tile = BuildTile(path, app);
            if (tile is null || used.Contains(tile.Path))
                continue;
            if (!File.Exists(tile.Path))
                continue;

            _recent.Add(tile);
        }

        if (_recent.Count == 0 && catalog is not null)
        {
            foreach (AppEntry entry in catalog.Apps
                         .Where(entry => entry.Kind == AppEntryKind.Application &&
                                         !string.IsNullOrWhiteSpace(entry.Path))
                         .Take(12))
            {
                if (used.Contains(entry.Path))
                    continue;

                _recent.Add(CreateCatalogTile(entry));

                if (_recent.Count >= 6)
                    break;
            }
        }
    }

    private static StartTile? BuildTile(string path, App app)
    {
        string target = ShortcutResolver.ResolveExecutable(path) ?? path;
        AppEntry? entry = app.Catalog?.FindByPath(path) ?? app.Catalog?.FindByPath(target);
        string name = entry?.Name ?? Path.GetFileNameWithoutExtension(target);

        if (string.IsNullOrWhiteSpace(name))
            return null;

        var tile = new StartTile
        {
            Name = name,
            Path = path,
            Glyph = "\uE71D",
            Icon = entry?.Icon,
            Menu = BuildMenu(path, name)
        };

        // Opening the panel must not wait for the shell to hand out icons.
        if (tile.Icon is null)
            IconLoader.Request(target, icon => tile.Icon = icon);

        return tile;
    }

    private static StartTile CreateCatalogTile(AppEntry entry)
    {
        var tile = new StartTile
        {
            Name = entry.Name,
            Path = entry.Path,
            Glyph = entry.Glyph ?? "\uE71D",
            Icon = entry.Icon
        };

        if (tile.Icon is null)
            IconLoader.Request(entry.Path, icon => tile.Icon = icon);

        return tile;
    }

    /// <summary>
    /// Full right-click menu for an app: the same actions Windows puts on a
    /// shortcut, plus pinning and the app's own uninstaller.
    /// </summary>
    private static ContextMenu BuildMenu(string path, string name)
    {
        var menu = new ContextMenu();

        void Add(string header, string glyph, Action action) =>
            menu.Items.Add(MenuFactory.Item(header, glyph, action));

        Add("Apri", "\uE8A7", () => App.Instance?.LaunchPath(path));

        menu.Items.Add(new Separator());

        Add("Apri come amministratore", "\uE7EF", () =>
            AppActions.RunAsAdmin(path, out string? error));
        Add("Apri percorso file", "\uE838", () =>
            AppLauncher.RevealInExplorer(ShortcutResolver.ResolveExecutable(path) ?? path, out _));
        Add("Apri con…", "\uE8E5", () => AppActions.OpenWith(path, out _));

        menu.Items.Add(new Separator());

        bool pinned = App.Instance?.Settings.PinnedPaths
            .Any(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase)) == true;
        Add(pinned ? "Rimuovi dalla taskbar" : "Fissa alla taskbar",
            pinned ? "\uE77A" : "\uE718",
            () => App.Instance?.TogglePin(path));

        menu.Items.Add(new Separator());

        Add("Disinstalla", "\uE74D", () =>
        {
            if (MessageBox.Show($"Disinstallare “{name}”?", "Nebula",
                    MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;

            string? target = AppActions.ResolveTarget(path);
            AppActions.Uninstall(target ?? path, name, out string? error);
            if (!string.IsNullOrWhiteSpace(error))
            {
                MessageBox.Show(error, "Nebula",
                    MessageBoxButton.OK, MessageBoxImage.Information);
            }
        });

        return menu;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // Un programma installato durante la sessione compare senza riavvio.
        if (App.Instance?.Catalog is { } catalog)
            catalog.LoadAsync();
        Dispatcher.InvokeAsync(PositionPanel, DispatcherPriority.Loaded);
        FocusSearch();
        BringToFront();
        BeginIntro();
    }

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);

        // Il pannello è riusato: a ogni apertura torna subito in mano alla
        // ricerca, prima che parta qualsiasi animazione.
        FocusSearch();
        BeginIntro();
    }

    /// <summary>Fa partire l'ingresso una volta sola, appena il pannello è visibile.</summary>
    public void BeginIntro()
    {
        if (!_introPending || !IsVisible)
            return;

        _introPending = false;
        _introTimer.Stop();
        AnimateIn();
    }

    /// <summary>
    /// Porta il pannello sopra ogni altra finestra, anche su un'altra finestra
    /// topmost, e gli ridà il fuoco della tastiera. Il pannello è Topmost in
    /// XAML, ma tra finestre topmost vince l'ultima portata in cima: senza questo
    /// passaggio poteva aprirsi dietro la dock o dietro un'app sempre in primo
    /// piano.
    /// </summary>
    public void BringToFront()
    {
        if (!IsVisible)
            return;

        try
        {
            Topmost = true;
            IntPtr handle = new WindowInteropHelper(this).Handle;
            if (handle != IntPtr.Zero)
            {
                NativeMethods.SetWindowPos(handle, new IntPtr(NativeMethods.HWND_TOPMOST),
                    0, 0, 0, 0,
                    NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_SHOWWINDOW);
                WindowAccess.ForceForeground(handle);
            }
        }
        catch (Exception ex)
        {
            Log.Write("Start panel front request failed: " + ex.Message);
        }

        Activate();
        FocusSearch();
    }

    /// <summary>Centra il pannello sullo schermo dove si sta lavorando.</summary>
    private void PositionPanel()
    {
        try
        {
            Rect work = ScreenGeometry.WorkAreaDip(ScreenGeometry.ActiveScreen());
            if (work.Width < 4 || work.Height < 4)
                return;

            const double width = 790;
            const double height = 640;

            // Su schermi o aree di lavoro più piccole del pannello (es. 1280×720
            // al 125% con la dock riservata) il pannello si riduce in proporzione
            // invece di uscire dallo schermo.
            double fit = FitScale(work.Width, work.Height);
            if (Math.Abs(PanelFit.ScaleX - fit) > 0.001 || Math.Abs(PanelFit.ScaleY - fit) > 0.001)
            {
                PanelFit.ScaleX = fit;
                PanelFit.ScaleY = fit;
                UpdateLayout();
            }

            double actualWidth = ActualWidth > 1 ? ActualWidth : width * fit;
            double actualHeight = ActualHeight > 1 ? ActualHeight : height * fit;
            Left = work.Left + Math.Max(0, (work.Width - actualWidth) / 2);
            Top = work.Top + Math.Max(0, (work.Height - actualHeight) / 2);
        }
        catch (Exception ex)
        {
            Log.Write("Start panel placement failed: " + ex.Message);
        }
    }

    /// <summary>
    /// Fattore di riduzione del pannello (790×640) per entrare nell'area di
    /// lavoro con 8 DIP di margine per lato. Il minimo 0,35 evita pannelli
    /// microscopici ma lascia entrare anche aree di lavoro molto basse.
    /// </summary>
    internal static double FitScale(double workWidth, double workHeight)
    {
        double fit = Math.Min(1, Math.Min((workWidth - 16) / 790.0, (workHeight - 16) / 640.0));
        return Math.Max(0.35, fit);
    }

    /// <summary>Porta il cursore nella ricerca, con il caret in fondo al testo.</summary>
    public void FocusSearch()
    {
        SearchBox.Focus();
        Keyboard.Focus(SearchBox);
        SearchBox.CaretIndex = SearchBox.Text.Length;
    }

    /// <summary>
    /// Prepara la finestra riusata alla prossima apertura: ricerca vuota,
    /// pagina iniziale e stato dell'animazione di ingresso. Non ricostruisce la
    /// finestra, così il tasto Windows apre il pannello senza il costo del
    /// primo layout e il testo digitato subito non si perde.
    /// </summary>
    public void PrepareForOpen()
    {
        _closing = false;
        _searchTimer.Stop();
        _searchVersion++;
        _quickQuery = "\u0000";
        _results.Clear();
        ResultList.SelectedIndex = -1;

        if (SearchBox.Text.Length > 0)
            SearchBox.Text = string.Empty;

        HomeView.Visibility = Visibility.Visible;
        ResultsView.Visibility = Visibility.Collapsed;
        SearchPlaceholder.Visibility = Visibility.Visible;

        // Azzera animazioni e trascinamento della volta precedente: il pannello
        // torna sempre al centro dello schermo attivo, senza salti.
        StopIntro();
        PanelDragShift.X = 0;
        PanelDragShift.Y = 0;
        PositionPanel();
        Panel.Opacity = 0;
        PanelShift.Y = 18;
        PanelScale.ScaleX = 0.985;
        PanelScale.ScaleY = 0.985;
        _introPending = true;
        _introTimer.Start();
    }

    private void AnimateIn()
    {
        AppSettings? settings = null;
        try
        {
            settings = App.Instance?.Settings;
        }
        catch
        {
            // Durante il selftest il profilo può non essere ancora pronto.
        }

        if (settings?.AnimationsEnabled == false)
        {
            Panel.Opacity = 1;
            PanelShift.Y = 0;
            PanelScale.ScaleX = 1;
            PanelScale.ScaleY = 1;
            return;
        }

        double speed = Math.Clamp(settings?.AnimationSpeed ?? 1, 0.5, 2);
        var outEase = new QuinticEase { EasingMode = EasingMode.EaseOut };

        // Ingresso unico e senza rimbalzi: dissolvenza di 150 ms, salita breve
        // di 18 px e scala da 0,985 a 1. Prima il pannello faceva un'overshoot
        // con BackEase e poi ogni icona partiva in ritardo, a scatti.
        Panel.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(150 / speed))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
        PanelShift.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(18, 0, TimeSpan.FromMilliseconds(230 / speed))
            {
                EasingFunction = outEase
            });
        var scale = new DoubleAnimation(0.985, 1, TimeSpan.FromMilliseconds(230 / speed))
        {
            EasingFunction = outEase
        };
        PanelScale.BeginAnimation(ScaleTransform.ScaleXProperty, scale);
        PanelScale.BeginAnimation(ScaleTransform.ScaleYProperty, scale);
    }

    private void StopIntro()
    {
        _introTimer.Stop();
        Panel.BeginAnimation(OpacityProperty, null);
        PanelShift.BeginAnimation(TranslateTransform.YProperty, null);
        PanelScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        PanelScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        SearchPlaceholder.Visibility = string.IsNullOrEmpty(SearchBox.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;

        // Switching views is instant; only the results wait for the pause.
        if (string.IsNullOrWhiteSpace(SearchBox.Text))
        {
            _searchTimer.Stop();
            _searchVersion++;
            _quickQuery = "\u0000";
            HomeView.Visibility = Visibility.Visible;
            ResultsView.Visibility = Visibility.Collapsed;
            _results.Clear();
            return;
        }

        HomeView.Visibility = Visibility.Collapsed;
        ResultsView.Visibility = Visibility.Visible;
        _searchTimer.Stop();
        _searchTimer.Start();
    }

    private void RefreshResults()
    {
        App app = App.Instance;
        if (app is null)
            return;

        _searchTimer.Stop();
        int version = ++_searchVersion;
        string query = SearchBox.Text.Trim();

        ApplyResults(query, BuildQuickResults(query, app));

        // Files are ranked on a worker thread: the list is already on screen
        // before the index is touched.
        if (query.Length == 0 || !app.Settings.SearchIncludeFiles)
            return;

        _ = LoadFileResultsAsync(query, version, app);
    }

    private List<AppEntry> BuildQuickResults(string query, App app)
    {
        if (string.Equals(query, _quickQuery, StringComparison.Ordinal))
            return _quick;

        var merged = new List<AppEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddRange(IEnumerable<AppEntry> entries)
        {
            foreach (AppEntry entry in entries)
            {
                if (seen.Add(KeyOf(entry)))
                    merged.Add(entry);
            }
        }

        AddRange(app.Catalog.Search(query, 16));

        if (app.Settings.SearchIncludeWindows)
            AddRange(SearchWindows(query, 4));

        _quickQuery = query;
        _quick.Clear();
        _quick.AddRange(merged);
        return _quick;
    }

    private async Task LoadFileResultsAsync(string query, int version, App app)
    {
        IReadOnlyList<FileSearchResult> files;
        try
        {
            files = await app.Files.SearchAsync(query, 6).ConfigureAwait(true);
        }
        catch
        {
            return;
        }

        if (_closing || version != _searchVersion)
            return;

        var merged = new List<AppEntry>(_quick);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (AppEntry entry in merged)
            seen.Add(KeyOf(entry));

        foreach (FileSearchResult file in files)
        {
            AppEntry entry = ToFileEntry(file);
            if (seen.Add(KeyOf(entry)))
                merged.Add(entry);
        }

        ApplyResults(query, merged);
    }

    private void ApplyResults(string query, List<AppEntry> merged)
    {
        List<AppEntry> final = merged.Count <= 22 ? merged : merged.GetRange(0, 22);
        if (final.Count != _results.Count || !SameSequence(final))
        {
            string? selectedKey = (ResultList.SelectedItem as AppEntry) is { } selected
                ? KeyOf(selected)
                : null;

            _results.Clear();
            foreach (AppEntry entry in final)
                _results.Add(entry);

            int index = selectedKey is null ? -1 : final.FindIndex(entry => KeyOf(entry) == selectedKey);
            ResultList.SelectedIndex = index >= 0 ? index : final.Count > 0 ? 0 : -1;
        }

        foreach (AppEntry entry in final)
            IconLoader.Request(entry);

        EmptyText.Visibility = _results.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private bool SameSequence(List<AppEntry> final)
    {
        for (int index = 0; index < final.Count; index++)
        {
            if (!string.Equals(KeyOf(_results[index]), KeyOf(final[index]), StringComparison.OrdinalIgnoreCase))
                return false;
        }

        return true;
    }

    private static string KeyOf(AppEntry entry) =>
        entry.WindowHandle != IntPtr.Zero
            ? "w:" + entry.WindowHandle
            : "p:" + entry.Path + "|" + entry.ActionId + "|" + entry.Name;

    private static AppEntry ToFileEntry(FileSearchResult file) => new()
    {
        Name = file.Name,
        Path = file.Path,
        FolderPath = file.Folder,
        Subtitle = (file.IsFolder ? "Cartella · " : "File · ") + file.Folder,
        Glyph = file.IsFolder ? "\uE8B7" : "\uE8A5",
        Kind = AppEntryKind.File
    };

    private IEnumerable<AppEntry> SearchWindows(string query, int limit)
    {
        App app = App.Instance;
        if (app is null)
            yield break;

        string q = query.ToLowerInvariant();
        var matches = new List<(int Rank, AppEntry Entry)>();
        foreach (AppGroup group in app.Tracker.Groups)
        {
            foreach (TrackedWindow window in group.Windows)
            {
                string title = window.Title.ToLowerInvariant();
                int rank = title.StartsWith(q, StringComparison.Ordinal) ? 0
                    : title.Contains(q, StringComparison.Ordinal) ? 1
                    : group.Name.ToLowerInvariant().Contains(q, StringComparison.Ordinal) ? 2
                    : -1;

                if (rank < 0)
                    continue;

                matches.Add((rank, new AppEntry
                {
                    Name = window.Title,
                    Subtitle = group.Name + " · finestra aperta",
                    Glyph = "\uE737",
                    WindowHandle = window.Handle,
                    Kind = AppEntryKind.Window,
                    Icon = group.Icon
                }));
            }
        }

        foreach ((int _, AppEntry entry) in matches
                     .OrderBy(match => match.Rank)
                     .ThenBy(match => match.Entry.Name, StringComparer.CurrentCultureIgnoreCase)
                     .Take(limit))
            yield return entry;
    }

    private void OnTileClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string path })
            return;

        LaunchPath(path);
    }

    private void LaunchPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        // The panel is on the active screen: the app opens there, not on the
        // primary monitor.
        if (!AppLauncher.LaunchOnMonitor(path, ScreenGeometry.ActiveIndex(), out string? error))
        {
            MessageBox.Show(error ?? "Impossibile aprire l'app.", "Nebula",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        App.Instance?.RecordRecent(path);
        Dismiss();
    }

    private void OnSearchResultSelected()
    {
        if (ResultList.SelectedItem is not AppEntry entry)
            return;

        if (entry.WindowHandle != IntPtr.Zero)
        {
            App.Instance?.Tracker.ActivateWindow(entry.WindowHandle);
            Dismiss();
            return;
        }

        if (!string.IsNullOrWhiteSpace(entry.ActionId))
        {
            App.Instance?.RunQuickAction(entry.ActionId);
            Dismiss();
            return;
        }

        LaunchPath(entry.Path);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Se il pannello è appena comparso e il fuoco non è ancora nella
        // ricerca, il primo tasto premuto la raggiunge invece di perdersi.
        if (!SearchBox.IsKeyboardFocusWithin && IsTypingKey(e.Key))
            FocusSearch();

        switch (e.Key)
        {
            case Key.Escape:
                Dismiss();
                e.Handled = true;
                break;
            case Key.Enter:
                // Finish any pending search first, so Enter opens the result the
                // user is looking at instead of the previous one.
                if (_searchTimer.IsEnabled)
                {
                    _searchTimer.Stop();
                    RefreshResults();
                }

                OnSearchResultSelected();
                e.Handled = true;
                break;
            case Key.Down:
                MoveSelection(1);
                e.Handled = true;
                break;
            case Key.Up:
                MoveSelection(-1);
                e.Handled = true;
                break;
        }
    }

    private void MoveSelection(int delta)
    {
        if (_results.Count == 0)
            return;

        int index = ResultList.SelectedIndex + delta;
        if (index < 0)
            index = _results.Count - 1;
        else if (index >= _results.Count)
            index = 0;

        ResultList.SelectedIndex = index;
        ResultList.ScrollIntoView(ResultList.SelectedItem);
    }

    private void OnResultDoubleClick(object sender, MouseButtonEventArgs e) => OnSearchResultSelected();

    /// <summary>Right-click on a search result: app actions or window actions.</summary>
    private void OnResultRightClick(object sender, MouseButtonEventArgs e)
    {
        ListBoxItem? container = FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject);
        if (container?.DataContext is not AppEntry entry)
            return;

        e.Handled = true;

        if (entry.WindowHandle != IntPtr.Zero)
        {
            var windowMenu = new ContextMenu();
            var activate = new MenuItem { Header = "Porta in primo piano" };
            activate.Click += (_, _) => App.Instance?.Tracker.ActivateWindow(entry.WindowHandle);
            windowMenu.Items.Add(activate);
            var close = new MenuItem { Header = "Chiudi finestra" };
            close.Click += (_, _) => WindowTracker.PostClose(entry.WindowHandle);
            windowMenu.Items.Add(close);
            windowMenu.PlacementTarget = container;
            windowMenu.IsOpen = true;
            return;
        }

        if (string.IsNullOrWhiteSpace(entry.Path))
            return;

        ContextMenu menu = BuildMenu(entry.Path, entry.Name);
        menu.PlacementTarget = container;
        menu.IsOpen = true;
    }

    private static T? FindAncestor<T>(DependencyObject? element) where T : DependencyObject
    {
        while (element is not null)
        {
            if (element is T match)
                return match;
            element = VisualTreeHelper.GetParent(element);
        }

        return null;
    }

    private void OnDimClick(object sender, MouseButtonEventArgs e) => Dismiss();

    private void OnCloseClick(object sender, RoutedEventArgs e) => Dismiss();

    private void OnPowerClick(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();

        void Add(string header, string glyph, string action)
        {
            menu.Items.Add(MenuFactory.Item(header, glyph, () =>
            {
                Dismiss();
                App.Instance?.RunPowerAction(action);
            }));
        }

        Add("Blocca", "\uE72E", "lock");
        Add("Sospendi", "\uE708", "sleep");
        menu.Items.Add(new Separator());
        Add("Riavvia", "\uE777", "restart");
        Add("Spegni", "\uE7E8", "shutdown");
        menu.Items.Add(new Separator());
        Add("Esci da Nebula", "\uE711", "exit");

        menu.PlacementTarget = sender as Button;
        menu.IsOpen = true;
    }

    private void OnLockPc(object sender, RoutedEventArgs e) => RunPowerFromPanel("lock");

    private void OnSleepPc(object sender, RoutedEventArgs e) => RunPowerFromPanel("sleep");

    private void OnRestartPc(object sender, RoutedEventArgs e) => RunPowerFromPanel("restart");

    private void OnShutdownPc(object sender, RoutedEventArgs e) => RunPowerFromPanel("shutdown");

    private void RunPowerFromPanel(string action)
    {
        Dismiss();
        App.Instance?.RunPowerAction(action);
    }

    private void OnOpenAllApps(object sender, RoutedEventArgs e)
    {
        Dismiss();
        App.Instance?.ShowLauncher();
    }

    private void OnOpenSettings(object sender, RoutedEventArgs e)
    {
        Dismiss();
        App.Instance?.ShowSettings();
    }

    private void OnOpenWidgets(object sender, RoutedEventArgs e)
    {
        Dismiss();
        App.Instance?.ShowWidgets();
    }

    private void OnOpenControls(object sender, RoutedEventArgs e)
    {
        Dismiss();
        App.Instance?.ShowControls();
    }

    private void OnOpenTabs(object sender, RoutedEventArgs e)
    {
        Dismiss();
        App.Instance?.ShowGroupPicker();
    }

    /// <summary>Chiude il pannello nascondendolo, pronto per la prossima apertura.</summary>
    public void Dismiss()
    {
        if (_closing)
            return;

        _closing = true;
        _introTimer.Stop();
        Hide();
        Dismissed?.Invoke();
    }

    /// <summary>
    /// Tasti che producono testo (o cancellano): meritano il fuoco nella
    /// ricerca anche quando il pannello è appena stato attivato.
    /// </summary>
    private static bool IsTypingKey(Key key) =>
        key is not (Key.None or Key.Escape or Key.Tab or Key.Enter
            or Key.Up or Key.Down or Key.Left or Key.Right or Key.Home or Key.End
            or Key.PageUp or Key.PageDown or Key.Insert or Key.Delete
            or Key.LeftShift or Key.RightShift or Key.LeftCtrl or Key.RightCtrl
            or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin or Key.Apps
            or Key.F1 or Key.F2 or Key.F3 or Key.F4 or Key.F5 or Key.F6
            or Key.F7 or Key.F8 or Key.F9 or Key.F10 or Key.F11 or Key.F12);
}
