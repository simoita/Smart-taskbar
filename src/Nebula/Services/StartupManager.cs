using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace Nebula.Services;

internal static class StartupManager
{
    private const string RunKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Nebula";

    /// <summary>
    /// Nome dell'attività pianificata. È lo stesso che l'installer rimuove
    /// alla disinstallazione: se cambia qui, va cambiato anche in Nebula.iss.
    /// </summary>
    public const string TaskName = "NebulaTaskbar";

    /// <summary>True when the current user already has a Nebula autostart entry.</summary>
    public static bool IsRegistered()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKey);
            if (key?.GetValue(ValueName) is not null)
                return true;
        }
        catch (Exception ex)
        {
            Log.Write("Startup registration check failed: " + ex.Message);
        }

        return TaskExists();
    }

    public static void Apply(bool enabled)
    {
        // Diagnostics and the self test run with an isolated profile. They must
        // never add or remove the real user's autostart entry.
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("NEBULA_DATA_DIR")))
            return;

        if (enabled)
        {
            string? processPath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(processPath) || !File.Exists(processPath))
                return;
            string exe = processPath;

            // Un'attività pianificata con privilegi massimi avvia Nebula
            // elevata all'accesso senza chiedere UAC a ogni avvio. Se Windows
            // la rifiuta, resta la voce HKCU: funziona, ma con il prompt UAC.
            if (CreateScheduledTask(exe))
            {
                DeleteRunValue();
                return;
            }

            Log.Write("Scheduled autostart unavailable; falling back to HKCU Run.");
            WriteRunValue(exe);
            return;
        }

        DeleteScheduledTask();
        DeleteRunValue();
    }

    private static bool TaskExists()
    {
        try
        {
            return RunTool("schtasks.exe", new[] { "/Query", "/TN", TaskName }, 3000) == 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool CreateScheduledTask(string exe)
    {
        try
        {
            // /RL HIGHEST fa partire il processo con il token elevato;
            // /SC ONLOGON lo avvia all'accesso dell'utente corrente.
            string command = $"\"{exe}\" --startup";
            int code = RunTool("schtasks.exe", new[]
            {
                "/Create", "/TN", TaskName, "/TR", command,
                "/SC", "ONLOGON", "/RL", "HIGHEST", "/F"
            }, 8000);
            if (code == 0)
                Log.Write("Autostart scheduled task registered (highest privileges).");
            else
                Log.Write($"Scheduled autostart registration failed (exit {code}).");
            return code == 0;
        }
        catch (Exception ex)
        {
            Log.Write("Scheduled autostart registration failed: " + ex.Message);
            return false;
        }
    }

    private static void DeleteScheduledTask()
    {
        try
        {
            if (TaskExists())
                RunTool("schtasks.exe", new[] { "/Delete", "/TN", TaskName, "/F" }, 5000);
        }
        catch (Exception ex)
        {
            Log.Write("Scheduled autostart removal failed: " + ex.Message);
        }
    }

    private static void WriteRunValue(string exe)
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKey, true);
            key?.SetValue(ValueName, $"\"{exe}\" --startup");
        }
        catch (Exception ex)
        {
            Log.Write("Startup registration failed: " + ex.Message);
        }
    }

    private static void DeleteRunValue()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKey, true);
            if (key?.GetValue(ValueName) is not null)
                key.DeleteValue(ValueName, false);
        }
        catch (Exception ex)
        {
            Log.Write("Startup removal failed: " + ex.Message);
        }
    }

    private static int RunTool(string file, string[] arguments, int timeoutMs)
    {
        var start = new ProcessStartInfo
        {
            FileName = file,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string argument in arguments)
            start.ArgumentList.Add(argument);

        using Process? process = Process.Start(start);
        if (process is null)
            return -1;

        if (!process.WaitForExit(timeoutMs))
        {
            try { process.Kill(); } catch { }
            return -2;
        }

        return process.ExitCode;
    }
}
