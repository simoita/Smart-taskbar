namespace Nebula.Models;

/// <summary>
/// Un tema di Nebula. I colori sono i "semi" da cui ThemeEngine ricava una
/// tavolozza tonale in stile materiale: superfici piene, contorni neutri e un
/// solo accento. Nessun tema è pensato per fare luce: l'accento serve a
/// orientare, non a decorare.
/// </summary>
public sealed record ThemePreset(
    string Id,
    string Name,
    string Tagline,
    bool IsLight,
    string GlassTop,
    string GlassBottom,
    string Stroke,
    string AccentA,
    string AccentB,
    string Text,
    string Muted,
    string GlowA,
    string GlowB,
    string Indicator,
    double RadiusBias)
{
    public static IReadOnlyList<ThemePreset> All { get; } = new List<ThemePreset>
    {
        new("nebula", "Nebula", "Indaco profondo, superfici calde", false,
            "#232338", "#10101C", "#C7C4E0", "#7C83E8", "#4FA79B",
            "#F4F3F8", "#A7A5BC", "#7C83E8", "#4FA79B", "pill", 0.95),
        new("aurora", "Aurora", "Verde bosco e luce fredda", false,
            "#143A36", "#08191A", "#BCD8D2", "#2F9E8A", "#7FA650",
            "#EDF8F5", "#8FB4AE", "#2F9E8A", "#7FA650", "pill", 0.90),
        new("neon", "Cobalto", "Blu inchiostro, luce calma", false,
            "#1A2742", "#0B1220", "#B8C7E0", "#4C7DE0", "#3AA0A0",
            "#F0F4FB", "#9AA8C0", "#4C7DE0", "#3AA0A0", "line", 0.80),
        new("ember", "Ember", "Terracotta e brace spenta", false,
            "#38211A", "#170D0A", "#E0C3B5", "#C26A3F", "#A84B4B",
            "#FBF2EC", "#C2A79B", "#C26A3F", "#A84B4B", "pill", 0.95),
        new("porcelain", "Porcelain", "Carta chiara, inchiostro blu", true,
            "#FFFFFF", "#EEF1F6", "#FFFFFF", "#4459C7", "#2E7D8A",
            "#161A26", "#5C6273", "#4459C7", "#2E7D8A", "dot", 1.00),
        new("mint", "Mint Glass", "Menta chiara e acqua", true,
            "#F7FCF9", "#E1F1E9", "#FFFFFF", "#1D8A6B", "#2C7E8F",
            "#0E2620", "#4F7368", "#1D8A6B", "#2C7E8F", "dot", 0.95),
        new("sakura", "Sakura", "Rosa carta e luce morbida", true,
            "#FDF7F9", "#F5E3EB", "#FFFFFF", "#B44C7A", "#8A5AA8",
            "#30101E", "#7C5C6A", "#B44C7A", "#8A5AA8", "line", 1.00),
        new("graphite", "Graphite", "Acciaio neutro, precisione", false,
            "#2A2D33", "#111316", "#D7DAE0", "#B9C2CF", "#8E99A8",
            "#F3F5F8", "#9AA2AE", "#B9C2CF", "#8E99A8", "line", 0.70),
        new("solar", "Solar", "Ambra calda e sabbia", false,
            "#352718", "#17110B", "#E3D1B6", "#C0892E", "#A55F4A",
            "#FBF4E8", "#C0AA90", "#C0892E", "#A55F4A", "pill", 0.90),
        new("ocean", "Ocean", "Blu acqua profondo", false,
            "#10293F", "#07131F", "#B4C9DA", "#3A8FBF", "#2F8F9C",
            "#EDF5FB", "#8FADC1", "#3A8FBF", "#2F8F9C", "dot", 0.85),
        new("candy", "Candy Pop", "Pesca e lampone, zucchero", true,
            "#FFF9F3", "#FCE6EE", "#FFFFFF", "#C2445F", "#B97A2C",
            "#2A1018", "#855F6E", "#C2445F", "#B97A2C", "pill", 1.05),
        new("forest", "Forest", "Muschio e notte verde", false,
            "#17301F", "#0A170F", "#B9CFB7", "#4E9A5C", "#3E8F86",
            "#F1F8EF", "#9DB49B", "#4E9A5C", "#3E8F86", "line", 0.90),
        new("lavender", "Lavender", "Lilla carta, viola calmo", true,
            "#FAF8FD", "#ECE5F6", "#FFFFFF", "#6B54B8", "#8A5FA8",
            "#221C33", "#716A85", "#6B54B8", "#8A5FA8", "dot", 1.00),
        new("midnight", "Midnight", "Blu notte e luce lunare", false,
            "#101B33", "#060B16", "#B3C1DA", "#4E7BC2", "#3F8FA8",
            "#EEF3FB", "#8E9FBD", "#4E7BC2", "#3F8FA8", "line", 0.75),
        new("sunset", "Sunset", "Corallo e ocra, sera", false,
            "#38202A", "#190D13", "#E0BEC4", "#C4546A", "#B57B3A",
            "#FBF1F2", "#C9A5AE", "#C4546A", "#B57B3A", "pill", 0.95),
        new("sage", "Sage", "Salvia chiara e terra", true,
            "#F7FAF4", "#E6EEDF", "#FFFFFF", "#56743F", "#387A72",
            "#1C2918", "#6B7A62", "#56743F", "#387A72", "dot", 0.95),
        new("prism", "Prism", "Carta chiara, accenti misurati", true,
            "#F8F9FC", "#E9ECF5", "#FFFFFF", "#5560C4", "#A8507F",
            "#171A28", "#5E6378", "#5560C4", "#A8507F", "dot", 1.00),
        new("obsidian", "Obsidian", "Nero carbone, ottone", false,
            "#1D1C1A", "#0B0B0A", "#D6CDB6", "#B08D3E", "#8F7233",
            "#F8F5EC", "#AFA78F", "#B08D3E", "#8F7233", "line", 0.70),
        new("cyber", "Notturno", "Blu notte e prugna", false,
            "#161C38", "#090C1B", "#BCC3E0", "#6B6FD0", "#9A5B9E",
            "#F1F2FA", "#9AA1C0", "#6B6FD0", "#9A5B9E", "line", 0.80)
    };

    public static ThemePreset Find(string? id) =>
        All.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)) ?? All[0];
}
