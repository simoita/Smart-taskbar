using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace Nebula.Utilities;

/// <summary>
/// Produces a downscaled, pre-blurred crop of the desktop wallpaper. The bar
/// stretches it back up, so a 512 px source keeps the glass smooth instead of
/// the blocky 110 px upscale it used before. The blur is baked once per
/// wallpaper and aspect, not recomputed per frame.
/// </summary>
internal static class BackdropFactory
{
    private const int TargetWidth = 512;

    /// <summary>Blur radius baked into the cached bitmap.</summary>
    private const double BlurRadius = 12;

    private static readonly Dictionary<string, ImageBrush?> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static ImageBrush? Get(double aspect)
    {
        if (aspect <= 0.1 || double.IsNaN(aspect) || double.IsInfinity(aspect))
            return null;

        string? wallpaper = GetWallpaperPath();
        if (wallpaper is null)
            return null;

        // A slideshow or a theme change rewrites the file without changing its
        // path: without the timestamp the bar kept showing yesterday's image.
        string key;
        try
        {
            var info = new FileInfo(wallpaper);
            key = $"{wallpaper}|{info.Length}|{info.LastWriteTimeUtc.Ticks}|{aspect:0.000}";
        }
        catch
        {
            return null;
        }

        lock (Cache)
        {
            if (Cache.TryGetValue(key, out ImageBrush? cached))
                return cached;
        }

        ImageBrush? brush = Create(wallpaper, aspect);
        lock (Cache)
        {
            if (Cache.Count > 8)
                Cache.Clear();
            Cache[key] = brush;
        }

        return brush;
    }

    /// <summary>
    /// Current wallpaper. Windows keeps the desktop image in the registry, but
    /// for slideshows and theme packs it rewrites <c>TranscodedWallpaper</c>:
    /// the newest of the two is the image actually on screen.
    /// </summary>
    public static string? GetWallpaperPath()
    {
        var candidates = new List<string>();

        try
        {
            if (Registry.GetValue(
                    @"HKEY_CURRENT_USER\Control Panel\Desktop", "WallPaper", null) is string fromRegistry &&
                !string.IsNullOrWhiteSpace(fromRegistry))
                candidates.Add(fromRegistry);
        }
        catch
        {
            // The fallbacks below still give a usable backdrop.
        }

        candidates.Add(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Microsoft", "Windows", "Themes", "TranscodedWallpaper"));

        candidates.Add(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "Web", "Wallpaper", "Windows", "img0.jpg"));

        string? best = null;
        DateTime bestStamp = DateTime.MinValue;

        foreach (string candidate in candidates)
        {
            try
            {
                if (!File.Exists(candidate))
                    continue;

                DateTime stamp = File.GetLastWriteTimeUtc(candidate);
                if (best is null || stamp >= bestStamp)
                {
                    best = candidate;
                    bestStamp = stamp;
                }
            }
            catch
            {
                // Skip a path the user cannot read and try the next one.
            }
        }

        return best;
    }

    private static ImageBrush? Create(string path, double aspect)
    {
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = 1600;
            image.UriSource = new Uri(path, UriKind.Absolute);
            image.EndInit();
            image.Freeze();

            int pixelWidth = image.PixelWidth;
            int pixelHeight = image.PixelHeight;
            if (pixelWidth < 8 || pixelHeight < 8)
                return null;

            int cropWidth, cropHeight;
            double sourceAspect = pixelWidth / (double)pixelHeight;
            if (sourceAspect > aspect)
            {
                cropHeight = pixelHeight;
                cropWidth = Math.Max(1, (int)(cropHeight * aspect));
            }
            else
            {
                cropWidth = pixelWidth;
                cropHeight = Math.Max(1, (int)(cropWidth / aspect));
            }

            int x = Math.Max(0, (pixelWidth - cropWidth) / 2);
            int y = Math.Max(0, (pixelHeight - cropHeight) / 2 - cropHeight / 18);

            var cropped = new CroppedBitmap(image, new Int32Rect(x, y, cropWidth, cropHeight));
            cropped.Freeze();

            int targetHeight = Math.Max(1, (int)Math.Round(TargetWidth / aspect));
            double pad = BlurRadius * 2;

            // Draw oversized so the blur has pixels to bleed into: without the
            // overscan the edges of the brush turned transparent and the bar
            // showed a dark halo around the wallpaper.
            var visual = new DrawingVisual
            {
                Effect = new BlurEffect
                {
                    Radius = BlurRadius,
                    KernelType = KernelType.Gaussian,
                    RenderingBias = RenderingBias.Quality
                }
            };

            using (DrawingContext dc = visual.RenderOpen())
            {
                dc.DrawImage(cropped, new Rect(
                    -pad, -pad, TargetWidth + pad * 2, targetHeight + pad * 2));
            }

            var bitmap = new RenderTargetBitmap(TargetWidth, targetHeight, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            bitmap.Freeze();

            var brush = new ImageBrush(bitmap)
            {
                Stretch = Stretch.Fill,
                AlignmentX = AlignmentX.Center,
                AlignmentY = AlignmentY.Center
            };
            brush.Freeze();
            return brush;
        }
        catch
        {
            return null;
        }
    }
}
