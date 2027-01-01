using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Nebula.Interop;

namespace Nebula.Services;

/// <summary>
/// Replaces the Windows shell bar: auto-hides it, takes it off screen and arms a
/// tiny watchdog process that restores it even when Nebula is force-killed.
/// </summary>
public sealed class NativeTaskbarController
{
    private const int AbsAutoHide = 1;
    private const int AbsAlwaysOnTop = 2;

    private static readonly string StateFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Nebula", "taskbar.pending");

    private readonly string _session = Guid.NewGuid().ToString("N");
    private Process? _watchdog;
    private int? _watchdogTimeoutSeconds;
    private IntPtr _shellHandle;
    private bool _canHide;
    private NativeMethods.WinEventDelegate? _showCallback;
    private IntPtr _showHook;

    private const int FullSweepTicks = 4;
    private int _protectionTicks;

    public bool IsApplied { get; private set; }
    public int OriginalState { get; private set; }

    /// <summary>
    /// Raised when the watchdog can no longer guarantee a restore. The app must
    /// stop the replacement instead of keeping the shell bar hidden.
    /// </summary>
    public event Action? ProtectionLost;

    public bool Apply(bool replace, int? watchdogTimeoutSeconds = null)
    {
        _watchdogTimeoutSeconds = watchdogTimeoutSeconds;
        if (!replace)
        {
            Restore();
            return true;
        }

        if (IsApplied)
        {
            if (_canHide)
            {
                HideTray();
                EnsureProtection();
            }
            else if (!TryEnableProtection())
            {
                Restore();
                return false;
            }

            return IsApplied && _canHide;
        }

        if (!Preflight(out string reason))
        {
            Log.Write("Taskbar replacement aborted; native taskbar left visible: " + reason);
            return false;
        }

        OriginalState = GetState();
        _shellHandle = FindPrimaryTray();

        if (!WritePending())
        {
            Log.Write("Taskbar replacement aborted: recovery state could not be written.");
            return false;
        }

        if (!StartWatchdog())
        {
            Log.Write("Taskbar replacement aborted: watchdog unavailable.");
            TryDelete(StateFile);
            return false;
        }

        _canHide = true;
        InstallHideHook();
        IsApplied = true;
        SetState(AbsAutoHide);
        HideTray();

        if (!TraySecured())
        {
            Log.Write("Taskbar replacement failed verification: a shell bar is still visible or not invisible; restoring.");
            Restore();
            return false;
        }

        Log.Write("Native taskbar hidden; crash watchdog armed.");
        return true;
    }

    /// <summary>Keeps the native bar hidden and the watchdog alive while replacement is active.</summary>
    public void EnsureProtection()
    {
        if (!IsApplied || !_canHide)
            return;

        if (_watchdog is not { HasExited: false })
        {
            Log.Write("Taskbar watchdog is no longer running; restarting it.");
            if (!WritePending() || !StartWatchdog())
            {
                Log.Write("Taskbar watchdog could not be restarted; restoring the native taskbar.");
                Restore();
                ProtectionLost?.Invoke();
                return;
            }
        }

        InstallHideHook();

        // Explorer can replace Shell_TrayWnd at any moment (restart from Task
        // Manager, shell update, primary DPI change). The new window comes back
        // with the user's saved state, so auto-hide has to be set again before
        // it reclaims the strip our own AppBar owns.
        IntPtr shell = FindPrimaryTray();
        if (shell != _shellHandle)
        {
            _shellHandle = shell;
            if (shell == IntPtr.Zero)
            {
                // Explorer is between the old and the new bar. Do not restore on
                // an empty shell: the watchdog is still armed and the next tick
                // will find the new window.
                return;
            }

            SetState(AbsAutoHide);
            HideTray();
            if (!TraySecured())
            {
                Log.Write("Taskbar guard lost the new shell bar; restoring.");
                Restore();
                ProtectionLost?.Invoke();
                return;
            }

            Log.Write("Explorer restarted: native taskbar made invisible again and auto-hide re-asserted.");
            return;
        }

        // Ogni tick: se Explorer ha rimostrato la barra o le ha tolto lo stile
        // invisibile, la rimettiamo a posto subito. Il controllo completo di
        // tutte le barre e dell'auto-hide resta ogni quattro tick.
        if (!TraySecured(primaryOnly: true))
            SecureTrays(primaryOnly: true);

        _protectionTicks++;
        if (_protectionTicks % FullSweepTicks == 0)
        {
            if ((GetState() & AbsAutoHide) == 0)
                SetState(AbsAutoHide);

            HideTray();
            if (!TraySecured())
            {
                Log.Write("Taskbar guard could not keep every shell bar hidden and invisible; restoring.");
                Restore();
                ProtectionLost?.Invoke();
            }
        }
    }

    public void Restore()
    {
        if (!IsApplied)
            return;

        // Disarm first: showing the tray while the hook is still armed would
        // make the callback hide it again immediately.
        RemoveHideHook();
        _canHide = false;
        // Never restore into auto-hide: the user must get a visible bar back.
        // The state goes first, then every bar is unghosted and shown; the loop
        // retries if Explorer is busy or recreates its bar in that instant.
        int visibleState = OriginalState & AbsAlwaysOnTop;
        bool shown = false;
        for (int attempt = 0; attempt < 10; attempt++)
        {
            SetState(visibleState);
            shown = ShowTray();
            if (shown)
                break;
            Thread.Sleep(50);
        }

        IsApplied = false;
        if (shown)
            TryDelete(StateFile);
        Log.Write(shown
            ? "Native taskbar restored."
            : "Native taskbar restore not verified yet; the watchdog will retry after exit.");
    }

    /// <summary>
    /// Emergency path used by <c>--restore-taskbar</c>. It does not depend on
    /// this process having hidden the bar: it always makes the shell bars visible.
    /// </summary>
    public static void RestoreNow()
    {
        try
        {
            bool shown = false;
            for (int attempt = 0; attempt < 20; attempt++)
            {
                SetState(0);
                shown = ShowTray();
                if (shown)
                    break;
                Thread.Sleep(50);
            }

            TryDelete(StateFile);
            Log.Write(shown
                ? "Emergency restore: native taskbar shown and pending state cleared."
                : "Emergency restore: pending state cleared; native taskbar still not verified visible.");
        }
        catch (Exception ex)
        {
            Log.Write("Emergency taskbar restore failed: " + ex.Message);
        }
    }

    /// <summary>True when at least one primary/secondary shell bar is visible.</summary>
    public static bool AnyTrayVisible()
    {
        try
        {
            return TrayWindows().Any(NativeMethods.IsWindowVisible);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// True when every shell bar has the layered, fully transparent and
    /// click-through style. This is the durable layer of the replacement: even
    /// if Explorer shows its bar again, the user cannot see or click it.
    /// </summary>
    public static bool AllTraysGhosted()
    {
        try
        {
            List<IntPtr> trays = TrayWindows();
            return trays.Count > 0 && trays.All(IsGhosted);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// True when every shell bar is visible and no longer layered/transparent.
    /// Used after a restore to be sure the user really gets the Windows taskbar back.
    /// </summary>
    public static bool AllTraysRestored()
    {
        try
        {
            List<IntPtr> trays = TrayWindows();
            return trays.Count > 0 && trays.All(tray => NativeMethods.IsWindowVisible(tray) && !IsGhosted(tray));
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Refuses to hide the shell unless Explorer's taskbar exists, the watchdog
    /// is deployed beside the app and the recovery state can be written. This is
    /// the "do not hide if verification cannot pass" gate for normal startup too.
    /// </summary>
    public static bool Preflight(out string reason)
    {
        reason = "";
        try
        {
            if (FindPrimaryTray() == IntPtr.Zero)
            {
                reason = "Shell_TrayWnd non trovata (Explorer non è attivo).";
                return false;
            }

            string watchdog = Path.Combine(AppContext.BaseDirectory, "Nebula.Watchdog.exe");
            if (!File.Exists(watchdog))
            {
                reason = "Nebula.Watchdog.exe non trovato accanto all'eseguibile.";
                return false;
            }

            string dir = Path.GetDirectoryName(StateFile)!;
            Directory.CreateDirectory(dir);
            string probe = StateFile + ".probe";
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch (Exception ex)
        {
            reason = "Stato di recupero non scrivibile: " + ex.Message;
            return false;
        }
    }

    /// <summary>Restores the taskbar if a previous session ended without cleaning up.</summary>
    public static void RecoverFromUncleanExit()
    {
        try
        {
            if (!File.Exists(StateFile))
                return;

            string[] lines = File.ReadAllLines(StateFile);
            int state = 0;
            if (lines.Length >= 2)
                int.TryParse(lines[1].Trim(), out state);
            else if (lines.Length == 1)
                int.TryParse(lines[0].Trim(), out state);

            // Safety first: after a crash leave the bar visible, not auto-hidden.
            int visibleState = state & AbsAlwaysOnTop;
            for (int attempt = 0; attempt < 10; attempt++)
            {
                SetState(visibleState);
                if (ShowTray())
                    break;
                Thread.Sleep(50);
            }
            File.Delete(StateFile);
            Log.Write("Recovered taskbar visibility after unclean exit.");
        }
        catch (Exception ex)
        {
            Log.Write("Taskbar recovery failed: " + ex.Message);
        }
    }

    public static int GetState()
    {
        try
        {
            var data = NewData();
            return (int)NativeMethods.SHAppBarMessage(NativeMethods.ABM_GETSTATE, ref data);
        }
        catch
        {
            return 0;
        }
    }

    private bool TryEnableProtection()
    {
        if (!Preflight(out string reason))
        {
            Log.Write("Taskbar protection could not be enabled: " + reason);
            return false;
        }

        if (!WritePending())
            return false;

        if (!StartWatchdog())
        {
            TryDelete(StateFile);
            return false;
        }

        _canHide = true;
        InstallHideHook();
        IsApplied = true;
        SetState(AbsAutoHide);
        HideTray();
        if (!TraySecured())
        {
            Log.Write("Taskbar protection verification failed; restoring.");
            Restore();
            return false;
        }

        Log.Write("Taskbar watchdog enabled; native taskbar hidden.");
        return true;
    }

    /// <summary>
    /// Hides the native bar the instant the shell shows it again (for example
    /// when hovering the autohide edge or after an Explorer restart), instead
    /// of waiting for the next watchdog tick.
    /// </summary>
    private void InstallHideHook()
    {
        if (_showHook != IntPtr.Zero)
            return;

        _showCallback = OnWindowShown;
        _showHook = NativeMethods.SetWinEventHook(
            NativeMethods.EVENT_OBJECT_SHOW, NativeMethods.EVENT_OBJECT_SHOW,
            IntPtr.Zero, _showCallback, 0, 0, NativeMethods.WINEVENT_OUTOFCONTEXT);

        if (_showHook == IntPtr.Zero)
            Log.Write("Taskbar show hook unavailable; the guard timer will keep hiding it.");
    }

    private void RemoveHideHook()
    {
        if (_showHook == IntPtr.Zero)
            return;

        NativeMethods.UnhookWinEvent(_showHook);
        _showHook = IntPtr.Zero;
        _showCallback = null;
    }

    private void OnWindowShown(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild,
        uint thread, uint time)
    {
        if (!IsApplied || !_canHide || hwnd == IntPtr.Zero)
            return;

        if (!HasClassName(hwnd, "Shell_TrayWnd") &&
            !HasClassName(hwnd, "Shell_SecondaryTrayWnd"))
            return;

        // La finestra Shell_TrayWnd di Nebula non è la taskbar di Explorer.
        NativeMethods.GetWindowThreadProcessId(hwnd, out uint ownerPid);
        if (ownerPid == (uint)Environment.ProcessId)
            return;

        // Prima la rendiamo trasparente e non cliccabile, poi la nascondiamo:
        // se Explorer la rimostra, resta comunque invisibile.
        GhostTray(hwnd);
        NativeMethods.ShowWindow(hwnd, NativeMethods.SW_HIDE);
    }

    private bool StartWatchdog()
    {
        if (_watchdog is { HasExited: false })
            return true;

        _watchdog?.Dispose();
        _watchdog = null;

        string exe = Path.Combine(AppContext.BaseDirectory, "Nebula.Watchdog.exe");
        if (!File.Exists(exe))
        {
            Log.Write("Watchdog executable not found: " + exe);
            return false;
        }

        try
        {
            string timeoutArg = _watchdogTimeoutSeconds is int seconds ? " " + seconds : "";
            var start = new ProcessStartInfo(exe, $"{Environment.ProcessId} {_session}{timeoutArg}")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = AppContext.BaseDirectory
            };

            _watchdog = Process.Start(start);
            if (_watchdog is null)
                return false;

            // A watchdog that dies immediately (missing runtime, unreadable
            // binary) must abort the replacement instead of leaving the shell
            // bar hidden without a way back.
            if (_watchdog.WaitForExit(400))
            {
                Log.Write($"Taskbar watchdog exited during startup (code {_watchdog.ExitCode}).");
                _watchdog.Dispose();
                _watchdog = null;
                return false;
            }

            Log.Write("Taskbar watchdog started.");
            return true;
        }
        catch (Exception ex)
        {
            Log.Write("Taskbar watchdog could not start: " + ex.Message);
            return false;
        }
    }

    private bool WritePending()
    {
        string? temp = null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(StateFile)!);
            // Scrittura atomica: il watchdog non deve mai leggere un file a metà
            // mentre Nebula lo aggiorna (perderebbe lo stato da ripristinare).
            temp = StateFile + "." + Environment.ProcessId + ".tmp";
            File.WriteAllText(temp, _session + Environment.NewLine + OriginalState);
            File.Move(temp, StateFile, true);
            temp = null;
            return true;
        }
        catch (Exception ex)
        {
            Log.Write("Taskbar recovery state write failed: " + ex.Message);
            if (temp is not null)
                TryDelete(temp);
            return false;
        }
    }

    private static void SetState(int state)
    {
        try
        {
            var data = NewData();
            data.lParam = (IntPtr)state;
            NativeMethods.SHAppBarMessage(NativeMethods.ABM_SETSTATE, ref data);
        }
        catch (Exception ex)
        {
            Log.Write("Taskbar state change failed: " + ex.Message);
        }
    }

    private static NativeMethods.APPBARDATA NewData()
    {
        return new NativeMethods.APPBARDATA
        {
            cbSize = Marshal.SizeOf<NativeMethods.APPBARDATA>(),
            hWnd = FindPrimaryTray()
        };
    }

    /// <summary>
    /// True when every shell bar is hidden AND ghosted. The old check only
    /// looked at IsWindowVisible: Explorer on Windows 11 can show its bar again
    /// seconds later, so "hidden right now" was not a durable guarantee.
    /// </summary>
    private static bool TraySecured(bool primaryOnly = false)
    {
        try
        {
            if (primaryOnly)
            {
                IntPtr primary = FindPrimaryTray();
                return primary != IntPtr.Zero && IsGhosted(primary) &&
                       !NativeMethods.IsWindowVisible(primary);
            }

            List<IntPtr> trays = TrayWindows();
            return trays.Count > 0 && trays.All(tray =>
                IsGhosted(tray) && !NativeMethods.IsWindowVisible(tray));
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Applies both layers to every bar (or just the primary one): invisible
    /// and click-through through the layered style, then hidden.
    /// </summary>
    private static void SecureTrays(bool primaryOnly = false)
    {
        try
        {
            if (primaryOnly)
            {
                IntPtr primary = FindPrimaryTray();
                if (primary == IntPtr.Zero)
                    return;

                if (!IsGhosted(primary))
                    GhostTray(primary);
                if (NativeMethods.IsWindowVisible(primary))
                    NativeMethods.ShowWindow(primary, NativeMethods.SW_HIDE);
                return;
            }

            HideTray();
        }
        catch (Exception ex)
        {
            Log.Write("Taskbar secure failed: " + ex.Message);
        }
    }

    /// <summary>
    /// Renders Explorer's taskbar invisible and click-through: WS_EX_LAYERED
    /// with zero alpha plus WS_EX_TRANSPARENT. ShowWindow(SW_HIDE) alone is
    /// undone by Explorer on Windows 11 too often to be permanent.
    /// </summary>
    private static bool GhostTray(IntPtr hwnd)
    {
        try
        {
            if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd))
                return false;

            long style = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
            long ghostStyle = style | NativeMethods.WS_EX_LAYERED | NativeMethods.WS_EX_TRANSPARENT;
            if (style != ghostStyle)
                NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE, (IntPtr)ghostStyle);

            if (!NativeMethods.SetLayeredWindowAttributes(hwnd, 0, 0, NativeMethods.LWA_ALPHA))
            {
                Log.Write("Taskbar ghost failed: error " + Marshal.GetLastWin32Error());
                return false;
            }

            return IsGhosted(hwnd);
        }
        catch (Exception ex)
        {
            Log.Write("Taskbar ghost failed: " + ex.Message);
            return false;
        }
    }

    private static bool IsGhosted(IntPtr hwnd)
    {
        try
        {
            if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd))
                return false;

            long style = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
            const long ghost = NativeMethods.WS_EX_LAYERED | NativeMethods.WS_EX_TRANSPARENT;
            if ((style & ghost) != ghost)
                return false;

            if (!NativeMethods.GetLayeredWindowAttributes(hwnd, out _, out byte alpha, out uint flags))
                return false;

            return alpha == 0 && (flags & NativeMethods.LWA_ALPHA) != 0;
        }
        catch
        {
            return false;
        }
    }

    private static void UnghostTray(IntPtr hwnd)
    {
        try
        {
            if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd))
                return;

            long style = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
            const long ghost = NativeMethods.WS_EX_LAYERED | NativeMethods.WS_EX_TRANSPARENT;
            if ((style & ghost) == 0)
                return;

            NativeMethods.SetLayeredWindowAttributes(hwnd, 0, 255, NativeMethods.LWA_ALPHA);
            NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE, (IntPtr)(style & ~ghost));

            // Clearing WS_EX_LAYERED needs a frame-change notification so DWM
            // flushes the cached layered style and repaints the bar.
            NativeMethods.SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER |
                NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_FRAMECHANGED |
                NativeMethods.SWP_ASYNCWINDOWPOS);
        }
        catch (Exception ex)
        {
            Log.Write("Taskbar unghost failed: " + ex.Message);
        }
    }

    private static void HideTray()
    {
        try
        {
            foreach (IntPtr tray in TrayWindows())
            {
                GhostTray(tray);
                NativeMethods.ShowWindow(tray, NativeMethods.SW_HIDE);
            }
        }
        catch (Exception ex)
        {
            Log.Write("Taskbar hide failed: " + ex.Message);
        }
    }

    /// <summary>
    /// Shows every Explorer shell bar and verifies that it is really visible
    /// and no longer ghosted/click-through. Retries while Explorer is busy.
    /// </summary>
    private static bool ShowTray()
    {
        try
        {
            int lastCount = 0;
            for (int attempt = 0; attempt < 30; attempt++)
            {
                List<IntPtr> trays = TrayWindows();
                lastCount = trays.Count;
                if (trays.Count > 0)
                {
                    foreach (IntPtr tray in trays)
                    {
                        UnghostTray(tray);
                        if (!NativeMethods.IsWindowVisible(tray))
                            NativeMethods.ShowWindow(tray, NativeMethods.SW_SHOW);
                    }

                    if (trays.All(tray => NativeMethods.IsWindowVisible(tray) && !IsGhosted(tray)))
                        return true;
                }

                Thread.Sleep(50);
            }

            Log.Write($"Taskbar show could not be verified (trays={lastCount}).");
            return false;
        }
        catch (Exception ex)
        {
            Log.Write("Taskbar show failed: " + ex.Message);
            return false;
        }
    }

    /// <summary>
    /// Finds Explorer's own primary taskbar. While Nebula hosts the taskbar its
    /// own Shell_TrayWnd window is on top, so FindWindow would return the host
    /// instead of the shell bar that must be hidden, verified and restored.
    /// </summary>
    public static IntPtr FindPrimaryTray()
    {
        IntPtr explorer = IntPtr.Zero;
        IntPtr fallback = IntPtr.Zero;
        try
        {
            NativeMethods.EnumWindows((hwnd, _) =>
            {
                if (!HasClassName(hwnd, "Shell_TrayWnd"))
                    return true;

                NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
                string processName = "";
                try
                {
                    using Process process = Process.GetProcessById((int)pid);
                    processName = process.ProcessName;
                }
                catch
                {
                    // The process can disappear between enumeration and lookup.
                }

                if (processName.Equals("explorer", StringComparison.OrdinalIgnoreCase))
                {
                    explorer = hwnd;
                    return false;
                }

                if (fallback == IntPtr.Zero &&
                    pid != Environment.ProcessId &&
                    !processName.Equals("Nebula", StringComparison.OrdinalIgnoreCase) &&
                    !processName.Equals("Nebula.Watchdog", StringComparison.OrdinalIgnoreCase))
                {
                    fallback = hwnd;
                }

                return true;
            }, IntPtr.Zero);
        }
        catch (Exception ex)
        {
            Log.Write("Taskbar window lookup failed: " + ex.Message);
        }

        return explorer != IntPtr.Zero ? explorer : fallback;
    }

    /// <summary>
    /// Finds the primary taskbar and every secondary taskbar, so replacing the
    /// shell bar also works on multi-monitor setups.
    /// </summary>
    private static List<IntPtr> TrayWindows()
    {
        var handles = new List<IntPtr>();
        IntPtr primary = FindPrimaryTray();
        if (primary != IntPtr.Zero)
            handles.Add(primary);

        NativeMethods.EnumWindows((handle, _) =>
        {
            if (HasClassName(handle, "Shell_SecondaryTrayWnd"))
                handles.Add(handle);
            return true;
        }, IntPtr.Zero);

        return handles;
    }

    /// <summary>
    /// Confronta il nome della classe della finestra senza costruire una
    /// stringa: la guardia lo chiama su ogni finestra di primo livello a ogni
    /// tick, e centinaia di stringhe al secondo erano solo rifiuti per il GC.
    /// </summary>
    private static unsafe bool HasClassName(IntPtr hwnd, ReadOnlySpan<char> expected)
    {
        Span<char> buffer = stackalloc char[64];
        fixed (char* pointer = buffer)
        {
            int length = GetClassNameW(hwnd, pointer, buffer.Length);
            if (length <= 0 || length > expected.Length)
                return false;

            return buffer.Slice(0, length).SequenceEqual(expected);
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetClassNameW", SetLastError = true)]
    private static extern unsafe int GetClassNameW(IntPtr hWnd, char* lpClassName, int nMaxCount);

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Best effort cleanup.
        }
    }
}
