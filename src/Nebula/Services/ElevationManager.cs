using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;

namespace Nebula.Services;

/// <summary>
/// Amministrazione senza rompere i comandi di servizio. Il processo principale
/// gira sempre elevato: se viene avviato senza privilegi si rilancia una sola
/// volta con il verbo <c>runas</c> di Windows. I comandi di ripristino,
/// disinstallazione, uscita e selftest restano invece eseguibili senza UAC:
/// devono funzionare anche quando Nebula è bloccata o l'installer è per-utente.
/// </summary>
internal static class ElevationManager
{
    private static readonly string[] MaintenanceFlags =
    {
        "--restore-taskbar", "--restore-icons", "--selftest", "--exit"
    };

    public static bool IsElevated
    {
        get
        {
            try
            {
                using WindowsIdentity identity = WindowsIdentity.GetCurrent();
                var principal = new WindowsPrincipal(identity);
                return principal.IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch (Exception ex)
            {
                Log.Write("Elevation check failed: " + ex.Message);
                return false;
            }
        }
    }

    public static bool IsMaintenanceMode(string[] args) =>
        args.Any(arg => MaintenanceFlags.Any(flag =>
            string.Equals(flag, arg, StringComparison.OrdinalIgnoreCase)));

    /// <summary>True when this launch should hand over to an elevated copy.</summary>
    public static bool ShouldElevate(string[] args)
    {
        if (IsElevated)
            return false;

        // Diagnostica e misure automatiche possono girare senza UAC.
        if (string.Equals(Environment.GetEnvironmentVariable("NEBULA_NO_ELEVATE"), "1",
                StringComparison.OrdinalIgnoreCase))
            return false;

        return !IsMaintenanceMode(args);
    }

    public static bool TryRelaunchElevated(string[] args, out string? error)
    {
        error = null;

        string? exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
        {
            error = "Percorso dell'eseguibile non disponibile.";
            return false;
        }

        try
        {
            var start = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = string.Join(" ", args.Select(Quote)),
                WorkingDirectory = Environment.CurrentDirectory,
                UseShellExecute = true,
                Verb = "runas"
            };

            Process? process = Process.Start(start);
            if (process is null)
            {
                error = "Windows non ha avviato la copia con privilegi di amministratore.";
                return false;
            }

            Log.Write($"Relaunched with administrator privileges (pid {process.Id}).");
            return true;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            error = "Elevazione annullata: Nebula richiede i privilegi di amministratore per funzionare.";
            return false;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            Log.Write("Elevation relaunch failed: " + ex);
            return false;
        }
    }

    private static string Quote(string arg) =>
        arg.Contains(' ') || arg.Contains('"')
            ? "\"" + arg.Replace("\"", "\\\"") + "\""
            : arg;
}
