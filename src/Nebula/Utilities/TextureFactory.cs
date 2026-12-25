using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Nebula.Utilities;

/// <summary>
/// Texture procedurali per le superfici Nebula. La grana è un rumore fine
/// generato una volta con un seme fisso e piastrellato: sostituisce il vecchio
/// pattern di triangoli da 5 px, che a schermo si leggeva come una trama
/// sgranata grossolana invece che come una superficie satinata.
/// </summary>
internal static class TextureFactory
{
    private const int Size = 128;
    private static readonly object Gate = new();
    private static ImageBrush? _dark;
    private static ImageBrush? _light;

    public static ImageBrush Grain(bool light)
    {
        lock (Gate)
        {
            return light
                ? _light ??= Create(light: true)
                : _dark ??= Create(light: false);
        }
    }

    private static ImageBrush Create(bool light)
    {
        const int stride = Size * 4;
        var pixels = new byte[Size * stride];
        uint state = light ? 0x9E3779B9u : 0x243F6A88u;

        for (int y = 0; y < Size; y++)
        {
            for (int x = 0; x < Size; x++)
            {
                state ^= state << 13;
                state ^= state >> 17;
                state ^= state << 5;

                // Micro-grana satinata: alpha 1–10, circa la metà della grana
                // precedente, così la lastra resta pulita anche da vicino.
                bool bright = (state & 7) != 0;
                byte alpha;
                byte value;
                if (light)
                {
                    if (bright)
                    {
                        value = 0;
                        alpha = (byte)(1 + ((state >> 8) & 0x05));
                    }
                    else
                    {
                        value = 255;
                        alpha = (byte)(1 + ((state >> 8) & 0x07));
                    }
                }
                else
                {
                    if (bright)
                    {
                        value = 255;
                        alpha = (byte)(1 + ((state >> 8) & 0x07));
                    }
                    else
                    {
                        value = 0;
                        alpha = (byte)(2 + ((state >> 8) & 0x09));
                    }
                }

                int offset = y * stride + x * 4;
                byte premultiplied = (byte)((value * alpha + 127) / 255);
                pixels[offset] = premultiplied;
                pixels[offset + 1] = premultiplied;
                pixels[offset + 2] = premultiplied;
                pixels[offset + 3] = alpha;
            }
        }

        BitmapSource bitmap = BitmapSource.Create(
            Size, Size, 96, 96, PixelFormats.Pbgra32, null, pixels, stride);
        bitmap.Freeze();

        var brush = new ImageBrush(bitmap)
        {
            TileMode = TileMode.Tile,
            Viewport = new Rect(0, 0, Size, Size),
            ViewportUnits = BrushMappingMode.Absolute,
            Stretch = Stretch.None,
            AlignmentX = AlignmentX.Left,
            AlignmentY = AlignmentY.Top
        };
        brush.Freeze();
        return brush;
    }
}
