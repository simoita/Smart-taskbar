using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace Nebula.Utilities;

/// <summary>
/// Strumenti di misura e di rilascio della memoria del processo. La
/// registrazione periodica si attiva solo con NEBULA_MEM_LOG=secondi, così in
/// uso normale non costa nulla.
/// </summary>
internal static class MemoryProbe
{
    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("user32.dll")]
    private static extern uint GetGuiResources(IntPtr hProcess, uint uiFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessWorkingSetSize(IntPtr hProcess, IntPtr min, IntPtr max);

    /// <summary>True when NEBULA_MEM_LOG asks for memory lines in the app log.</summary>
    public static bool Enabled =>
        int.TryParse(Environment.GetEnvironmentVariable("NEBULA_MEM_LOG"), out int seconds) && seconds >= 1;

    public static string Snapshot(string tag)
    {
        Process process = Process.GetCurrentProcess();
        process.Refresh();
        GCMemoryInfo info = GC.GetGCMemoryInfo();
        CultureInfo c = CultureInfo.InvariantCulture;

        double mb = 1048576.0;
        return string.Format(c,
            "{0} | managed={1:0.0}MB committed={2:0.0}MB ws={3:0.0}MB priv={4:0.0}MB paged={5:0.0}MB " +
            "gdi={6} user={7} gc={8}/{9}/{10}",
            tag,
            GC.GetTotalMemory(false) / mb,
            info.TotalCommittedBytes / mb,
            process.WorkingSet64 / mb,
            process.PrivateMemorySize64 / mb,
            process.PagedMemorySize64 / mb,
            GetGuiResources(process.Handle, 0),
            GetGuiResources(process.Handle, 1),
            GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2));
    }

    public static void Log(string tag)
    {
        if (Enabled)
            Services.Log.Write("MEM " + Snapshot(tag));
    }

    /// <summary>
    /// Restituisce a Windows le pagine del working set che il processo non usa
    /// più. Le pagine ancora necessarie tornano in memoria da sole al primo
    /// accesso: è ciò che tiene la barra ferma a un ingombro vicino al suo
    /// fabbisogno reale invece che al picco toccato una volta sola.
    /// </summary>
    public static void TrimWorkingSet()
    {
        SetProcessWorkingSetSize(GetCurrentProcess(), (IntPtr)(-1), (IntPtr)(-1));
    }

    public static void StartTimerFromEnvironment()
    {
        if (!int.TryParse(Environment.GetEnvironmentVariable("NEBULA_MEM_LOG"), out int seconds) || seconds < 1)
            return;

        var timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(seconds)
        };
        timer.Tick += (_, _) => Log("tick");
        timer.Start();
    }
}
