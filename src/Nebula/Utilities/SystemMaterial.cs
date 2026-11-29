using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Nebula.Interop;

namespace Nebula.Utilities;

/// <summary>
/// Windows 11 acrylic backdrop for the full-width bar. DWM only draws it on a
/// non-layered window, so the dock switches to that mode before it is shown.
/// Every call is best-effort: on an unsupported build the dock keeps the
/// solid theme fill instead of turning transparent.
/// </summary>
internal static class SystemMaterial
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwaBorderColor = 34;
    private const int DwmwaSystemBackdropType = 38;
    private const int DwmwaMicaEffect = 1029;
    private const int DwmColorNone = unchecked((int)0xFFFFFFFE);
    private const int DwmwcpDoNotRound = 1;
    private const int DwmsbtTransientWindow = 3;

    /// <summary>Acrylic exists on Windows 11 22H2 and later.</summary>
    public static bool IsSupported =>
        Environment.OSVersion.Version.Build >= 22621 &&
        !SystemParameters.HighContrast;

    public static bool Apply(Window window)
    {
        try
        {
            IntPtr handle = new WindowInteropHelper(window).Handle;
            if (handle == IntPtr.Zero)
                return false;

            HwndSource? source = HwndSource.FromHwnd(handle);
            if (source?.CompositionTarget is not null)
                source.CompositionTarget.BackgroundColor = Colors.Transparent;

            var margins = new NativeMethods.MARGINS
            {
                Left = -1,
                Right = -1,
                Top = -1,
                Bottom = -1
            };

            if (NativeMethods.DwmExtendFrameIntoClientArea(handle, ref margins) != 0)
                return false;

            int acrylic = DwmsbtTransientWindow;
            if (NativeMethods.DwmSetWindowAttribute(handle, DwmwaSystemBackdropType, ref acrylic, sizeof(int)) != 0)
            {
                // Windows 11 21H2 predates the backdrop attribute.
                int mica = 1;
                if (NativeMethods.DwmSetWindowAttribute(handle, DwmwaMicaEffect, ref mica, sizeof(int)) != 0)
                    return false;
            }

            // The bar is square so the shell and the DWM clip cannot disagree.
            int square = DwmwcpDoNotRound;
            NativeMethods.DwmSetWindowAttribute(handle, DwmwaWindowCornerPreference, ref square, sizeof(int));

            int noBorder = DwmColorNone;
            NativeMethods.DwmSetWindowAttribute(handle, DwmwaBorderColor, ref noBorder, sizeof(int));

            int dark = 1;
            NativeMethods.DwmSetWindowAttribute(handle, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));

            return true;
        }
        catch
        {
            return false;
        }
    }
}
