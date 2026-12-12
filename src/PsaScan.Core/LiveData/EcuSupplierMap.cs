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
            var raw = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(File.ReadAllText(file))
                      ?? throw new DatabaseException(file, "file is empty");
            return raw.ToDictionary(kv => kv.Key, kv => (IReadOnlyDictionary<string, string>)kv.Value);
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
