using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Nebula.Interop;
using Nebula.Services;

namespace Nebula.Utilities;

/// <summary>
/// Nebula tiene sempre in primo piano dock, tab bar, capsula e pannello Start.
/// Menu, popup e finestre normali non lo sono: senza una spinta finivano sotto
/// quelle finestre (un menu aperto dalla dock poteva coprirsi con la tab bar).
/// Qui la superficie che l'utente sta usando viene portata sopra la fascia
/// topmost, senza attivarla e senza rubare il fuoco.
/// </summary>
internal static class ZOrder
{
    private static readonly IntPtr HwndTopmost = new(NativeMethods.HWND_TOPMOST);
    private static readonly IntPtr HwndNoTopmost = new(-2);
    private static readonly ConditionalWeakTable<Popup, object> HookedPopups = new();
    private static bool _installed;

    /// <summary>Registra una volta per processo gli agganci a menu e popup.</summary>
    public static void Install()
    {
        if (_installed)
            return;
        _installed = true;

        EventManager.RegisterClassHandler(typeof(FrameworkElement),
            ContextMenuService.ContextMenuOpeningEvent, new ContextMenuEventHandler(OnContextMenuOpening));
        EventManager.RegisterClassHandler(typeof(ContextMenu), ContextMenu.OpenedEvent,
            new RoutedEventHandler(OnContextMenuOpened));
        EventManager.RegisterClassHandler(typeof(MenuItem), MenuItem.SubmenuOpenedEvent,
            new RoutedEventHandler(OnSubmenuOpened));
        EventManager.RegisterClassHandler(typeof(ToolTip), ToolTip.OpenedEvent,
            new RoutedEventHandler(OnToolTipOpened));
        EventManager.RegisterClassHandler(typeof(Popup), FrameworkElement.LoadedEvent,
            new RoutedEventHandler(OnPopupLoaded));
    }

    /// <summary>
    /// Una finestra normale (Studio, ricerca, widget, selettori) sta sopra la
    /// fascia topmost finché è attiva; quando perde il fuoco torna normale, così
    /// non copre più le altre app.
    /// </summary>
    public static void KeepAboveBars(Window window)
    {
        window.Activated += (_, _) => Promote(window);
        window.Deactivated += (_, _) =>
        {
            if (window.Topmost)
                return;
            IntPtr handle = new WindowInteropHelper(window).Handle;
            SetWindowPos(handle, HwndNoTopmost,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        };
    }

    public static void Promote(Window? window)
    {
        if (window is null || !window.IsVisible)
            return;

        SetTopmost(new WindowInteropHelper(window).Handle);
    }

    public static void PromoteVisual(Visual? visual)
    {
        if (visual is null || PresentationSource.FromVisual(visual) is not HwndSource source)
            return;

        SetTopmost(source.Handle);
    }

    public static void SetTopmost(IntPtr handle)
    {
        if (handle != IntPtr.Zero)
            SetWindowPos(handle, HwndTopmost,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
    }

    private static void SetWindowPos(IntPtr handle, IntPtr insertAfter, uint flags)
    {
        if (handle == IntPtr.Zero)
            return;

        try
        {
            NativeMethods.SetWindowPos(handle, insertAfter, 0, 0, 0, 0, flags);
        }
        catch (Exception ex)
        {
            Log.Write("Z-order update failed: " + ex.Message);
        }
    }

    /// <summary>
    /// Altezza massima di un menu: l'area di lavoro dello schermo sotto il
    /// cursore, meno un margine. Il modello del menu scorre oltre quel limite.
    /// </summary>
    private static double MaxPopupHeight()
    {
        try
        {
            System.Windows.Forms.Screen screen =
                System.Windows.Forms.Screen.FromPoint(System.Windows.Forms.Cursor.Position);
            Rect work = ScreenGeometry.WorkAreaDip(screen);
            if (work.Height > 120)
                return work.Height - 24;
        }
        catch
        {
            // Se lo schermo non risponde resta il valore di sistema.
        }

        return Math.Max(180, SystemParameters.WorkArea.Height - 24);
    }

    private static double MaxPopupWidth()
    {
        try
        {
            System.Windows.Forms.Screen screen =
                System.Windows.Forms.Screen.FromPoint(System.Windows.Forms.Cursor.Position);
            Rect work = ScreenGeometry.WorkAreaDip(screen);
            if (work.Width > 160)
                return work.Width - 24;
        }
        catch
        {
            // Se lo schermo non risponde resta il valore di sistema.
        }

        return Math.Max(220, SystemParameters.WorkArea.Width - 24);
    }

    private static void LimitMenu(ContextMenu menu)
    {
        double maxHeight = MaxPopupHeight();
        if (double.IsNaN(menu.MaxHeight) || menu.MaxHeight > maxHeight)
            menu.MaxHeight = maxHeight;

        double maxWidth = MaxPopupWidth();
        if (double.IsNaN(menu.MaxWidth) || menu.MaxWidth > maxWidth)
            menu.MaxWidth = maxWidth;
    }

    // Il limite va messo prima che il popup si misuri, così WPF sceglie il lato
    // giusto rispetto al cursore e il menu non esce dallo schermo.
    private static void OnContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source &&
            ContextMenuService.GetContextMenu(source) is { } menu)
            LimitMenu(menu);
    }

    private static void OnContextMenuOpened(object sender, RoutedEventArgs e)
    {
        if ((e.OriginalSource as ContextMenu ?? e.Source as ContextMenu) is not { } menu)
            return;

        LimitMenu(menu);
        menu.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            PromoteVisual(menu);
        });
    }

    private static void OnSubmenuOpened(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not MenuItem item)
            return;

        item.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (item.Template?.FindName("PART_Popup", item) is not Popup popup)
                return;

            if (popup.Child is FrameworkElement child)
            {
                double max = MaxPopupHeight() - 12;
                foreach (ScrollViewer scroller in FindChildren<ScrollViewer>(child))
                {
                    if (double.IsNaN(scroller.MaxHeight) || scroller.MaxHeight > max)
                        scroller.MaxHeight = max;
                }
            }

            PromotePopup(popup);
        });
    }

    private static void OnToolTipOpened(object sender, RoutedEventArgs e)
    {
        if ((e.OriginalSource as ToolTip ?? e.Source as ToolTip) is not { } tip)
            return;

        tip.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => PromoteVisual(tip));
    }

    // I Popup dichiarati in XAML (es. icone nascoste della dock) non passano da
    // ContextMenu: si aggancia il loro evento Opened quando entrano nell'albero.
    private static void OnPopupLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Popup popup || HookedPopups.TryGetValue(popup, out _))
            return;

        HookedPopups.Add(popup, new object());
        popup.Opened += (_, _) =>
        {
            if (popup.Child is FrameworkElement child)
            {
                double max = MaxPopupHeight() - 12;
                foreach (ScrollViewer scroller in FindChildren<ScrollViewer>(child))
                {
                    if (double.IsNaN(scroller.MaxHeight) || scroller.MaxHeight > max)
                        scroller.MaxHeight = max;
                }
            }

            PromotePopup(popup);
        };
    }

    private static void PromotePopup(Popup popup)
    {
        if (popup.Child is Visual child)
            PromoteVisual(child);
    }

    private static IEnumerable<T> FindChildren<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
                yield return match;
            foreach (T descendant in FindChildren<T>(child))
                yield return descendant;
        }
    }
}
