using System.Collections.ObjectModel;
using System.IO;
using System.Net.NetworkInformation;
using Nebula.Interop;
using Nebula.Models;

namespace Nebula.Services;

public sealed class SystemMonitor : ObservableObject
{
    private ulong _prevIdle, _prevKernel, _prevUser;
    private bool _primed;
    private int _tick;
    private double _cpu;
    private double _ram;
    private string _cpuText = "--";
    private string _ramText = "--";
    private string _batteryText = "--";
    private bool _hasBattery;
    private bool _isCharging;
    private string _uptime = "--";
    private string _ramDetail = "";
    private string _diskText = "";
    private string _diskFreeText = "";
    private double _diskUsage;
    private string _networkText = "Rete";
    private bool _networkAvailable;
    private string _networkKind = "offline";
    private int _batteryPercent;
    private bool _batteryCharging;
    private bool _batteryPlugged;
    private string _batteryState = "ac";

    public ObservableCollection<double> CpuHistory { get; } = new();

    public double Cpu
    {
        get => _cpu;
        private set => SetProperty(ref _cpu, value);
    }

    public double Ram
    {
        get => _ram;
        private set => SetProperty(ref _ram, value);
    }

    public string CpuText
    {
        get => _cpuText;
        private set => SetProperty(ref _cpuText, value);
    }

    public string RamText
    {
        get => _ramText;
        private set => SetProperty(ref _ramText, value);
    }

    public string RamDetail
    {
        get => _ramDetail;
        private set => SetProperty(ref _ramDetail, value);
    }

    public string BatteryText
    {
        get => _batteryText;
        private set => SetProperty(ref _batteryText, value);
    }

    public bool HasBattery
    {
        get => _hasBattery;
        private set => SetProperty(ref _hasBattery, value);
    }

    public bool IsCharging
    {
        get => _isCharging;
        private set => SetProperty(ref _isCharging, value);
    }

    /// <summary>Percentuale della batteria (0–100); 100 quando non c'è batteria.</summary>
    public int BatteryPercent
    {
        get => _batteryPercent;
        private set => SetProperty(ref _batteryPercent, value);
    }

    /// <summary>La batteria si sta caricando (alimentazione collegata e carica in corso).</summary>
    public bool BatteryCharging
    {
        get => _batteryCharging;
        private set => SetProperty(ref _batteryCharging, value);
    }

    /// <summary>Alimentazione collegata, anche se la batteria non si sta caricando.</summary>
    public bool BatteryPlugged
    {
        get => _batteryPlugged;
        private set => SetProperty(ref _batteryPlugged, value);
    }

    /// <summary>ac, charging, plugged, full, low o discharging.</summary>
    public string BatteryState
    {
        get => _batteryState;
        private set => SetProperty(ref _batteryState, value);
    }

    public string Uptime
    {
        get => _uptime;
        private set => SetProperty(ref _uptime, value);
    }

    public string DiskText
    {
        get => _diskText;
        private set => SetProperty(ref _diskText, value);
    }

    /// <summary>Free space on the system volume, shortened for the taskbar.</summary>
    public string DiskFreeText
    {
        get => _diskFreeText;
        private set => SetProperty(ref _diskFreeText, value);
    }

    /// <summary>Percentage of the system volume in use.</summary>
    public double DiskUsage
    {
        get => _diskUsage;
        private set => SetProperty(ref _diskUsage, value);
    }

    public string NetworkText
    {
        get => _networkText;
        private set => SetProperty(ref _networkText, value);
    }

    public bool NetworkAvailable
    {
        get => _networkAvailable;
        private set => SetProperty(ref _networkAvailable, value);
    }

    /// <summary>wifi, ethernet, other o offline.</summary>
    public string NetworkKind
    {
        get => _networkKind;
        private set => SetProperty(ref _networkKind, value);
    }

    public SystemMonitor()
    {
        Update();
    }

    public void Update()
    {
        _tick++;
        UpdateCpu();
        UpdateMemory();

        // Power, disk and network enumeration are comparatively expensive and
        // change slowly. CPU and RAM refresh every tick; the rest is throttled
        // so an idle dock does not enumerate adapters and volumes every 2 s.
        if (_tick == 1 || _tick % 10 == 0)
            UpdatePower();
        if (_tick == 1 || _tick % 15 == 0)
            UpdateDisk();
        if (_tick == 1 || _tick % 15 == 0)
            UpdateNetwork();

        Uptime = FormatUptime(TimeSpan.FromMilliseconds(Environment.TickCount64));
    }

    private void UpdateCpu()
    {
        if (!NativeMethods.GetSystemTimes(out var idle, out var kernel, out var user))
            return;

        ulong idleTicks = ToUlong(idle);
        ulong kernelTicks = ToUlong(kernel);
        ulong userTicks = ToUlong(user);

        if (!_primed)
        {
            _prevIdle = idleTicks;
            _prevKernel = kernelTicks;
            _prevUser = userTicks;
            _primed = true;
            return;
        }

        ulong idleDelta = idleTicks - _prevIdle;
        ulong kernelDelta = kernelTicks - _prevKernel;
        ulong userDelta = userTicks - _prevUser;
        ulong total = kernelDelta + userDelta;

        _prevIdle = idleTicks;
        _prevKernel = kernelTicks;
        _prevUser = userTicks;

        if (total == 0)
            return;

        double usage = Math.Clamp((1.0 - idleDelta / (double)total) * 100.0, 0, 100);
        Cpu = usage;
        CpuText = $"{usage:0}%";

        CpuHistory.Add(Cpu);
        while (CpuHistory.Count > 48)
            CpuHistory.RemoveAt(0);
    }

    private void UpdateMemory()
    {
        try
        {
            var mem = new NativeMethods.MEMORYSTATUSEX();
            if (!NativeMethods.GlobalMemoryStatusEx(mem))
                return;

            Ram = mem.dwMemoryLoad;
            RamText = $"{mem.dwMemoryLoad}%";
            double total = mem.ullTotalPhys / 1024.0 / 1024.0 / 1024.0;
            double used = (mem.ullTotalPhys - mem.ullAvailPhys) / 1024.0 / 1024.0 / 1024.0;
            RamDetail = $"{used:0.0} / {total:0.0} GB";
        }
        catch
        {
            // Monitoring is decorative; never crash the dock.
        }
    }

    private void UpdatePower()
    {
        if (!NativeMethods.GetSystemPowerStatus(out var status))
            return;

        HasBattery = status.BatteryFlag != 128 && status.BatteryLifePercent != 255;
        if (!HasBattery)
        {
            BatteryText = "AC";
            BatteryPercent = 100;
            BatteryCharging = false;
            BatteryPlugged = status.ACLineStatus == 1;
            IsCharging = false;
            BatteryState = "ac";
            return;
        }

        int percent = Math.Clamp((int)status.BatteryLifePercent, 0, 100);
        bool plugged = status.ACLineStatus == 1;
        // Il flag 8 di Windows dice "in carica"; al 100% la batteria è piena,
        // non in carica, anche se l'alimentazione resta collegata.
        bool charging = (status.BatteryFlag & 8) != 0 && percent < 100;
        BatteryPercent = percent;
        BatteryPlugged = plugged;
        BatteryCharging = charging;
        IsCharging = charging;
        BatteryState = charging
            ? "charging"
            : plugged
                ? percent >= 100 ? "full" : "plugged"
                : percent <= 20 ? "low" : "discharging";
        BatteryText = $"{percent}%";
    }

    private void UpdateDisk()
    {
        try
        {
            string root = Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";
            var drive = new DriveInfo(root);
            double free = drive.AvailableFreeSpace / 1024.0 / 1024.0 / 1024.0;
            double total = drive.TotalSize / 1024.0 / 1024.0 / 1024.0;
            DiskText = $"{free:0} GB liberi di {total:0} GB";
            DiskFreeText = $"{free:0} GB";
            DiskUsage = total > 0 ? Math.Clamp((1.0 - free / total) * 100.0, 0, 100) : 0;
        }
        catch
        {
            DiskText = "";
            DiskFreeText = "";
            DiskUsage = 0;
        }
    }

    private void UpdateNetwork()
    {
        try
        {
            // One enumeration instead of GetIsNetworkAvailable() plus a full
            // adapter scan: the status of the Up adapter is the same answer.
            NetworkInterface? active = NetworkInterface.GetAllNetworkInterfaces()
                .FirstOrDefault(nic => nic.OperationalStatus == OperationalStatus.Up &&
                                       nic.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
                                       nic.NetworkInterfaceType != NetworkInterfaceType.Tunnel);

            NetworkAvailable = active is not null;
            NetworkKind = active?.NetworkInterfaceType switch
            {
                null => "offline",
                NetworkInterfaceType.Wireless80211 => "wifi",
                NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet or
                    NetworkInterfaceType.FastEthernetT or NetworkInterfaceType.FastEthernetFx => "ethernet",
                _ => "other"
            };
            NetworkText = active is null
                ? "Offline"
                : NetworkKind switch
                {
                    "wifi" => "Wi-Fi",
                    "ethernet" => "Ethernet",
                    _ => active.Name
                };
        }
        catch
        {
            NetworkText = "Rete";
            NetworkAvailable = false;
            NetworkKind = "offline";
        }
    }

    private static ulong ToUlong(NativeMethods.FILETIME time) =>
        ((ulong)time.dwHighDateTime << 32) | time.dwLowDateTime;

    private static string FormatUptime(TimeSpan span)
    {
        if (span.TotalDays >= 1)
            return $"{(int)span.TotalDays}g {span.Hours}h {span.Minutes}m";
        if (span.TotalHours >= 1)
            return $"{span.Hours}h {span.Minutes}m";
        return $"{span.Minutes}m";
    }
}
