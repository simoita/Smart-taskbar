using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Nebula.Watchdog;

/// <summary>
/// Lives only as long as the Nebula process. If Nebula disappears for any reason
/// (including taskkill /F), this restores the shell taskbar instead of leaving the
/// user without one. It is intentionally dependency-free and does not use WPF.
/// </summary>
internal static class Program
{
    private const int Synchronize = 0x00100000;
    private const int Terminate = 0x0001;
    private const uint Infinite = 0xFFFFFFFF;
    private const uint WaitTimeout = 0x00000102;
    private const int SwShow = 5;
    private const uint AbmSetState = 0x0000000A;
    private const uint AbsAlwaysOnTop = 0x00000002;
    private const int GwlExStyle = -20;
    private const int WsExLayered = 0x00080000;
    private const int WsExTransparent = 0x00000020;
    private const uint LwaAlpha = 0x00000002;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;
    private const uint SwpAsyncWindowPos = 0x4000;

    private static readonly string StateDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Nebula");
    private static readonly string PendingPath = Path.Combine(StateDir, "taskbar.pending");
    private static readonly string TabsPendingPath = Path.Combine(StateDir, "tabs.pending");
    private static readonly string LogPath = Path.Combine(StateDir, "watchdog.log");

    [STAThread]
    private static void Main(string[] args)
    {
        try
        {
            if (args.Length < 2 || !int.TryParse(args[0], out int parentPid) || string.IsNullOrWhiteSpace(args[1]))
            {
                Log("watchdog started without a valid parent/session");
                return;
            }

            string session = args[1];
            int timeoutSeconds = 0;
            if (args.Length >= 3 && int.TryParse(args[2], out int parsedTimeout))
                timeoutSeconds = Math.Clamp(parsedTimeout, 5, 600);

            Log($"watchdog armed pid={parentPid} session={session[..Math.Min(8, session.Length)]}" +
                (timeoutSeconds > 0 ? $" timeout={timeoutSeconds}s" : ""));

            // Ricorda lo stato originale già all'avvio: se il file pendente
            // venisse cancellato o riscritto a metà proprio mentre il processo
            // muore, il ripristino ha comunque lo stato giusto da rimettere.
            int fallbackState = 0;
            for (int attempt = 0; attempt < 8; attempt++)
            {
                (string Session, int State)? initial = ReadPending();
                if (initial is not null)
                {
                    if (string.Equals(initial.Value.Session, session, StringComparison.Ordinal))
                        fallbackState = initial.Value.State & (int)AbsAlwaysOnTop;
                    break;
                }

                Thread.Sleep(50);
            }

            IntPtr handle = OpenProcess(Synchronize | Terminate, false, parentPid);
            if (handle != IntPtr.Zero)
            {
                try
                {
                    uint wait = timeoutSeconds > 0 ? (uint)(timeoutSeconds * 1000) : Infinite;
                    uint result = WaitForSingleObject(handle, wait);
                    if (result == WaitTimeout && timeoutSeconds > 0)
                    {
                        Log("selftest/emergency timeout reached; terminating the parent for a guaranteed restore");
                        TerminateProcess(handle, 3);
                        Thread.Sleep(120);
                    }
                }
                finally
                {
                    CloseHandle(handle);
                }
            }
            else
            {
                Log("parent handle unavailable; restoring immediately");
            }

            // Give a clean shutdown the chance to restore first.
            Thread.Sleep(180);
            RestoreTabs();
            RestorePending(session, fallbackState);
        }
        catch (Exception ex)
        {
            Log("watchdog failure: " + ex);
        }
    }

    private static void RestorePending(string session, int fallbackState)
    {
        (string Session, int State)? pending = ReadPending();
        if (pending is not null &&
            !string.Equals(pending.Value.Session, session, StringComparison.Ordinal))
        {
            Log("pending state belongs to another session; leaving it alone");
            return;
        }

        // A crash restore always leaves the bar on screen. Auto-hide would hide it
        // again and defeat the safety guarantee; keep the always-on-top bit only.
        // Se il file pendente manca (uscita pulita già avvenuta o file perso),
        // verifichiamo comunque che la taskbar di Explorer sia visibile e non
        // "fantasma": il ripristino è idempotente e non lascia mai l'utente senza barra.
        int state = pending is not null ? pending.Value.State : fallbackState;
        int visibleState = state & (int)AbsAlwaysOnTop;
        bool restored = RestoreTaskbar(visibleState);
        if (restored)
        {
            TryDeletePending();
            Log(pending is not null
                ? $"taskbar restored after parent exit (state={visibleState})"
                : $"taskbar verified visible after parent exit (state={visibleState})");
        }
        else
        {
            Log("taskbar restore could not be verified; pending state kept for the next start");
        }
    }

    private static void RestoreTabs()
    {
        for (int attempt = 0; attempt < 8; attempt++)
        {
            try
            {
                if (!File.Exists(TabsPendingPath))
                {
                    Log("no pending tab groups; nothing to restore");
                    return;
                }

                string[] lines = File.ReadAllLines(TabsPendingPath);
                if (lines.Length == 0 || !string.Equals(lines[0].Trim(), "NebulaTabs v1", StringComparison.Ordinal))
                {
                    Log("tabs.pending has an unknown format; leaving it for the app");
                    return;
                }

                int restored = 0;
                int failed = 0;
                foreach (string line in lines.Skip(1))
                {
                    if (!TryParseTab(line, out IntPtr hwnd, out WindowPlacement placement))
                        continue;

                    if (!IsWindow(hwnd))
                        continue;

                    placement.length = Marshal.SizeOf<WindowPlacement>();
                    bool placed = SetWindowPlacement(hwnd, ref placement);
                    if (!placed || !IsWindowVisible(hwnd))
                    {
                        // SetWindowPlacement can report success yet leave a window
                        // hidden (observed with a member that was foreground at kill).
                        ShowWindow(hwnd, SwShow);
                    }

                    if (IsWindowVisible(hwnd))
                        restored++;
                    else
                        failed++;
                }

                if (failed == 0)
                {
                    try { File.Delete(TabsPendingPath); }
                    catch { }
                }

                Log($"restored {restored} grouped window(s) after parent exit" +
                    (failed > 0 ? $"; {failed} could not be restored" : ""));
                return;
            }
            catch (IOException)
            {
                Thread.Sleep(50);
            }
            catch (Exception ex)
            {
                Log("tab restore failure: " + ex.Message);
                return;
            }
        }
    }

    private static bool TryParseTab(string line, out IntPtr hwnd, out WindowPlacement placement)
    {
        hwnd = IntPtr.Zero;
        placement = default;
        string[] parts = line.Split('|');
        if (parts.Length < 12 || parts[0] != "window")
            return false;

        if (!long.TryParse(parts[1], out long handle) ||
            !int.TryParse(parts[2], out int flags) ||
            !int.TryParse(parts[3], out int show))
            return false;

        int[] rest = new int[8];
        for (int i = 0; i < rest.Length; i++)
        {
            if (!int.TryParse(parts[i + 4], out rest[i]))
                return false;
        }

        placement = new WindowPlacement
        {
            length = Marshal.SizeOf<WindowPlacement>(),
            flags = flags,
            showCmd = show,
            ptMinPosition = new Point { X = rest[0], Y = rest[1] },
            ptMaxPosition = new Point { X = rest[2], Y = rest[3] },
            rcNormalPosition = new SmallRect
            {
                Left = rest[4],
                Top = rest[5],
                Right = rest[6],
                Bottom = rest[7]
            }
        };
        hwnd = (IntPtr)handle;
        return true;
    }

    private static (string Session, int State)? ReadPending()
    {
        for (int attempt = 0; attempt < 8; attempt++)
        {
            try
            {
                if (!File.Exists(PendingPath))
                    return null;

                string[] lines = File.ReadAllLines(PendingPath);
                if (lines.Length >= 2)
                {
                    string session = lines[0].Trim();
                    if (int.TryParse(lines[1].Trim(), out int state))
                        return (session, state);
                }
                else if (lines.Length == 1 && int.TryParse(lines[0].Trim(), out int oldState))
                {
                    // Compatibility with the pre-watchdog single-value file.
                    return ("legacy", oldState);
                }
            }
            catch (IOException)
            {
                // The app may still be writing the file.
            }

            Thread.Sleep(50);
        }

        return null;
    }

    private static bool RestoreTaskbar(int state)
    {
        // Explorer può essere a metà riavvio: si riprova abbastanza a lungo da
        // aspettare la nuova Shell_TrayWnd senza rinunciare al ripristino.
        for (int attempt = 0; attempt < 40; attempt++)
        {
            List<IntPtr> trays = TrayWindows();
            int restored = 0;
            foreach (IntPtr tray in trays)
            {
                // La barra può essere ancora "fantasma" (layered, alpha 0,
                // click-through): prima si rimette normale, poi si toglie
                // l'auto-hide e si mostra.
                Unghost(tray);
                SetState(tray, state);
                if (!IsWindowVisible(tray))
                    ShowWindow(tray, SwShow);
                if (IsWindowVisible(tray) && !IsGhosted(tray))
                    restored++;
            }

            if (trays.Count > 0 && restored == trays.Count)
                return true;

            Thread.Sleep(150);
        }

        return false;
    }

    /// <summary>
    /// Explorer's primary taskbar. While Nebula is alive it also owns a hidden
    /// Shell_TrayWnd window (the taskbar host): that window is not the taskbar
    /// to restore, so it is skipped here as well.
    /// </summary>
    private static IntPtr FindPrimaryTray()
    {
        IntPtr explorer = IntPtr.Zero;
        IntPtr fallback = IntPtr.Zero;
        EnumWindows((hwnd, _) =>
        {
            var name = new StringBuilder(64);
            if (GetClassName(hwnd, name, name.Capacity) == 0 ||
                !string.Equals(name.ToString(), "Shell_TrayWnd", StringComparison.Ordinal))
                return true;

            GetWindowThreadProcessId(hwnd, out uint pid);
            string processName = "";
            try
            {
                using Process process = Process.GetProcessById((int)pid);
                processName = process.ProcessName;
            }
            catch
            {
                // Process already gone: keep the window out of the fallback.
            }

            if (processName.Equals("explorer", StringComparison.OrdinalIgnoreCase))
            {
                explorer = hwnd;
                return false;
            }

            if (fallback == IntPtr.Zero &&
                !processName.Equals("Nebula", StringComparison.OrdinalIgnoreCase) &&
                !processName.Equals("Nebula.Watchdog", StringComparison.OrdinalIgnoreCase))
            {
                fallback = hwnd;
            }

            return true;
        }, IntPtr.Zero);

        return explorer != IntPtr.Zero ? explorer : fallback;
    }

    private static List<IntPtr> TrayWindows()
    {
        var handles = new List<IntPtr>();
        IntPtr primary = FindPrimaryTray();
        if (primary != IntPtr.Zero)
            handles.Add(primary);

        EnumWindows((handle, _) =>
        {
            var name = new StringBuilder(64);
            GetClassName(handle, name, name.Capacity);
            if (string.Equals(name.ToString(), "Shell_SecondaryTrayWnd", StringComparison.Ordinal))
                handles.Add(handle);
            return true;
        }, IntPtr.Zero);

        return handles;
    }

    private static void Unghost(IntPtr tray)
    {
        try
        {
            long style = GetWindowLongPtr(tray, GwlExStyle).ToInt64();
            const long ghost = WsExLayered | WsExTransparent;
            if ((style & ghost) == 0)
                return;

            if ((style & WsExLayered) != 0)
                SetLayeredWindowAttributes(tray, 0, 255, LwaAlpha);
            SetWindowLongPtr(tray, GwlExStyle, (IntPtr)(style & ~ghost));
            SetWindowPos(tray, IntPtr.Zero, 0, 0, 0, 0,
                SwpNoSize | SwpNoMove | SwpNoZOrder | SwpNoActivate |
                SwpFrameChanged | SwpAsyncWindowPos);
        }
        catch
        {
            // Best effort: the show attempt below is still made.
        }
    }

    private static bool IsGhosted(IntPtr tray)
    {
        try
        {
            if (tray == IntPtr.Zero || !IsWindow(tray))
                return false;

            long style = GetWindowLongPtr(tray, GwlExStyle).ToInt64();
            const long ghost = WsExLayered | WsExTransparent;
            if ((style & ghost) != ghost)
                return false;

            if (!GetLayeredWindowAttributes(tray, out _, out byte alpha, out uint flags))
                return false;

            return alpha == 0 && (flags & LwaAlpha) != 0;
        }
        catch
        {
            return false;
        }
    }

    private static void SetState(IntPtr tray, int state)
    {
        var data = new AppBarData
        {
            cbSize = Marshal.SizeOf<AppBarData>(),
            hWnd = tray,
            lParam = (IntPtr)state
        };
        SHAppBarMessage(AbmSetState, ref data);
    }

    private static void TryDeletePending()
    {
        try
        {
            if (File.Exists(PendingPath))
                File.Delete(PendingPath);
        }
        catch
        {
            // The next launch also performs recovery.
        }
    }

    private static void Log(string message)
    {
        try
        {
            Directory.CreateDirectory(StateDir);
            File.AppendAllText(LogPath,
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}");
        }
        catch
        {
            // Never let logging prevent a restore.
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AppBarData
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uCallbackMessage;
        public uint uEdge;
        public Rect rc;
        public IntPtr lParam;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SmallRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPlacement
    {
        public int length;
        public int flags;
        public int showCmd;
        public Point ptMinPosition;
        public Point ptMaxPosition;
        public SmallRect rcNormalPosition;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(int access, bool inherit, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(IntPtr handle, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int command);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder className, int maxCount);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetLayeredWindowAttributes(IntPtr hWnd, uint crKey, byte bAlpha, uint dwFlags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetLayeredWindowAttributes(IntPtr hWnd, out uint pcrKey, out byte pbAlpha, out uint pdwFlags);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
        int x, int y, int cx, int cy, uint flags);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPlacement(IntPtr hWnd, ref WindowPlacement placement);

    [DllImport("shell32.dll")]
    private static extern IntPtr SHAppBarMessage(uint message, ref AppBarData data);
}
