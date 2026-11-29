using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Nebula.Interop;
using Nebula.Models;
using Nebula.Services;

namespace Nebula.Views;

/// <summary>One window of a taskbar group, with its captured picture.</summary>
public sealed class WindowPreviewItem : ObservableObject
{
    private ImageSource? _thumbnail;

    public IntPtr Handle { get; init; }
    public string Title { get; init; } = "";

    /// <summary>Filled asynchronously so a slow window never blocks the bar.</summary>
    public ImageSource? Thumbnail
    {
        get => _thumbnail;
        set => SetProperty(ref _thumbnail, value);
    }

    public ImageSource? Icon { get; init; }

    /// <summary>Generic window glyph shown until (or instead of) the capture.</summary>
    public string Glyph => "\uE737";
}

/// <summary>
/// Hover flyout of a bar icon with more than one window. Every window of the
/// group gets its own preview, exactly like the Windows taskbar, and a click
/// brings that window to the front.
/// </summary>
public partial class WindowPreviewWindow : Window
{
    private readonly Action<IntPtr> _activate;
    private readonly Func<bool> _anchorHovered;
    private readonly DispatcherTimer _leaveTimer;
    private readonly DispatcherTimer _liveTimer;
    private readonly IReadOnlyList<WindowPreviewItem> _items;
    private int _liveBusy;

    public WindowPreviewWindow(
        IReadOnlyList<WindowPreviewItem> items,
        Action<IntPtr> activate,
        Func<bool> anchorHovered)
    {
        InitializeComponent();

        _activate = activate;
        _anchorHovered = anchorHovered;
        _items = items;
        CardList.ItemsSource = items;

        // Explicit size: SizeToContent measures the flyout before the captured
        // images exist and clipped the last card on some DPI scales.
        Width = Math.Min(6, Math.Max(1, items.Count)) * 190 + 60;
        Height = 196;

        _leaveTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(320)
        };
        _leaveTimer.Tick += (_, _) =>
        {
            _leaveTimer.Stop();
            if (!IsMouseOver && !_anchorHovered())
                Close();
        };

        // The pictures used to be a single snapshot taken when the flyout
        // opened. Refresh them while it stays open so a playing video or a
        // document being edited is actually visible, like on the taskbar.
        _liveTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(500)
        };
        _liveTimer.Tick += OnLiveTick;
        Loaded += (_, _) => _liveTimer.Start();
        Closed += (_, _) => _liveTimer.Stop();

        MouseEnter += (_, _) => _leaveTimer.Stop();
        MouseLeave += (_, _) => _leaveTimer.Start();
        SourceInitialized += OnSourceInitialized;
    }

    public int ItemCount => CardList.Items.Count;
    public FrameworkElement CardElement => Card;

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        try
        {
            IntPtr handle = new WindowInteropHelper(this).Handle;
            long style = NativeMethods.GetWindowLongPtr(handle, NativeMethods.GWL_EXSTYLE).ToInt64();
            style |= NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE;
            NativeMethods.SetWindowLongPtr(handle, NativeMethods.GWL_EXSTYLE, (IntPtr)style);
        }
        catch (Exception ex)
        {
            Log.Write("Window preview style failed: " + ex.Message);
        }
    }

    /// <summary>
    /// Places the flyout right above (bar at the bottom) or below (bar at the
    /// top) the bar, centred on the icon and clamped to the screen.
    /// </summary>
    public void Place(Rect anchorDip, Rect screenDip, bool above)
    {
        UpdateLayout();
        double width = ActualWidth;
        double height = ActualHeight;

        double left = anchorDip.Left + anchorDip.Width / 2 - width / 2;
        double top = above
            ? anchorDip.Top - height - 10
            : anchorDip.Bottom + 10;

        left = Math.Clamp(left, screenDip.Left + 8,
            Math.Max(screenDip.Left + 8, screenDip.Right - width - 8));
        top = Math.Clamp(top, screenDip.Top + 8,
            Math.Max(screenDip.Top + 8, screenDip.Bottom - height - 8));

        Left = left;
        Top = top;
    }

    private void OnLiveTick(object? sender, EventArgs e)
    {
        if (!IsVisible || _items.Count == 0)
        {
            _liveTimer.Stop();
            return;
        }

        if (Interlocked.Exchange(ref _liveBusy, 1) != 0)
            return;

        var handles = _items
            .Where(item => item.Handle != IntPtr.Zero && !NativeMethods.IsIconic(item.Handle))
            .Select(item => (item.Handle, Item: item))
            .ToList();

        if (handles.Count == 0)
        {
            Interlocked.Exchange(ref _liveBusy, 0);
            return;
        }

        _ = RefreshLiveAsync(handles);
    }

    /// <summary>
    /// Captures every visible window off the UI thread and swaps the pictures
    /// in when they arrive. A slow or protected window only misses a frame.
    /// </summary>
    private async Task RefreshLiveAsync(List<(IntPtr Handle, WindowPreviewItem Item)> handles)
    {
        try
        {
            var updates = await Task.Run(() =>
            {
                var result = new List<(WindowPreviewItem Item, ImageSource? Image)>();
                foreach (var pair in handles)
                {
                    try
                    {
                        result.Add((pair.Item,
                            WindowThumbnail.Capture(pair.Handle, 340, 204, allowScreenFallback: false)));
                    }
                    catch
                    {
                        // The window may have closed mid-capture.
                    }
                }

                return result;
            });

            if (!IsVisible)
                return;

            foreach (var update in updates)
            {
                if (update.Image is not null)
                    update.Item.Thumbnail = update.Image;
            }
        }
        finally
        {
            Interlocked.Exchange(ref _liveBusy, 0);
        }
    }

    private void OnItemClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: WindowPreviewItem item })
            return;

        e.Handled = true;
        try
        {
            _activate(item.Handle);
        }
        catch (Exception ex)
        {
            Log.Write("Window preview activation failed: " + ex.Message);
        }

        Close();
    }
}
