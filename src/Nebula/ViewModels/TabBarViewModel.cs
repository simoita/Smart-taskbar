using System.Collections.ObjectModel;
using System.Windows.Media;
using Nebula.Models;
using Nebula.Services;

namespace Nebula.ViewModels;

public sealed class TabChipViewModel : ObservableObject
{
    public TabChipViewModel(TabMember member, string styleKey)
    {
        Member = member;
        _styleKey = styleKey;
    }

    public TabMember Member { get; }
    public IntPtr Handle => Member.Handle;
    public string Title => Member.Title;
    public string ProcessName => System.IO.Path.GetFileNameWithoutExtension(Member.Capture.ExePath);
    public ImageSource? Icon => Member.Icon;

    private string _styleKey;
    public string StyleKey
    {
        get => _styleKey;
        set => SetProperty(ref _styleKey, value);
    }

    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    public void Refresh()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Icon));
        OnPropertyChanged(nameof(ProcessName));
    }
}

public sealed class TabBarViewModel : ObservableObject
{
    private readonly TabGroup _group;
    private readonly TabGroupService _service;
    private readonly AppSettings _settings;

    private double _barHeight;

    public TabBarViewModel(TabGroup group, TabGroupService service, AppSettings settings)
    {
        _group = group;
        _service = service;
        _settings = settings;
        _barHeight = Math.Clamp(settings.TabsBarHeight, 34, 64);
        Sync();
    }

    public TabGroup Group => _group;
    public ObservableCollection<TabChipViewModel> Tabs { get; } = new();

    public string StyleKey => _settings.TabsStyle;

    /// <summary>Altezza corrente: quella della fascia della finestra o quella scelta per la barra staccata.</summary>
    public double BarHeight => _barHeight;

    // Scheda: 10 px più bassa della barra (4 px sopra e sotto, 2 di margine),
    // icona 20 max, chiusura 18 max — allineate al raggio 8 della scheda.
    public double ChipHeight => Math.Max(20, _barHeight - 10);
    public double ChipIconSize => Math.Clamp(_barHeight - 18, 14, 20);
    public double ChipCloseSize => Math.Clamp(_barHeight - 16, 16, 18);
    public double ChipMarkHeight => Math.Clamp(_barHeight - 16, 10, 18);

    public void SetBarHeight(double value)
    {
        value = Math.Clamp(value, 28, 72);
        if (Math.Abs(_barHeight - value) < 0.1)
            return;

        _barHeight = value;
        OnPropertyChanged(nameof(BarHeight));
        OnPropertyChanged(nameof(ChipHeight));
        OnPropertyChanged(nameof(ChipIconSize));
        OnPropertyChanged(nameof(ChipCloseSize));
        OnPropertyChanged(nameof(ChipMarkHeight));
    }
    public string BarPosition => _settings.TabsBarPosition;
    public bool Animations => _settings.AnimationsEnabled;
    public double AnimationSpeed => Math.Clamp(_settings.AnimationSpeed, 0.5, 2);

    public void Sync()
    {
        var live = _group.Members.ToList();

        for (int i = Tabs.Count - 1; i >= 0; i--)
        {
            if (!live.Any(m => m.Handle == Tabs[i].Handle))
                Tabs.RemoveAt(i);
        }

        foreach (TabMember member in live)
        {
            TabChipViewModel? chip = Tabs.FirstOrDefault(t => t.Handle == member.Handle);
            if (chip is null)
            {
                chip = new TabChipViewModel(member, StyleKey);
                Tabs.Add(chip);
            }
            else
            {
                chip.Refresh();
            }

            chip.StyleKey = StyleKey;
            chip.IsSelected = member.Handle == _group.ActiveHandle;
        }

        for (int i = 0; i < live.Count; i++)
        {
            TabChipViewModel? chip = Tabs.FirstOrDefault(t => t.Handle == live[i].Handle);
            if (chip is null)
                continue;

            int current = Tabs.IndexOf(chip);
            if (current != i)
                Tabs.Move(current, i);
        }

        OnPropertyChanged(nameof(StyleKey));
        OnPropertyChanged(nameof(BarHeight));
        OnPropertyChanged(nameof(BarPosition));
        OnPropertyChanged(nameof(Animations));
        OnPropertyChanged(nameof(AnimationSpeed));
    }

    public TabChipViewModel? Find(IntPtr handle) =>
        Tabs.FirstOrDefault(t => t.Handle == handle);

    public int IndexOf(IntPtr handle) =>
        Tabs.ToList().FindIndex(t => t.Handle == handle);

    public void Select(TabChipViewModel chip) => _service.Select(_group, chip.Member);

    public void Close(TabChipViewModel chip) => _service.CloseMember(_group, chip.Member);

    public void Detach(TabChipViewModel chip) => _service.Detach(_group, chip.Member, out _);

    public void Move(TabChipViewModel chip, int targetIndex) =>
        _service.Move(_group, chip.Member, targetIndex);

    public void CloseGroup() => _service.CloseGroup(_group);
}
