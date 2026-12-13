using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using PsaScan.Core.Database;

namespace PsaScan.Core.LiveData;

public class ReadingCatalog
{
    private const string EngineModule = "engine";
    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };
    private static readonly Regex BitsPattern = new(@"^(\d+)\.([0-7])(?:-(\d+|n)\.([0-7]))?$", RegexOptions.Compiled);

    private readonly Dictionary<string, ReadingDefinition> _byId;
    private readonly Dictionary<(string Module, string Model), List<ReadingDefinition>> _models;
    private readonly Dictionary<string, List<IdentificationRecord>> _identification;
    private readonly Dictionary<(string Module, string Model), List<SnapshotRecord>> _snapshots;

    public IReadOnlyList<ReadingDefinition> Standard { get; }

    private ReadingCatalog(
        IReadOnlyList<ReadingDefinition> standard,
        Dictionary<(string, string), List<ReadingDefinition>> models,
        Dictionary<string, List<IdentificationRecord>> identification,
        Dictionary<string, ReadingDefinition> byId,
        Dictionary<(string, string), List<SnapshotRecord>> snapshots)
    {
        _snapshots = snapshots;
        Standard = standard;
        _models = models;
        _identification = identification;
        _byId = byId;
    }

    /// <param name="dataRoot">The data folder (contains obd/mode01.json).</param>
    /// <param name="vehicleDir">A vehicle folder; its readings/&lt;module&gt;/&lt;MODEL&gt;.json files are optional.</param>
    public static ReadingCatalog Load(string dataRoot, string vehicleDir)
    {
        var byId = new Dictionary<string, ReadingDefinition>(StringComparer.Ordinal);
        var models = new Dictionary<(string, string), List<ReadingDefinition>>();
        var ident = new Dictionary<string, List<IdentificationRecord>>(StringComparer.Ordinal);
        var snaps = new Dictionary<(string, string), List<SnapshotRecord>>();

        var stdFile = Path.Combine(dataRoot, "obd", "mode01.json");
        var std = LoadFile(stdFile, standard: true);
        if (std.Snapshots.Count > 0) throw new DatabaseException(stdFile, "standard readings cannot have snapshots");
        var standard = new List<ReadingDefinition>();
        foreach (var r in std.Readings) { Register(byId, r, stdFile); standard.Add(r); }

        var readingsDir = Path.Combine(vehicleDir, "readings");
        if (Directory.Exists(readingsDir))
        {
            foreach (var moduleDir in Directory.GetDirectories(readingsDir).OrderBy(d => d, StringComparer.Ordinal))
            {
                foreach (var file in Directory.GetFiles(moduleDir, "*.json").OrderBy(f => f, StringComparer.Ordinal))
                {
                    var (readings, ids, moduleId, model, snapshots) = LoadFile(file, standard: false);
                    var list = new List<ReadingDefinition>();
                    foreach (var r in readings) { Register(byId, r, file); list.Add(r); }
                    models[(moduleId, model!)] = list;
                    if (!ident.TryGetValue(moduleId, out var il)) ident[moduleId] = il = new();
                    il.AddRange(ids);
                    snaps[(moduleId, model!)] = snapshots;
                }
            }
        }
        return new ReadingCatalog(standard, models, ident, byId, snaps);
    }

    public IReadOnlyList<string> ModelsFor(string moduleId) =>
        _models.Keys.Where(k => k.Module == moduleId).Select(k => k.Model).OrderBy(m => m, StringComparer.Ordinal).ToList();

    /// <summary>Engine: standard OBD readings then the model's. Other modules: the model's only.</summary>
    public IReadOnlyList<ReadingDefinition> For(string moduleId, string? ecuModel)
    {
        var result = new List<ReadingDefinition>();
        if (moduleId == EngineModule) result.AddRange(Standard);
        if (ecuModel is not null && _models.TryGetValue((moduleId, ecuModel), out var own))
            result.AddRange(own);
        return result;
    }

    public IReadOnlyList<IdentificationRecord> Identification(string moduleId) =>
        _identification.TryGetValue(moduleId, out var l) ? l : Array.Empty<IdentificationRecord>();

    /// <summary>Fault snapshot records (LID 0x87) of one ECU model; empty when it has none.</summary>
    public IReadOnlyList<SnapshotRecord> Snapshots(string moduleId, string model) =>
        _snapshots.TryGetValue((moduleId, model), out var l) ? l : Array.Empty<SnapshotRecord>();

    public ReadingDefinition? Find(string id) => _byId.GetValueOrDefault(id);

    private static void Register(Dictionary<string, ReadingDefinition> byId, ReadingDefinition r, string file)
    {
        if (!byId.TryAdd(r.Id, r))
            throw new DatabaseException(file, $"duplicate reading id '{r.Id}'");
    }

    private static (List<ReadingDefinition> Readings, List<IdentificationRecord> Ident, string ModuleId, string? Model,
        List<SnapshotRecord> Snapshots) LoadFile(string file, bool standard)
    {
        var dto = Read(file);
        var moduleId = Required(dto.ModuleId, "moduleId", file);
        var source = Required(dto.Source, "source", file);
        string? model = null;
        if (!standard) model = Required(dto.EcuModel, "ecuModel", file);

        var readings = new List<ReadingDefinition>();
        foreach (var r in dto.Readings ?? new())
        {
            var id = Required(r.Id, "reading id", file);
            var service = ParseService(r.Service, id, file);
            var ident = ParseIdentifier(r.Identifier, id, file);
            if (r.RecordLength is null) throw new DatabaseException(file, $"reading '{id}': missing 'recordLength'");
            if (r.Verified is null) throw new DatabaseException(file, $"reading '{id}': missing 'verified'");
            readings.Add(new ReadingDefinition(
                id, moduleId, model, Required(r.Name, $"reading '{id}' name", file), r.Group ?? "Other",
                service, ident, r.RecordLength.Value, ParseParams(r.Params, id, file), source, r.Verified.Value, r.Notes));
        }

        var idents = new List<IdentificationRecord>();
        foreach (var r in dto.Identification ?? new())
        {
            var id = Required(r.Id, "identification id", file);
            idents.Add(new IdentificationRecord(moduleId, model ?? "", ParseService(r.Service, id, file),
                ParseIdentifier(r.Identifier, id, file), ParseParams(r.Params, id, file)));
        }
        var snapshots = new List<SnapshotRecord>();
        foreach (var r in dto.Snapshots ?? new())
        {
            var id = Required(r.Id, "snapshot id", file);
            if (ParseService(r.Service, id, file) != ReadingService.Kwp21)
                throw new DatabaseException(file, $"snapshot '{id}': only kwp21 snapshots are supported");
            var lid = ParseIdentifier(r.Identifier, id, file);
            if (lid > 0xFF) throw new DatabaseException(file, $"snapshot '{id}': bad local id");
            if (r.RecordLength is null) throw new DatabaseException(file, $"snapshot '{id}': missing 'recordLength'");
            var ps = ParseParams(r.Params, id, file);
            var selector = Required(r.Selector, $"snapshot '{id}' selector", file);
            if (ps.Count == 0 || ps[0].Name != selector)
                throw new DatabaseException(file, $"snapshot '{id}': the first param must be the selector '{selector}'");
            snapshots.Add(new SnapshotRecord(moduleId, model ?? "", (byte)lid, r.RecordLength.Value, ps));
        }
        return (readings, idents, moduleId, model, snapshots);
    }

    private static List<ReadingParam> ParseParams(List<ParamDto>? dtos, string readingId, string file)
    {
        var list = new List<ReadingParam>();
        foreach (var p in dtos ?? new())
        {
            var name = Required(p.Name, $"reading '{readingId}' param name", file);
            var bits = Required(p.Bits, $"reading '{readingId}' param '{name}' bits", file);
            ValidateBits(bits, readingId, name, file);
            if (!Enum.TryParse<ParamType>(p.Type, ignoreCase: true, out var type))
                throw new DatabaseException(file, $"reading '{readingId}' param '{name}': unknown type '{p.Type}'");
            var values = new Dictionary<long, string>();
            foreach (var (k, v) in p.Values ?? new())
            {
                if (!TryParseNumber(k, out var key))
                    throw new DatabaseException(file, $"reading '{readingId}' param '{name}': bad value key '{k}'");
                values[key] = v;
            }
            list.Add(new ReadingParam(name, p.DisplayName ?? name, bits, type, p.Factor ?? 1, p.Offset ?? 0, p.Units, values));
        }
        return list;
    }

    private static void ValidateBits(string bits, string readingId, string param, string file)
    {
        var m = BitsPattern.Match(bits);
        var ok = m.Success && int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) >= 1;
        if (ok && m.Groups[3].Success && m.Groups[3].Value != "n")
        {
            var startByte = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            var endByte = int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
            var startBit = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            var endBit = int.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture);
            ok = endByte > startByte || (endByte == startByte && endBit <= startBit);
        }
        if (!ok)
            throw new DatabaseException(file, $"reading '{readingId}' param '{param}': bad bits notation '{bits}'");
    }

    private static ReadingService ParseService(string? text, string id, string file) =>
        text?.ToLowerInvariant() switch
        {
            "obd01" => ReadingService.Obd01,
            "kwp21" => ReadingService.Kwp21,
            "uds22" => ReadingService.Uds22,
            _ => throw new DatabaseException(file, $"reading '{id}': unknown service '{text}' (use obd01, kwp21 or uds22)")
        };

    private static ushort ParseIdentifier(JsonElement? el, string id, string file)
    {
        if (el is { ValueKind: JsonValueKind.Number } n && n.TryGetInt32(out var i) && i is >= 0 and <= 0xFFFF)
            return (ushort)i;
        if (el is { ValueKind: JsonValueKind.String } s && TryParseNumber(s.GetString()!, out var v) && v is >= 0 and <= 0xFFFF)
            return (ushort)v;
        throw new DatabaseException(file, $"reading '{id}': bad or missing identifier");
    }

    private static bool TryParseNumber(string text, out long value)
    {
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return long.TryParse(text.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value);
        return long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
    }

    private static string Required(string? value, string field, string file) =>
        string.IsNullOrWhiteSpace(value) ? throw new DatabaseException(file, $"missing required field '{field}'") : value;

    private static FileDto Read(string file)
    {
        string json;
        try { json = File.ReadAllText(file); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new DatabaseException(file, "cannot read file: " + ex.Message, ex);
        }
        try
        {
            return JsonSerializer.Deserialize<FileDto>(json, Options)
                   ?? throw new DatabaseException(file, "file is empty");
        }
        catch (JsonException ex)
        {
            throw new DatabaseException(file, "invalid JSON: " + ex.Message, ex);
        }
    }

    private class FileDto
    {
        public string? ModuleId { get; set; }
        public string? EcuModel { get; set; }
        public string? Source { get; set; }
        public List<ReadingDto>? Readings { get; set; }
        public List<ReadingDto>? Identification { get; set; }
        public List<ReadingDto>? Snapshots { get; set; }
    }

    private class ReadingDto
    {
        public string? Id { get; set; }
        public string? Name { get; set; }
        public string? Group { get; set; }
        public string? Service { get; set; }
        public JsonElement? Identifier { get; set; }
        public int? RecordLength { get; set; }
        public bool? Verified { get; set; }
        public string? Notes { get; set; }
        public string? Selector { get; set; }
        public List<ParamDto>? Params { get; set; }
    }

    private class ParamDto
    {
        public string? Name { get; set; }
        public string? DisplayName { get; set; }
        public string? Bits { get; set; }
        public string? Type { get; set; }
        public double? Factor { get; set; }
        public double? Offset { get; set; }
        public string? Units { get; set; }
        public Dictionary<string, string>? Values { get; set; }
    }
}
