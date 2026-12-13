using System.Text.Json;
using PsaScan.Core.Database;

namespace PsaScan.Core.LiveData;

/// <summary>
/// Hand-written map of which supplier (as the ECU reports it in NAME_SUPPLIER) builds each engine ECU model.
/// File: <c>&lt;vehicleDir&gt;/ecu-suppliers.json</c>, shaped <c>{ "engine": { "EDC17C10_BR2": "BOSCH", ... } }</c>.
/// </summary>
public static class EcuSupplierMap
{
    /// <summary>Returns module id → (model → supplier name). A missing file gives an empty map.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Load(string vehicleDir)
    {
        var file = Path.Combine(vehicleDir, "ecu-suppliers.json");
        if (!File.Exists(file))
            return new Dictionary<string, IReadOnlyDictionary<string, string>>();
        try
        {
            var raw = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string?>?>>(File.ReadAllText(file))
                      ?? throw new DatabaseException(file, "file is empty");
            // Hand-written: a null module or supplier ("SID807": null) is skipped, not an error.
            return raw.Where(kv => kv.Value is not null).ToDictionary(
                kv => kv.Key,
                kv => (IReadOnlyDictionary<string, string>)kv.Value!
                    .Where(m => !string.IsNullOrWhiteSpace(m.Value))
                    .ToDictionary(m => m.Key, m => m.Value!));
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
}
