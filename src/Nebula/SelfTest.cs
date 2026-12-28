using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Nebula.Interop;
using Nebula.Models;
using Nebula.Services;
using Nebula.Utilities;
using Nebula.ViewModels;
using Nebula.Views;
using Forms = System.Windows.Forms;

namespace Nebula;

public partial class App
{
    private sealed record SelfTestCheck(string Name, bool Passed, string Detail);

    /// <summary>
    /// End-to-end proof that the replacement is real: it uses an isolated settings
    /// directory, registers a genuine AppBar, hides the native bars, measures the
    /// resulting work area, checks widget order after save/reload and always
    /// restores the shell before exiting. The watchdog gets a hard timeout too.
    /// </summary>
    private async Task RunSelfTestAsync()
    {
        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        string outputRoot = Environment.GetEnvironmentVariable("NEBULA_SELFTEST_OUTPUT") ??
                            Path.Combine(Environment.CurrentDirectory, "artifacts", "selftest");
        string outputDir = Path.Combine(outputRoot, stamp);
        Directory.CreateDirectory(outputDir);

        string dataDir = Path.Combine(Path.GetTempPath(), "NebulaSelfTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataDir);
        Environment.SetEnvironmentVariable("NEBULA_DATA_DIR", dataDir);

        var checks = new List<SelfTestCheck>();
        var report = new StringBuilder();
        var failSafe = new DispatcherTimer(DispatcherPriority.Send)
        {
            Interval = TimeSpan.FromSeconds(75)
        };
        failSafe.Tick += (_, _) =>
        {
            NativeTaskbarController.RestoreNow();
            Log.Write("SELFTEST hard timeout: taskbar restored and process terminated.");
            TryWriteReport(outputDir, checks, "TIMEOUT");
            Environment.Exit(2);
        };
        failSafe.Start();

        SettingsStore? store = null;
        DockWindow? dock = null;
        IslandWindow? island = null;
        SettingsWindow? studio = null;
        NativeTaskbarController? native = null;
        TaskbarTrayHost? trayHost = null;
        string? fatal = null;
        bool restoredVisible = false;
        int originalWorkBottom = 0;
        int hiddenWorkBottom = 0;

        try
        {
            Write(report, $"Nebula self-test {stamp}");
            Write(report, $"Data: {dataDir}");
            Write(report, $"Output: {outputDir}");
            Write(report, $"OS: {Environment.OSVersion}");
            Write(report, $"Elevation: administrator={ElevationManager.IsElevated} (il selftest gira senza elevazione per poter essere automatizzato)");

            // 1. Isolated settings and widget round-trip through the real store.
            store = new SettingsStore();
            AppSettings settings = store.Settings;
            settings.ReplaceWindowsTaskbar = true;
            settings.ReserveTaskbarSpace = true;
            settings.TaskbarFullWidth = true;
            settings.DockOnTop = false;
            settings.AnimationsEnabled = false;
            settings.EdgeMargin = 10;
            settings.TaskbarWidgets = new List<string> { "clock", "cpu", "separator", "battery" };
            settings.DockButtons = new List<string> { "lock", "bogus", "lock", "taskview" };
            store.SaveNow();
            string firstOrder = string.Join(",", settings.TaskbarWidgets);
            store.Dispose();
            store = new SettingsStore();
            settings = store.Settings;
            string reloadedOrder = string.Join(",", settings.TaskbarWidgets);
            Add(checks, "settings.widgets.roundtrip",
                firstOrder == "clock,cpu,separator,battery" && reloadedOrder == firstOrder,
                $"written={firstOrder}; reloaded={reloadedOrder}; file={store.FilePath}");
            string reloadedButtons = string.Join(",", settings.DockButtons);
            Add(checks, "settings.dock_buttons", reloadedButtons == "lock,taskview",
                $"reloaded={reloadedButtons} (atteso lock,taskview)");

            // Un profilo della vecchia release (vetro, schema 2) deve passare
            // alla nuova superficie Studio predefinita.
            settings.DockFinish = "glass";
            settings.SettingsVersion = 2;
            store.SaveNow();
            store.Dispose();
            store = new SettingsStore();
            settings = store.Settings;
            bool studioMigration = settings.DockFinish == "studio" && settings.SettingsVersion == 4;
            Add(checks, "settings.studio_migration", studioMigration,
                $"finish={settings.DockFinish}; version={settings.SettingsVersion}");

            Forms.Screen screen = ScreenGeometry.Target(settings.MonitorIndex);
            double scale = ScreenGeometry.Scale(screen);
            Write(report, $"Screen: {screen.Bounds.Width}x{screen.Bounds.Height} px; DPI scale={scale:0.##}");
            Write(report, "150% coverage: 1920x1080 at 150% has a 1280x720 DIP work area, so the 1280x720 layout run below is the same logical layout. The host DPI was not changed.");
            originalWorkBottom = WorkArea().Bottom;

            // 2. Refuse to hide unless watchdog + recovery state are usable.
            bool preflight = NativeTaskbarController.Preflight(out string preflightReason);
            Add(checks, "taskbar.preflight", preflight, preflight ? "watchdog, Shell_TrayWnd and recovery state ready" : preflightReason);
            if (!preflight)
                throw new InvalidOperationException("Preflight failed: " + preflightReason);

            var theme = new ThemeEngine(settings);

            // The Liquid preset must resolve to the shared S.* resources, not
            // only be accepted by the settings validator.
            string originalSurface = settings.SurfaceStyle;
            settings.SurfaceStyle = "liquid";
            theme.Reload();
            object radiusValue = Application.Current.Resources["S.CardRadius"];
            object brushValue = Application.Current.Resources["S.CardBg"];
            bool liquidRadius = radiusValue is CornerRadius liquidCorner &&
                                Math.Abs(liquidCorner.TopLeft - 24) < 0.01;
            bool liquidBrush = brushValue is LinearGradientBrush;
            Add(checks, "theme.liquid_surface", liquidRadius && liquidBrush && ThemePreset.All.Count >= 19,
                $"themes={ThemePreset.All.Count}; radius={radiusValue}; brush={brushValue?.GetType().Name}");
            settings.SurfaceStyle = originalSurface;
            theme.Reload();

            var tracker = new WindowTracker();
            var monitor = new SystemMonitor();
            var dockVm = new DockViewModel(settings, theme, tracker, monitor);

            // Materiale di sistema: la barra va ricreata sia accendendolo sia
            // spegnendolo. Senza la ricreazione in uscita resta la finestra
            // acrilica grigia invece del materiale del tema.
            settings.DockSystemMaterial = true;
            bool wantsAcrylic = DockWindow.WantsSystemMaterial(settings);
            bool acrylicStable = !DockWindow.NeedsMaterialRecreate(wantsAcrylic, settings);
            settings.DockSystemMaterial = false;
            bool backToTheme = DockWindow.NeedsMaterialRecreate(wantsAcrylic, settings) == wantsAcrylic;
            bool themeStable = !DockWindow.NeedsMaterialRecreate(false, settings);
            Add(checks, "theme.system_material_toggle",
                acrylicStable && backToTheme && themeStable,
                $"supported={SystemMaterial.IsSupported}; wantsAcrylic={wantsAcrylic}; " +
                $"acrylicStable={acrylicStable}; backToTheme={backToTheme}; themeStable={themeStable}");

            native = new NativeTaskbarController();

            // 3. Real native hiding + real AppBar reservation.
            bool applied = native.Apply(true, 60);
            Add(checks, "taskbar.native.apply", applied && native.IsApplied,
                $"Apply={applied}; IsApplied={native.IsApplied}");
            if (!applied)
                throw new InvalidOperationException("Native taskbar hiding failed; native bar was left visible.");

            hiddenWorkBottom = WorkArea().Bottom;
            bool hidden = !NativeTaskbarController.AnyTrayVisible();
            Add(checks, "taskbar.native.hidden_all_monitors", hidden,
                $"AnyTrayVisible={NativeTaskbarController.AnyTrayVisible()}");

            // La barra nativa non è solo nascosta: è anche trasparente e non
            // cliccabile, così Explorer non può farla ricomparire davvero.
            bool ghosted = NativeTaskbarController.AllTraysGhosted();
            Add(checks, "taskbar.native.invisible_clickthrough", ghosted,
                $"AllTraysGhosted={ghosted}");

            // Simula Explorer che rimostra la barra: la guardia deve renderla di
            // nuovo invisibile senza far cadere la sostituzione.
            IntPtr primaryTray = NativeTaskbarController.FindPrimaryTray();
            if (primaryTray != IntPtr.Zero)
            {
                NativeMethods.ShowWindow(primaryTray, NativeMethods.SW_SHOW);
                await Task.Delay(220);
                native.EnsureProtection();
                await Task.Delay(120);
            }
            bool reshowHidden = !NativeTaskbarController.AnyTrayVisible() &&
                                NativeTaskbarController.AllTraysGhosted();
            Add(checks, "taskbar.native.reshow_rehidden", reshowHidden && native.IsApplied,
                $"AnyTrayVisible={NativeTaskbarController.AnyTrayVisible()}; " +
                $"AllTraysGhosted={NativeTaskbarController.AllTraysGhosted()}; applied={native.IsApplied}");

            // L'ingresso della barra è animato: parte oltre il bordo e sale al
            // suo posto. Va osservato con le animazioni attive, non con la
            // scorciatoia che il resto del test usa per essere deterministico.
            bool animationsDuringReveal = settings.AnimationsEnabled;
            settings.AnimationsEnabled = true;
            dock = new DockWindow(dockVm, store);
            dock.ShowActivated = false;
            dock.Show();
            await Task.Delay(70);
            double revealStartTop = dock.Top;
            dock.ApplySettings();
            await WaitUntilAsync(() => dock.IsAppBarRegistered && dock.AppBarApplySucceeded, 4000);
            await Task.Delay(650);
            dock.UpdateLayout();

            double revealSettledTop = dock.Top;
            bool revealRose = revealStartTop > revealSettledTop + 20 &&
                              dock.Root.Opacity >= 0.99;
            Add(checks, "dock.reveal", revealRose,
                $"startTop={revealStartTop:0.#} settledTop={revealSettledTop:0.#}; " +
                $"opacity={dock.Root.Opacity:0.00}");
            settings.AnimationsEnabled = animationsDuringReveal;

            Add(checks, "appbar.registered", dock.IsAppBarRegistered,
                $"IsRegistered={dock.IsAppBarRegistered}");
            Add(checks, "appbar.setpos", dock.AppBarApplySucceeded,
                $"ApplySucceeded={dock.AppBarApplySucceeded}");

            Rect shellDip = dock.ShellBoundsDip;
            Point shellTopLeft = dock.PointToScreen(new Point(shellDip.Left, shellDip.Top));
            Point shellBottomRight = dock.PointToScreen(new Point(shellDip.Right, shellDip.Bottom));
            double expectedShellWidthPx = screen.Bounds.Width - 2 * settings.EdgeMargin * scale;
            double shellWidthPx = shellBottomRight.X - shellTopLeft.X;
            double expectedShellLeftPx = screen.Bounds.Left + settings.EdgeMargin * scale;
            double expectedShellTopPx = screen.Bounds.Bottom - settings.EdgeMargin * scale - shellDip.Height * scale;
            var dockRoot = (FrameworkElement)dock.FindName("Root");
            var dockShell = (FrameworkElement)dock.FindName("Shell");
            string geometryDetail = $"shellWidth={shellWidthPx:0.#}px expected={expectedShellWidthPx:0.#}px; left={shellTopLeft.X:0.#}px expected={expectedShellLeftPx:0.#}px; " +
                                    $"window.Width={dock.Width:0.#} actual={dock.ActualWidth:0.#} max={dock.MaxWidth:0.#}; root={dockRoot.ActualWidth:0.#}; shell={dockShell.ActualWidth:0.#}; shellDip={shellDip.Width:0.#}";
            Add(checks, "dock.full_width", Math.Abs(shellWidthPx - expectedShellWidthPx) <= 2.5 &&
                Math.Abs(shellTopLeft.X - expectedShellLeftPx) <= 2.5,
                geometryDetail);
            Add(checks, "dock.bottom_edge", Math.Abs(shellTopLeft.Y - expectedShellTopPx) <= 3.0,
                $"shellTop={shellTopLeft.Y:0.#}px expected={expectedShellTopPx:0.#}px; shellHeight={shellDip.Height:0.#}dip");

            // 3b. Senza margine dal bordo la taskbar appoggia sul fondo dello
            // schermo: niente riga né spazio sotto, angoli inferiori squadrati e
            // bordo superiore ancora arrotondato.
            settings.EdgeMargin = 0;
            dock.Reposition();
            await Task.Delay(450);
            dock.UpdateLayout();
            Rect flushShell = dock.ShellBoundsDip;
            Point flushBottomRight = dock.PointToScreen(new Point(flushShell.Right, flushShell.Bottom));
            CornerRadius flushCorners = dock.Shell.CornerRadius;
            // La finitura piena non ha alcun bordo; il vetro mantiene la
            // cornice superiore ma non quella sul bordo dello schermo.
            bool borderAllowed = settings.DockFinish == "flat"
                ? dock.Shell.BorderThickness == new Thickness(0)
                : dock.Shell.BorderThickness.Bottom == 0 && dock.Shell.BorderThickness.Top > 0;
            bool flushBottom =
                Math.Abs(flushBottomRight.Y - screen.Bounds.Bottom) <= 3.0 &&
                flushCorners.BottomLeft == 0 && flushCorners.BottomRight == 0 &&
                flushCorners.TopLeft > 0 && flushCorners.TopRight > 0 && borderAllowed;
            Add(checks, "dock.flush_bottom", flushBottom,
                $"finish={settings.DockFinish}; shellBottom={flushBottomRight.Y:0.#}px " +
                $"screenBottom={screen.Bounds.Bottom}px; corners={flushCorners}; " +
                $"border={dock.Shell.BorderThickness}");
            settings.EdgeMargin = 10;
            dock.Reposition();
            await Task.Delay(450);
            dock.UpdateLayout();

            int afterBottom = WorkArea().Bottom;
            int reservedPx = hiddenWorkBottom - afterBottom;
            double expectedReservedPx = (shellDip.Height + settings.EdgeMargin) * scale;
            Add(checks, "appbar.work_area_reserved", Math.Abs(reservedPx - expectedReservedPx) <= 7.0 &&
                Math.Abs(afterBottom - shellTopLeft.Y) <= 3.0,
                $"workAreaBottom {hiddenWorkBottom}->{afterBottom}; reserved={reservedPx}px expected={expectedReservedPx:0.#}px; shellTop={shellTopLeft.Y:0.#}px");

            // 4. Widgets in the exact saved order, both in the view model and the visual tree.
            string expectedWidgets = string.Join(",", settings.TaskbarWidgets);
            string actualWidgets = string.Join(",", dockVm.TaskbarWidgetItems.Select(w => w.Id));
            var widgetHost = dock.FindName("TaskbarWidgets") as ItemsControl;
            Add(checks, "widgets.order_initial", actualWidgets == expectedWidgets && widgetHost?.Items.Count == settings.TaskbarWidgets.Count,
                $"expected={expectedWidgets}; viewModel={actualWidgets}; visual={widgetHost?.Items.Count}");

            // 4-bis. Riordinare o aggiungere voci non deve distruggere e ricreare
            // tutte le icone della barra: con tante app aperte il lampeggio era
            // visibile. Gli elementi già presenti devono restare gli stessi.
            bool itemsReused = true;
            string itemsReuseDetail = "meno di due elementi";
            if (dockVm.Items.Count >= 2)
            {
                DockItemViewModel firstItem = dockVm.Items[0];
                DockItemViewModel secondItem = dockVm.Items[1];
                string firstKey = firstItem.Key;
                string secondKey = secondItem.Key;
                List<string> previousItemOrder = settings.DockItemOrder.ToList();
                dockVm.MoveItem(secondKey, firstKey);
                bool movedReusing = dockVm.Items.Count >= 2 &&
                                    dockVm.Items[0].Key == secondKey &&
                                    dockVm.Items[1].Key == firstKey &&
                                    ReferenceEquals(dockVm.Items[0], secondItem) &&
                                    ReferenceEquals(dockVm.Items[1], firstItem);
                dockVm.MoveItem(firstKey, secondKey);
                bool restoredReusing = dockVm.Items.Count >= 2 &&
                                       dockVm.Items[0].Key == firstKey &&
                                       ReferenceEquals(dockVm.Items[0], firstItem) &&
                                       ReferenceEquals(dockVm.Items[1], secondItem);
                settings.DockItemOrder = previousItemOrder;
                dockVm.RefreshItems();
                itemsReused = movedReusing && restoredReusing;
                itemsReuseDetail = $"items={dockVm.Items.Count}; moved={movedReusing}; restored={restoredReusing}";
            }
            Add(checks, "dock.items_reused", itemsReused, itemsReuseDetail);
            await Task.Delay(200);

            // 4-ter. Riconoscere lo schermo intero: una finestra massimizzata
            // normale non deve contare, altrimenti la barra entra in auto-hide
            // e scompare/ricompare appena una finestra occupa lo schermo.
            var fsProbe = new Forms.Form
            {
                Text = "Nebula fullscreen probe",
                FormBorderStyle = Forms.FormBorderStyle.Sizable,
                ShowInTaskbar = false,
                StartPosition = Forms.FormStartPosition.Manual,
                Location = new System.Drawing.Point(screen.Bounds.Left + 60, screen.Bounds.Top + 60),
                Size = new System.Drawing.Size(320, 200)
            };
            fsProbe.Show();
            Forms.Application.DoEvents();
            IntPtr fsHandle = fsProbe.Handle;
            NativeMethods.GetWindowRect(fsHandle, out NativeMethods.RECT fsRect);
            var fsBounds = new System.Drawing.Rectangle(fsRect.Left, fsRect.Top,
                fsRect.Right - fsRect.Left, fsRect.Bottom - fsRect.Top);
            bool normalCoversIsFullscreen = WindowTracker.LooksLikeFullscreenWindow(fsHandle, fsBounds);
            long fsStyle = NativeMethods.GetWindowLongPtr(fsHandle, NativeMethods.GWL_STYLE).ToInt64();
            NativeMethods.SetWindowLongPtr(fsHandle, NativeMethods.GWL_STYLE,
                (IntPtr)(fsStyle | NativeMethods.WS_MAXIMIZE));
            bool maximizedExcluded = !WindowTracker.LooksLikeFullscreenWindow(fsHandle, fsBounds);
            // Anche una finestra massimizzata senza barra del titolo (app con
            // cornice personalizzata) non è schermo intero.
            NativeMethods.SetWindowLongPtr(fsHandle, NativeMethods.GWL_STYLE,
                (IntPtr)((fsStyle & ~NativeMethods.WS_CAPTION) | NativeMethods.WS_MAXIMIZE));
            bool borderlessMaximizedExcluded = !WindowTracker.LooksLikeFullscreenWindow(fsHandle, fsBounds);
            NativeMethods.SetWindowLongPtr(fsHandle, NativeMethods.GWL_STYLE, (IntPtr)fsStyle);

            // Un player senza cornice che copre tutto il monitor invece è
            // schermo intero e deve far entrare la barra in auto-hide.
            fsProbe.FormBorderStyle = Forms.FormBorderStyle.None;
            fsProbe.StartPosition = Forms.FormStartPosition.Manual;
            fsProbe.Bounds = screen.Bounds;
            Forms.Application.DoEvents();
            IntPtr borderlessHandle = fsProbe.Handle;
            bool borderlessFullscreen = WindowTracker.LooksLikeFullscreenWindow(borderlessHandle, screen.Bounds);
            fsProbe.Close();
            Add(checks, "fullscreen.maximized_excluded",
                normalCoversIsFullscreen && maximizedExcluded && borderlessMaximizedExcluded && borderlessFullscreen,
                $"cover={normalCoversIsFullscreen}; maximizedExcluded={maximizedExcluded}; " +
                $"borderlessMaximizedExcluded={borderlessMaximizedExcluded}; " +
                $"borderlessFullscreen={borderlessFullscreen}; style=0x{fsStyle:X}");

            // Regole di visibilità: in schermo intero la barra resta se il
            // puntatore è sulla barra o sul bordo, se c'è un menu/anteprima
            // aperto o durante il tempo di grazia; si richiude solo quando il
            // puntatore è altrove e il tempo di grazia è finito.
            bool hideAway = DockWindow.ShouldHideDock(true, false, false, false, false, 0, 2000);
            bool stayInside = !DockWindow.ShouldHideDock(true, false, true, false, false, 0, 2000);
            bool stayEdge = !DockWindow.ShouldHideDock(true, false, false, true, false, 0, 2000);
            bool stayGrace = !DockWindow.ShouldHideDock(true, false, false, false, false, 1900, 2000);
            bool stayInteracting = !DockWindow.ShouldHideDock(true, false, false, false, true, 0, 2000);
            bool stayNoAutoHide = !DockWindow.ShouldHideDock(false, false, false, false, false, 0, 2000);
            bool hideByUser = DockWindow.ShouldHideDock(false, true, false, false, false, 0, 2000);
            Add(checks, "fullscreen.visibility_rules",
                hideAway && stayInside && stayEdge && stayGrace && stayInteracting && stayNoAutoHide && hideByUser,
                $"away={hideAway}; inside={stayInside}; edge={stayEdge}; grace={stayGrace}; " +
                $"interacting={stayInteracting}; noAutoHide={stayNoAutoHide}; userHidden={hideByUser}");

            // La barra che ricompare sul bordo in schermo intero deve tornare
            // sopra una finestra topmost, altrimenti il puntatore la attraversa
            // e non è cliccabile.
            var topmostProbe = new Forms.Form
            {
                FormBorderStyle = Forms.FormBorderStyle.None,
                ShowInTaskbar = false,
                StartPosition = Forms.FormStartPosition.Manual,
                Bounds = screen.Bounds,
                TopMost = true
            };
            try
            {
                topmostProbe.Show();
                Forms.Application.DoEvents();
                dock.HideDock();
                await Task.Delay(120);
                dock.ShowDock();
                await Task.Delay(180);
                int revealDockZ = ZOrderIndex(new WindowInteropHelper(dock).Handle);
                int probeZ = ZOrderIndex(topmostProbe.Handle);
                bool revealOnTop = !dock.IsHidden && dock.IsVisible &&
                                   revealDockZ >= 0 && probeZ >= 0 && revealDockZ < probeZ;
                Add(checks, "fullscreen.reveal_above_topmost", revealOnTop,
                    $"hidden={dock.IsHidden}; visible={dock.IsVisible}; dockZ={revealDockZ}; probeZ={probeZ}");
            }
            finally
            {
                topmostProbe.Close();
            }

            // 4-bis. Su una barra più stretta del contenuto le zone si restringono
            // e scorrono al proprio interno: mai fuori dalla riga né sovrapposte.
            foreach (double narrow in new[] { 1024.0, 820.0, 620.0, 480.0 })
            {
                (bool narrowPass, string narrowDetail) = dock.CheckZoneFitAtWidth(narrow);
                Add(checks, $"dock.narrow_{narrow:0}", narrowPass, narrowDetail);
            }
            await Task.Delay(250);

            // Su schermi piccoli le app aperte restano tutte visibili: la barra
            // stringe le icone e mette da parte le fissate chiuse, invece di
            // spingere le app aperte fuori dallo scorrimento.
            var savedPinsForCompact = settings.PinnedPaths.ToList();
            settings.PinnedPaths.AddRange(new[] { @"C:\NebulaTest\Fissa1.exe", @"C:\NebulaTest\Fissa2.exe" });
            for (int index = 0; index < 6; index++)
            {
                dockVm.SyntheticGroupsForTest.Add(new AppGroup
                {
                    ExePath = $"C:\\NebulaTest\\Aperta{index}.exe",
                    Name = $"Aperta {index}"
                });
            }
            dockVm.RefreshItems();
            await Task.Delay(220);
            foreach (double narrow in new[] { 1024.0, 820.0, 620.0, 480.0 })
            {
                (bool appsPass, string appsDetail) = dock.CheckOpenAppsFitAtWidth(narrow);
                Add(checks, $"dock.open_apps_{narrow:0}", appsPass, appsDetail);
            }
            dockVm.SyntheticGroupsForTest.Clear();
            settings.PinnedPaths.Clear();
            settings.PinnedPaths.AddRange(savedPinsForCompact);
            dockVm.RefreshItems();
            await Task.Delay(220);

            // 4-ter. Zone separate (pillole): stesso vincolo, nessuna sovrapposizione
            // né uscita dallo schermo; l'ingrandimento dei widget si spegne quando
            // le zone sono compresse o i widget scorrono.
            bool separateBefore = settings.DockZonesSeparate;
            settings.DockZonesSeparate = true;
            dock.ApplySettings();
            dock.Reposition();
            await Task.Delay(450);
            dock.UpdateLayout();
            foreach (double narrow in new[] { 1024.0, 820.0, 620.0, 480.0, 400.0 })
            {
                (bool narrowPass, string narrowDetail) = dock.CheckZoneFitAtWidth(narrow);
                Add(checks, $"dock.separate_{narrow:0}", narrowPass, narrowDetail);
            }
            foreach (double widthProbe in new[] { 400.0, 1600.0 })
            {
                (bool growPass, string growDetail) = dock.CheckWidgetGrowAtWidth(widthProbe);
                Add(checks, $"dock.widget_grow_{widthProbe:0}", growPass, growDetail);
            }
            settings.DockZonesSeparate = separateBefore;
            dock.ApplySettings();
            dock.Reposition();
            await Task.Delay(350);
            dock.UpdateLayout();

            // 5. A maximized window must stop above the bar.
            // WinForms uses the live work area, unlike WPF's cached
            // SystemParameters.WorkArea, so this is a real maximize test.
            var probe = new Forms.Form
            {
                FormBorderStyle = Forms.FormBorderStyle.Sizable,
                ShowInTaskbar = false,
                StartPosition = Forms.FormStartPosition.Manual,
                Location = new System.Drawing.Point(screen.Bounds.Left, screen.Bounds.Top),
                Size = new System.Drawing.Size(900, 600),
                WindowState = Forms.FormWindowState.Maximized
            };
            probe.Show();
            Forms.Application.DoEvents();
            await Task.Delay(450);
            System.Drawing.Point clientBottom = probe.PointToScreen(new System.Drawing.Point(0, probe.ClientSize.Height));
            int frameBottom = probe.Bounds.Bottom;
            Add(checks, "maximized.window_respects_appbar", clientBottom.Y <= shellTopLeft.Y + 3.0,
                $"maximizedClientBottom={clientBottom.Y:0.#}px; frameBottom={frameBottom}px; shellTop={shellTopLeft.Y:0.#}px; formBounds={probe.Bounds}; client={probe.ClientSize}");
            probe.Close();

            // 5b. The same AppBar contract on the top edge.
            settings.DockOnTop = true;
            dock.Reposition();
            await Task.Delay(450);
            dock.UpdateLayout();
            Rect topShell = dock.ShellBoundsDip;
            Point topOrigin = dock.PointToScreen(new Point(topShell.Left, topShell.Top));
            int topWorkTop = WorkArea().Top;
            int topExpected = (int)Math.Round(topOrigin.Y + topShell.Height * scale);
            Add(checks, "appbar.top_reserved", Math.Abs(topWorkTop - topExpected) <= 7.0 &&
                Math.Abs(topOrigin.Y - screen.Bounds.Top - settings.EdgeMargin * scale) <= 3.0,
                $"workAreaTop={topWorkTop}px; expected={topExpected}px; shellTop={topOrigin.Y:0.#}px");
            settings.DockOnTop = false;
            dock.Reposition();
            await Task.Delay(450);
            dock.UpdateLayout();

            // 6. Explorer restart path: TaskbarCreated re-registers the AppBar and the guard re-hides the shell.
            IntPtr dockHandle = new WindowInteropHelper(dock).Handle;
            uint taskbarCreated = NativeMethods.RegisterWindowMessage("TaskbarCreated");
            NativeMethods.SendMessage(dockHandle, taskbarCreated, IntPtr.Zero, IntPtr.Zero);
            await Task.Delay(650);
            native.EnsureProtection();
            await Task.Delay(300);
            Add(checks, "explorer_restart.appbar_reregistered", dock.IsAppBarRegistered && dock.AppBarApplySucceeded,
                $"TaskbarCreated sent; IsRegistered={dock.IsAppBarRegistered}; ApplySucceeded={dock.AppBarApplySucceeded}");
            Add(checks, "explorer_restart.native_rehidden", !NativeTaskbarController.AnyTrayVisible(),
                $"AnyTrayVisible={NativeTaskbarController.AnyTrayVisible()}");

            // Una riorganizzazione interna (nuova icona, layout, tray) non deve
            // riapplicare l'AppBar se bordo, altezza e monitor non cambiano:
            // ogni ABM_SETPOS in più muove l'area di lavoro e fa lampeggiare la barra.
            await Task.Delay(300);
            int placesBefore = dock.AppBarPlaceCount;
            double edgeTopBefore = dock.Top;
            dock.Reposition();
            dock.Reposition();
            dock.ApplySettings();
            await Task.Delay(160);
            int placesAfter = dock.AppBarPlaceCount;
            bool noRedundantPlace = placesBefore == placesAfter &&
                                    Math.Abs(dock.Top - edgeTopBefore) < 0.5 &&
                                    dock.AppBarApplySucceeded;
            Add(checks, "appbar.no_redundant_setpos", noRedundantPlace,
                $"before={placesBefore}; after={placesAfter}; top={edgeTopBefore:0.#}->{dock.Top:0.#}; ok={dock.AppBarApplySucceeded}");

            // 6d. Native notification area: Nebula hosts its own Shell_TrayWnd
            // above Explorer's hidden one, receives the icons sent to the
            // taskbar and shows them in the bar.
            var traySnapshots = new List<TrayIconSnapshot>();
            trayHost = new TaskbarTrayHost();
            trayHost.IconsChanged += icons =>
            {
                lock (traySnapshots)
                {
                    traySnapshots.Clear();
                    traySnapshots.AddRange(icons);
                }
                dockVm.UpdateTrayIcons(icons);
            };
            trayHost.Start();
            await WaitUntilAsync(() => trayHost.IsRunning && trayHost.HostHandle != IntPtr.Zero &&
                NativeMethods.FindWindow("Shell_TrayWnd", null) == trayHost.HostHandle, 2500);
            IntPtr trayHostHandle = trayHost.HostHandle;
            var trayHostClass = new StringBuilder(64);
            if (trayHostHandle != IntPtr.Zero)
                NativeMethods.GetClassName(trayHostHandle, trayHostClass, trayHostClass.Capacity);
            NativeMethods.GetWindowThreadProcessId(trayHostHandle, out uint trayHostPid);
            IntPtr explorerTray = NativeTaskbarController.FindPrimaryTray();
            NativeMethods.GetWindowThreadProcessId(explorerTray, out uint explorerTrayPid);
            Add(checks, "tray.host.shell_traywnd",
                trayHostHandle != IntPtr.Zero && trayHostClass.ToString() == "Shell_TrayWnd" &&
                trayHostPid == (uint)Environment.ProcessId && explorerTray != IntPtr.Zero &&
                explorerTray != trayHostHandle && explorerTrayPid != (uint)Environment.ProcessId,
                $"host=0x{trayHostHandle.ToInt64():X} class={trayHostClass} pid={trayHostPid}; " +
                $"explorerTray=0x{explorerTray.ToInt64():X} pid={explorerTrayPid}");

            byte[] blob = new byte[960];
            WriteUInt32(blob, 0, 0x34753423);
            WriteUInt32(blob, 4, 0);
            WriteUInt32(blob, 12, 0x1234);
            WriteUInt32(blob, 16, 7);
            WriteUInt32(blob, 20, 1 | 2 | 4);
            WriteUInt32(blob, 24, 0x8001);
            WriteUInt32(blob, 28, 42);
            byte[] tipBytes = Encoding.Unicode.GetBytes("Nebula selftest");
            Array.Copy(tipBytes, 0, blob, 32, tipBytes.Length);
            WriteUInt32(blob, 808, 4);
            bool payloadParsed = TaskbarTrayHost.TryParseTrayMessage(blob, out TaskbarTrayHost.TrayWireMessage parsed) &&
                                 parsed.Operation == 0 && parsed.Hwnd == 0x1234 && parsed.Id == 7 &&
                                 parsed.Flags == (1 | 2 | 4) && parsed.Callback == 0x8001 &&
                                 parsed.Icon == 42 && parsed.Tip == "Nebula selftest" &&
                                 parsed.Version == 4 && parsed.Key == "w:4660:7";
            Add(checks, "tray.payload.parse", payloadParsed,
                $"op={parsed.Operation}; key={parsed.Key}; tip='{parsed.Tip}'; callback=0x{parsed.Callback:X}; version={parsed.Version}");

            var clickV4 = TaskbarTrayHost.ClickParameters(4, 9, TrayClickKind.Left, 100, 200);
            var clickV0 = TaskbarTrayHost.ClickParameters(0, 9, TrayClickKind.Left, 0, 0);
            var contextV4 = TaskbarTrayHost.ClickParameters(4, 9, TrayClickKind.Right, 100, 200);
            var doubleV4 = TaskbarTrayHost.ClickParameters(4, 9, TrayClickKind.DoubleClick, 100, 200);
            uint packedPoint = (200u << 16) | 100u;
            bool clicksCorrect = clickV4.Count == 3 && clickV4[0].WParam == packedPoint &&
                                 clickV4[0].LParam == (0x0201u | (9u << 16)) &&
                                 clickV4.Any(p => (p.LParam & 0xFFFF) == 0x0400) &&
                                 clickV0.Count == 2 && clickV0[0] == (9u, 0x0201u) &&
                                 clickV0[1] == (9u, 0x0202u) &&
                                 contextV4.Any(p => (p.LParam & 0xFFFF) == 0x007B) &&
                                 doubleV4.Count == 3 &&
                                 (doubleV4[0].LParam & 0xFFFF) == 0x0201 &&
                                 (doubleV4[1].LParam & 0xFFFF) == 0x0203 &&
                                 (doubleV4[2].LParam & 0xFFFF) == 0x0202;
            Add(checks, "tray.click_parameters", clicksCorrect,
                $"v4.left={clickV4.Count}; v0.left={clickV0.Count}; v4.right={contextV4.Count}; v4.double={doubleV4.Count}");

            var trayProbe = new TrayProbeForm { ShowInTaskbar = false, CallbackMessage = 0x8000 + 0x77 };
            IntPtr probeHandle = trayProbe.Handle;
            var trayData = new NotifyIconDataW
            {
                cbSize = Marshal.SizeOf<NotifyIconDataW>(),
                hWnd = probeHandle,
                uID = 0x4E42,
                uFlags = 1 | 2 | 4,
                uCallbackMessage = 0x8000 + 0x77,
                hIcon = System.Drawing.SystemIcons.Application.Handle,
                szTip = "Nebula selftest",
                szInfo = "",
                szInfoTitle = ""
            };
            IntPtr firstShellWindow = NativeMethods.FindWindow("Shell_TrayWnd", null);
            bool hostIsFirstShellWindow = firstShellWindow == trayHost.HostHandle;
            bool iconAdded = Shell_NotifyIconW(0, ref trayData);
            await WaitUntilAsync(() =>
            {
                lock (traySnapshots)
                    return traySnapshots.Any(icon => icon.Tooltip == "Nebula selftest" && icon.Icon is not null);
            }, 3000);
            string? selftestIconId;
            lock (traySnapshots)
                selftestIconId = traySnapshots.FirstOrDefault(icon => icon.Tooltip == "Nebula selftest")?.Id;
            dock.UpdateLayout();
            var trayZone = dock.FindName("TrayZone") as FrameworkElement;
            bool iconInVm = dockVm.TrayIcons.Concat(dockVm.TrayOverflowIcons)
                .Any(icon => icon.Tooltip == "Nebula selftest");
            Add(checks, "tray.native.received_and_shown",
                iconAdded && selftestIconId is not null && iconInVm &&
                dockVm.TrayZoneVisibility == Visibility.Visible && trayZone?.Visibility == Visibility.Visible,
                $"added={iconAdded}; id={selftestIconId}; inBar={dockVm.TrayIcons.Count}; " +
                $"overflow={dockVm.TrayOverflowIcons.Count}; inVm={iconInVm}; zone={trayZone?.Visibility}; " +
                $"hostFirst={hostIsFirstShellWindow}; first=0x{firstShellWindow.ToInt64():X}; host=0x{trayHost.HostHandle.ToInt64():X}");

            // Un aggiornamento del solo tooltip non deve ricostruire zone o
            // riposizionare la barra; una seconda icona può aggiornare il layout
            // ma non deve staccare e riattaccare le zone (lampeggio).
            List<TrayIconSnapshot> trayBase;
            lock (traySnapshots)
                trayBase = traySnapshots.Where(icon => icon.Icon is not null).ToList();
            int baseIndex = trayBase.FindIndex(icon => icon.Tooltip == "Nebula selftest");
            TrayIconSnapshot updateBase = trayBase[baseIndex];
            trayBase[baseIndex] = updateBase with { Tooltip = "Nebula selftest aggiornato" };
            await Task.Delay(180);
            dock.UpdateLayout();
            var trayZoneHost = dock.FindName("ZoneHost") as Panel;
            object? zoneBlockBefore = trayZoneHost is { Children.Count: > 0 } ? trayZoneHost.Children[0] : null;
            double trayTopBefore = dock.Top;
            int trayEvents = 0;
            void CountTrayEvent() => trayEvents++;
            dockVm.TrayIconsChanged += CountTrayEvent;
            dockVm.UpdateTrayIcons(trayBase);
            await Task.Delay(160);
            int eventsAfterTooltip = trayEvents;
            TrayIconViewModel? updatedTrayVm = dockVm.TrayIcons.Concat(dockVm.TrayOverflowIcons)
                .FirstOrDefault(icon => icon.Id == updateBase.Id);
            bool tooltipUpdated = updatedTrayVm?.Tooltip == "Nebula selftest aggiornato";
            var withSecond = new List<TrayIconSnapshot>(trayBase)
            {
                updateBase with { Id = "selftest:second", Tooltip = "Seconda icona" }
            };
            dockVm.UpdateTrayIcons(withSecond);
            await Task.Delay(240);
            dock.UpdateLayout();
            int eventsAfterSecond = trayEvents;
            bool zoneStillSame = zoneBlockBefore is not null && trayZoneHost is not null &&
                                 trayZoneHost.Children.Count > 0 &&
                                 ReferenceEquals(zoneBlockBefore, trayZoneHost.Children[0]);
            Rect shellAfterUpdate = dock.ShellBoundsDip;
            Point shellOriginAfter = dock.PointToScreen(new Point(shellAfterUpdate.Left, shellAfterUpdate.Top));
            double expectedShellLeft = screen.Bounds.Left + settings.EdgeMargin * scale;
            bool windowStillThere = dock.IsVisible && !dock.IsHidden &&
                                    Math.Abs(dock.Top - trayTopBefore) < 0.5 &&
                                    Math.Abs(shellOriginAfter.X - expectedShellLeft) <= 2.5;
            bool stableTray = tooltipUpdated && eventsAfterTooltip == 0 && eventsAfterSecond == 1 &&
                              zoneStillSame && windowStillThere;
            Add(checks, "tray.updates_stable", stableTray,
                $"tooltip={tooltipUpdated}; events={eventsAfterTooltip}/{eventsAfterSecond}; " +
                $"sameZone={zoneStillSame}; top={trayTopBefore:0.#}->{dock.Top:0.#}; " +
                $"shellLeft={shellOriginAfter.X:0.#} expected={expectedShellLeft:0.#}");
            List<TrayIconSnapshot> trayOriginal;
            lock (traySnapshots)
                trayOriginal = traySnapshots.Where(icon => icon.Icon is not null).ToList();
            dockVm.UpdateTrayIcons(trayOriginal);
            await Task.Delay(220);
            dockVm.TrayIconsChanged -= CountTrayEvent;
            dock.UpdateLayout();

            trayData.uTimeoutOrVersion = 4;
            bool versionSet = Shell_NotifyIconW(4, ref trayData);
            await Task.Delay(350);
            bool activated = selftestIconId is not null &&
                             trayHost.Activate(selftestIconId, TrayClickKind.Left);
            for (int i = 0; i < 60 && trayProbe.CallbackCount < 2; i++)
            {
                Forms.Application.DoEvents();
                await Task.Delay(25);
            }
            List<int> probeEvents = trayProbe.SnapshotEvents();
            bool callbackOk = activated && probeEvents.Contains(0x0201) && probeEvents.Contains(0x0202) &&
                              (!versionSet || probeEvents.Contains(0x0400));
            Add(checks, "tray.native.click_delivered", callbackOk,
                $"activated={activated}; versionSet={versionSet}; events=[{string.Join(",", probeEvents.Select(e => e.ToString("X")))}]");

            IntPtr shellAtDelete = NativeMethods.FindWindow("Shell_TrayWnd", null);
            bool hostWasFirstAtDelete = shellAtDelete == trayHost.HostHandle;
            bool iconDeleted = Shell_NotifyIconW(2, ref trayData);
            await WaitUntilAsync(() =>
            {
                lock (traySnapshots)
                    return !traySnapshots.Any(icon => icon.Id == selftestIconId);
            }, 2500);
            bool removedFromVm;
            for (int i = 0; i < 40; i++)
            {
                removedFromVm = dockVm.TrayIcons.Concat(dockVm.TrayOverflowIcons)
                    .All(icon => icon.Tooltip != "Nebula selftest");
                if (removedFromVm)
                    break;
                await Task.Delay(50);
            }
            removedFromVm = dockVm.TrayIcons.Concat(dockVm.TrayOverflowIcons)
                .All(icon => icon.Tooltip != "Nebula selftest");
            bool goneFromSnapshots;
            lock (traySnapshots)
                goneFromSnapshots = !traySnapshots.Any(icon => icon.Id == selftestIconId);
            Add(checks, "tray.native.removed", iconDeleted && goneFromSnapshots && removedFromVm,
                $"deleted={iconDeleted}; gone={goneFromSnapshots}; removedFromVm={removedFromVm}; " +
                $"hostFirstAtDelete={hostWasFirstAtDelete}; first=0x{shellAtDelete.ToInt64():X}");
            trayProbe.Dispose();

            // Lo screenshot conserva le icone reali dell'area di notifica
            // ricevute dall'host, prima di fermarlo per il ripristino.
            Capture(dock.Shell, Path.Combine(outputDir, "taskbar.png"));
            trayHost.Stop();
            Add(checks, "tray.host.stops", !trayHost.IsRunning && NativeTaskbarController.FindPrimaryTray() == explorerTray,
                $"running={trayHost.IsRunning}; primaryTray=0x{NativeTaskbarController.FindPrimaryTray().ToInt64():X}");

            // 6b. Light presets: the shell used to be hard-coded near-black, so
            // a preset like Porcelain showed dark text on a dark bar and its
            // white stroke disappeared. The shell, the stroke and the bevel now
            // come from the theme; this check keeps them readable.
            string previousTheme = settings.ThemeId;
            settings.ThemeId = "porcelain";
            dockVm.Theme.Reload();
            dock.ApplySettings();
            await Task.Delay(350);
            dock.UpdateLayout();
            Color lightShell = BrushAverageColor(dock.Shell.Background);
            double shellLuminance =
                (0.2126 * lightShell.R + 0.7152 * lightShell.G + 0.0722 * lightShell.B) / 255.0;
            bool lightReadable = dockVm.Theme.IsLight && shellLuminance > 0.55 &&
                                 (0.2126 * dockVm.Theme.TextColor.R +
                                  0.7152 * dockVm.Theme.TextColor.G +
                                  0.0722 * dockVm.Theme.TextColor.B) / 255.0 < 0.45;
            Add(checks, "dock.light_theme_shell", lightReadable,
                $"theme={settings.ThemeId}; shell={lightShell}; luminance={shellLuminance:0.00}; " +
                $"text={dockVm.Theme.TextColor}");
            Capture(dock.Shell, Path.Combine(outputDir, "taskbar-light.png"));
            settings.ThemeId = previousTheme;
            dockVm.Theme.Reload();
            dock.ApplySettings();
            await Task.Delay(300);

            // 6c. Short bar with the largest icons: the glyph must stay inside
            // its slot, above the indicator lane. Before the shared metrics a
            // 36 px icon overflowed a 44 px bar and touched its neighbours.
            double previousHeight = settings.DockHeight;
            double previousIcon = settings.IconSize;
            settings.DockHeight = 44;
            settings.IconSize = 36;
            dock.ApplySettings();
            await Task.Delay(300);
            dock.UpdateLayout();
            bool iconsFit = dockVm.IconSize <= dockVm.ItemSize - dockVm.IndicatorLane - 2 + 0.01 &&
                            dockVm.Items.All(item => item.IconDisplaySize <=
                                dockVm.IconSize - (item.IconStyle == "native" ? 0 : 6) + 0.01);
            Add(checks, "dock.icon_fit", iconsFit,
                $"height={settings.DockHeight}; item={dockVm.ItemSize}; icon={dockVm.IconSize}; " +
                $"lane={dockVm.IndicatorLane}; items={dockVm.Items.Count}; " +
                $"max={dockVm.Items.Select(item => item.IconDisplaySize).DefaultIfEmpty(0).Max()}");
            settings.DockHeight = previousHeight;
            settings.IconSize = previousIcon;
            dock.ApplySettings();
            await Task.Delay(300);

            // 7. Widget mutation, persistence and visual refresh.
            settings.TaskbarWidgets = new List<string> { "battery", "separator", "clock", "cpu", "network" };
            store.SaveNow();
            dockVm.RefreshTaskbarWidgets();
            await Task.Delay(350);
            string mutated = string.Join(",", dockVm.TaskbarWidgetItems.Select(w => w.Id));
            int visualMutated = widgetHost?.Items.Count ?? -1;
            using (var verifyStore = new SettingsStore())
            {
                string persisted = string.Join(",", verifyStore.Settings.TaskbarWidgets);
                Add(checks, "widgets.reorder_persisted", mutated == "battery,separator,clock,cpu,network" &&
                    persisted == mutated && visualMutated == 5,
                    $"viewModel={mutated}; reloaded={persisted}; visual={visualMutated}");
            }

            // 7b. Widget layouts: an icon-only shortcut is never treated as
            // expanded, an expandable widget really expands, and the order can
            // be changed by a drag-style move in the bar.
            settings.TaskbarWidgets = new List<string> { "clock", "search", "cpu", "separator" };
            settings.TaskbarWidgetModes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["search"] = "expanded",
                ["clock"] = "icon"
            };
            dockVm.RefreshTaskbarWidgets();
            await Task.Delay(250);

            TaskbarWidgetViewModel clockWidget = dockVm.TaskbarWidgetItems.First(w => w.Id == "clock");
            TaskbarWidgetViewModel searchWidget = dockVm.TaskbarWidgetItems.First(w => w.Id == "search");
            Add(checks, "widgets.icon_only_mode",
                !searchWidget.SupportsExpanded && searchWidget.IsIconMode && !searchWidget.IsExpandedMode,
                $"search: supportsExpanded={searchWidget.SupportsExpanded}; iconMode={searchWidget.IsIconMode}; mode={searchWidget.Mode}");

            settings.TaskbarWidgetModes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["clock"] = "expanded"
            };
            dockVm.RefreshTaskbarWidgets();
            await Task.Delay(250);
            TaskbarWidgetViewModel clockExpanded = dockVm.TaskbarWidgetItems.First(w => w.Id == "clock");
            Add(checks, "widgets.expand_mode",
                clockExpanded.SupportsExpanded && clockExpanded.IsExpandedMode && !clockExpanded.IsIconMode,
                $"clock: supportsExpanded={clockExpanded.SupportsExpanded}; expanded={clockExpanded.IsExpandedMode}; mode={clockExpanded.Mode}");

            dockVm.MoveTaskbarWidget("cpu", "clock");
            await Task.Delay(200);
            string draggedOrder = string.Join(",", dockVm.TaskbarWidgetItems.Select(w => w.Id));
            Add(checks, "widgets.drag_reorder", draggedOrder == "cpu,clock,search,separator",
                $"order={draggedOrder}");

            // 7c. Pulsanti extra della dockbar: solo azioni del catalogo, senza
            // doppioni, nell'ordine scelto e davvero resi nella zona azioni.
            settings.DockButtons = new List<string> { "lock", "bogus", "search", "lock", "taskview" };
            dockVm.RefreshDockButtons();
            await Task.Delay(300);
            string dockButtonOrder = string.Join(",", dockVm.DockButtons.Select(b => b.Id));
            int dockButtonHost = dock.DockButtonsList?.Items.Count ?? -1;
            Add(checks, "dock.custom_buttons",
                dockButtonOrder == "lock,search,taskview" && dockButtonHost == 3 &&
                dockVm.DockButtonsVisibility == Visibility.Visible,
                $"model={dockButtonOrder}; visual={dockButtonHost}; " +
                $"visibility={dockVm.DockButtonsVisibility}");

            // La superficie predefinita è Studio: gradiente satinato, bordo a
            // filo e livello di grana, non più il vecchio riempimento piatto.
            string finishInfo = dock.Shell.Background is LinearGradientBrush shellGradient
                ? $"gradient/{shellGradient.GradientStops.Count} stops"
                : dock.Shell.Background?.GetType().Name ?? "null";
            bool studioShell = settings.DockFinish == "studio" &&
                               dock.Shell.BorderThickness == new Thickness(1) &&
                               dock.FlatFill.Visibility == Visibility.Collapsed &&
                               dock.ShellChrome.Visibility == Visibility.Visible &&
                               dock.Shell.Background is LinearGradientBrush &&
                               Application.Current.Resources["C.DockGrain"] is ImageBrush;
            Add(checks, "dock.studio_surface", studioShell,
                $"finish={settings.DockFinish}; border={dock.Shell.BorderThickness}; " +
                $"flat={dock.FlatFill.Visibility}; chrome={dock.ShellChrome.Visibility}; " +
                $"shell={finishInfo}");
            Capture(dock.ActionsZone, Path.Combine(outputDir, "dock-actions.png"));

            store.SaveNow();
            using (var modeStore = new SettingsStore())
            {
                bool staleDropped = !modeStore.Settings.TaskbarWidgetModes.ContainsKey("search");
                Add(checks, "widgets.icon_only_mode_reloaded", staleDropped,
                    $"modes={string.Join(",", modeStore.Settings.TaskbarWidgetModes.Select(p => p.Key + "=" + p.Value))}");
            }

            // 8. Dockbar: persisted options, applied style resources,
            // compact/expanded geometry and click-through outside the capsule.
            settings.IslandStyle = "pill";
            settings.IslandScale = 1.1;
            settings.IslandTopMargin = 12;
            settings.ShowIsland = true;
            store.SaveNow();
            using (var islandStore = new SettingsStore())
            {
                AppSettings saved = islandStore.Settings;
                Add(checks, "island.settings_roundtrip",
                    saved.ShowIsland && saved.IslandStyle == "pill" &&
                    Math.Abs(saved.IslandScale - 1.1) < 0.001 &&
                    Math.Abs(saved.IslandTopMargin - 12) < 0.001,
                    $"show={saved.ShowIsland}; style={saved.IslandStyle}; scale={saved.IslandScale}; margin={saved.IslandTopMargin}");
            }

            using var islandActivities = new ActivityCenter(settings);
            using var islandShelf = new FileShelf(islandActivities);
            island = new IslandWindow(dockVm, islandActivities, islandShelf) { ShowActivated = false };
            island.Show();
            await WaitUntilAsync(() => island.IsLoaded, 4000);
            await Task.Delay(350);
            island.ApplySettings();
            island.UpdateLayout();

            double compactWidth = island.CapsuleWidth;
            // Sistema Materiale: compatta 256×44 (×1,1 di scala = 281,6) ed
            // espansa 448 di larghezza (×1,1 = 492,8); lo sfondo è la lastra del
            // tema (piena o a gradiente tonale).
            bool islandStyleApplied = island.AppliedStyleKey == "pill" &&
                                      island.CapsuleBackground is not null &&
                                      island.CapsuleCornerRadius > 0 &&
                                      Math.Abs(island.CompactWidth - 256 * 1.1) < 1.0 &&
                                      Math.Abs(island.ExpandedWidth - 448 * 1.1) < 1.0;
            Capture(island.Capsule, Path.Combine(outputDir, "island-compact.png"));

            island.ExpandForTest();
            await Task.Delay(250);
            island.UpdateLayout();
            Rect islandRect = island.CapsuleScreenRect;
            bool islandExpanded = island.IsExpanded &&
                                  island.CapsuleWidth > compactWidth + 10 &&
                                  island.CapsuleHeight > island.CompactHeight + 10;
            Capture(island.Capsule, Path.Combine(outputDir, "island-expanded.png"));

            bool inside = island.IsPointInteractive(new Point(
                islandRect.Left + islandRect.Width / 2,
                islandRect.Top + islandRect.Height / 2));
            bool outside = island.IsPointInteractive(new Point(
                islandRect.Right + 40, islandRect.Bottom + 40));

            Add(checks, "island.style_resources", islandStyleApplied,
                $"style={island.AppliedStyleKey}; background={island.CapsuleBackground?.GetType().Name}; " +
                $"radius={island.CapsuleCornerRadius:0.#}; compact={island.CompactWidth:0.#}x{island.CompactHeight:0.#}; " +
                $"expanded={island.ExpandedWidth:0.#}x{island.ExpandedHeight:0.#}");
            Add(checks, "island.expand", islandExpanded,
                $"compactWidth={compactWidth:0.#}; capsule={island.CapsuleWidth:0.#}x{island.CapsuleHeight:0.#}; " +
                $"expanded={island.IsExpanded}");
            Add(checks, "island.hit_test_transparent_outside", inside && !outside,
                $"inside={inside}; outside={outside}; rect={islandRect}");

            // 8b. The island docked inside a bottom bar: the capsule must sit
            // in the granted bar rectangle, stay on screen, be in front of the
            // bar and expand upward without leaving the monitor.
            island.CollapseForTest();
            await Task.Delay(250);
            settings.IslandPlacement = "taskbar";
            settings.DockOnTop = false;
            settings.ReplaceWindowsTaskbar = true;
            settings.TaskbarFullWidth = true;
            settings.ReserveTaskbarSpace = true;
            settings.ShowIsland = true;
            dock.ApplySettings();
            dock.Reposition();
            await Task.Delay(700);
            island.ApplySettings();
            await Task.Delay(400);
            island.UpdateLayout();

            // Every rectangle below is in physical pixels: the capsule, the bar
            // and the monitor all come from Win32, so no DPI conversion is
            // involved and a mixed-DPI desktop cannot skew the comparison.
            Rect screenPx = new(screen.Bounds.Left, screen.Bounds.Top,
                screen.Bounds.Width, screen.Bounds.Height);
            bool hasBarRect = dock.TryGetBarScreenRect(out Rect barRect);
            Rect compactPx = island.CapsuleScreenRect;
            bool capsuleInBar = hasBarRect &&
                                compactPx.Top >= barRect.Top - 2 &&
                                compactPx.Bottom <= barRect.Bottom + 2 &&
                                compactPx.Left >= screenPx.Left - 2 &&
                                compactPx.Right <= screenPx.Right + 2;
            int islandZ = ZOrderIndex(new WindowInteropHelper(island).Handle);
            int dockZ = ZOrderIndex(new WindowInteropHelper(dock).Handle);
            bool islandInFront = islandZ >= 0 && dockZ >= 0 && islandZ < dockZ;
            Add(checks, "island.bottom_in_bar", capsuleInBar && islandInFront && island.IsVisible,
                $"capsule={compactPx}; bar={barRect}; screen={screenPx}; z(island)={islandZ}; z(dock)={dockZ}; visible={island.IsVisible}");
            bool barMetricsShared = Math.Abs(island.CapsuleWidth - dockVm.CapsuleCompactWidth) < 1.0 &&
                                    Math.Abs(island.CapsuleHeight - dockVm.CapsuleHeight) < 1.0 &&
                                    Math.Abs(island.CapsuleCornerRadius - dockVm.CapsuleRadiusValue) < 0.51 &&
                                    Math.Abs(island.CapsuleBorderWidth - 1.0) < 0.01;
            Add(checks, "island.bar_metrics", barMetricsShared,
                $"capsule={island.CapsuleWidth:0.#}x{island.CapsuleHeight:0.#}; " +
                $"bar={dockVm.CapsuleCompactWidth:0.#}x{dockVm.CapsuleHeight:0.#}; " +
                $"radius={island.CapsuleCornerRadius:0.#}/{dockVm.CapsuleRadiusValue:0.#}; " +
                $"border={island.CapsuleBorderWidth:0.#}");

            // Con la capsula dentro la barra le zone laterali stanno in due colonne
            // uguali: anche qui, su barre strette, nessuna zona esce o si accavalla.
            foreach (double narrow in new[] { 1024.0, 820.0, 620.0 })
            {
                (bool narrowPass, string narrowDetail) = dock.CheckZoneFitAtWidth(narrow);
                Add(checks, $"dock.island_narrow_{narrow:0}", narrowPass, narrowDetail);
            }
            await Task.Delay(250);
            Capture(island.Capsule, Path.Combine(outputDir, "island-bottom-compact.png"));

            island.ExpandForTest();
            await Task.Delay(320);
            island.UpdateLayout();
            Rect expandedPx = island.CapsuleScreenRect;
            bool grew = expandedPx.Height > compactPx.Height + 10;
            bool anchored = Math.Abs(expandedPx.Bottom - compactPx.Bottom) < 3;
            bool expandedOnScreen = expandedPx.Top >= screenPx.Top - 2 &&
                                    expandedPx.Bottom <= screenPx.Bottom + 2;
            Add(checks, "island.bottom_expanded", grew && anchored && expandedOnScreen,
                $"compact={compactPx}; expanded={expandedPx}; screen={screenPx}");
            Capture(island.Capsule, Path.Combine(outputDir, "island-bottom-expanded.png"));
            island.CollapseForTest();
            await Task.Delay(250);

            // 8b-bis. Con la capsula dentro la barra l'ordine delle zone resta
            // libero: widgets e azioni chiesti prima delle app devono stare a
            // sinistra dello slot della capsula, non essere spinti a destra.
            string previousOrder = settings.DockZoneOrder;
            settings.DockZoneOrder = "system,actions,apps";
            dock.ApplySettings();
            dock.Reposition();
            await Task.Delay(700);
            island.ApplySettings();
            await Task.Delay(300);
            dock.UpdateLayout();

            var systemZone = dock.FindName("SystemZone") as FrameworkElement;
            var actionsZone = dock.FindName("ActionsZone") as FrameworkElement;
            bool slotFound = dock.TryGetIslandSlotCenter(out double slotCenterX);
            double systemRight = systemZone is null
                ? double.MaxValue
                : systemZone.PointToScreen(new Point(systemZone.ActualWidth, 0)).X;
            double actionsRight = actionsZone is null
                ? double.MaxValue
                : actionsZone.PointToScreen(new Point(actionsZone.ActualWidth, 0)).X;
            bool widgetsLeft = slotFound &&
                               systemZone is { IsVisible: true, ActualWidth: > 0 } &&
                               systemRight <= slotCenterX;
            bool actionsLeft = slotFound &&
                               (actionsZone is not { IsVisible: true } || actionsRight <= slotCenterX);
            Add(checks, "island.left_zones", widgetsLeft && actionsLeft,
                $"slot={slotCenterX:0}; systemRight={systemRight:0}; actionsRight={actionsRight:0}; " +
                $"systemVisible={systemZone?.IsVisible}; actionsVisible={actionsZone?.IsVisible}");

            settings.DockZoneOrder = previousOrder;
            dock.ApplySettings();
            dock.Reposition();
            await Task.Delay(300);

            settings.IslandPlacement = "floating";
            island.ApplySettings();

            // 8c. Hover preview: a group with two windows gets two cards, each
            // with its own title and captured picture.
            using (var alpha = new Forms.Form
                   {
                       Text = "Nebula preview Alpha",
                       Size = new System.Drawing.Size(520, 340),
                       StartPosition = Forms.FormStartPosition.Manual,
                       Location = new System.Drawing.Point(screen.Bounds.Left + 80, screen.Bounds.Top + 80),
                       ShowInTaskbar = false
                   })
            using (var beta = new Forms.Form
                   {
                       Text = "Nebula preview Beta",
                       Size = new System.Drawing.Size(480, 300),
                       StartPosition = Forms.FormStartPosition.Manual,
                       Location = new System.Drawing.Point(screen.Bounds.Left + 640, screen.Bounds.Top + 160),
                       ShowInTaskbar = false
                   })
            {
                alpha.Show();
                beta.Show();
                Forms.Application.DoEvents();
                await Task.Delay(400);

                var previewCards = new List<WindowPreviewItem>
                {
                    new()
                    {
                        Handle = alpha.Handle,
                        Title = alpha.Text,
                        Thumbnail = WindowThumbnail.Capture(alpha.Handle, 170, 102)
                    },
                    new()
                    {
                        Handle = beta.Handle,
                        Title = beta.Text,
                        Thumbnail = WindowThumbnail.Capture(beta.Handle, 170, 102)
                    }
                };

                var preview = new WindowPreviewWindow(previewCards, _ => { }, () => false)
                {
                    ShowActivated = false
                };
                preview.Show();
                await WaitUntilAsync(() => preview.IsLoaded, 3000);
                await Task.Delay(300);
                preview.UpdateLayout();
                // The preview panel is placed from the work area in DIPs, which
                // is what the panel itself expects.
                Rect screenDip = ScreenGeometry.BoundsDip(screen);
                preview.Place(new Rect(400, screenDip.Bottom - 120, 44, 44), screenDip, above: true);

                bool twoCards = preview.ItemCount == 2 &&
                                preview.ActualWidth > 100 &&
                                preview.ActualHeight > 80 &&
                                preview.Top < screenDip.Bottom - 120;
                Add(checks, "preview.multi_window", twoCards && previewCards.Any(card => card.Thumbnail is not null),
                    $"cards={preview.ItemCount}; size={preview.ActualWidth:0.#}x{preview.ActualHeight:0.#}; " +
                    $"thumbs={previewCards.Count(card => card.Thumbnail is not null)}; top={preview.Top:0.#}");
                Capture(preview.CardElement, Path.Combine(outputDir, "preview-two-windows.png"));
                preview.Close();
            }

            island.Close();
            island = null;

            // 8c. La tab bar prende il posto della barra del titolo di Windows:
            // due finestre classiche esterne vengono raggruppate davvero e la
            // barra deve coprire esattamente la fascia del titolo, senza
            // coprire il contenuto e senza lasciare scoperto il bordo vecchio.
            string probeScript = Path.Combine(dataDir, "tab-probe.ps1");
            File.WriteAllText(probeScript,
                "param([string]$Title)\r\n" +
                "Add-Type -AssemblyName System.Windows.Forms\r\n" +
                "$f = New-Object System.Windows.Forms.Form\r\n" +
                "$f.Text = $Title\r\n" +
                "$f.Width = 780\r\n" +
                "$f.Height = 520\r\n" +
                "$f.StartPosition = 'Manual'\r\n" +
                "$f.Left = 260\r\n" +
                "$f.Top = 200\r\n" +
                "[void]$f.ShowDialog()\r\n");

            var probeProcesses = new List<System.Diagnostics.Process>();
            var probeService = new TabGroupService(settings);
            TabBarWindow? probeBar = null;
            bool previousEnableTabs = settings.EnableTabs;
            try
            {
                settings.EnableTabs = true;
                for (int i = 0; i < 2; i++)
                {
                    probeProcesses.Add(System.Diagnostics.Process.Start(
                        new System.Diagnostics.ProcessStartInfo
                        {
                            FileName = "powershell.exe",
                            Arguments = "-NoProfile -ExecutionPolicy Bypass -File \"" + probeScript +
                                        "\" -Title \"Nebula tab probe " + (char)('A' + i) + "\"",
                            UseShellExecute = false,
                            CreateNoWindow = true
                        })!);
                }

                IntPtr probeA = IntPtr.Zero;
                IntPtr probeB = IntPtr.Zero;
                await WaitUntilAsync(() =>
                {
                    probeA = NativeMethods.FindWindow(null, "Nebula tab probe A");
                    probeB = NativeMethods.FindWindow(null, "Nebula tab probe B");
                    return probeA != IntPtr.Zero && probeB != IntPtr.Zero;
                }, 12000);

                string tabDetail = $"A={probeA}; B={probeB}";
                bool tabCovered = false;
                // La finestra esiste prima che WinForms abbia finito di mostrarla:
                // il raggruppamento la scarterebbe come non visibile.
                if (probeA != IntPtr.Zero && probeB != IntPtr.Zero)
                    await Task.Delay(600);

                string? tabError = null;
                if (probeA != IntPtr.Zero && probeB != IntPtr.Zero &&
                    probeService.CreateGroup(new[] { probeA, probeB }, out tabError))
                {
                    TabGroup group = probeService.Groups[0];
                    probeBar = new TabBarWindow(group, probeService, settings, theme)
                    {
                        ShowActivated = false
                    };
                    probeBar.Show();
                    await Task.Delay(900);
                    probeBar.UpdateLayout();

                    // Ogni scheda è ritagliata sulla propria pillola: accento e
                    // sottolineatura non possono sbordare dagli angoli.
                    var tabRoots = FindVisualChildren<Border>(probeBar.TabItems)
                        .Where(border => border.Name == "TabRoot")
                        .ToList();
                    bool chipClip = tabRoots.Count == 2 && tabRoots.All(root =>
                        root.Clip is RectangleGeometry geometry &&
                        Math.Abs(geometry.Rect.Width - root.ActualWidth) <= 1 &&
                        Math.Abs(geometry.Rect.Height - root.ActualHeight) <= 1 &&
                        Math.Abs(geometry.RadiusX - root.CornerRadius.TopLeft) <= 0.1 &&
                        geometry.RadiusX > 0);
                    Add(checks, "tabs.chip_clip", chipClip,
                        tabRoots.Count == 0
                            ? "nessuna scheda trovata"
                            : string.Join(", ", tabRoots.Select(root =>
                                $"{root.ActualWidth:0.#}x{root.ActualHeight:0.#}/" +
                                $"{(root.Clip is RectangleGeometry g ? $"r={g.RadiusX:0.#}" : "no-clip")}")));

                    IntPtr active = group.ActiveMember?.Handle ?? IntPtr.Zero;
                    IntPtr barHandle = new WindowInteropHelper(probeBar).Handle;
                    NativeMethods.GetWindowRect(barHandle, out NativeMethods.RECT probeBarRect);
                    NativeMethods.GetWindowRect(active, out NativeMethods.RECT probeWindowRect);
                    NativeMethods.GetClientRect(active, out _);
                    var clientOrigin = new NativeMethods.POINT();
                    NativeMethods.ClientToScreen(active, ref clientOrigin);

                    NativeMethods.DwmGetWindowAttributeRect(
                        active, NativeMethods.DWMWA_EXTENDED_FRAME_BOUNDS,
                        out NativeMethods.RECT probeVisible, Marshal.SizeOf<NativeMethods.RECT>());

                    int band = clientOrigin.Y - probeVisible.Top;
                    tabCovered = band >= 26 &&
                                 Math.Abs(probeBarRect.Left - probeVisible.Left) <= 2 &&
                                 Math.Abs(probeBarRect.Top - probeVisible.Top) <= 2 &&
                                 Math.Abs((probeBarRect.Right - probeBarRect.Left) - (probeVisible.Right - probeVisible.Left)) <= 2 &&
                                 Math.Abs((probeBarRect.Bottom - probeBarRect.Top) - band) <= 2;
                    tabDetail = $"bar={probeBarRect.Left},{probeBarRect.Top},{probeBarRect.Right},{probeBarRect.Bottom}; " +
                                $"visible={probeVisible.Left},{probeVisible.Top},{probeVisible.Right},{probeVisible.Bottom}; " +
                                $"window={probeWindowRect.Left},{probeWindowRect.Top},{probeWindowRect.Right},{probeWindowRect.Bottom}; " +
                                $"clientTop={clientOrigin.Y} band={band}";
                }
                else
                {
                    tabDetail += tabError is null
                        ? "; gruppo non creato"
                        : "; " + tabError;
                }

                Add(checks, "tabs.custom_title_bar", tabCovered, tabDetail);

                if (probeBar is not null && probeBar.IsVisible)
                {
                    // Un menu aperto sopra la tab bar deve restare sopra di lei,
                    // anche se la tab bar è topmost.
                    var zMenu = new ContextMenu
                    {
                        PlacementTarget = probeBar.Bar,
                        Placement = PlacementMode.Bottom
                    };
                    zMenu.Items.Add(new MenuItem { Header = "Prova z-order" });
                    zMenu.IsOpen = true;
                    await Task.Delay(400);
                    zMenu.UpdateLayout();
                    IntPtr barProbeHandle = new WindowInteropHelper(probeBar).Handle;
                    IntPtr menuHandle = PresentationSource.FromVisual(zMenu) is HwndSource menuSource
                        ? menuSource.Handle
                        : IntPtr.Zero;
                    int menuZ = ZOrderIndex(menuHandle);
                    int probeBarZ = ZOrderIndex(barProbeHandle);
                    Add(checks, "zorder.context_menu_above_tabbar",
                        menuHandle != IntPtr.Zero && menuZ >= 0 && probeBarZ >= 0 && menuZ < probeBarZ,
                        $"menuZ={menuZ}; barZ={probeBarZ}; menuHwnd=0x{menuHandle.ToInt64():X}");
                    zMenu.IsOpen = false;
                }

                if (probeBar is not null)
                    Capture(probeBar.Bar, Path.Combine(outputDir, "tabbar-window-top.png"));
            }
            finally
            {
                try { probeBar?.Close(); } catch { }
                try { probeService.CloseAll(); } catch { }
                probeService.Dispose();
                settings.EnableTabs = previousEnableTabs;
                foreach (System.Diagnostics.Process process in probeProcesses)
                {
                    try
                    {
                        if (!process.HasExited)
                            process.Kill();
                    }
                    catch { }
                    process.Dispose();
                }
            }

            // 9. Studio layout at common sizes, plus screenshots of every page.
            var tabs = new TabGroupService(settings);
            var icons = new SystemIconService();
            var updates = new UpdateCoordinator(settings);
            var studioVm = new SettingsViewModel(settings, dockVm, theme, monitor, tabs, icons, updates);
            studio = new SettingsWindow(studioVm, store) { ShowActivated = false };
            studio.Show();
            await WaitUntilAsync(() => studio.IsLoaded, 4000);
            await Task.Delay(500);

            // 9-bis. Lo Studio di Nebula è un'app aperta nella barra: il tracker
            // lo vede solo dopo la registrazione esplicita dell'handle, e la
            // dock crea una voce in esecuzione con indicatore.
            IntPtr studioHandle = new System.Windows.Interop.WindowInteropHelper(studio).Handle;
            bool studioUntracked = !tracker.Groups.Any(g =>
                g.Windows.Any(w => w.Handle == studioHandle));
            tracker.SetOwnStudioWindow(studioHandle);
            tracker.Refresh();
            bool studioTracked = tracker.Groups.Any(g =>
                g.Windows.Any(w => w.Handle == studioHandle));
            dockVm.RefreshItems();
            bool studioDockItem = dockVm.Items.Any(i =>
                i.IsRunning && i.Group is not null &&
                i.Group.Windows.Any(w => w.Handle == studioHandle));
            tracker.SetOwnStudioWindow(IntPtr.Zero);
            tracker.Refresh();
            dockVm.RefreshItems();
            Add(checks, "dock.studio_open_item",
                studioUntracked && studioTracked && studioDockItem,
                $"untracked={studioUntracked}; tracked={studioTracked}; dockItem={studioDockItem}");

            // 9a. Le pagine dell'app non usano più la barra del titolo di
            // Windows: cornice disegnata da Nebula, con trascinamento, aggancio,
            // ridimensionamento e pulsanti della finestra ancora disponibili.
            bool studioChrome = studio.WindowStyle == WindowStyle.None &&
                                !studio.AllowsTransparency &&
                                System.Windows.Shell.WindowChrome.GetWindowChrome(studio) is not null &&
                                studio.FindName("StudioCaption") is CaptionButtons &&
                                studio.ResizeMode == ResizeMode.CanResize;
            Add(checks, "studio.custom_chrome", studioChrome,
                $"style={studio.WindowStyle}; transparent={studio.AllowsTransparency}; " +
                $"resize={studio.ResizeMode}; taskbar={studio.ShowInTaskbar}; " +
                $"caption={studio.FindName("StudioCaption")?.GetType().Name ?? "no"}");

            // 9b. Anche le altre pagine che si aprono dall'app usano la cornice
            // disegnata da Nebula: crearle qui verifica che il nuovo chrome non
            // rompa il caricamento di nessuna di esse.
            var pages = new List<(string Name, Window Window)>();
            try
            {
                if (App.Instance is { } appInstance)
                {
                    pages.Add(("launcher", new LauncherWindow(
                        appInstance.Catalog ?? new AppCatalog(), null, settings)));
                    pages.Add(("widgets", new WidgetsWindow(dockVm)));

                    // Start reads the app catalog owner, which the self-test
                    // host creates later; check it only when the app is fully
                    // started.
                    if (appInstance.Catalog is not null)
                        pages.Add(("start", new StartPanelWindow()));
                }

                bool chromePages = pages.Count >= 2 && pages.All(page =>
                    page.Window.WindowStyle == WindowStyle.None &&
                    !page.Window.AllowsTransparency &&
                    System.Windows.Shell.WindowChrome.GetWindowChrome(page.Window) is not null);
                Add(checks, "pages.custom_chrome", chromePages,
                    pages.Count == 0
                        ? "App.Instance non disponibile"
                        : string.Join(", ", pages.Select(page =>
                            $"{page.Name}={page.Window.WindowStyle}/transparent={page.Window.AllowsTransparency}")));
            }
            finally
            {
                foreach ((string _, Window page) in pages)
                {
                    try { page.Close(); } catch { }
                }
            }

            // 9c. Il pannello Start è riusato: la seconda apertura non
            // ricostruisce la finestra, azzera la ricerca e mette subito il
            // fuoco nel campo, così il testo digitato non va perso.
            if (App.Instance is not null)
            {
                var startProbe = new StartPanelWindow();
                try
                {
                    startProbe.PrepareForOpen();
                    startProbe.Show();
                    startProbe.BringToFront();
                    startProbe.BeginIntro();
                    startProbe.FocusSearch();
                    await Task.Delay(520);
                    bool startFocused = startProbe.SearchBox.IsKeyboardFocusWithin ||
                                        Keyboard.FocusedElement == startProbe.SearchBox;
                    await WaitUntilAsync(() => startProbe.Panel.Opacity >= 0.99, 2000);
                    bool startIntroDone = startProbe.Panel.Opacity >= 0.99;

                    startProbe.SearchBox.Text = "prova";
                    startProbe.Dismiss();
                    bool startHidden = !startProbe.IsVisible && startProbe.IsLoaded;

                    startProbe.PrepareForOpen();
                    bool startCleared = startProbe.SearchBox.Text.Length == 0;
                    startProbe.Show();
                    await Task.Delay(140);
                    bool startReopened = startProbe.IsVisible && startProbe.IsLoaded;

                    Add(checks, "start.instant_search",
                        startFocused && startHidden && startCleared && startReopened,
                        $"focused={startFocused}; hiddenReusable={startHidden}; " +
                        $"cleared={startCleared}; reopened={startReopened}");
                    Add(checks, "start.topmost", startProbe.Topmost && startIntroDone,
                        $"topmost={startProbe.Topmost}; opacity={startProbe.Panel.Opacity:0.00}");
                }
                finally
                {
                    try { startProbe.Close(); } catch { }
                }
            }

            // 9c-ter. Pannelli Widget/Controlli/Rete: catture per il controllo
            // visivo, schede di pari larghezza, contenuti dentro le card e
            // apertura del pannello Rete senza attese percepibili.
            try
            {
                var widgetsProbe = new WidgetsWindow(dockVm) { ShowActivated = false };
                widgetsProbe.Show();
                await WaitUntilAsync(() => widgetsProbe.IsLoaded, 4000);
                await Task.Delay(350);

                bool tabsEqual = true;
                bool controlsInside = true;
                bool networkInside = true;
                var outsideItems = new List<string>();
                string tabInfo = "";
                long networkOpenMs = 0;
                long networkLoadMs = 0;
                bool networkLoaded = false;

                foreach ((WidgetsPanel panel, string name) in new[]
                         {
                             (WidgetsPanel.Widget, "widget"),
                             (WidgetsPanel.Controls, "controls"),
                             (WidgetsPanel.Network, "network")
                         })
                {
                    var openWatch = System.Diagnostics.Stopwatch.StartNew();
                    widgetsProbe.ShowPanel(panel);
                    openWatch.Stop();
                    if (panel == WidgetsPanel.Network)
                    {
                        networkOpenMs = openWatch.ElapsedMilliseconds;
                        var loadWatch = System.Diagnostics.Stopwatch.StartNew();
                        await WaitUntilAsync(() => !widgetsProbe.IsNetworkLoadingForTest, 9000);
                        loadWatch.Stop();
                        networkLoaded = !widgetsProbe.IsNetworkLoadingForTest;
                        networkLoadMs = loadWatch.ElapsedMilliseconds;
                        await Task.Delay(400);
                    }
                    else
                    {
                        await Task.Delay(450);
                    }

                    widgetsProbe.UpdateLayout();
                    if (widgetsProbe.FindName("Card") is FrameworkElement cardProbe)
                        Capture(cardProbe, Path.Combine(outputDir, $"widgets-{name}.png"));

                    // Schede a segmenti: tutte quelle visibili devono avere la
                    // stessa larghezza (UniformGrid), altrimenti il bordo del
                    // selettore "salta" cambiando pagina.
                    var visibleTabs = new List<FrameworkElement>();
                    foreach (string tabName in new[] { "WidgetTab", "ControlsTab", "NetworkTab" })
                    {
                        if (widgetsProbe.FindName(tabName) is FrameworkElement tab && tab.IsVisible)
                            visibleTabs.Add(tab);
                    }
                    if (visibleTabs.Count > 0)
                    {
                        double firstWidth = visibleTabs[0].ActualWidth;
                        bool equal = firstWidth > 60 &&
                                     visibleTabs.All(tab => Math.Abs(tab.ActualWidth - firstWidth) < 1.5);
                        tabsEqual &= equal;
                        tabInfo += $"{name}:{string.Join("/", visibleTabs.Select(tab => tab.ActualWidth.ToString("0.#")))}; ";
                    }

                    if (panel == WidgetsPanel.Controls &&
                        widgetsProbe.FindName("ControlsPage") is FrameworkElement controlsPage)
                    {
                        foreach (string elementName in new[]
                                 {
                                     "MuteButton", "VolumeSlider", "VolumeValue",
                                     "BrightnessSlider", "BrightnessValue", "ControlStatus"
                                 })
                        {
                            if (widgetsProbe.FindName(elementName) is FrameworkElement element &&
                                element.IsVisible && !BoundsInside(element, controlsPage, 1.5))
                            {
                                controlsInside = false;
                                outsideItems.Add("controls." + elementName);
                            }
                        }

                        if (widgetsProbe.FindName("VolumeSlider") is FrameworkElement volumeSlider &&
                            volumeSlider.IsVisible && volumeSlider.ActualWidth < 150)
                        {
                            controlsInside = false;
                            outsideItems.Add("volumeSlider.tooNarrow");
                        }
                    }

                    if (panel == WidgetsPanel.Network &&
                        widgetsProbe.FindName("NetworkPage") is FrameworkElement networkPage)
                    {
                        foreach (string elementName in new[]
                                 {
                                     "WifiSwitch", "WifiStateText", "WifiPasswordPanel", "WifiListScroller",
                                     "WifiEmptyText", "WifiRefreshButton", "BluetoothSwitch", "BluetoothStateText",
                                     "BluetoothListScroller", "BluetoothEmptyText", "BluetoothRefreshButton",
                                     "WirelessStatus"
                                 })
                        {
                            if (widgetsProbe.FindName(elementName) is FrameworkElement element &&
                                element.IsVisible && !BoundsInside(element, networkPage, 1.5))
                            {
                                networkInside = false;
                                outsideItems.Add("network." + elementName);
                            }
                        }
                    }
                }

                // Rete con dati simulati: su questa macchina può non esserci
                // un adattatore Wi-Fi, quindi le righe delle reti e dei
                // dispositivi si verificano iniettando elementi finti e
                // catturando il pannello (solo nel selftest).
                bool networkRowsOk = false;
                bool passwordPromptOk = false;
                if (widgetsProbe.FindName("WifiPasswordPanel") is FrameworkElement passwordPanel &&
                    widgetsProbe.FindName("NetworkPage") is FrameworkElement networkPage2 &&
                    widgetsProbe.FindName("Card") is FrameworkElement cardNetworkProbe)
                {
                    const BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
                    var fakeWifi = new List<WifiNetworkItem>
                    {
                        new("Casa Mia", 82, "82% · Connessa", "Connesso", true, true, true, "WPA2-Personal", "CCMP"),
                        new("Ufficio", 64, "64% · Salvata", "Connetti", false, true, true, "WPA2-Enterprise", "CCMP"),
                        new("Ospiti", 55, "55% · Aperta", "Connetti", false, false, false, "Aperta", "Nessuna"),
                        new("Vicinato_5G", 28, "28% · Protetta", "Connetti", false, false, true, "WPA2-Personal", "CCMP")
                    };
                    var fakeBluetooth = new List<BluetoothDeviceItem>
                    {
                        new("Cuffie Bluetooth", "Connesso", true),
                        new("Mouse Wireless", "Associato", false)
                    };
                    if (typeof(WidgetsWindow).GetField("_wifiNetworks", privateInstance)?.GetValue(widgetsProbe)
                            is ObservableCollection<WifiNetworkItem> wifiItems &&
                        typeof(WidgetsWindow).GetField("_bluetoothDevices", privateInstance)?.GetValue(widgetsProbe)
                            is ObservableCollection<BluetoothDeviceItem> bluetoothItems)
                    {
                        wifiItems.Clear();
                        foreach (WifiNetworkItem item in fakeWifi)
                            wifiItems.Add(item);
                        bluetoothItems.Clear();
                        foreach (BluetoothDeviceItem item in fakeBluetooth)
                            bluetoothItems.Add(item);

                        void SetField(string name, object value) =>
                            typeof(WidgetsWindow).GetField(name, privateInstance)?.SetValue(widgetsProbe, value);
                        SetField("_wifiKnown", true);
                        SetField("_wifiSupported", true);
                        SetField("_wifiOn", true);
                        SetField("_wifiBusy", true);
                        SetField("_bluetoothKnown", true);
                        SetField("_bluetoothSupported", true);
                        SetField("_bluetoothOn", true);
                        SetField("_bluetoothBusy", true);
                        typeof(WidgetsWindow).GetMethod("UpdateWifiVisuals", privateInstance)?.Invoke(widgetsProbe, null);
                        typeof(WidgetsWindow).GetMethod("UpdateBluetoothVisuals", privateInstance)?.Invoke(widgetsProbe, null);
                        await Task.Delay(200);
                        widgetsProbe.UpdateLayout();
                        Capture(cardNetworkProbe, Path.Combine(outputDir, "widgets-network-list.png"));

                        string wifiHeader = (widgetsProbe.FindName("WifiStateText") as TextBlock)?.Text ?? "";
                        string bluetoothHeader = (widgetsProbe.FindName("BluetoothStateText") as TextBlock)?.Text ?? "";
                        bool rowsInside = widgetsProbe.FindName("WifiListScroller") is FrameworkElement wifiScroller &&
                                          wifiScroller.IsVisible &&
                                          BoundsInside(wifiScroller, networkPage2, 1.5) &&
                                          wifiScroller.ActualHeight > 120 &&
                                          widgetsProbe.FindName("BluetoothListScroller") is FrameworkElement bluetoothScroller &&
                                          bluetoothScroller.IsVisible &&
                                          BoundsInside(bluetoothScroller, networkPage2, 1.5);
                        networkRowsOk = rowsInside &&
                                        wifiHeader.Contains("Casa Mia") &&
                                        wifiHeader.Contains("82%") &&
                                        bluetoothHeader.Contains("connesso") &&
                                        !((FrameworkElement)widgetsProbe.FindName("WifiEmptyText")).IsVisible &&
                                        !((FrameworkElement)widgetsProbe.FindName("BluetoothEmptyText")).IsVisible;
                        Add(checks, "widgets.network_rows", networkRowsOk,
                            $"wifi='{wifiHeader}'; bluetooth='{bluetoothHeader}'; dentro={rowsInside}");

                        // Prompt password inline: si apre, resta dentro la card,
                        // si vede nella cattura e si chiude senza toccare la rete.
                        var promptMethod = typeof(WidgetsWindow).GetMethod("ShowWifiPasswordPrompt",
                            privateInstance);
                        promptMethod?.Invoke(widgetsProbe, new object[] { fakeWifi[3] });
                        await Task.Delay(200);
                        widgetsProbe.UpdateLayout();
                        Capture(cardNetworkProbe, Path.Combine(outputDir, "widgets-network-password.png"));
                        bool shown = passwordPanel.IsVisible &&
                                     BoundsInside((FrameworkElement)passwordPanel, networkPage2, 1.5) &&
                                     widgetsProbe.FindName("WifiPasswordBox") is PasswordBox box && box.IsVisible;
                        var hideMethod = typeof(WidgetsWindow).GetMethod("HideWifiPasswordPrompt",
                            privateInstance);
                        hideMethod?.Invoke(widgetsProbe, null);
                        await Task.Delay(80);
                        passwordPromptOk = shown && !passwordPanel.IsVisible;

                        wifiItems.Clear();
                        bluetoothItems.Clear();
                        SetField("_wifiBusy", false);
                        SetField("_bluetoothBusy", false);
                    }
                }

                widgetsProbe.Close();

                Add(checks, "widgets.tabs_equal", tabsEqual, tabInfo.Trim());
                Add(checks, "widgets.controls_layout", controlsInside,
                    outsideItems.Count == 0 ? "tutti i controlli dentro la pagina" : string.Join(", ", outsideItems));
                Add(checks, "widgets.network_layout", networkInside,
                    outsideItems.Count == 0 ? "tutti gli elementi dentro la pagina" : string.Join(", ", outsideItems));
                Add(checks, "widgets.password_prompt", passwordPromptOk,
                    $"aperto={passwordPromptOk}");
                Add(checks, "widgets.network_loading_fast", networkLoaded && networkOpenMs < 400 && networkLoadMs < 8000,
                    $"showPanel={networkOpenMs}ms; caricamento={networkLoadMs}ms; completato={networkLoaded}");
            }
            catch (Exception ex)
            {
                Log.Write("widgets probe failed: " + ex.Message);
            }

            // 9c-quater. Rete: parsing dell'output netsh (italiano e inglese) e
            // profilo WLAN generato per il collegamento inline.
            string sampleNetsh = string.Join("\n", new[]
            {
                "Interfaccia wireless: Wi-Fi",
                "",
                "SSID 1 : Casa Mia",
                "    Descrizione rete : Casa Mia",
                "    Tipo di autenticazione : WPA2-Personal",
                "    Crittografia : CCMP",
                "    Stato : Connesso",
                "    BSSID 1 : 00:11:22:33:44:55",
                "         Segnale : 82%",
                "         Tipo di radio : 802.11ac",
                "         Canale : 36",
                "",
                "SSID 2 : Ospiti",
                "    Autenticazione : Aperta",
                "    Crittografia : Nessuna",
                "    Segnale : 55%",
                "",
                "SSID 3 : Ufficio",
                "    Autenticazione : WPA2-Enterprise",
                "    Crittografia : CCMP",
                "    Segnale : 40%",
            });
            var savedNetworks = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Ufficio", "Vecchia Rete" };
            List<WifiNetworkItem> parsedNetworks = WirelessPanelService.ParseNetworks(sampleNetsh, savedNetworks, "Casa Mia");
            bool wifiParseOk = parsedNetworks.Count == 3 &&
                           parsedNetworks[0].Name == "Casa Mia" && parsedNetworks[0].IsConnected &&
                           !parsedNetworks[0].IsSaved && parsedNetworks[0].IsSecure &&
                           parsedNetworks[0].Signal == 82 && parsedNetworks[0].Detail.Contains("Connessa") &&
                           parsedNetworks[0].ActionLabel == "Connesso" &&
                           parsedNetworks[1].Name == "Ospiti" && !parsedNetworks[1].IsSecure &&
                           !parsedNetworks[1].IsSaved && parsedNetworks[1].Signal == 55 &&
                           parsedNetworks[1].Detail.Contains("Aperta") &&
                           parsedNetworks[2].Name == "Ufficio" && parsedNetworks[2].IsSaved &&
                           parsedNetworks[2].IsSecure && parsedNetworks[2].Detail.Contains("Salvata") &&
                           parsedNetworks[2].Auth.Contains("Enterprise") &&
                           parsedNetworks.All(n => n.ActionLabel == (n.IsConnected ? "Connesso" : "Connetti"));
            Add(checks, "wireless.parse_netsh", wifiParseOk,
                string.Join(" | ", parsedNetworks.Select(n =>
                    $"{n.Name}: {n.Detail}, {n.ActionLabel}, secure={n.IsSecure}, saved={n.IsSaved}, auth='{n.Auth}'")));

            string openXml = WirelessPanelService.BuildWifiProfile("Bar & <Caffè>", null);
            string wpaXml = WirelessPanelService.BuildWifiProfile("Casa", "p<&>ss\"word1");
            string wepXml = WirelessPanelService.BuildWifiProfile("Vecchia", "12345", wep: true);
            bool profileOk =
                openXml.Contains("<authentication>open</authentication>") &&
                openXml.Contains("<encryption>none</encryption>") && !openXml.Contains("<sharedKey>") &&
                openXml.Contains("Bar &amp; &lt;Caffè&gt;") &&
                wpaXml.Contains("<authentication>WPA2PSK</authentication>") &&
                wpaXml.Contains("<encryption>AES</encryption>") &&
                wpaXml.Contains("<keyType>passPhrase</keyType>") &&
                wpaXml.Contains("<keyMaterial>p&lt;&amp;&gt;ss&quot;word1</keyMaterial>") &&
                wepXml.Contains("<encryption>WEP</encryption>") &&
                wepXml.Contains("<keyType>networkKey</keyType>") &&
                wepXml.Contains("<keyMaterial>12345</keyMaterial>");
            Add(checks, "wireless.profile_xml", profileOk,
                $"open={openXml.Contains("<encryption>none</encryption>")}; wpa={wpaXml.Contains("WPA2PSK")}; wep={wepXml.Contains("WEP")}");

            // 9c-bis. I campi AI dello Studio mostrano i valori salvati (e non
            // solo l'interruttore): un TextBox troppo basso con il padding
            // grande del tema poteva tagliare il testo.
            string endpointText = (studio.FindName("AiEndpointBox") as TextBox)?.Text ?? "<assente>";
            string modelText = (studio.FindName("AiModelBox") as TextBox)?.Text ?? "<assente>";
            bool aiFieldsBound = endpointText == studioVm.Settings.SmartAiEndpoint &&
                                 modelText == studioVm.Settings.SmartAiModel &&
                                 endpointText.Length > 0 && modelText.Length > 0;
            Add(checks, "studio.ai_fields", aiFieldsBound,
                $"endpoint='{endpointText}'; model='{modelText}'; " +
                $"settings='{studioVm.Settings.SmartAiEndpoint}'/'{studioVm.Settings.SmartAiModel}'");

            // 9d. Barra intelligente: il parser locale riconosce calcoli e
            // comandi italiani, il client AI compone la richiesta giusta e la
            // card compare nella barra in basso con il risultato.
            bool mathOk = SmartSearchService.TryEvaluate("12*(3+4)-5", out double mathValue, out string mathText) &&
                          Math.Abs(mathValue - 79) < 0.001;
            bool percentOk = SmartSearchService.TryEvaluate("15% di 240", out double percentValue, out string percentText) &&
                             Math.Abs(percentValue - 36) < 0.001;
            SmartCommand? dockTop = SmartSearchService.Suggest("metti la dock in alto")?.Command;
            SmartCommand? themeCmd = SmartSearchService.Suggest("tema aurora")?.Command;
            SmartCommand? bluetooth = SmartSearchService.Suggest("impostazioni bluetooth")?.Command;
            SmartCommand? volumeCmd = SmartSearchService.Suggest("volume al 35")?.Command;
            bool parseOk = dockTop?.Id == "dock.top" &&
                           themeCmd?.Id == "theme.set" && themeCmd.Argument == "aurora" &&
                           bluetooth?.Id == "windows.settings" && bluetooth.Argument == "ms-settings:bluetooth" &&
                           volumeCmd?.Id == "volume.set" && volumeCmd.Argument == "35";
            Add(checks, "smart.local_engine", mathOk && percentOk && parseOk,
                $"math={mathText}; percent={percentText}; dock={dockTop?.Id}; " +
                $"theme={themeCmd?.Id}/{themeCmd?.Argument}; windows={bluetooth?.Id}/{bluetooth?.Argument}; " +
                $"volume={volumeCmd?.Id}/{volumeCmd?.Argument}");

            var stubSettings = new AppSettings
            {
                SmartAiEndpoint = "http://127.0.0.1:9/v1",
                SmartAiModel = "mock-model",
                SmartAiKey = "test-key"
            };
            var stub = new StubAiHandler();
            AiReply aiReply = await SmartSearchService.AskAiAsync(
                stubSettings, "Quanto fa 2+2?", CancellationToken.None, stub);
            bool aiOk = aiReply.Error is null && aiReply.Text == "Quarantadue" &&
                        stub.Authorization == "Bearer test-key" &&
                        stub.Body?.Contains("\"model\":\"mock-model\"") == true &&
                        stub.Target?.AbsolutePath.EndsWith("/chat/completions") == true;
            Add(checks, "smart.ai_client", aiOk,
                $"answer={aiReply.Text ?? aiReply.Error}; auth={(stub.Authorization is null ? "no" : "Bearer ***")}; " +
                $"uri={stub.Target}");

            var smartLauncher = new LauncherWindow(
                App.Instance?.Catalog ?? new AppCatalog(), null, settings);
            try
            {
                smartLauncher.Show();
                await WaitUntilAsync(() => smartLauncher.IsLoaded, 4000);
                await Task.Delay(250);
                smartLauncher.SearchBox.Text = "12*(3+4)-5";
                await Task.Delay(700);

                var smartCard = (FrameworkElement?)smartLauncher.FindName("SmartCard");
                var smartTitle = (TextBlock?)smartLauncher.FindName("SmartTitle");
                Rect smartWork = ScreenGeometry.BoundsDip(ScreenGeometry.PanelTarget(
                    settings.MonitorIndex, settings.PanelsFollowDock));
                bool cardVisible = smartCard?.Visibility == Visibility.Visible &&
                                   smartCard.ActualHeight > 10;
                bool answerShown = smartTitle?.Text.Contains("79") == true;
                bool placedBottom = smartLauncher.Top > smartWork.Top + smartWork.Height * 0.5;
                Add(checks, "smart.bar_card", cardVisible && answerShown && placedBottom,
                    $"visible={cardVisible}; title={smartTitle?.Text}; " +
                    $"top={smartLauncher.Top:0}; workBottom={smartWork.Bottom:0}");

                if (smartLauncher.FindName("Card") is FrameworkElement smartShell)
                    Capture(smartShell, Path.Combine(outputDir, "smart-bar.png"));
            }
            finally
            {
                try { smartLauncher.Close(); } catch { }
            }

            // 9e. Icone di stato (batteria, rete, Wi-Fi, Bluetooth, audio): mappe
            // pure verificate per ogni stato senza dipendere dall'hardware.
            bool batteryGlyphs =
                StatusGlyphs.BatteryGlyph(false, false, 100) == StatusGlyphs.BatteryAc &&
                StatusGlyphs.BatteryGlyph(true, false, 100) == StatusGlyphs.BatteryFull &&
                StatusGlyphs.BatteryGlyph(true, false, 5) == "\uE850" &&
                StatusGlyphs.BatteryGlyph(true, false, 55) == "\uE855" &&
                StatusGlyphs.BatteryGlyph(true, true, 0) == "\uE85A" &&
                StatusGlyphs.BatteryGlyph(true, true, 60) == "\uE860" &&
                StatusGlyphs.BatteryGlyph(true, true, 95) == StatusGlyphs.BatteryCharging9 &&
                StatusGlyphs.BatteryGlyph(true, true, 100) == StatusGlyphs.BatteryCharging10 &&
                StatusGlyphs.BatteryTone(false, false, true, 100) == "Faint" &&
                StatusGlyphs.BatteryTone(true, true, true, 20) == "Success" &&
                StatusGlyphs.BatteryTone(true, false, true, 80) == "Warn" &&
                StatusGlyphs.BatteryTone(true, false, false, 15) == "Danger" &&
                StatusGlyphs.BatteryTone(true, false, false, 35) == "Warn" &&
                StatusGlyphs.BatteryTone(true, false, false, 80) == "Default";
            bool wirelessGlyphs =
                StatusGlyphs.WifiGlyph(false, false, false) == StatusGlyphs.Wifi &&
                StatusGlyphs.WifiGlyph(true, false, false) == StatusGlyphs.Wifi &&
                StatusGlyphs.WifiGlyph(true, true, false) == StatusGlyphs.WifiNotConnected &&
                StatusGlyphs.WifiGlyph(true, true, true) == StatusGlyphs.Wifi &&
                StatusGlyphs.WifiTone(false, false, false) == "Faint" &&
                StatusGlyphs.WifiTone(true, false, false) == "Faint" &&
                StatusGlyphs.WifiTone(true, true, false) == "Warn" &&
                StatusGlyphs.WifiTone(true, true, true) == "Accent" &&
                StatusGlyphs.BluetoothTone(false, true, true) == "Faint" &&
                StatusGlyphs.BluetoothTone(true, false, false) == "Faint" &&
                StatusGlyphs.BluetoothTone(true, true, false) == "Default" &&
                StatusGlyphs.BluetoothTone(true, true, true) == "Accent" &&
                StatusGlyphs.NetworkGlyph("wifi") == StatusGlyphs.Wifi &&
                StatusGlyphs.NetworkGlyph("ethernet") == StatusGlyphs.Ethernet &&
                StatusGlyphs.NetworkGlyph("other") == StatusGlyphs.Globe &&
                StatusGlyphs.NetworkGlyph("offline") == StatusGlyphs.NetworkOffline &&
                StatusGlyphs.NetworkTone(true) == "Accent" && StatusGlyphs.NetworkTone(false) == "Faint";
            bool widgetGlyphState = dockVm.TaskbarWidgetItems.Count > 0 &&
                dockVm.TaskbarWidgetItems.All(w => !string.IsNullOrEmpty(w.Glyph) &&
                    w.GlyphTone is "Default" or "Text" or "Accent" or "Success" or "Warn" or "Danger" or "Faint");
            Add(checks, "icons.status_glyphs", batteryGlyphs && wirelessGlyphs && widgetGlyphState,
                $"battery={batteryGlyphs}; wireless={wirelessGlyphs}; widget={widgetGlyphState}");

            // 9f. Wi-Fi su Windows 11 24H2+: se netsh nega l'accesso perché manca
            // la Posizione, il pannello mostra i profili salvati (senza segnale
            // inventato) e un messaggio che spiega come attivarla.
            var wirelessProbe = new WirelessPanelService();
            var blockedScan = new WirelessPanelService.NetshResult(1,
                "Impossibile visualizzare le reti wireless sul computer. Il servizio Posizione deve essere attivo. need location permission. Access is denied.");
            var savedProfiles = new WirelessPanelService.NetshResult(0,
                "Profili utente\n-------------\n    Tutti i profili utente : Casa\n    Profilo Tutti i profili utente : Ufficio\n");
            var emptyInterfaces = new WirelessPanelService.NetshResult(1, "Access is denied. need location permission.");
            WifiScanOutcome blockedOutcome = wirelessProbe.BuildScanOutcome(
                blockedScan, savedProfiles, emptyInterfaces, "Casa");
            bool locationFallback =
                blockedOutcome.NeedsLocation && blockedOutcome.Networks.Count == 2 &&
                blockedOutcome.Message.Contains("Posizione", StringComparison.OrdinalIgnoreCase) &&
                blockedOutcome.Networks[0].Name == "Casa" && blockedOutcome.Networks[0].IsConnected &&
                blockedOutcome.Networks[0].IsSaved && !blockedOutcome.Networks[0].SignalKnown &&
                blockedOutcome.Networks[0].Signal == 0 &&
                blockedOutcome.Networks[0].Detail.Contains("Connessa", StringComparison.OrdinalIgnoreCase) &&
                blockedOutcome.Networks[1].Name == "Ufficio" && !blockedOutcome.Networks[1].IsConnected &&
                !blockedOutcome.Networks[1].SignalKnown &&
                blockedOutcome.Networks[1].Detail.Contains("Salvata", StringComparison.OrdinalIgnoreCase) &&
                blockedOutcome.Networks[1].ActionLabel == "Connetti";
            Add(checks, "wireless.location_fallback", locationFallback,
                $"needsLocation={blockedOutcome.NeedsLocation}; reti={blockedOutcome.Networks.Count}; " +
                string.Join(" | ", blockedOutcome.Networks.Select(n =>
                    $"{n.Name}:{n.Detail}:signalKnown={n.SignalKnown}")));

            string wpa3Xml = WirelessPanelService.BuildWifiProfile("Moderno", "password123", wpa3: true);
            bool wpa3Ok = wpa3Xml.Contains("<authentication>WPA3SAE</authentication>") &&
                          wpa3Xml.Contains("<encryption>AES</encryption>") &&
                          wpa3Xml.Contains("<keyMaterial>password123</keyMaterial>");
            Add(checks, "wireless.profile_wpa3", wpa3Ok, $"WPA3SAE={wpa3Xml.Contains("WPA3SAE")}");

            // 9g. Start e Ricerca: la scheda riempie la finestra (niente cornice
            // scura), il campo di ricerca non ha un secondo riquadro, "Nessun
            // risultato" non compare con la scheda intelligente attiva. Catture
            // delle due superfici e verifica che tutto stia dentro lo schermo.
            bool startFitOk = true;
            foreach ((double w, double h) in new[] { (1920.0, 1040.0), (1280.0, 680.0), (1024.0, 560.0), (800.0, 480.0), (640.0, 360.0), (480.0, 320.0) })
            {
                double fit = StartPanelWindow.FitScale(w, h);
                if (790 * fit > Math.Max(w - 16, 0) + 0.5 && fit > 0.35 + 0.0001)
                    startFitOk = false;
                if (640 * fit > Math.Max(h - 16, 0) + 0.5 && fit > 0.35 + 0.0001)
                    startFitOk = false;
            }
            bool searchFitOk = true;
            foreach ((double preferred, double w) in new[] { (900.0, 1920.0), (720.0, 1024.0), (720.0, 800.0), (720.0, 640.0), (900.0, 560.0) })
            {
                double target = LauncherWindow.FitCardWidthFor(preferred, w);
                if (target > Math.Min(preferred, Math.Max(180, w - 16)) + 0.5)
                    searchFitOk = false;
                if (w >= 260 && target > w - 8 + 0.5)
                    searchFitOk = false;
            }
            Add(checks, "panels.small_screen_fit", startFitOk && searchFitOk,
                $"start={startFitOk}; search={searchFitOk}");

            var startShot = new StartPanelWindow { ShowActivated = false };
            try
            {
                const BindingFlags privateShot = BindingFlags.Instance | BindingFlags.NonPublic;
                if (typeof(StartPanelWindow).GetField("_pinned", privateShot)?.GetValue(startShot)
                        is ObservableCollection<StartTile> pinnedShot &&
                    typeof(StartPanelWindow).GetField("_recent", privateShot)?.GetValue(startShot)
                        is ObservableCollection<StartTile> recentShot)
                {
                    string[] pinnedNames = { "Esplora file", "Browser", "Posta", "Musica", "Foto", "Terminale", "Note", "Calcolatrice", "Impostazioni" };
                    foreach (string name in pinnedNames)
                        pinnedShot.Add(new StartTile { Name = name, Path = @"C:\NebulaTest\" + name + ".exe", Glyph = "\uE8B7" });
                    string[] recentNames = { "Documento", "Foglio di calcolo", "Presentazione", "Progetto", "Immagine" };
                    foreach (string name in recentNames)
                        recentShot.Add(new StartTile { Name = name, Path = @"C:\NebulaTest\" + name + ".exe", Glyph = "\uE8A5" });
                }

                startShot.Show();
                await WaitUntilAsync(() => startShot.IsLoaded, 4000);
                await Task.Delay(320);
                startShot.UpdateLayout();

                var startPanel = (FrameworkElement)startShot.FindName("Panel");
                var startSearch = (FrameworkElement)startShot.FindName("SearchBox");
                var startPinned = (FrameworkElement)startShot.FindName("PinnedItems");
                var startRecent = (FrameworkElement)startShot.FindName("RecentItems");
                var startHome = (FrameworkElement)startShot.FindName("HomeView");
                var startUser = (FrameworkElement)startShot.FindName("UserText");
                Rect startWork = ScreenGeometry.WorkAreaDip(ScreenGeometry.ActiveScreen());
                bool startInside = BoundsInside(startSearch, startPanel, 1.5) &&
                                   BoundsInside(startPinned, startHome, 2.5) &&
                                   BoundsInside(startRecent, startHome, 2.5) &&
                                   BoundsInside(startUser, startPanel, 1.5) &&
                                   startPinned.ActualHeight > 60 && startRecent.ActualHeight > 60 &&
                                   startShot.Left >= startWork.Left - 1 &&
                                   startShot.Top >= startWork.Top - 1 &&
                                   startShot.Left + startShot.ActualWidth <= startWork.Right + 1 &&
                                   startShot.Top + startShot.ActualHeight <= startWork.Bottom + 1;
                Capture(startPanel, Path.Combine(outputDir, "start-panel.png"));
                Add(checks, "start.layout", startInside,
                    $"panel={startPanel.ActualWidth:0}x{startPanel.ActualHeight:0}; " +
                    $"screen={startShot.Left:0},{startShot.Top:0} {startShot.ActualWidth:0}x{startShot.ActualHeight:0}; " +
                    $"work={startWork.Left:0},{startWork.Top:0} {startWork.Width:0}x{startWork.Height:0}; " +
                    $"pinned={startPinned.ActualHeight:0}; recent={startRecent.ActualHeight:0}");

                startShot.SearchBox.Text = "prova";
                await Task.Delay(300);
                startShot.UpdateLayout();
                bool searchInStart = ((FrameworkElement)startShot.FindName("ResultsView")).IsVisible &&
                                     !startHome.IsVisible;
                Add(checks, "start.search_switches", searchInStart, $"results={searchInStart}");
            }
            finally
            {
                try { startShot.Close(); } catch { }
            }

            var searchShot = new LauncherWindow(App.Instance?.Catalog ?? new AppCatalog(), null, settings)
            {
                ShowActivated = false
            };
            try
            {
                searchShot.Show();
                await WaitUntilAsync(() => searchShot.IsLoaded, 4000);
                await Task.Delay(320);
                searchShot.UpdateLayout();
                var searchCard = (FrameworkElement)searchShot.FindName("Card");
                var searchBox = (FrameworkElement)searchShot.FindName("SearchBox");
                var searchSmart = (FrameworkElement)searchShot.FindName("SmartCard");
                var searchEmpty = (FrameworkElement)searchShot.FindName("EmptyText");
                var searchScroll = (FrameworkElement)searchShot.FindName("CardScroll");
                Capture(searchCard, Path.Combine(outputDir, "search-panel.png"));

                searchShot.SearchBox.Text = "12*(3+4)-5";
                await Task.Delay(700);
                searchShot.UpdateLayout();
                double cardWidth = searchCard.ActualWidth;
                bool cardFillsWindow = Math.Abs(searchShot.ActualWidth - cardWidth) < 1.5 &&
                                       searchCard.Margin == new Thickness(0);
                bool smartClean = searchSmart.IsVisible && !searchEmpty.IsVisible &&
                                  BoundsInside(searchBox, searchCard, 1.5) &&
                                  BoundsInside(searchScroll, searchCard, 1.5) &&
                                  searchShot.ActualWidth <= settings.SearchCardWidth + 1 &&
                                  searchShot.Top + searchShot.ActualHeight <=
                                      ScreenGeometry.BoundsDip(ScreenGeometry.PanelTarget(settings.MonitorIndex, settings.PanelsFollowDock)).Bottom + 1;
                Add(checks, "search.clean_layout", cardFillsWindow && smartClean,
                    $"window={searchShot.ActualWidth:0}; width={searchShot.Width:0}; " +
                    $"root={(searchShot.Content as FrameworkElement)?.ActualWidth:0}; card={cardWidth:0}; margin={searchCard.Margin}; " +
                    $"smart={searchSmart.IsVisible}; empty={searchEmpty.IsVisible}; " +
                    $"scroll={searchScroll.ActualWidth:0}x{searchScroll.ActualHeight:0}");
                Capture(searchCard, Path.Combine(outputDir, "search-smart.png"));
            }
            finally
            {
                try { searchShot.Close(); } catch { }
            }

            await MeasureStudioAsync(studio, 1000, 560, "1000x560", outputDir, checks);
            await MeasureStudioAsync(studio, 1280, 720, "1280x720", outputDir, checks);
            await MeasureStudioAsync(studio, 1920, 1080, "1920x1080", outputDir, checks);
        }
        catch (Exception ex)
        {
            fatal = ex.ToString();
            Add(checks, "selftest.completed", false, ex.Message);
            Log.Write("SELFTEST exception: " + ex);
        }
        finally
        {
            failSafe.Stop();
            try { trayHost?.Stop(); } catch { }
            try { trayHost?.Dispose(); } catch { }
            try { island?.Close(); } catch { }
            try { studio?.Close(); } catch { }
            try { dock?.Close(); } catch { }
            try { native?.Restore(); } catch { }
            try { NativeTaskbarController.RestoreNow(); } catch { }
            await Task.Delay(500);
            restoredVisible = NativeTaskbarController.AnyTrayVisible();
            int restoredBottom = WorkArea().Bottom;
            Add(checks, "shutdown.native_visible", restoredVisible,
                $"AnyTrayVisible={restoredVisible}");
            bool restoredClean = NativeTaskbarController.AllTraysRestored();
            Add(checks, "shutdown.native_not_ghosted", restoredClean,
                $"visible={restoredVisible}; AllTraysGhosted={NativeTaskbarController.AllTraysGhosted()}; AllTraysRestored={restoredClean}");
            Add(checks, "shutdown.work_area_restored", Math.Abs(restoredBottom - originalWorkBottom) <= 5,
                $"workAreaBottom={restoredBottom}; expected={originalWorkBottom}");
            Add(checks, "shutdown.appbar_released", dock is null || !dock.IsAppBarRegistered,
                $"registered={(dock?.IsAppBarRegistered.ToString() ?? "no dock")}");

            try { store?.Dispose(); } catch { }
            if (Environment.GetEnvironmentVariable("NEBULA_KEEP_TEST_DATA") == "1")
                Write(report, "Data kept for restart verification: " + dataDir);
            else
                try { Directory.Delete(dataDir, true); } catch { }

            bool passed = checks.Count > 0 && checks.All(c => c.Passed) && fatal is null;
            Write(report, "");
            foreach (SelfTestCheck check in checks)
                Write(report, $"[{(check.Passed ? "PASS" : "FAIL")}] {check.Name}: {check.Detail}");
            Write(report, $"RESULT: {(passed ? "PASS" : "FAIL")}");
            if (fatal is not null)
                Write(report, fatal);

            TryWriteReport(outputDir, checks, passed ? "PASS" : "FAIL", report.ToString());
            Log.Write($"SELFTEST {(passed ? "PASS" : "FAIL")}; report={Path.Combine(outputDir, "selftest-report.txt")}");
            Shutdown(passed ? 0 : 1);
        }
    }

    private async Task MeasureStudioAsync(SettingsWindow studio, double width, double height,
        string label, string outputDir, List<SelfTestCheck> checks)
    {
        studio.Width = width;
        studio.Height = height;
        studio.UpdateLayout();
        await Task.Delay(180);

        MethodInfo showPage = typeof(SettingsWindow).GetMethod("ShowPage",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        MethodInfo normalize = typeof(SettingsWindow).GetMethod("NormalizeSettingRows",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var pages = new (string Key, string Element)[]
        {
            ("style", "PageStyle"), ("dock", "PageDock"), ("icons", "PageSystemIcons"),
            ("tabs", "PageTabs"), ("widgets", "PageWidget"), ("search", "PageSearch"),
            ("controls", "PageControls"), ("motion", "PageAnimations"),
            ("behavior", "PageBehavior"), ("info", "PageInfo")
        };

        foreach ((string key, string elementName) in pages)
        {
            RadioButton? nav = FindVisualChildren<RadioButton>(studio).FirstOrDefault(r => r.Uid == key);
            if (nav is not null)
                nav.IsChecked = true;
            else
                showPage.Invoke(studio, new object[] { key });
            await Task.Delay(220);
            normalize.Invoke(studio, null);
            studio.UpdateLayout();

            var scroll = (ScrollViewer)studio.FindName("ContentScroll");
            var page = (FrameworkElement)studio.FindName(elementName);
            var rowStyle = studio.TryFindResource("Row") as Style;
            int overlaps = 0;
            int clipped = 0;
            var samples = new List<string>();
            foreach (Border row in FindVisualChildren<Border>(page))
            {
                if (!row.IsVisible || !ReferenceEquals(row.Style, rowStyle) || row.Child is not Grid grid)
                    continue;
                if (grid.ColumnDefinitions.Count < 2 || grid.Children.Count < 2)
                    continue;
                if (grid.Children[0] is not FrameworkElement a || grid.Children[1] is not FrameworkElement b)
                    continue;
                Rect ar = a.TransformToAncestor(scroll).TransformBounds(new Rect(a.RenderSize));
                Rect br = b.TransformToAncestor(scroll).TransformBounds(new Rect(b.RenderSize));
                bool realOverlap = ar.Right > br.Left + 0.5 && br.Right > ar.Left + 0.5 &&
                                   ar.Bottom > br.Top + 0.5 && br.Bottom > ar.Top + 0.5;
                if (realOverlap)
                {
                    overlaps++;
                    if (samples.Count < 4)
                        samples.Add($"overlap {a.GetType().Name}/{b.GetType().Name} a={ar} b={br} grid={grid.ActualWidth:0.#} cols={grid.ColumnDefinitions[0].ActualWidth:0.#}/{grid.ColumnDefinitions[1].ActualWidth:0.#}");
                }
                if (br.Right > scroll.ViewportWidth + 1.5 || br.Left < -1.5)
                {
                    clipped++;
                    if (samples.Count < 4)
                        samples.Add($"clip {b.GetType().Name} b={br} viewport={scroll.ViewportWidth:0.#} grid={grid.ActualWidth:0.#}");
                }
            }

            bool horizontalClip = scroll.ExtentWidth > scroll.ViewportWidth + 1.5;
            scroll.ScrollToBottom();
            studio.UpdateLayout();
            await Task.Delay(60);
            bool canReachBottom = scroll.ScrollableHeight <= 0.5 ||
                                  scroll.VerticalOffset + scroll.ViewportHeight >= scroll.ExtentHeight - 2;
            scroll.ScrollToTop();
            studio.UpdateLayout();
            await Task.Delay(40);

            bool pass = !horizontalClip && overlaps == 0 && clipped == 0 && canReachBottom;
            Add(checks, $"layout.{label}.{key}", pass,
                $"viewport={scroll.ViewportWidth:0.#}x{scroll.ViewportHeight:0.#}dip; extent={scroll.ExtentWidth:0.#}x{scroll.ExtentHeight:0.#}dip; hclip={horizontalClip}; overlaps={overlaps}; clippedControls={clipped}; bottomReachable={canReachBottom}" +
                (samples.Count > 0 ? "; samples=" + string.Join(" | ", samples) : ""));

            Capture((FrameworkElement)studio.FindName("Chrome"),
                Path.Combine(outputDir, $"studio-{label}-{key}.png"));

            // La pagina Dock è lunga: la parte bassa (pulsanti extra della
            // dockbar) merita una cattura propria, altrimenti resta invisibile
            // ai controlli visivi che guardano solo l'inizio della pagina.
            if (key == "dock")
            {
                // Un VisualBrush di un elemento fuori dall'area visibile esce
                // slavato: si porta prima la scheda sotto la finestra e si
                // cattura lo Studio, come lo vede l'utente.
                var buttonsCard = (FrameworkElement)studio.FindName("DockButtonsCard");
                var pageHost = (FrameworkElement)studio.FindName("PageHost");
                Point cardOrigin = buttonsCard.TransformToAncestor(pageHost).Transform(new Point(0, 0));
                scroll.ScrollToVerticalOffset(Math.Max(0, cardOrigin.Y - 12));
                studio.UpdateLayout();
                await Task.Delay(140);
                Capture((FrameworkElement)studio.FindName("Chrome"),
                    Path.Combine(outputDir, $"studio-{label}-{key}-buttons.png"));
                scroll.ScrollToBottom();
                studio.UpdateLayout();
                await Task.Delay(80);
                Capture((FrameworkElement)studio.FindName("Chrome"),
                    Path.Combine(outputDir, $"studio-{label}-{key}-bottom.png"));
                scroll.ScrollToTop();
                studio.UpdateLayout();
                await Task.Delay(40);
            }
        }
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
                yield return match;
            foreach (T descendant in FindVisualChildren<T>(child))
                yield return descendant;
        }
    }

    /// <summary>Position of a top-level window from the top of the Z order.</summary>
    private static int ZOrderIndex(IntPtr hwnd)
    {
        IntPtr current = NativeMethods.GetTopWindow(IntPtr.Zero);
        for (int index = 0; current != IntPtr.Zero && index < 5000; index++)
        {
            if (current == hwnd)
                return index;

            current = NativeMethods.GetWindow(current, (uint)NativeMethods.GW_HWNDNEXT);
        }

        return -1;
    }

    private static void Capture(FrameworkElement element, string path)
    {
        try
        {
            element.UpdateLayout();
            int width = (int)Math.Ceiling(element.ActualWidth);
            int height = (int)Math.Ceiling(element.ActualHeight);
            if (width < 2 || height < 2)
                return;
            // RenderTargetBitmap.Render(visual) includes the visual's offset
            // inside its parent. A VisualBrush draws the element from its own
            // top-left corner, so centred elements (the dockbar) are not
            // clipped in their screenshot.
            var visual = new DrawingVisual();
            using (DrawingContext context = visual.RenderOpen())
            {
                var brush = new VisualBrush(element)
                {
                    Stretch = Stretch.None,
                    AlignmentX = AlignmentX.Left,
                    AlignmentY = AlignmentY.Top
                };
                context.DrawRectangle(brush, null, new Rect(0, 0, width, height));
            }

            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using FileStream stream = File.Create(path);
            encoder.Save(stream);
        }
        catch (Exception ex)
        {
            Log.Write("SELFTEST screenshot failed: " + ex.Message);
        }
    }

    /// <summary>Vero se l'elemento visibile sta tutto dentro il rettangolo dell'antenato.</summary>
    private static bool BoundsInside(FrameworkElement child, FrameworkElement ancestor, double tolerance = 2)
    {
        try
        {
            GeneralTransform transform = child.TransformToAncestor(ancestor);
            Rect bounds = transform.TransformBounds(new Rect(0, 0, child.ActualWidth, child.ActualHeight));
            return bounds.Left >= -tolerance && bounds.Top >= -tolerance &&
                   bounds.Right <= ancestor.ActualWidth + tolerance &&
                   bounds.Bottom <= ancestor.ActualHeight + tolerance;
        }
        catch
        {
            return false;
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs)
    {
        int waited = 0;
        while (!condition() && waited < timeoutMs)
        {
            await Task.Delay(50);
            waited += 50;
        }
    }

    /// <summary>Risposta HTTP finta per verificare il client AI senza rete.</summary>
    private sealed class StubAiHandler : HttpMessageHandler
    {
        public string? Authorization { get; private set; }
        public string? Body { get; private set; }
        public Uri? Target { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Authorization = request.Headers.Authorization?.ToString();
            Target = request.RequestUri;
            Body = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);

            const string json =
                "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"Quarantadue\"}}]}";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        }
    }

    private static void Add(List<SelfTestCheck> checks, string name, bool passed, string detail)
    {
        checks.Add(new SelfTestCheck(name, passed, detail));
        Log.Write($"SELFTEST {name}: {(passed ? "PASS" : "FAIL")} - {detail}");
    }

    private static void Write(StringBuilder report, string line) => report.AppendLine(line);

    private static void TryWriteReport(string outputDir, List<SelfTestCheck> checks, string result, string? existing = null)
    {
        try
        {
            Directory.CreateDirectory(outputDir);
            var text = new StringBuilder(existing ?? "");
            if (existing is null)
            {
                text.AppendLine("RESULT: " + result);
                foreach (SelfTestCheck check in checks)
                    text.AppendLine($"[{(check.Passed ? "PASS" : "FAIL")}] {check.Name}: {check.Detail}");
            }
            File.WriteAllText(Path.Combine(outputDir, "selftest-report.txt"), text.ToString());
        }
        catch
        {
            // The app log still contains the individual checks.
        }
    }

    private static Color BrushAverageColor(Brush? brush)
    {
        switch (brush)
        {
            case SolidColorBrush solid:
                return solid.Color;
            case GradientBrush gradient when gradient.GradientStops.Count > 0:
                double r = 0, g = 0, b = 0;
                foreach (GradientStop stop in gradient.GradientStops)
                {
                    r += stop.Color.R;
                    g += stop.Color.G;
                    b += stop.Color.B;
                }
                int count = gradient.GradientStops.Count;
                return Color.FromRgb((byte)(r / count), (byte)(g / count), (byte)(b / count));
            default:
                return default;
        }
    }

    private static void WriteUInt32(byte[] data, int offset, uint value)
    {
        data[offset] = (byte)value;
        data[offset + 1] = (byte)(value >> 8);
        data[offset + 2] = (byte)(value >> 16);
        data[offset + 3] = (byte)(value >> 24);
    }

    private static NativeRect WorkArea()
    {
        if (!SystemParametersInfo(0x0030, 0, out NativeRect rect, 0))
            return default;
        return rect;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfo(uint action, uint param, out NativeRect rect, uint winIni);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIconW(uint message, ref NotifyIconDataW data);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconDataW
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    private sealed class TrayProbeForm : Forms.Form
    {
        private readonly List<int> _events = new();
        public int CallbackMessage { get; set; }
        public int CallbackCount { get { lock (_events) return _events.Count; } }

        public List<int> SnapshotEvents()
        {
            lock (_events)
                return new List<int>(_events);
        }

        protected override void WndProc(ref Forms.Message m)
        {
            if (CallbackMessage != 0 && m.Msg == CallbackMessage)
            {
                lock (_events)
                    _events.Add((int)((long)m.LParam & 0xFFFF));
            }
            base.WndProc(ref m);
        }
    }
}