using System.Windows;
using System.Windows.Media;
using Nebula.Models;
using Nebula.Utilities;

namespace Nebula.Services;

/// <summary>
/// Risolve un tema + le preferenze utente nella tavolozza condivisa dell'app.
///
/// Il sistema è "materiale": ogni tema genera una scala tonale di superfici
/// piene (base, bassa, contenitore, alta, altissima), un contorno neutro e un
/// accento usato con parsimonia. Non ci sono bordi sfumati d'accento, aloni
/// luminosi né lavaggi diagonali: la profondità nasce dal tono, dal filo di
/// luce superiore e da un'ombra breve.
/// </summary>
public sealed class ThemeEngine
{
    private readonly AppSettings _settings;

    public ThemeEngine(AppSettings settings)
    {
        _settings = settings;
        Reload();
    }

    public ThemePreset Preset { get; private set; } = ThemePreset.All[0];
    public bool IsLight => Preset.IsLight;
    public Color AccentA { get; private set; }
    public Color AccentB { get; private set; }
    public Color TextColor { get; private set; }
    public Color MutedColor { get; private set; }
    public Color OutlineColor { get; private set; }
    public Color SurfaceColor { get; private set; }
    public Brush AccentBrush { get; private set; } = Brushes.MediumPurple;
    public Brush AccentGradient { get; private set; } = Brushes.MediumPurple;
    public Brush TintBrush { get; private set; } = Brushes.Transparent;
    public Brush DockStrokeBrush { get; private set; } = Brushes.Transparent;
    public Brush GlowBrush { get; private set; } = Brushes.Transparent;
    public Brush ItemHoverBrush { get; private set; } = Brushes.Transparent;
    public Brush UiBackground { get; private set; } = Brushes.Black;
    public Color UiBackgroundColor { get; private set; }

    public event Action? Changed;

    public static Color Hex(string value) => ColorUtil.Parse(value);

    public void Reload()
    {
        Preset = ThemePreset.Find(_settings.ThemeId);

        bool hasCustomAccent = !string.IsNullOrWhiteSpace(_settings.AccentHex) &&
                               _settings.AccentHex.TrimStart('#').Length >= 6;
        AccentA = hasCustomAccent ? ColorUtil.Parse(_settings.AccentHex) : ColorUtil.Parse(Preset.AccentA);
        AccentB = hasCustomAccent
            ? ColorUtil.ShiftHue(AccentA, 26, 0.02, 0.02)
            : ColorUtil.Parse(Preset.AccentB);
        TextColor = ColorUtil.Parse(Preset.Text);
        MutedColor = ColorUtil.Parse(Preset.Muted);

        AccentBrush = Solid(AccentA);
        AccentGradient = BuildAccentGradient();
        TintBrush = BuildTint();
        DockStrokeBrush = BuildStroke();
        GlowBrush = BuildGlow();
        ItemHoverBrush = Solid(Preset.IsLight
            ? Color.FromArgb(16, 15, 23, 42)
            : Color.FromArgb(24, 255, 255, 255));

        ApplyUiResources();
        Changed?.Invoke();
    }

    /// <summary>
    /// Sfumatura dell'accento: due toni vicini dello stesso colore, non un
    /// arcobaleno. Serve solo a loghi e indicatori piccoli; i testi e i pulsanti
    /// usano il colore pieno.
    /// </summary>
    private Brush BuildAccentGradient()
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 1)
        };
        brush.GradientStops.Add(new GradientStop(AccentA, 0));
        brush.GradientStops.Add(new GradientStop(ColorUtil.Mix(AccentA, AccentB, 0.35), 1));
        brush.Freeze();
        return brush;
    }

    /// <summary>Velo del tema per la finitura Vetro (trasparenza regolabile).</summary>
    private Brush BuildTint()
    {
        double op = Math.Clamp(_settings.GlassOpacity, 0.3, 1.0);
        Color top = ColorUtil.Parse(Preset.GlassTop);
        Color bottom = ColorUtil.Parse(Preset.GlassBottom);
        Color mid = ColorUtil.Mix(top, bottom, 0.5);

        byte a0 = (byte)(Preset.IsLight ? 150 + 70 * op : 140 + 84 * op);
        byte a1 = (byte)(Preset.IsLight ? 170 + 62 * op : 176 + 64 * op);
        byte a2 = (byte)(Preset.IsLight ? 190 + 54 * op : 204 + 48 * op);

        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1)
        };
        brush.GradientStops.Add(new GradientStop(
            ColorUtil.WithAlpha(ColorUtil.Mix(top, Colors.White, Preset.IsLight ? 0.4 : 0.05), a0), 0));
        brush.GradientStops.Add(new GradientStop(ColorUtil.WithAlpha(mid, a1), 0.5));
        brush.GradientStops.Add(new GradientStop(ColorUtil.WithAlpha(bottom, a2), 1));
        brush.Freeze();
        return brush;
    }

    /// <summary>
    /// Contorno della barra: una linea neutra da 1 px, solo lievemente tinta
    /// dall'accento. Sostituisce il vecchio bordo sfumato colorato.
    /// </summary>
    private Brush BuildStroke()
    {
        Color baseColor = Preset.IsLight
            ? ColorUtil.Mix(ColorUtil.Parse("#101828"), AccentA, 0.06)
            : ColorUtil.Mix(ColorUtil.Parse(Preset.Stroke), Colors.White, 0.55);
        byte alpha = (byte)(Preset.IsLight ? 88 : 46);
        return Solid(ColorUtil.WithAlpha(baseColor, alpha));
    }

    private Brush BuildGlow()
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1)
        };
        brush.GradientStops.Add(new GradientStop(ColorUtil.WithAlpha(AccentA, (byte)(Preset.IsLight ? 34 : 56)), 0));
        brush.GradientStops.Add(new GradientStop(ColorUtil.WithAlpha(AccentB, (byte)(Preset.IsLight ? 14 : 22)), 1));
        brush.Freeze();
        return brush;
    }

    /// <summary>
    /// Superficie della barra: una lastra piena illuminata dall'alto. Il
    /// gradiente è quasi impercettibile e verticale; la barra resta un oggetto
    /// solido e leggibile su qualsiasi sfondo, come la taskbar di Windows.
    /// </summary>
    private Brush BuildStudioShell(ThemePreset p)
    {
        Color top = ColorUtil.Parse(p.GlassTop);
        Color bottom = ColorUtil.Parse(p.GlassBottom);

        Color topTone, midTone, bottomTone;
        byte aTop, aMid, aBottom;

        if (p.IsLight)
        {
            topTone = ColorUtil.Mix(bottom, Colors.White, 0.62);
            midTone = ColorUtil.Mix(bottom, Colors.White, 0.34);
            bottomTone = ColorUtil.Mix(bottom, Colors.Black, 0.025);
            aTop = 250;
            aMid = 252;
            aBottom = 254;
        }
        else
        {
            topTone = ColorUtil.Mix(top, Colors.White, 0.035);
            midTone = ColorUtil.Mix(top, bottom, 0.58);
            bottomTone = ColorUtil.Mix(bottom, Colors.Black, 0.12);
            aTop = 252;
            aMid = 253;
            aBottom = 255;
        }

        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1)
        };
        brush.GradientStops.Add(new GradientStop(ColorUtil.WithAlpha(topTone, aTop), 0));
        brush.GradientStops.Add(new GradientStop(ColorUtil.WithAlpha(midTone, aMid), 0.45));
        brush.GradientStops.Add(new GradientStop(ColorUtil.WithAlpha(bottomTone, aBottom), 1));
        brush.Freeze();
        return brush;
    }

    /// <summary>Filo di luce superiore: si accende al centro e si spegne ai lati.</summary>
    private static Brush BuildGlint(ThemePreset p)
    {
        byte alpha = (byte)(p.IsLight ? 170 : 48);
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 0)
        };
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0, 255, 255, 255), 0));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(alpha, 255, 255, 255), 0.35));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb((byte)(alpha * 0.65), 255, 255, 255), 0.65));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0, 255, 255, 255), 1));
        brush.Freeze();
        return brush;
    }

    /// <summary>
    /// Luce e ombra della lastra: chiara in alto, neutra in basso. Sostituisce
    /// il vecchio lavaggio diagonale che dava un aspetto "lucido".
    /// </summary>
    private static Brush BuildSweep(ThemePreset p)
    {
        byte light = (byte)(p.IsLight ? 46 : 20);
        byte dark = (byte)(p.IsLight ? 12 : 46);
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1)
        };
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(light, 255, 255, 255), 0));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0, 255, 255, 255), 0.34));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0, 0, 0, 0), 0.66));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(dark, 0, 0, 0), 1));
        brush.Freeze();
        return brush;
    }

    /// <summary>Riempimento delle card: gradiente verticale brevissimo, tonale.</summary>
    private static Brush BuildCardSurface(ThemePreset p, Color topTone, Color bottomTone)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0.1, 1)
        };
        brush.GradientStops.Add(new GradientStop(topTone, 0));
        brush.GradientStops.Add(new GradientStop(bottomTone, 1));
        brush.Freeze();
        return brush;
    }

    private void ApplyUiResources()
    {
        if (Application.Current is null)
            return;

        ThemePreset p = Preset;
        Color glassBottom = ColorUtil.Parse(p.GlassBottom);
        Color glassTop = ColorUtil.Parse(p.GlassTop);
        Color nearBlack = ColorUtil.Parse("#07080B");

        Color bgColor;
        Color containerLow;
        Color container;
        Color containerHigh;
        Color containerHighest;
        Color outline;
        Color outlineVariant;
        Color strokeColor;
        Color strokeSoft;
        Color track;
        Color navActive;
        Color hover;
        Color selected;
        Color tooltipBg;

        if (p.IsLight)
        {
            bgColor = ColorUtil.Mix(ColorUtil.Parse("#F5F4F8"), glassBottom, 0.30);
            containerLow = ColorUtil.Mix(Colors.White, glassBottom, 0.10);
            container = ColorUtil.Mix(Colors.White, glassBottom, 0.20);
            containerHigh = ColorUtil.Mix(Colors.White, glassBottom, 0.32);
            containerHighest = ColorUtil.Mix(Colors.White, glassBottom, 0.46);
            outline = ColorUtil.Mix(ColorUtil.Parse("#6F7686"), AccentA, 0.05);
            outlineVariant = ColorUtil.Mix(ColorUtil.Parse("#B9BFCC"), glassBottom, 0.20);
            strokeColor = ColorUtil.WithAlpha(outlineVariant, 160);
            strokeSoft = ColorUtil.WithAlpha(outlineVariant, 100);
            track = ColorUtil.WithAlpha(ColorUtil.Parse("#1B1D24"), 30);
            hover = ColorUtil.WithAlpha(ColorUtil.Parse("#1B1D24"), 16);
            navActive = ColorUtil.Mix(containerHigh, AccentA, 0.10);
            selected = ColorUtil.WithAlpha(AccentA, 40);
            tooltipBg = ColorUtil.Mix(Colors.White, glassBottom, 0.10);
        }
        else
        {
            Color baseSurf = ColorUtil.Mix(ColorUtil.Mix(glassBottom, nearBlack, 0.42), glassTop, 0.10);
            bgColor = ColorUtil.Mix(baseSurf, nearBlack, 0.30);
            containerLow = ColorUtil.Mix(bgColor, Colors.White, 0.045);
            container = ColorUtil.Mix(bgColor, Colors.White, 0.075);
            containerHigh = ColorUtil.Mix(bgColor, Colors.White, 0.110);
            containerHighest = ColorUtil.Mix(bgColor, Colors.White, 0.150);
            outline = Color.FromArgb(68, 255, 255, 255);
            outlineVariant = Color.FromArgb(30, 255, 255, 255);
            strokeColor = Color.FromArgb(38, 255, 255, 255);
            strokeSoft = Color.FromArgb(22, 255, 255, 255);
            track = Color.FromArgb(44, 255, 255, 255);
            hover = Color.FromArgb(22, 255, 255, 255);
            navActive = Color.FromArgb(30, 255, 255, 255);
            selected = ColorUtil.WithAlpha(AccentA, 62);
            tooltipBg = containerHighest;
        }

        Color panelColor = containerLow;
        Color cardColor = container;
        Color cardHover = containerHigh;

        Color cardSurface = ColorUtil.Composite(cardColor, bgColor);
        Color cardHoverSurface = ColorUtil.Composite(cardHover, bgColor);
        Color panelSurface = ColorUtil.Composite(panelColor, bgColor);
        Color highestSurface = containerHighest;
        Color selectedSurface = ColorUtil.Composite(selected, cardSurface);

        Color primaryContainer = p.IsLight
            ? ColorUtil.Mix(Colors.White, AccentA, 0.15)
            : ColorUtil.Mix(containerHigh, AccentA, 0.30);
        Color secondaryContainer = p.IsLight
            ? ColorUtil.Mix(Colors.White, AccentB, 0.15)
            : ColorUtil.Mix(containerHigh, AccentB, 0.26);

        byte accentSoftAlpha = (byte)(p.IsLight ? 28 : 46);
        Color accentSoftSurface = ColorUtil.Composite(ColorUtil.WithAlpha(AccentA, accentSoftAlpha), cardSurface);
        Color primaryContainerSurface = ColorUtil.Composite(primaryContainer, cardSurface);
        Color secondaryContainerSurface = ColorUtil.Composite(secondaryContainer, cardSurface);

        Color[] textSurfaces =
        {
            bgColor, containerLow, container, containerHigh, containerHighest,
            cardSurface, cardHoverSurface, panelSurface, selectedSurface,
            primaryContainerSurface, secondaryContainerSurface, accentSoftSurface
        };

        Color textColor = ColorUtil.EnsureContrast(TextColor, 7.0, textSurfaces);
        Color muted = ColorUtil.EnsureContrast(MutedColor, 5.0, textSurfaces);
        Color faint = ColorUtil.EnsureContrast(ColorUtil.Mix(MutedColor, bgColor, 0.30), 4.5, textSurfaces);
        Color accentText = ColorUtil.EnsureContrast(AccentA, 4.5, textSurfaces);
        Color onPrimaryContainer = ColorUtil.EnsureContrast(
            p.IsLight ? ColorUtil.Mix(AccentA, Colors.Black, 0.32) : ColorUtil.Mix(AccentA, Colors.White, 0.62),
            5.0, primaryContainerSurface, cardSurface, containerHigh);
        Color onSecondaryContainer = ColorUtil.EnsureContrast(
            p.IsLight ? ColorUtil.Mix(AccentB, Colors.Black, 0.36) : ColorUtil.Mix(AccentB, Colors.White, 0.64),
            5.0, secondaryContainerSurface, cardSurface, containerHigh);

        Color inverseSurface = p.IsLight ? ColorUtil.Parse("#24252C") : ColorUtil.Parse("#ECECF1");
        Color inverseText = p.IsLight ? ColorUtil.Parse("#F4F4F8") : ColorUtil.Parse("#1B1C22");

        ResourceDictionary r = Application.Current.Resources;

        var bgGradient = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1)
        };
        bgGradient.GradientStops.Add(new GradientStop(ColorUtil.Mix(bgColor, AccentA, 0.035), 0));
        bgGradient.GradientStops.Add(new GradientStop(bgColor, 0.45));
        bgGradient.GradientStops.Add(new GradientStop(ColorUtil.Mix(bgColor, AccentB, 0.025), 1));
        bgGradient.Freeze();

        UiBackground = bgGradient;
        UiBackgroundColor = bgColor;
        OutlineColor = outline;
        SurfaceColor = bgColor;

        r["C.Bg"] = bgGradient;
        r["C.BgColor"] = bgColor;
        r["C.Panel"] = Solid(panelColor);
        r["C.SurfaceLow"] = Solid(containerLow);
        r["C.SurfaceContainer"] = Solid(container);
        r["C.SurfaceHigh"] = Solid(containerHigh);
        r["C.SurfaceHighest"] = Solid(containerHighest);
        r["C.Card"] = BuildCardSurface(p, containerHigh, container);
        r["C.CardHover"] = Solid(cardHover);
        r["C.Stroke"] = Solid(strokeColor);
        r["C.StrokeSoft"] = Solid(strokeSoft);
        r["C.Outline"] = Solid(outline);
        r["C.OutlineVariant"] = Solid(outlineVariant);
        r["C.Divider"] = Solid(strokeSoft);
        r["C.Text"] = Solid(textColor);
        r["C.TextColor"] = textColor;
        r["C.TextMuted"] = Solid(muted);
        r["C.TextFaint"] = Solid(faint);
        r["C.Accent"] = AccentBrush;
        r["C.AccentText"] = Solid(accentText);
        r["C.Accent2"] = Solid(AccentB);
        r["C.AccentColor"] = AccentA;
        r["C.Accent2Color"] = AccentB;
        r["C.AccentGrad"] = AccentGradient;
        r["C.AccentSoft"] = Solid(ColorUtil.WithAlpha(AccentA, accentSoftAlpha));
        r["C.AccentFaint"] = Solid(ColorUtil.WithAlpha(AccentA, (byte)(p.IsLight ? 16 : 26)));
        r["C.PrimaryContainer"] = Solid(primaryContainer);
        r["C.OnPrimaryContainer"] = Solid(onPrimaryContainer);
        r["C.SecondaryContainer"] = Solid(secondaryContainer);
        r["C.OnSecondaryContainer"] = Solid(onSecondaryContainer);
        r["C.InverseSurface"] = Solid(inverseSurface);
        r["C.InverseText"] = Solid(inverseText);
        // Il testo su un riempimento d'accento resta leggibile: bianco o nero,
        // quello che vince il contrasto.
        r["C.OnAccent"] = Solid(ColorUtil.BestForeground(AccentA));
        r["C.Track"] = Solid(track);
        r["C.NavActive"] = Solid(navActive);
        r["C.Hover"] = Solid(hover);
        r["C.Selected"] = Solid(selected);
        r["C.Knob"] = Solid(p.IsLight ? Colors.White : Color.FromRgb(246, 246, 250));
        r["C.Success"] = Solid(ColorUtil.EnsureContrast(
            p.IsLight ? ColorUtil.Parse("#1F7A55") : ColorUtil.Parse("#63C79A"), 4.5, textSurfaces));
        r["C.Warn"] = Solid(ColorUtil.EnsureContrast(
            p.IsLight ? ColorUtil.Parse("#946200") : ColorUtil.Parse("#E8B45A"), 4.5, textSurfaces));
        r["C.Danger"] = Solid(ColorUtil.EnsureContrast(
            p.IsLight ? ColorUtil.Parse("#A8323A") : ColorUtil.Parse("#F08A8A"), 4.5, textSurfaces));
        r["C.TooltipBg"] = Solid(tooltipBg);
        r["C.DockGlass"] = TintBrush;
        r["C.DockStroke"] = DockStrokeBrush;

        Color dockTone = p.IsLight
            ? ColorUtil.Mix(glassBottom, Colors.White, 0.45)
            : glassBottom;

        r["C.DockShell"] = BuildStudioShell(p);
        r["C.DockGrain"] = TextureFactory.Grain(p.IsLight);
        r["C.DockGlint"] = BuildGlint(p);
        r["C.DockSweep"] = BuildSweep(p);
        r["C.SystemMaterial"] = Solid(ColorUtil.WithAlpha(
            ColorUtil.Mix(dockTone, p.IsLight ? Colors.White : Colors.Black, p.IsLight ? 0.10 : 0.16),
            (byte)(p.IsLight ? 186 : 176)));
        r["C.DockHighlight"] = Solid(p.IsLight
            ? Color.FromArgb(150, 255, 255, 255)
            : Color.FromArgb(26, 255, 255, 255));
        r["C.DockShade"] = Solid(p.IsLight
            ? Color.FromArgb(22, 15, 23, 42)
            : Color.FromArgb(64, 0, 0, 0));
        r["C.Separator"] = Solid(p.IsLight
            ? Color.FromArgb(42, 15, 23, 42)
            : Color.FromArgb(34, 255, 255, 255));
        r["C.DockGlow"] = GlowBrush;
        r["C.ItemHover"] = ItemHoverBrush;
        r["C.Shadow"] = Solid(Color.FromArgb(112, 0, 0, 0));
        r["C.WallpaperTint"] = Solid(ColorUtil.WithAlpha(
            ColorUtil.Mix(glassBottom, Colors.Black, p.IsLight ? 0.05 : 0.35), 40));

        ApplySurfaceResources(r, p, bgColor, container, containerHigh, containerHighest,
            outlineVariant, strokeSoft);
    }

    /// <summary>
    /// Risorse delle superfici (widget, controlli rapidi, ricerca). I sei preset
    /// cambiano raggio, densità e profondità, non il linguaggio: restano tutti
    /// materiali, con bordi a filo e senza bagliori.
    /// </summary>
    private void ApplySurfaceResources(ResourceDictionary r, ThemePreset p, Color bgColor,
        Color container, Color containerHigh, Color containerHighest,
        Color outlineVariant, Color strokeSoft)
    {
        string style = _settings.SurfaceStyle;
        if (style is not ("glass" or "minimal" or "neon" or "soft" or "mono" or "liquid"))
            style = _settings.TabsStyle;

        Color innerLight = ColorUtil.Mix(Colors.White, ColorUtil.Parse(p.GlassBottom), 0.16);
        Brush innerDark = Solid(Color.FromArgb(22, 255, 255, 255));

        Brush cardBg;
        Brush cardBorder;
        Brush innerBg;
        Brush innerBorder;
        Brush dim;
        Brush sheen;
        CornerRadius cardRadius;
        CornerRadius innerRadius;
        CornerRadius resultRadius;
        CornerRadius controlRadius;
        Thickness cardPadding;
        Thickness resultPadding;
        Thickness borderThickness;
        double trackHeight;
        double knobSize;
        string textFont = "Segoe UI Variable Text, Segoe UI";
        string displayFont = "Segoe UI Variable Display, Segoe UI";
        FontWeight titleWeight = FontWeights.SemiBold;

        switch (style)
        {
            case "minimal":
                cardBg = Solid(p.IsLight ? Colors.White : container);
                cardBorder = Solid(outlineVariant);
                innerBg = p.IsLight ? Solid(innerLight) : innerDark;
                innerBorder = Solid(strokeSoft);
                dim = Solid(Color.FromArgb(132, 0, 0, 0));
                sheen = Solid(Color.FromArgb(p.IsLight ? (byte)120 : (byte)10, 255, 255, 255));
                cardRadius = new CornerRadius(14);
                innerRadius = new CornerRadius(10);
                resultRadius = new CornerRadius(8);
                controlRadius = new CornerRadius(8);
                cardPadding = new Thickness(18);
                resultPadding = new Thickness(10, 7, 10, 7);
                borderThickness = new Thickness(1);
                trackHeight = 3;
                knobSize = 14;
                titleWeight = FontWeights.SemiBold;
                break;

            case "neon":
                // "Netto": contrasto deciso, bordo pieno d'accento, nessuna luce.
                cardBg = p.IsLight
                    ? Solid(Colors.White)
                    : Solid(ColorUtil.Mix(bgColor, Colors.Black, 0.34));
                cardBorder = Solid(AccentA);
                innerBg = Solid(ColorUtil.WithAlpha(AccentA, (byte)(p.IsLight ? 14 : 24)));
                innerBorder = Solid(ColorUtil.WithAlpha(AccentA, (byte)84));
                dim = Solid(Color.FromArgb(170, 0, 0, 0));
                sheen = Solid(Color.FromArgb(14, 255, 255, 255));
                cardRadius = new CornerRadius(16);
                innerRadius = new CornerRadius(12);
                resultRadius = new CornerRadius(10);
                controlRadius = new CornerRadius(10);
                cardPadding = new Thickness(18);
                resultPadding = new Thickness(11, 8, 11, 8);
                borderThickness = new Thickness(1.5);
                trackHeight = 4;
                knobSize = 16;
                titleWeight = FontWeights.Bold;
                break;

            case "soft":
                cardBg = Solid(ColorUtil.WithAlpha(
                    p.IsLight
                        ? ColorUtil.Mix(Colors.White, ColorUtil.Parse(p.GlassBottom), 0.14)
                        : containerHigh,
                    250));
                cardBorder = Solid(ColorUtil.WithAlpha(AccentA, 62));
                innerBg = p.IsLight
                    ? Solid(ColorUtil.Mix(Colors.White, AccentA, 0.04))
                    : Solid(Color.FromArgb(26, 255, 255, 255));
                innerBorder = Solid(ColorUtil.WithAlpha(AccentA, 34));
                dim = Solid(Color.FromArgb(166, 7, 8, 16));
                sheen = Solid(Color.FromArgb(p.IsLight ? (byte)150 : (byte)20, 255, 255, 255));
                cardRadius = new CornerRadius(24);
                innerRadius = new CornerRadius(16);
                resultRadius = new CornerRadius(12);
                controlRadius = new CornerRadius(12);
                cardPadding = new Thickness(22);
                resultPadding = new Thickness(12, 9, 12, 9);
                borderThickness = new Thickness(1);
                trackHeight = 5;
                knobSize = 18;
                titleWeight = FontWeights.SemiBold;
                break;

            case "liquid":
                // "Materiale": lastra scolpita, gradiente tonale verticale e luce
                // ampia in alto. È il preset di riferimento del nuovo sistema.
                cardBg = new LinearGradientBrush(
                    ColorUtil.Mix(containerHighest, Colors.White, p.IsLight ? 0.25 : 0.035),
                    ColorUtil.Mix(container, Colors.Black, p.IsLight ? 0.015 : 0.10),
                    new Point(0, 0), new Point(0.12, 1));
                cardBorder = Solid(outlineVariant);
                innerBg = p.IsLight
                    ? Solid(ColorUtil.Mix(Colors.White, ColorUtil.Parse(p.GlassBottom), 0.12))
                    : Solid(Color.FromArgb(26, 255, 255, 255));
                innerBorder = Solid(strokeSoft);
                dim = Solid(Color.FromArgb(160, 7, 8, 16));
                sheen = new LinearGradientBrush(
                    Color.FromArgb(p.IsLight ? (byte)170 : (byte)34, 255, 255, 255),
                    Color.FromArgb(0, 255, 255, 255),
                    new Point(0, 0), new Point(0, 1));
                cardRadius = new CornerRadius(24);
                innerRadius = new CornerRadius(16);
                resultRadius = new CornerRadius(12);
                controlRadius = new CornerRadius(12);
                cardPadding = new Thickness(20);
                resultPadding = new Thickness(12, 9, 12, 9);
                borderThickness = new Thickness(1);
                trackHeight = 4;
                knobSize = 18;
                titleWeight = FontWeights.SemiBold;
                break;

            case "mono":
                cardBg = Solid(p.IsLight ? Colors.White : ColorUtil.Mix(bgColor, Colors.Black, 0.46));
                cardBorder = Solid(ColorUtil.Mix(p.IsLight ? outlineVariant : strokeSoft, Colors.Gray, 0.25));
                innerBg = p.IsLight
                    ? Solid(ColorUtil.Mix(Colors.White, Colors.Black, 0.035))
                    : Solid(Color.FromArgb(16, 255, 255, 255));
                innerBorder = Solid(strokeSoft);
                dim = Solid(Color.FromArgb(168, 0, 0, 0));
                sheen = Solid(Color.FromArgb(p.IsLight ? (byte)100 : (byte)10, 255, 255, 255));
                cardRadius = new CornerRadius(10);
                innerRadius = new CornerRadius(8);
                resultRadius = new CornerRadius(6);
                controlRadius = new CornerRadius(6);
                cardPadding = new Thickness(16);
                resultPadding = new Thickness(10, 7, 10, 7);
                borderThickness = new Thickness(1);
                trackHeight = 3;
                knobSize = 14;
                titleWeight = FontWeights.SemiBold;
                break;

            default:
                // Vetro: strato tonale con luce verticale, bordo a filo neutro.
                cardBg = new LinearGradientBrush(
                    p.IsLight
                        ? ColorUtil.Mix(Colors.White, ColorUtil.Parse(p.GlassBottom), 0.06)
                        : ColorUtil.Mix(containerHigh, Colors.White, 0.045),
                    p.IsLight
                        ? ColorUtil.Mix(Colors.White, ColorUtil.Parse(p.GlassBottom), 0.26)
                        : ColorUtil.Mix(container, Colors.Black, 0.10),
                    new Point(0, 0), new Point(0.12, 1));
                cardBorder = Solid(outlineVariant);
                innerBg = p.IsLight ? Solid(innerLight) : innerDark;
                innerBorder = Solid(strokeSoft);
                dim = Solid(Color.FromArgb(156, 7, 8, 16));
                sheen = new LinearGradientBrush(
                    Color.FromArgb(p.IsLight ? (byte)140 : (byte)26, 255, 255, 255),
                    Color.FromArgb(0, 255, 255, 255),
                    new Point(0, 0), new Point(0, 1));
                cardRadius = new CornerRadius(20);
                innerRadius = new CornerRadius(14);
                resultRadius = new CornerRadius(10);
                controlRadius = new CornerRadius(10);
                cardPadding = new Thickness(20);
                resultPadding = new Thickness(11, 8, 11, 8);
                borderThickness = new Thickness(1);
                trackHeight = 4;
                knobSize = 16;
                titleWeight = FontWeights.SemiBold;
                break;
        }

        r["S.CardBg"] = cardBg;
        r["S.CardBorder"] = cardBorder;
        r["S.InnerBg"] = innerBg;
        r["S.InnerBorder"] = innerBorder;
        r["S.Dim"] = dim;
        r["S.Sheen"] = sheen;
        r["S.CardRadius"] = cardRadius;
        r["S.InnerRadius"] = innerRadius;
        r["S.ResultRadius"] = resultRadius;
        r["S.ControlRadius"] = controlRadius;
        r["S.CardPadding"] = cardPadding;
        r["S.ResultPadding"] = resultPadding;
        r["S.BorderThickness"] = borderThickness;
        r["S.TrackHeight"] = trackHeight;
        r["S.TrackRadius"] = new CornerRadius(trackHeight <= 3 ? 1.5 : 2);
        r["S.KnobSize"] = knobSize;
        r["S.KnobHoverSize"] = knobSize + 2;
        r["S.FontFamily"] = new FontFamily(textFont);
        r["S.DisplayFont"] = new FontFamily(displayFont);
        r["S.TitleWeight"] = titleWeight;
    }

    private static SolidColorBrush Solid(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}

public static class ColorUtil
{
    public static Color Parse(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex))
            return Colors.Transparent;

        string s = hex.Trim().TrimStart('#');
        try
        {
            return s.Length switch
            {
                8 => Color.FromArgb(Convert.ToByte(s.Substring(0, 2), 16), Convert.ToByte(s.Substring(2, 2), 16),
                    Convert.ToByte(s.Substring(4, 2), 16), Convert.ToByte(s.Substring(6, 2), 16)),
                6 => Color.FromRgb(Convert.ToByte(s.Substring(0, 2), 16), Convert.ToByte(s.Substring(2, 2), 16),
                    Convert.ToByte(s.Substring(4, 2), 16)),
                _ => Colors.Transparent
            };
        }
        catch
        {
            return Colors.Transparent;
        }
    }

    public static string ToHex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

    public static Color WithAlpha(Color c, byte a) => Color.FromArgb(a, c.R, c.G, c.B);

    public static Color Mix(Color a, Color b, double t)
    {
        t = Math.Clamp(t, 0, 1);
        return Color.FromRgb(
            (byte)(a.R + (b.R - a.R) * t),
            (byte)(a.G + (b.G - a.G) * t),
            (byte)(a.B + (b.B - a.B) * t));
    }

    public static Color Darken(Color c, double amount) => Mix(c, Colors.Black, Math.Clamp(amount, 0, 1));

    public static Color Lighten(Color c, double amount) => Mix(c, Colors.White, Math.Clamp(amount, 0, 1));

    public static double Luminance(Color c) => (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255.0;

    public static Color Composite(Color foreground, Color background)
    {
        double a = foreground.A / 255.0;
        return Color.FromRgb(
            (byte)Math.Round(foreground.R * a + background.R * (1 - a)),
            (byte)Math.Round(foreground.G * a + background.G * (1 - a)),
            (byte)Math.Round(foreground.B * a + background.B * (1 - a)));
    }

    public static double Contrast(Color a, Color b)
    {
        double la = RelativeLuminance(a);
        double lb = RelativeLuminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    private static double RelativeLuminance(Color c)
    {
        static double Channel(byte value)
        {
            double v = value / 255.0;
            return v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
    }

    public static Color BestForeground(params Color[] backgrounds)
    {
        Color dark = Color.FromRgb(5, 6, 11);
        Color light = Colors.White;
        double darkScore = backgrounds.Length == 0 ? 0 : backgrounds.Min(b => Contrast(dark, b));
        double lightScore = backgrounds.Length == 0 ? 0 : backgrounds.Min(b => Contrast(light, b));
        return darkScore >= lightScore ? dark : light;
    }

    /// <summary>
    /// Preserva il colore originale quando è leggibile, altrimenti lo avvicina
    /// a bianco o nero finché tutte le superfici indicate raggiungono il minimo.
    /// </summary>
    public static Color EnsureContrast(Color foreground, double minimum, params Color[] backgrounds)
    {
        if (backgrounds.Length == 0)
            return foreground;

        double Score(Color c) => backgrounds.Min(b => Contrast(c, b));
        if (Score(foreground) >= minimum)
            return foreground;

        Color target = BestForeground(backgrounds);
        Color best = foreground;
        double bestScore = Score(foreground);
        for (int step = 1; step <= 20; step++)
        {
            Color candidate = Mix(foreground, target, step / 20.0);
            double score = Score(candidate);
            if (score > bestScore)
            {
                best = candidate;
                bestScore = score;
            }

            if (score >= minimum)
                return candidate;
        }

        return bestScore >= Score(target) ? best : target;
    }

    public static Color ShiftHue(Color c, double degrees, double lighten, double saturate)
    {
        ToHsl(c, out double h, out double s, out double l);
        h = (h + degrees / 360.0) % 1.0;
        s = Math.Clamp(s + saturate, 0, 1);
        l = Math.Clamp(l + lighten, 0, 1);
        return FromHsl(h, s, l);
    }

    private static void ToHsl(Color c, out double h, out double s, out double l)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b));
        double min = Math.Min(r, Math.Min(g, b));
        l = (max + min) / 2.0;
        double d = max - min;

        if (d < 0.0001)
        {
            h = 0;
            s = 0;
            return;
        }

        s = l > 0.5 ? d / (2.0 - max - min) : d / (max + min);
        if (max == r)
            h = ((g - b) / d + (g < b ? 6 : 0)) / 6.0;
        else if (max == g)
            h = ((b - r) / d + 2) / 6.0;
        else
            h = ((r - g) / d + 4) / 6.0;
    }

    private static Color FromHsl(double h, double s, double l)
    {
        if (s <= 0)
        {
            byte v = (byte)Math.Round(l * 255);
            return Color.FromRgb(v, v, v);
        }

        double q = l < 0.5 ? l * (1 + s) : l + s - l * s;
        double p = 2 * l - q;
        return Color.FromRgb(Channel(p, q, h + 1.0 / 3), Channel(p, q, h), Channel(p, q, h - 1.0 / 3));
    }

    private static byte Channel(double p, double q, double t)
    {
        if (t < 0) t += 1;
        if (t > 1) t -= 1;
        double v;
        if (t < 1.0 / 6) v = p + (q - p) * 6 * t;
        else if (t < 0.5) v = q;
        else if (t < 2.0 / 3) v = p + (q - p) * (2.0 / 3 - t) * 6;
        else v = p;
        return (byte)Math.Round(Math.Clamp(v, 0, 1) * 255);
    }
}
