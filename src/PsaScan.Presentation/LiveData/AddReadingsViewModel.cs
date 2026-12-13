using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using PsaScan.Core.Database;
using PsaScan.Core.LiveData;

namespace PsaScan.Presentation.LiveData;

/// <summary>A reading offered in the Add readings dialog.</summary>
public partial class AddReadingItem : ObservableObject
{
    public AddReadingItem(string id, string name, string group, bool isUnverified, bool alreadyAdded, bool isRaw = false)
    {
        IsRaw = isRaw;
        Id = id;
        Name = name;
        Group = group;
        IsUnverified = isUnverified;
        AlreadyAdded = alreadyAdded;
    }

    public string Id { get; }
    public string Name { get; }
    public string Group { get; }
    public bool IsUnverified { get; }
    public bool AlreadyAdded { get; }

    /// <summary>Only raw bytes or text (no number or named value): hidden unless "Show raw values" is ticked.</summary>
    public bool IsRaw { get; }

    [ObservableProperty] private bool isSelected;
}

/// <summary>A module in the Add readings dialog with the readings of its (detected or only) ECU model.</summary>
/// <param name="Note">Shown under the list, e.g. which of several models is listed.</param>
public record AddReadingsModule(string Id, string Name, string? Model, IReadOnlyList<AddReadingItem> Readings, string? Note);

/// <summary>The Add readings dialog: modules on the left, a searchable reading list on the right.</summary>
public partial class AddReadingsViewModel : ObservableObject
{
    public AddReadingsViewModel(IReadOnlyList<AddReadingsModule> modules)
    {
        Modules = modules;
        selectedModule = modules.FirstOrDefault();
        Refresh();
    }

    /// <summary>
    /// Lists the car's modules that have readings. Engine: standard readings, then those of <paramref name="engineModel"/>
    /// (if known). Other modules: their only model's readings; if the data has several models, the first is listed (with a note).
    /// Without a car, only the engine's standard readings are offered.
    /// </summary>
    public static AddReadingsViewModel Build(VehicleProfile? vehicle, ReadingCatalog catalog, string? engineModel,
        Func<string, bool> isChecked, Func<string, bool> isAdded)
    {
        const string engine = "engine";
        var modules = vehicle?.Modules.Select(m => (m.Id, m.Name)).ToList() ?? new() { (engine, "Engine") };
        var result = new List<AddReadingsModule>();
        foreach (var (id, name) in modules)
        {
            string? model;
            string? note = null;
            if (id == engine)
            {
                model = engineModel;
                if (model is null && catalog.ModelsFor(engine).Count > 0)
                    note = "Only the standard readings are listed until the engine ECU model is known.";
            }
            else
            {
                var models = catalog.ModelsFor(id);
                if (models.Count == 0) continue;
                model = models[0];
                if (models.Count > 1)
                    note = $"This module may be {string.Join(" or ", models)}; the {model} readings are listed.";
            }
            var readings = catalog.For(id, model)
                .Select(d => new AddReadingItem(d.Id, d.Name, d.Group, !d.Verified && !isChecked(d.Id), isAdded(d.Id), IsRawReading(d)))
                .ToList();
            if (readings.Count > 0) result.Add(new AddReadingsModule(id, name, model, readings, note));
        }
        return new AddReadingsViewModel(result);
    }

    /// <summary>Bytes or text only: nothing a car owner can read without knowing the format (ruling R3).</summary>
    private static bool IsRawReading(ReadingDefinition d) =>
        d.Params.Count > 0 && d.Params.All(p => p.Type is ParamType.Bytes or ParamType.Str);

    public IReadOnlyList<AddReadingsModule> Modules { get; }
    public ObservableCollection<AddReadingItem> VisibleReadings { get; } = new();

    [ObservableProperty] private AddReadingsModule? selectedModule;
    [ObservableProperty] private string searchText = "";
    [ObservableProperty] private bool showRawValues;

    partial void OnSelectedModuleChanged(AddReadingsModule? value) => Refresh();
    partial void OnSearchTextChanged(string value) => Refresh();
    partial void OnShowRawValuesChanged(bool value) => Refresh();

    /// <summary>Ticked readings across all modules, in module order.</summary>
    public IReadOnlyList<string> SelectedIds =>
        Modules.SelectMany(m => m.Readings).Where(r => r.IsSelected && !r.AlreadyAdded).Select(r => r.Id).Distinct().ToList();

    private void Refresh()
    {
        VisibleReadings.Clear();
        if (SelectedModule is null) return;
        var words = (SearchText ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (var r in SelectedModule.Readings)
            if ((ShowRawValues || !r.IsRaw) && words.All(w => r.Name.Contains(w, StringComparison.OrdinalIgnoreCase) || r.Group.Contains(w, StringComparison.OrdinalIgnoreCase)))
                VisibleReadings.Add(r);
    }
}
