using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using Nebula.Interop;

namespace Nebula.Services;

public enum TrayClickKind
{
    Left,
    DoubleClick,
    Right
}

/// <summary>One notification-area icon shown in the Nebula bar.</summary>
public sealed record TrayIconSnapshot(
    string Id,
    string Tooltip,
    BitmapSource? Icon,
    bool Promoted,
    bool Hidden);

/// <summary>
/// Hosts the notification area while Nebula replaces the Windows taskbar.
///
/// Applications do not talk to "the taskbar": Shell_NotifyIcon sends its data
/// to the first top-level window of class Shell_TrayWnd. This service creates
/// such a window above Explorer's (which stays hidden) and keeps it there.
/// Every notification message is parsed for the Nebula bar and forwarded
/// unchanged to Explorer's real tray, so Explorer's record stays complete and
/// Windows takes over without gaps when Nebula stops. AppBar and private
/// taskbar messages are forwarded to Explorer too.
///
/// The host window lives in a small dedicated thread with its own message
/// loop, so forwarding to Explorer can never block the WPF interface.
/// </summary>
public sealed class TaskbarTrayHost : IDisposable
{
    private const uint WmCopyData = 0x004A;
    private const uint WmClose = 0x0010;
    private const uint WmCommand = 0x0111;
    private const uint WmTimer = 0x0113;
    private const uint WmSysCommand = 0x0112;
    private const uint WmApp = 0x8000;
    private const uint WmQuitHost = WmApp + 0x51;
    private const uint ScTaskList = 0xF130;
    private const uint SmtoAbortIfHung = 0x0002;
    private const uint MsgFltAllow = 1;
    private const uint ForwardTimeoutMs = 800;

    private const int KeepTimerId = 1;
    private const uint TickMilliseconds = 250;
    private const int PreferencesEveryTicks = 12;

    private const uint TraySignature = 0x34753423;
    private const int CopyDataNotifyIcon = 1;
    private const uint NifMessage = 0x01;
    private const uint NifIcon = 0x02;
    private const uint NifTip = 0x04;
    private const uint NifState = 0x08;
    private const uint NifGuid = 0x20;
    private const uint NisHidden = 0x01;
    private const int NimAdd = 0;
    private const int NimModify = 1;
    private const int NimDelete = 2;
    private const int NimSetFocus = 3;
    private const int NimSetVersion = 4;

    private const uint NinSelect = 0x0400;
    private const uint WmContextMenu = 0x007B;
    private const uint WmLButtonDown = 0x0201;
    private const uint WmLButtonUp = 0x0202;
    private const uint WmLButtonDblClk = 0x0203;
    private const uint WmRButtonDown = 0x0204;
    private const uint WmRButtonUp = 0x0205;

    private const int IndexSignature = 0;
    private const int IndexOperation = 4;
    private const int IndexNid = 8;
    private const int IndexHwnd = IndexNid + 4;
    private const int IndexId = IndexNid + 8;
    private const int IndexFlags = IndexNid + 12;
    private const int IndexCallback = IndexNid + 16;
    private const int IndexIcon = IndexNid + 20;
    private const int IndexTip = IndexNid + 24;
    private const int TipCharacters = 128;
    private const int IndexState = IndexNid + 280;
    private const int IndexStateMask = IndexNid + 284;
    private const int IndexVersion = IndexNid + 800;
    private const int IndexGuid = IndexNid + 936;

    private static readonly object RegistrationLock = new();
    private static bool _classesRegistered;
    private static TaskbarTrayHost? _active;

    private static readonly WndProcDelegate HostProcDelegate = HostWindowProc;
    private static readonly WndProcDelegate ControlProcDelegate = ControlWindowProc;
    private static readonly WndProcDelegate ChildProcDelegate = ChildWindowProc;

    private readonly object _sync = new();
    private readonly List<TrayIconState> _icons = new();

    private Thread? _thread;
    private ManualResetEventSlim? _ready;
    private IntPtr _controlHandle;
    private IntPtr _hostHandle;
    private volatile bool _stopRequested;
    private bool _disposed;
    private TrayPreferences _preferences = TrayPreferences.AllVisible;
    private int _tickCount;
    private string _lastSignature = "";

    public event Action<IReadOnlyList<TrayIconSnapshot>>? IconsChanged;

    /// <summary>Window handle of Nebula's Shell_TrayWnd host, or zero.</summary>
    public IntPtr HostHandle
    {
        get
        {
            lock (_sync)
                return _hostHandle;
        }
    }

    public bool IsRunning => _thread is { IsAlive: true };

    public void Start()
    {
        if (_disposed)
            return;

        lock (_sync)
        {
            if (_thread is { IsAlive: true })
                return;

            _stopRequested = false;
            _ready = new ManualResetEventSlim(false);
            _thread = new Thread(HostThreadMain)
            {
                IsBackground = true,
                Name = "NebulaTaskbarTrayHost"
            };
            _thread.Start();
        }

        _ready?.Wait(2000);
    }

    public void Stop()
    {
        Thread? thread;
        lock (_sync)
            thread = _thread;

        if (thread is null)
            return;

        _stopRequested = true;
        IntPtr control = _controlHandle;
        if (control != IntPtr.Zero)
            PostMessage(control, WmQuitHost, IntPtr.Zero, IntPtr.Zero);

        if (!thread.Join(3000))
            Log.Write("Taskbar tray host did not stop in time.");

        lock (_sync)
        {
            if (!thread.IsAlive)
            {
                _thread = null;
                _ready = null;
            }
        }

        Publish(Array.Empty<TrayIconSnapshot>());
    }

    /// <summary>
    /// Sends a click to the application that owns the icon, in the same shape
    /// the notification area would send. Returns false if the icon is unknown
    /// or the application registered no callback message.
    /// </summary>
    public bool Activate(string id, TrayClickKind click)
    {
        IntPtr hwnd;
        uint callback;
        uint version;
        uint uid;
        uint pid;
        lock (_sync)
        {
            TrayIconState? icon = _icons.Find(item => item.Key == id);
            if (icon is null || icon.Callback == 0 || icon.Hwnd == 0)
                return false;

            hwnd = (IntPtr)(long)icon.Hwnd;
            callback = icon.Callback;
            version = icon.Version;
            uid = icon.Uid;
            pid = icon.Pid;
        }

        if (!IsWindow(hwnd))
            return false;

        var cursor = new POINT();
        GetCursorPos(ref cursor);
        if (pid != 0)
            AllowSetForegroundWindow((int)pid);

        foreach ((uint wParam, uint lParam) in ClickParameters(version, uid, click, cursor.X, cursor.Y))
            PostMessage(hwnd, callback, (IntPtr)(long)wParam, (IntPtr)(long)lParam);

        return true;
    }

    /// <summary>
    /// wParam/lParam of every callback message the notification area sends for
    /// a click, per NOTIFYICON_VERSION. Version 4 packs the cursor position in
    /// wParam and the event plus icon id in lParam; older versions send the id
    /// and the bare event.
    /// </summary>
    internal static IReadOnlyList<(uint WParam, uint LParam)> ClickParameters(
        uint version, uint uid, TrayClickKind click, int x, int y)
    {
        var events = new List<uint>();
        switch (click)
        {
            case TrayClickKind.Left:
                events.Add(WmLButtonDown);
                events.Add(WmLButtonUp);
                if (version >= 3)
                    events.Add(NinSelect);
                break;
            case TrayClickKind.DoubleClick:
                events.Add(WmLButtonDown);
                events.Add(WmLButtonDblClk);
                events.Add(WmLButtonUp);
                break;
            case TrayClickKind.Right:
                events.Add(WmRButtonDown);
                events.Add(WmRButtonUp);
                if (version >= 3)
                    events.Add(WmContextMenu);
                break;
        }

        var result = new List<(uint, uint)>(events.Count);
        foreach (uint eventId in events)
        {
            if (version > 3)
            {
                uint packedPoint = ((uint)(ushort)y << 16) | (ushort)x;
                uint packedEvent = (eventId & 0xFFFF) | ((uid & 0xFFFF) << 16);
                result.Add((packedPoint, packedEvent));
            }
            else
            {
                result.Add((uid, eventId));
            }
        }

        return result;
    }

    /// <summary>Parses the marshalled Shell_NotifyIcon payload.</summary>
    internal readonly record struct TrayWireMessage(
        int Operation,
        uint Hwnd,
        uint Id,
        uint Flags,
        uint Callback,
        uint Icon,
        string Tip,
        uint State,
        uint StateMask,
        uint Version,
        byte[] Guid)
    {
        public bool IsGuidIcon => (Flags & NifGuid) != 0 && Guid.Any(value => value != 0);

        public string Key => IsGuidIcon
            ? "g:" + Convert.ToHexString(Guid)
            : $"w:{Hwnd}:{Id}";
    }

    internal static bool TryParseTrayMessage(byte[] data, out TrayWireMessage message)
    {
        message = default;
        if (data.Length < IndexIcon + 4 || ReadUInt32(data, IndexSignature) != TraySignature)
            return false;

        int operation = (int)ReadUInt32(data, IndexOperation);
        if (operation is < NimAdd or > NimSetVersion)
            return false;

        uint flags = ReadUInt32(data, IndexFlags);
        var tip = new StringBuilder(TipCharacters);
        for (int index = 0; index < TipCharacters; index++)
        {
            int offset = IndexTip + index * 2;
            if (offset + 1 >= data.Length)
                break;
            char character = (char)(data[offset] | (data[offset + 1] << 8));
            if (character == '\0')
                break;
            tip.Append(character);
        }

        var guid = new byte[16];
        if (data.Length >= IndexGuid + 16)
            Array.Copy(data, IndexGuid, guid, 0, 16);

        message = new TrayWireMessage(
            operation,
            ReadUInt32(data, IndexHwnd),
            ReadUInt32(data, IndexId),
            flags,
            ReadUInt32OrZero(data, IndexCallback),
            ReadUInt32OrZero(data, IndexIcon),
            tip.ToString(),
            ReadUInt32OrZero(data, IndexState),
            ReadUInt32OrZero(data, IndexStateMask),
            ReadUInt32OrZero(data, IndexVersion),
            guid);
        return true;
    }

    private static uint ReadUInt32(byte[] data, int offset) =>
        (uint)(data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16) | (data[offset + 3] << 24));

    private static uint ReadUInt32OrZero(byte[] data, int offset) =>
        offset >= 0 && offset + 4 <= data.Length ? ReadUInt32(data, offset) : 0;

    private void HostThreadMain()
    {
        try
        {
            if (!EnsureClassesRegistered())
                return;

            IntPtr module = GetModuleHandle(null);
            Volatile.Write(ref _active, this);
            IntPtr control = CreateWindowEx(
                0, "NebulaTrayHostControl", "", WsPopup, 0, 0, 1, 1,
                IntPtr.Zero, IntPtr.Zero, module, IntPtr.Zero);
            if (control == IntPtr.Zero)
            {
                Log.Write("Taskbar tray host control window could not be created.");
                return;
            }

            lock (_sync)
                _controlHandle = control;

            SetTimer(control, (IntPtr)KeepTimerId, TickMilliseconds, IntPtr.Zero);
            _ready?.Set();
            Tick();

            while (GetMessage(out MSG message, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref message);
                DispatchMessage(ref message);
            }
        }
        catch (Exception ex)
        {
            Log.Write("Taskbar tray host failed: " + ex.Message);
        }
        finally
        {
            CleanupHost();
            lock (_sync)
                _controlHandle = IntPtr.Zero;

            if (ReferenceEquals(Volatile.Read(ref _active), this))
                Volatile.Write(ref _active, null);

            _ready?.Set();
            Publish(Array.Empty<TrayIconSnapshot>());
        }
    }

    private static bool EnsureClassesRegistered()
    {
        lock (RegistrationLock)
        {
            if (_classesRegistered)
                return true;

            IntPtr module = GetModuleHandle(null);
            if (!RegisterWindowClass("NebulaTrayHostControl", ControlProcDelegate, module) ||
                !RegisterWindowClass("Shell_TrayWnd", HostProcDelegate, module) ||
                !RegisterWindowClass("TrayNotifyWnd", ChildProcDelegate, module))
                return false;

            _classesRegistered = true;
            return true;
        }
    }

    private static bool RegisterWindowClass(string name, WndProcDelegate proc, IntPtr module)
    {
        var windowClass = new WNDCLASS
        {
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(proc),
            hInstance = module,
            lpszClassName = name
        };

        if (RegisterClass(ref windowClass) != 0)
            return true;

        int error = Marshal.GetLastWin32Error();
        if (error == 1410) // ERROR_CLASS_ALREADY_EXISTS: registered for this process already.
            return true;

        Log.Write($"Taskbar tray host class '{name}' could not be registered (error {error}).");
        return false;
    }

    private static IntPtr ControlWindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        TaskbarTrayHost? host = Volatile.Read(ref _active);
        if (host is not null)
            return host.OnControlMessage(hwnd, msg, wParam, lParam);
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private static IntPtr ChildWindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam) =>
        DefWindowProc(hwnd, msg, wParam, lParam);

    private static IntPtr HostWindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        TaskbarTrayHost? host = Volatile.Read(ref _active);
        if (host is not null)
            return host.OnHostMessage(hwnd, msg, wParam, lParam);
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private IntPtr OnControlMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WmQuitHost)
        {
            PostQuitMessage(0);
            return IntPtr.Zero;
        }

        if (msg == WmTimer && wParam.ToInt64() == KeepTimerId)
        {
            Tick();
            return IntPtr.Zero;
        }

        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private void Tick()
    {
        if (_stopRequested)
        {
            PostQuitMessage(0);
            return;
        }

        IntPtr explorer = NativeTaskbarController.FindPrimaryTray();
        IntPtr host = HostHandle;
        if (explorer == IntPtr.Zero)
        {
            if (host != IntPtr.Zero)
            {
                DestroyHost();
                ClearIconsAndPublish();
            }

            return;
        }

        if (host == IntPtr.Zero)
        {
            if (!CreateHost(explorer))
                return;

            _preferences = ReadPreferences();
            _tickCount = 0;
            BroadcastTaskbarCreated(explorer);
            PublishSnapshot();
            return;
        }

        // The lookup behind Shell_NotifyIcon uses z-order: ours must stay first.
        if (FindWindow("Shell_TrayWnd", null) != host)
            PositionHost(host, explorer);

        bool changed = false;
        changed |= PruneDeadIcons();

        _tickCount++;
        if (_tickCount % PreferencesEveryTicks == 0)
        {
            TrayPreferences preferences = ReadPreferences();
            _preferences = preferences;
            lock (_sync)
            {
                foreach (TrayIconState icon in _icons)
                {
                    bool promoted = preferences.Promotes(icon);
                    if (promoted != icon.Promoted)
                    {
                        icon.Promoted = promoted;
                        changed = true;
                    }
                }
            }
        }

        if (changed)
            PublishSnapshot();
    }

    private bool CreateHost(IntPtr explorer)
    {
        IntPtr module = GetModuleHandle(null);
        IntPtr host = CreateWindowEx(
            WsExToolWindow | WsExTopMost | WsExNoActivate,
            "Shell_TrayWnd",
            "Nebula Taskbar Host",
            WsPopup,
            0, 0, 1, 1,
            IntPtr.Zero, IntPtr.Zero, module, IntPtr.Zero);
        if (host == IntPtr.Zero)
        {
            Log.Write("Taskbar tray host window could not be created.");
            return false;
        }

        CreateWindowEx(
            0, "TrayNotifyWnd", "", WsChild, 0, 0, 1, 1,
            host, IntPtr.Zero, module, IntPtr.Zero);

        // Nebula runs elevated while ordinary applications do not: UIPI would
        // silently drop their WM_COPYDATA icon messages without this filter.
        ChangeWindowMessageFilterEx(host, WmCopyData, MsgFltAllow, IntPtr.Zero);
        uint taskbarCreated = RegisterWindowMessage("TaskbarCreated");
        if (taskbarCreated != 0)
            ChangeWindowMessageFilterEx(host, taskbarCreated, MsgFltAllow, IntPtr.Zero);

        // ITaskbarList::HrInit reads the TaskbandHWND property of the first
        // Shell_TrayWnd. Mirror Explorer's value so taskbar progress and
        // thumbnail APIs keep working while Explorer's bar is hidden.
        IntPtr taskband = GetProp(explorer, "TaskbandHWND");
        if (taskband != IntPtr.Zero)
            SetProp(host, "TaskbandHWND", taskband);

        // Prima si porta in cima alla pila (è il primo Shell_TrayWnd che Windows
        // cerca per Shell_NotifyIcon), poi si pubblica l'handle: chi aspetta
        // HostHandle non deve mai vedere un host non ancora posizionato.
        PositionHost(host, explorer);
        lock (_sync)
            _hostHandle = host;

        Log.Write("Taskbar host created: Nebula now receives notification-area icons and AppBar messages.");
        return true;
    }

    private void DestroyHost()
    {
        IntPtr host;
        lock (_sync)
        {
            host = _hostHandle;
            _hostHandle = IntPtr.Zero;
        }

        if (host != IntPtr.Zero)
            DestroyWindow(host);
    }

    private void CleanupHost()
    {
        DestroyHost();
        lock (_sync)
            _icons.Clear();
        _lastSignature = "";
    }

    private void ClearIconsAndPublish()
    {
        lock (_sync)
            _icons.Clear();
        _lastSignature = "";
        Publish(Array.Empty<TrayIconSnapshot>());
    }

    private static void PositionHost(IntPtr host, IntPtr explorer)
    {
        // The host stays hidden; its rectangle only tells applications where
        // the taskbar is. Use the monitor's bottom strip so flyouts that line
        // up with the taskbar land at the bar instead of an auto-hidden rect.
        int left = 0, top = 0, width = 1, height = 1;
        IntPtr monitor = MonitorFromWindow(explorer, 2);
        var info = new NativeMethods.MONITORINFO
        {
            cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>()
        };
        if (monitor != IntPtr.Zero && NativeMethods.GetMonitorInfo(monitor, ref info))
        {
            width = Math.Max(1, info.rcMonitor.Right - info.rcMonitor.Left);
            height = Math.Max(32, (int)Math.Round(48 * GetDpiForWindow(explorer) / 96.0));
            left = info.rcMonitor.Left;
            top = info.rcMonitor.Bottom - height;
        }
        else if (GetWindowRect(explorer, out NativeMethods.RECT rect))
        {
            left = rect.Left;
            top = rect.Top;
            width = Math.Max(1, rect.Right - rect.Left);
            height = Math.Max(1, rect.Bottom - rect.Top);
        }

        SetWindowPos(host, (IntPtr)(-1), left, top, width, height, SwpNoActivate);
    }

    private static void BroadcastTaskbarCreated(IntPtr explorer)
    {
        uint message = RegisterWindowMessage("TaskbarCreated");
        if (message == 0)
            return;

        int self = Environment.ProcessId;
        GetWindowThreadProcessId(explorer, out uint explorerPid);
        EnumWindows((hwnd, _) =>
        {
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid != self && pid != explorerPid)
                SendNotifyMessage(hwnd, message, IntPtr.Zero, IntPtr.Zero);
            return true;
        }, IntPtr.Zero);
    }

    private IntPtr OnHostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WmCopyData:
                return OnCopyData(wParam, lParam);
            case WmClose:
                // A forced close request aimed at the process must not take the
                // taskbar host down while the application is still running.
                return IntPtr.Zero;
            case WmCommand:
                ForwardOrPost(msg, wParam, lParam);
                return IntPtr.Zero;
            case WmSysCommand when ((uint)wParam.ToInt64() & 0xFFF0) == ScTaskList:
                ForwardOrPost(msg, wParam, lParam);
                return IntPtr.Zero;
        }

        // Private taskbar messages (WM_USER .. 0xBFFF) are Explorer's business.
        if (msg >= 0x0400 && msg < 0xC000)
        {
            ForwardOrPost(msg, wParam, lParam);
            return IntPtr.Zero;
        }

        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private static void ForwardOrPost(uint msg, IntPtr wParam, IntPtr lParam)
    {
        IntPtr explorer = NativeTaskbarController.FindPrimaryTray();
        if (explorer == IntPtr.Zero)
            return;

        if (InSendMessage())
            Forward(msg, wParam, lParam);
        else
            PostMessage(explorer, msg, wParam, lParam);
    }

    private IntPtr OnCopyData(IntPtr wParam, IntPtr lParam)
    {
        IntPtr answer = Forward(WmCopyData, wParam, lParam);
        if (lParam == IntPtr.Zero)
            return answer;

        COPYDATASTRUCT data;
        try
        {
            data = Marshal.PtrToStructure<COPYDATASTRUCT>(lParam);
        }
        catch
        {
            return answer;
        }

        if (data.dwData != (IntPtr)CopyDataNotifyIcon || data.lpData == IntPtr.Zero || data.cbData < 32)
            return answer;

        var blob = new byte[Math.Min(data.cbData, 4096)];
        try
        {
            Marshal.Copy(data.lpData, blob, 0, blob.Length);
        }
        catch
        {
            return answer;
        }

        if (!TryParseTrayMessage(blob, out TrayWireMessage message))
            return answer;

        bool handled = true;
        try
        {
            bool changed = ApplyMessage(message);
            if (changed)
                PublishSnapshot();
        }
        catch (Exception ex)
        {
            Log.Write("Taskbar tray icon handling failed: " + ex.Message);
        }

        if (message.Operation == NimAdd && answer == IntPtr.Zero)
        {
            // Explorer already has this icon: an application that re-adds its
            // icons after TaskbarCreated would be told the add failed. Retry as
            // a modify so Explorer keeps the record current too.
            try
            {
                blob[IndexOperation] = NimModify;
                var retry = new COPYDATASTRUCT
                {
                    dwData = (IntPtr)CopyDataNotifyIcon,
                    cbData = blob.Length,
                    lpData = Marshal.AllocHGlobal(blob.Length)
                };
                try
                {
                    Marshal.Copy(blob, 0, retry.lpData, blob.Length);
                    ForwardCopyData(retry, wParam);
                }
                finally
                {
                    Marshal.FreeHGlobal(retry.lpData);
                }
            }
            catch
            {
                // Explorer remains the secondary copy; Nebula already has the icon.
            }
        }

        return handled ? (IntPtr)1 : answer;
    }

    private static IntPtr ForwardCopyData(COPYDATASTRUCT data, IntPtr wParam)
    {
        IntPtr explorer = NativeTaskbarController.FindPrimaryTray();
        if (explorer == IntPtr.Zero)
            return IntPtr.Zero;

        IntPtr buffer = Marshal.AllocHGlobal(Marshal.SizeOf<COPYDATASTRUCT>());
        try
        {
            Marshal.StructureToPtr(data, buffer, false);
            IntPtr ok = SendMessageTimeout(
                explorer, WmCopyData, wParam, buffer, SmtoAbortIfHung, ForwardTimeoutMs, out IntPtr result);
            return ok == IntPtr.Zero ? IntPtr.Zero : result;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static IntPtr Forward(uint msg, IntPtr wParam, IntPtr lParam)
    {
        IntPtr explorer = NativeTaskbarController.FindPrimaryTray();
        if (explorer == IntPtr.Zero)
            return IntPtr.Zero;

        IntPtr ok = SendMessageTimeout(
            explorer, msg, wParam, lParam, SmtoAbortIfHung, ForwardTimeoutMs, out IntPtr result);
        return ok == IntPtr.Zero ? IntPtr.Zero : result;
    }

    private bool ApplyMessage(TrayWireMessage message)
    {
        string key = message.Key;
        bool changed = false;
        lock (_sync)
        {
            int index = _icons.FindIndex(icon => icon.Key == key);
            switch (message.Operation)
            {
                case NimDelete:
                    if (index >= 0)
                    {
                        _icons.RemoveAt(index);
                        changed = true;
                    }

                    break;

                case NimSetVersion:
                    if (index >= 0)
                        _icons[index].Version = message.Version;
                    break;

                case NimSetFocus:
                    break;

                case NimAdd:
                case NimModify:
                    TrayIconState icon;
                    if (index < 0)
                    {
                        icon = new TrayIconState
                        {
                            Key = key,
                            Hwnd = message.Hwnd,
                            Uid = message.Id,
                            Guid = message.Guid,
                            Promoted = true
                        };
                        _icons.Add(icon);
                        index = _icons.Count - 1;
                        changed = true;
                    }
                    else
                    {
                        icon = _icons[index];
                    }

                    if (icon.Hwnd != message.Hwnd || icon.Uid != message.Id)
                    {
                        icon.Hwnd = message.Hwnd;
                        icon.Uid = message.Id;
                        changed = true;
                    }

                    if ((message.Flags & NifMessage) != 0 && icon.Callback != message.Callback)
                    {
                        icon.Callback = message.Callback;
                        changed = true;
                    }

                    if ((message.Flags & NifIcon) != 0 && message.Icon != 0)
                    {
                        // While WM_COPYDATA is handled the sender waits for our
                        // answer, so the icon handle is still valid here.
                        BitmapSource? image = RenderIcon((IntPtr)(long)message.Icon);
                        if (image is not null)
                        {
                            icon.Image = image;
                            icon.ImageVersion++;
                            changed = true;
                        }
                    }

                    if ((message.Flags & NifTip) != 0)
                    {
                        string tip = CleanTip(message.Tip);
                        if (!string.Equals(icon.Tip, tip, StringComparison.Ordinal))
                        {
                            icon.Tip = tip;
                            changed = true;
                        }
                    }

                    if ((message.Flags & NifState) != 0 && (message.StateMask & NisHidden) != 0)
                    {
                        bool hidden = (message.State & NisHidden) != 0;
                        if (icon.Hidden != hidden)
                        {
                            icon.Hidden = hidden;
                            changed = true;
                        }
                    }

                    if (icon.Hwnd != 0 && string.IsNullOrEmpty(icon.ExeLower))
                    {
                        ResolveOwner(icon);
                    }

                    bool promoted = _preferences.Promotes(icon);
                    if (icon.Promoted != promoted)
                    {
                        icon.Promoted = promoted;
                        changed = true;
                    }

                    break;
            }
        }

        return changed;
    }

    private bool PruneDeadIcons()
    {
        bool changed = false;
        lock (_sync)
        {
            for (int index = _icons.Count - 1; index >= 0; index--)
            {
                if (!IsWindow((IntPtr)(long)_icons[index].Hwnd))
                {
                    _icons.RemoveAt(index);
                    changed = true;
                }
            }
        }

        return changed;
    }

    private void PublishSnapshot()
    {
        var snapshot = new List<TrayIconSnapshot>();
        var signature = new StringBuilder();
        lock (_sync)
        {
            foreach (TrayIconState icon in _icons)
            {
                if (icon.Hidden || icon.Image is null)
                    continue;

                string tooltip = TooltipFor(icon);
                snapshot.Add(new TrayIconSnapshot(icon.Key, tooltip, icon.Image, icon.Promoted, icon.Hidden));
                signature.Append(icon.Key).Append('|')
                    .Append(icon.Promoted ? '1' : '0').Append('|')
                    .Append(icon.ImageVersion).Append('|')
                    .Append(tooltip).Append('\n');
            }
        }

        string value = signature.ToString();
        if (string.Equals(value, _lastSignature, StringComparison.Ordinal))
            return;

        _lastSignature = value;
        Publish(snapshot);
    }

    private void Publish(IReadOnlyList<TrayIconSnapshot> snapshot)
    {
        Dispatcher? dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                try { IconsChanged?.Invoke(snapshot); }
                catch (Exception ex) { Log.Write("Taskbar tray UI update failed: " + ex.Message); }
            }));
            return;
        }

        try { IconsChanged?.Invoke(snapshot); }
        catch (Exception ex) { Log.Write("Taskbar tray UI update failed: " + ex.Message); }
    }

    private static string TooltipFor(TrayIconState icon)
    {
        if (!string.IsNullOrWhiteSpace(icon.Tip))
            return icon.Tip;
        if (!string.IsNullOrWhiteSpace(icon.ProcessName))
            return icon.ProcessName;
        return "App";
    }

    private static string CleanTip(string tip)
    {
        if (string.IsNullOrWhiteSpace(tip))
            return "";
        string clean = tip.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return clean.Length <= 127 ? clean : clean[..127].TrimEnd();
    }

    private static void ResolveOwner(TrayIconState icon)
    {
        GetWindowThreadProcessId((IntPtr)(long)icon.Hwnd, out uint pid);
        icon.Pid = pid;
        if (pid == 0)
            return;

        string? path = null;
        IntPtr process = OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
        if (process != IntPtr.Zero)
        {
            try
            {
                var buffer = new StringBuilder(1024);
                uint size = (uint)buffer.Capacity;
                if (QueryFullProcessImageName(process, 0, buffer, ref size))
                    path = buffer.ToString();
            }
            finally
            {
                CloseHandle(process);
            }
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            try
            {
                using Process processInfo = Process.GetProcessById((int)pid);
                icon.ProcessName = processInfo.ProcessName;
            }
            catch
            {
                // The process may have exited.
            }

            icon.ExeLower = icon.ProcessName.ToLowerInvariant();
            return;
        }

        icon.ProcessName = Path.GetFileNameWithoutExtension(path);
        icon.ExeLower = path.ToLowerInvariant();
    }

    private sealed class TrayIconState
    {
        public string Key = "";
        public uint Hwnd;
        public uint Uid;
        public byte[] Guid = new byte[16];
        public uint Callback;
        public uint Version;
        public uint Pid;
        public string Tip = "";
        public string ExeLower = "";
        public string ProcessName = "";
        public bool Hidden;
        public bool Promoted = true;
        public BitmapSource? Image;
        public int ImageVersion;
        public bool IsGuidIcon => Guid.Any(value => value != 0);
    }

    // ---------------------------------------------------------------------
    // Windows preferences: Settings > Personalisation > Taskbar > Other
    // system tray icons. When the list exists only promoted icons go in the
    // bar; the rest stay in Nebula's overflow panel.
    // ---------------------------------------------------------------------
    private sealed class TrayPreferences
    {
        public static readonly TrayPreferences AllVisible = new(null);

        private readonly List<Entry>? _entries;

        public TrayPreferences(List<Entry>? entries) => _entries = entries;

        public bool Promotes(TrayIconState icon)
        {
            if (_entries is null)
                return true;

            foreach (Entry entry in _entries)
            {
                if (!entry.Promoted)
                    continue;
                if (!string.Equals(entry.ExecutablePath, icon.ExeLower, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (icon.IsGuidIcon)
                {
                    if (entry.Guid is not null && entry.Guid.AsSpan().SequenceEqual(icon.Guid))
                        return true;
                }
                else if (entry.Guid is null && entry.Uid == (int)icon.Uid)
                {
                    return true;
                }
            }

            return false;
        }

        public sealed record Entry(string ExecutablePath, int? Uid, byte[]? Guid, bool Promoted);
    }

    private static TrayPreferences ReadPreferences()
    {
        try
        {
            using RegistryKey? root = Registry.CurrentUser.OpenSubKey(@"Control Panel\NotifyIconSettings");
            if (root is null)
                return TrayPreferences.AllVisible;

            var entries = new List<TrayPreferences.Entry>();
            foreach (string name in root.GetSubKeyNames())
            {
                try
                {
                    using RegistryKey? sub = root.OpenSubKey(name);
                    if (sub is null)
                        continue;
                    if (sub.GetValue("ExecutablePath") is not string rawPath || string.IsNullOrWhiteSpace(rawPath))
                        continue;

                    string path = ExpandKnownFolder(rawPath).ToLowerInvariant();
                    int? uid = null;
                    object? uidValue = sub.GetValue("UID");
                    if (uidValue is not null)
                    {
                        try { uid = unchecked((int)Convert.ToInt64(uidValue)); }
                        catch { }
                    }

                    byte[]? guid = null;
                    if (sub.GetValue("IconGuid") is string guidText)
                        guid = ParseGuidBytes(guidText);
                    bool promoted = false;
                    object? promotedValue = sub.GetValue("IsPromoted");
                    if (promotedValue is not null)
                    {
                        try { promoted = Convert.ToInt64(promotedValue) == 1; }
                        catch { }
                    }

                    entries.Add(new TrayPreferences.Entry(path, uid, guid, promoted));
                }
                catch
                {
                    // One unreadable entry must not hide the whole area.
                }
            }

            return new TrayPreferences(entries);
        }
        catch (Exception ex)
        {
            Log.Write("Notification icon preferences could not be read: " + ex.Message);
            return TrayPreferences.AllVisible;
        }
    }

    private static string ExpandKnownFolder(string path)
    {
        if (!path.StartsWith('{'))
            return path;

        int end = path.IndexOf('}');
        if (end <= 0)
            return path;

        if (!Guid.TryParse(path[..(end + 1)], out Guid folderId))
            return path;

        IntPtr buffer = IntPtr.Zero;
        try
        {
            if (SHGetKnownFolderPath(ref folderId, 0, IntPtr.Zero, out buffer) != 0 || buffer == IntPtr.Zero)
                return path;
            string? directory = Marshal.PtrToStringUni(buffer);
            if (string.IsNullOrWhiteSpace(directory))
                return path;
            return directory.TrimEnd('\\') + path[(end + 1)..];
        }
        catch
        {
            return path;
        }
        finally
        {
            if (buffer != IntPtr.Zero)
                CoTaskMemFree(buffer);
        }
    }

    private static byte[]? ParseGuidBytes(string text)
    {
        if (!Guid.TryParse(text.Trim(), out Guid value))
            return null;
        // The wire format carries the GUID in memory order.
        return value.ToByteArray();
    }

    // ---------------------------------------------------------------------
    // Icon rendering. The handle belongs to the application and is valid
    // only while the message is handled: it is copied, drawn into two DIBs
    // (black and white) to recover alpha for both 32-bit icons and legacy
    // mask icons, and copied into a frozen Pbgra32 bitmap.
    // ---------------------------------------------------------------------
    private static BitmapSource? RenderIcon(IntPtr sourceIcon)
    {
        if (sourceIcon == IntPtr.Zero)
            return null;

        IntPtr icon = CopyIcon(sourceIcon);
        if (icon == IntPtr.Zero)
            return null;

        try
        {
            int size = 32;
            if (GetIconInfo(icon, out ICONINFO info))
            {
                IntPtr measured = info.hbmColor != IntPtr.Zero ? info.hbmColor : info.hbmMask;
                if (measured != IntPtr.Zero && GetObject(measured, Marshal.SizeOf<BITMAP>(), out BITMAP bitmap) != 0 &&
                    bitmap.bmWidth > 0)
                    size = bitmap.bmWidth;
                if (info.hbmColor != IntPtr.Zero)
                    DeleteObject(info.hbmColor);
                if (info.hbmMask != IntPtr.Zero)
                    DeleteObject(info.hbmMask);
            }

            size = Math.Clamp(size, 16, 64);
            int length = size * size * 4;
            if (!DrawIconToBuffer(icon, size, false, length, out byte[] onBlack) ||
                !DrawIconToBuffer(icon, size, true, length, out byte[] onWhite))
                return null;

            var pixels = new byte[length];
            for (int offset = 0; offset < length; offset += 4)
            {
                int bB = onBlack[offset], bG = onBlack[offset + 1], bR = onBlack[offset + 2];
                int wB = onWhite[offset], wG = onWhite[offset + 1], wR = onWhite[offset + 2];
                int diff = Math.Max(Math.Abs(wB - bB), Math.Max(Math.Abs(wG - bG), Math.Abs(wR - bR)));
                int alpha = Math.Clamp(255 - diff, 0, 255);
                pixels[offset] = (byte)bB;
                pixels[offset + 1] = (byte)bG;
                pixels[offset + 2] = (byte)bR;
                pixels[offset + 3] = (byte)alpha;
            }

            BitmapSource image = BitmapSource.Create(
                size, size, 96, 96, PixelFormats.Pbgra32, null, pixels, size * 4);
            image.Freeze();
            return image;
        }
        catch
        {
            return null;
        }
        finally
        {
            DestroyIcon(icon);
        }
    }

    private static bool DrawIconToBuffer(IntPtr icon, int size, bool whiteBackground, int length, out byte[] pixels)
    {
        pixels = Array.Empty<byte>();
        IntPtr dc = CreateCompatibleDC(IntPtr.Zero);
        if (dc == IntPtr.Zero)
            return false;

        IntPtr bitmap = IntPtr.Zero;
        IntPtr previous = IntPtr.Zero;
        IntPtr brush = IntPtr.Zero;
        try
        {
            var info = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = size,
                    biHeight = -size,
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0 // BI_RGB
                }
            };
            bitmap = CreateDIBSection(dc, ref info, 0, out IntPtr bits, IntPtr.Zero, 0);
            if (bitmap == IntPtr.Zero || bits == IntPtr.Zero)
                return false;

            previous = SelectObject(dc, bitmap);
            if (whiteBackground)
            {
                brush = CreateSolidBrush(0x00FFFFFF);
                var rect = new NativeMethods.RECT { Left = 0, Top = 0, Right = size, Bottom = size };
                FillRect(dc, ref rect, brush);
            }

            if (!DrawIconEx(dc, 0, 0, icon, size, size, 0, IntPtr.Zero, 3)) // DI_NORMAL
                return false;
            GdiFlush();

            pixels = new byte[length];
            Marshal.Copy(bits, pixels, 0, length);
            return true;
        }
        finally
        {
            if (previous != IntPtr.Zero)
                SelectObject(dc, previous);
            if (bitmap != IntPtr.Zero)
                DeleteObject(bitmap);
            if (brush != IntPtr.Zero)
                DeleteObject(brush);
            DeleteDC(dc);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Stop();
    }

    // ---------------------------------------------------------------------
    // Win32 interop
    // ---------------------------------------------------------------------
    private const uint WsPopup = 0x80000000;
    private const uint WsChild = 0x40000000;
    private const uint WsExToolWindow = 0x00000080;
    private const uint WsExTopMost = 0x00000008;
    private const uint WsExNoActivate = 0x08000000;
    private const uint SwpNoActivate = 0x0010;

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASS
    {
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? lpszMenuName;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string lpszClassName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct COPYDATASTRUCT
    {
        public IntPtr dwData;
        public int cbData;
        public IntPtr lpData;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public POINT pt;
        public uint lPrivate;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        public bool fIcon;
        public int xHotspot;
        public int yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAP
    {
        public int bmType;
        public int bmWidth;
        public int bmHeight;
        public int bmWidthBytes;
        public ushort bmPlanes;
        public ushort bmBitsPixel;
        public IntPtr bmBits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClass(ref WNDCLASS windowClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(
        uint exStyle, string className, string windowName, uint style,
        int x, int y, int width, int height,
        IntPtr parent, IntPtr menu, IntPtr instance, IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr SetTimer(IntPtr hwnd, IntPtr id, uint elapse, IntPtr timerProc);

    [DllImport("user32.dll")]
    private static extern bool KillTimer(IntPtr hwnd, IntPtr id);

    [DllImport("user32.dll")]
    private static extern int GetMessage(out MSG message, IntPtr hwnd, uint filterMin, uint filterMax);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG message);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref MSG message);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int exitCode);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeout(
        IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam,
        uint flags, uint timeout, out IntPtr result);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SendNotifyMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? className, string? windowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out NativeMethods.RECT rect);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(
        IntPtr hwnd, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool InSendMessage();

    [DllImport("user32.dll")]
    private static extern bool ChangeWindowMessageFilterEx(IntPtr hwnd, uint msg, uint action, IntPtr changeFilterStruct);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string message);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetProp(IntPtr hwnd, string name);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SetProp(IntPtr hwnd, string name, IntPtr data);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(ref POINT point);

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? moduleName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder name, ref uint size);

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(ref Guid folderId, uint flags, IntPtr token, out IntPtr path);

    [DllImport("ole32.dll")]
    private static extern void CoTaskMemFree(IntPtr memory);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CopyIcon(IntPtr icon);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr icon);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetIconInfo(IntPtr icon, out ICONINFO info);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateCompatibleDC(IntPtr dc);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateDIBSection(
        IntPtr dc, ref BITMAPINFO info, uint usage, out IntPtr bits, IntPtr section, uint offset);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr obj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateSolidBrush(uint color);

    [DllImport("user32.dll")]
    private static extern int FillRect(IntPtr dc, ref NativeMethods.RECT rect, IntPtr brush);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DrawIconEx(
        IntPtr dc, int x, int y, IntPtr icon, int width, int height,
        uint step, IntPtr flickerFreeBrush, uint flags);

    [DllImport("gdi32.dll")]
    private static extern bool GdiFlush();

    [DllImport("gdi32.dll")]
    private static extern int GetObject(IntPtr obj, int size, out BITMAP bitmap);
}
