using Nebula.Models;

namespace Nebula.ViewModels;

/// <summary>Un pulsante scelto dall'utente per la zona azioni della dockbar.</summary>
public sealed class DockButtonViewModel : ObservableObject
{
    private string _glyph;
    private string _glyphTone = "Default";

    public DockButtonViewModel(TaskbarWidgetDefinition definition)
    {
        Id = definition.Id;
        Name = definition.Name;
        _glyph = definition.Glyph;
        Description = definition.Description;
    }

    public string Id { get; }
    public string Name { get; }
    public string Description { get; }

    /// <summary>Glifo corrente; cambia con lo stato per rete, Wi-Fi, Bluetooth, volume e media.</summary>
    public string Glyph
    {
        get => _glyph;
        private set => SetProperty(ref _glyph, value);
    }

    public string GlyphTone
    {
        get => _glyphTone;
        private set => SetProperty(ref _glyphTone, value);
    }

    public void SetState(string? glyph, string tone)
    {
        if (!string.IsNullOrEmpty(glyph))
            Glyph = glyph;
        GlyphTone = tone;
    }
}
