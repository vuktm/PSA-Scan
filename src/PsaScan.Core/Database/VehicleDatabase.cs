using System.Text.Json;
using System.Text.RegularExpressions;
using PsaScan.Core.Protocols;

namespace PsaScan.Core.Database;

public class VehicleDatabase
{
    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };

    public IReadOnlyList<VehicleProfile> Profiles { get; }

    private VehicleDatabase(IReadOnlyList<VehicleProfile> profiles) => Profiles = profiles;

    public static VehicleDatabase LoadFrom(string dataRoot)
    {
        var profiles = new List<VehicleProfile>();
        var vehiclesDir = Path.Combine(dataRoot, "vehicles");
        if (!Directory.Exists(vehiclesDir))
            throw new DatabaseException(vehiclesDir, "vehicles folder not found");

        foreach (var dir in Directory.GetDirectories(vehiclesDir).OrderBy(d => d, StringComparer.Ordinal))
            profiles.Add(LoadVehicle(dir));
        return new VehicleDatabase(profiles);
    }

    public IReadOnlyList<VehicleProfile> MatchVin(string vin) =>
        Profiles.Where(p => p.VinPatterns.Any(pat => Regex.IsMatch(vin, pat, RegexOptions.IgnoreCase))).ToList();

    private static VehicleProfile LoadVehicle(string dir)
    {
        var file = Path.Combine(dir, "vehicle.json");
        var dto = Read<VehicleDto>(file);
        var id = Required(dto.Id, "id", file);
        var name = Required(dto.Name, "name", file);
        var patterns = dto.VinPatterns ?? new List<string>();
        foreach (var p in patterns)
        {
            try { _ = new Regex(p); }
            catch (ArgumentException ex) { throw new DatabaseException(file, $"invalid VIN pattern '{p}'", ex); }
        }

        var modules = new List<ModuleDefinition>();
        var modulesDir = Path.Combine(dir, "modules");
        if (Directory.Exists(modulesDir))
        {
            var files = Directory.GetFiles(modulesDir, "*.json").OrderBy(f => Path.GetFileName(f), StringComparer.Ordinal);
            foreach (var mf in files)
            {
                var module = LoadModule(mf);
                var dupId = modules.FirstOrDefault(m => m.Id == module.Id);
                if (dupId is not null)
                    throw new DatabaseException(mf, $"duplicate module id '{module.Id}'");
                var dupReq = modules.FirstOrDefault(m => m.RequestId == module.RequestId);
                if (dupReq is not null)
                    throw new DatabaseException(mf, $"duplicate request id {module.RequestId:X} (already used by '{dupReq.Id}')");
                modules.Add(module);
            }
        }
        return new VehicleProfile(id, name, patterns, modules, string.IsNullOrWhiteSpace(dto.ShortName) ? null : dto.ShortName.Trim());
    }

    private static ModuleDefinition LoadModule(string file)
    {
        var dto = Read<ModuleDto>(file);
        var id = Required(dto.Id, "id", file);
        var name = Required(dto.Name, "name", file);
        var source = Required(dto.Source, "source", file);
        if (dto.Verified is null) throw new DatabaseException(file, "missing required field 'verified'");
        var protocol = ParseProtocol(dto.Protocol, file);
        var req = ParseCanId(dto.RequestId, "requestId", file);
        var resp = ParseCanId(dto.ResponseId, "responseId", file);
        var speed = dto.BusSpeedKbps ?? 500;
        var dtcs = new Dictionary<string, string>(dto.Dtcs ?? new(), StringComparer.OrdinalIgnoreCase);
        var docsSearch = string.IsNullOrWhiteSpace(dto.DocsSearch) ? null : dto.DocsSearch.Trim();
        return new ModuleDefinition(id, name, protocol, req, resp, speed, dto.Verified.Value, source, dtcs, docsSearch);
    }

    private static string Required(string? value, string field, string file) =>
        string.IsNullOrWhiteSpace(value) ? throw new DatabaseException(file, $"missing required field '{field}'") : value;

    private static ProtocolKind ParseProtocol(string? text, string file)
    {
        if (text is null) throw new DatabaseException(file, "missing required field 'protocol'");
        return text.ToLowerInvariant() switch
        {
            "auto" => ProtocolKind.Auto,
            "uds" => ProtocolKind.Uds,
            "kwp" => ProtocolKind.Kwp,
            _ => throw new DatabaseException(file, $"unknown protocol '{text}' (use auto, uds or kwp)")
        };
    }

    private static ushort ParseCanId(string? text, string field, string file)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new DatabaseException(file, $"missing required field '{field}'");
        if (text.Length > 3 || !ushort.TryParse(text, System.Globalization.NumberStyles.AllowHexSpecifier,
                System.Globalization.CultureInfo.InvariantCulture, out var value) || value > 0x7FF)
            throw new DatabaseException(file, $"{field} '{text}' is not a 1-3 digit hex CAN id up to 7FF");
        return value;
    }

    private static T Read<T>(string file)
    {
        string json;
        try { json = File.ReadAllText(file); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new DatabaseException(file, "cannot read file: " + ex.Message, ex);
        }
        try
        {
            return JsonSerializer.Deserialize<T>(json, Options)
                   ?? throw new DatabaseException(file, "file is empty");
        }
        catch (JsonException ex)
        {
            throw new DatabaseException(file, "invalid JSON: " + ex.Message, ex);
        }
    }

    private sealed class VehicleDto
    {
        public string? Id { get; set; }
        public string? Name { get; set; }
        public List<string>? VinPatterns { get; set; }
        public string? ShortName { get; set; }
    }

    private sealed class ModuleDto
    {
        public string? Id { get; set; }
        public string? Name { get; set; }
        public string? Protocol { get; set; }
        public string? RequestId { get; set; }
        public string? ResponseId { get; set; }
        public int? BusSpeedKbps { get; set; }
        public bool? Verified { get; set; }
        public string? Source { get; set; }
        public Dictionary<string, string>? Dtcs { get; set; }
        public string? DocsSearch { get; set; }
    }
}
