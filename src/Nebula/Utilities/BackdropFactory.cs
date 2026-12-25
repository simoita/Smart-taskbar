using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace Nebula.Utilities;

/// <summary>
/// Produces a downscaled, pre-blurred crop of the desktop wallpaper. The bar
/// stretches it back up, so a 512 px source keeps the glass smooth instead of
/// the blocky 110 px upscale it used before. The blur is baked once per
/// wallpaper and aspect, not recomputed per frame.
///
/// La sfocatura è fatta sui pixel (tre passate di box blur) invece che con
/// BlurEffect + RenderTargetBitmap: quegli oggetti inizializzano la pipeline
/// effetti di WPF, che riservava decine di MB per un'immagine alta 27 pixel.
/// </summary>
internal static class BackdropFactory
{
    private const int TargetWidth = 512;

    /// <summary>Blur radius baked into the cached bitmap.</summary>
    private const double BlurRadius = 12;

    /// <summary>
    /// Il risultato è largo 512 px: decodificare la sfondo a 1600 px serviva
    /// solo a scartarne la maggior parte dopo il ritaglio.
    /// </summary>
    private const int DecodeWidth = 720;

    private const int CacheLimit = 4;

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
            if (Cache.Count >= CacheLimit)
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
            image.DecodePixelWidth = DecodeWidth;
            image.UriSource = new Uri(path, UriKind.Absolute);
            image.EndInit();
            image.Freeze();

            int sourceWidth = image.PixelWidth;
            int sourceHeight = image.PixelHeight;
            if (sourceWidth < 8 || sourceHeight < 8)
                return null;

            int cropWidth, cropHeight;
            double sourceAspect = sourceWidth / (double)sourceHeight;
            if (sourceAspect >= aspect)
            {
                cropHeight = sourceHeight;
                cropWidth = Math.Max(1, (int)(cropHeight * aspect));
            }
            else
            {
                cropWidth = sourceWidth;
                cropHeight = Math.Max(1, (int)(cropWidth / aspect));
            }

            int cropX = Math.Max(0, (sourceWidth - cropWidth) / 2);
            int cropY = Math.Max(0, (sourceHeight - cropHeight) / 2 - cropHeight / 18);

            var converted = new FormatConvertedBitmap(image, PixelFormats.Pbgra32, null, 0);
            converted.Freeze();
            int sourceStride = sourceWidth * 4;
            byte[] source = new byte[sourceStride * sourceHeight];
            converted.CopyPixels(source, sourceStride, 0);

            int width = TargetWidth;
            int height = Math.Max(1, (int)Math.Round(TargetWidth / aspect));
            byte[] pixels = new byte[width * height * 4];

            // Riduzione per media d'area: ogni pixel di destinazione prende la
            // media dei pixel sorgente che copre, senza aliasing sul bordo.
            for (int y = 0; y < height; y++)
            {
                int y0 = Math.Clamp((int)(cropY + y * (double)cropHeight / height), 0, sourceHeight - 1);
                int y1 = Math.Clamp((int)Math.Ceiling(cropY + (y + 1) * (double)cropHeight / height) - 1,
                    y0, sourceHeight - 1);
                for (int x = 0; x < width; x++)
                {
                    int x0 = Math.Clamp((int)(cropX + x * (double)cropWidth / width), 0, sourceWidth - 1);
                    int x1 = Math.Clamp((int)Math.Ceiling(cropX + (x + 1) * (double)cropWidth / width) - 1,
                        x0, sourceWidth - 1);

                    int blue = 0, green = 0, red = 0, alpha = 0, count = 0;
                    for (int sy = y0; sy <= y1; sy++)
                    {
                        int row = sy * sourceStride;
                        for (int sx = x0; sx <= x1; sx++)
                        {
                            int index = row + sx * 4;
                            blue += source[index];
                            green += source[index + 1];
                            red += source[index + 2];
                            alpha += source[index + 3];
                            count++;
                        }
                    }

                    int target = (y * width + x) * 4;
                    pixels[target] = (byte)(blue / count);
                    pixels[target + 1] = (byte)(green / count);
                    pixels[target + 2] = (byte)(red / count);
                    pixels[target + 3] = (byte)(alpha / count);
                }
            }

            // Tre passate di box blur danno una gaussiana morbida senza toccare
            // il bordo della finestra, che resta pieno (nessun alone scuro).
            int radius = Math.Max(2, (int)Math.Round(BlurRadius * 0.65));
            byte[] scratch = new byte[pixels.Length];
            for (int pass = 0; pass < 3; pass++)
            {
                BlurHorizontal(pixels, scratch, width, height, radius);
                BlurVertical(scratch, pixels, width, height, radius);
            }

            BitmapSource bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Pbgra32, null,
                pixels, width * 4);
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

    private static void BlurHorizontal(byte[] source, byte[] target, int width, int height, int radius)
    {
        int window = radius * 2 + 1;
        Span<int> sums = stackalloc int[4];

        for (int y = 0; y < height; y++)
        {
            int row = y * width * 4;
            sums.Clear();
            for (int k = -radius; k <= radius; k++)
            {
                int index = row + Math.Clamp(k, 0, width - 1) * 4;
                for (int channel = 0; channel < 4; channel++)
                    sums[channel] += source[index + channel];
            }

            for (int x = 0; x < width; x++)
            {
                int output = row + x * 4;
                for (int channel = 0; channel < 4; channel++)
                    target[output + channel] = (byte)(sums[channel] / window);

                int leaving = row + Math.Clamp(x - radius, 0, width - 1) * 4;
                int entering = row + Math.Clamp(x + radius + 1, 0, width - 1) * 4;
                for (int channel = 0; channel < 4; channel++)
                    sums[channel] += source[entering + channel] - source[leaving + channel];
            }
        }
    }

    private static void BlurVertical(byte[] source, byte[] target, int width, int height, int radius)
    {
        int window = radius * 2 + 1;
        int stride = width * 4;
        Span<int> sums = stackalloc int[4];

        for (int x = 0; x < width; x++)
        {
            int column = x * 4;
            sums.Clear();
            for (int k = -radius; k <= radius; k++)
            {
                int index = Math.Clamp(k, 0, height - 1) * stride + column;
                for (int channel = 0; channel < 4; channel++)
                    sums[channel] += source[index + channel];
            }

            for (int y = 0; y < height; y++)
            {
                int output = y * stride + column;
                for (int channel = 0; channel < 4; channel++)
                    target[output + channel] = (byte)(sums[channel] / window);

                int leaving = Math.Clamp(y - radius, 0, height - 1) * stride + column;
                int entering = Math.Clamp(y + radius + 1, 0, height - 1) * stride + column;
                for (int channel = 0; channel < 4; channel++)
                    sums[channel] += source[entering + channel] - source[leaving + channel];
            }
        }
    }
}
