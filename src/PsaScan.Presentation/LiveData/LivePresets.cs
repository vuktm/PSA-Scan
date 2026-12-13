using System.Text.Json;
using PsaScan.Core.Database;

namespace PsaScan.Presentation.LiveData;

/// <summary>
/// The live data presets (<c>live-presets.json</c> in a vehicle folder). Each preset is either a plain list of
/// reading ids (the same for every engine) or an object of engine model → reading ids.
/// </summary>
public sealed class LivePresets
{
    /// <summary>Standing in a preset for "fuel rail pressure": the first PID the car supports of 0x23, 0x22, 0x59.</summary>
    public const string RailPressureId = "obd.0123";

    /// <summary>The key in the file that maps engine model → the four injector-correction reading ids; not a preset.</summary>
    public const string InjectorBalanceKey = "injectorBalance";

    private readonly IReadOnlyDictionary<string, IReadOnlyList<string>> _injectorBalance;
    private readonly List<(string Name, IReadOnlyList<string>? Common, IReadOnlyDictionary<string, IReadOnlyList<string>>? ByModel)> _presets;

    private LivePresets(List<(string, IReadOnlyList<string>?, IReadOnlyDictionary<string, IReadOnlyList<string>>?)> presets,
        IReadOnlyDictionary<string, IReadOnlyList<string>> injectorBalance)
    {
        _presets = presets;
        _injectorBalance = injectorBalance;
    }

    public static LivePresets Empty { get; } = new(new(), new Dictionary<string, IReadOnlyList<string>>());

    /// <summary>The injector-correction reading ids (cylinders 1–4) for the engine model; null when the model has no entry.</summary>
    public IReadOnlyList<string>? InjectorBalanceIds(string? engineModel) =>
        engineModel is not null && _injectorBalance.TryGetValue(engineModel, out var ids) ? ids : null;

    /// <summary>Every model's four ids, for a replay whose engine model is not known.</summary>
    public IEnumerable<IReadOnlyList<string>> AllInjectorBalanceIds => _injectorBalance.Values;

    public IReadOnlyList<string> Names => _presets.Select(p => p.Name).ToList();

    public bool Contains(string name) => _presets.Any(p => p.Name == name);

    /// <summary>True when the preset lists readings per engine model.</summary>
    public bool NeedsEngineModel(string name) => _presets.Any(p => p.Name == name && p.ByModel is not null);

    /// <summary>The preset's reading ids for the engine model (empty when the model is not listed).</summary>
    public IReadOnlyList<string> IdsFor(string name, string? engineModel)
    {
        var p = _presets.FirstOrDefault(x => x.Name == name);
        if (p.Common is not null) return p.Common;
        if (p.ByModel is not null && engineModel is not null && p.ByModel.TryGetValue(engineModel, out var ids)) return ids;
        return Array.Empty<string>();
    }

    /// <summary>Loads the file; a missing file gives no presets. A malformed file throws <see cref="DatabaseException"/>.</summary>
    public static LivePresets Load(string file)
    {
        if (!File.Exists(file)) return Empty;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new DatabaseException(file, "expected an object of presets");
            var list = new List<(string, IReadOnlyList<string>?, IReadOnlyDictionary<string, IReadOnlyList<string>>?)>();
            var balance = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Name == InjectorBalanceKey)
                {
                    if (prop.Value.ValueKind != JsonValueKind.Object)
                        throw new DatabaseException(file, $"'{InjectorBalanceKey}': expected an object of engine models");
                    foreach (var m in prop.Value.EnumerateObject())
                    {
                        var ids = m.Value.ValueKind == JsonValueKind.Array ? Ids(m.Value, file, InjectorBalanceKey) : null;
                        if (ids is null || ids.Count != 4)
                            throw new DatabaseException(file, $"'{InjectorBalanceKey}' model '{m.Name}': expected 4 reading ids (cylinders 1 to 4)");
                        balance[m.Name] = ids;
                    }
                    continue;
                }
                switch (prop.Value.ValueKind)
                {
                    case JsonValueKind.Array:
                        list.Add((prop.Name, Ids(prop.Value, file, prop.Name), null));
                        break;
                    case JsonValueKind.Object:
                        var byModel = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
                        foreach (var m in prop.Value.EnumerateObject())
                        {
                            if (m.Value.ValueKind != JsonValueKind.Array)
                                throw new DatabaseException(file, $"preset '{prop.Name}' model '{m.Name}': expected a list of reading ids");
                            byModel[m.Name] = Ids(m.Value, file, prop.Name);
                        }
                        list.Add((prop.Name, null, byModel));
                        break;
                    default:
                        throw new DatabaseException(file, $"preset '{prop.Name}': expected a list or an object of engine models");
                }
            }
            return new LivePresets(list, balance);
        }
        catch (JsonException ex)
        {
            throw new DatabaseException(file, "invalid JSON: " + ex.Message, ex);
        }
        catch (IOException ex)
        {
            throw new DatabaseException(file, "cannot read file: " + ex.Message, ex);
        }
    }

    private static List<string> Ids(JsonElement array, string file, string preset) =>
        array.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String
            ? e.GetString()!
            : throw new DatabaseException(file, $"preset '{preset}': reading ids must be strings")).ToList();
}
