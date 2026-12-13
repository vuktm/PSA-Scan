using System.Text.Json;

namespace PsaScan.Presentation.Settings;

/// <summary>
/// Small per-user settings file (<c>settings.json</c>): which live readings are ticked and which ECU model
/// was detected or chosen per VIN and module, and the auto-record on fault toggle. Writes are atomic (temp file + move); a corrupt file is
/// kept as <c>settings.json.bad</c> and the store starts empty.
/// </summary>
public class UserSettingsStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly object _lock = new();
    private readonly string _folder;
    private readonly string _file;
    private Data _data;

    public UserSettingsStore(string folder)
    {
        _folder = folder;
        _file = Path.Combine(folder, "settings.json");
        Directory.CreateDirectory(folder);
        _data = Load();
        if (!File.Exists(_file)) Save();
    }

    public string? ModelFor(string vin, string moduleId)
    {
        lock (_lock)
            return _data.Models.TryGetValue(vin, out var m) && m.TryGetValue(moduleId, out var model) ? model : null;
    }

    public void SetModel(string vin, string moduleId, string model)
    {
        lock (_lock)
        {
            if (!_data.Models.TryGetValue(vin, out var m)) _data.Models[vin] = m = new();
            m[moduleId] = model;
            Save();
        }
        ModelChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Raised (on the caller's thread) after <see cref="SetModel"/>.</summary>
    public event EventHandler? ModelChanged;

    public bool IsChecked(string readingId)
    {
        lock (_lock) return _data.Checked.Contains(readingId);
    }

    public void SetChecked(string readingId, bool value)
    {
        lock (_lock)
        {
            var changed = value ? _data.Checked.Add(readingId) : _data.Checked.Remove(readingId);
            if (changed) Save();
        }
    }

    /// <summary>Live data's "Auto-record on fault" toggle. Off by default.</summary>
    public bool AutoRecordOnFault
    {
        get { lock (_lock) return _data.AutoRecordOnFault; }
        set
        {
            lock (_lock)
            {
                if (_data.AutoRecordOnFault == value) return;
                _data.AutoRecordOnFault = value;
                Save();
            }
        }
    }

    public IReadOnlyCollection<string> CheckedReadings
    {
        get { lock (_lock) return _data.Checked.OrderBy(x => x, StringComparer.Ordinal).ToList(); }
    }

    private Data Load()
    {
        if (!File.Exists(_file)) return new Data();
        try
        {
            var d = JsonSerializer.Deserialize<Data>(File.ReadAllText(_file));
            if (d is null) throw new JsonException("empty");
            d.Checked ??= new();
            d.Models ??= new();
            return d;
        }
        catch (JsonException)
        {
            try { File.Copy(_file, _file + ".bad", overwrite: true); } catch (IOException) { }
            return new Data();
        }
    }

    private void Save()
    {
        var temp = Path.Combine(_folder, "settings." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(_data, Json));
            File.Move(temp, _file, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private class Data
    {
        public HashSet<string> Checked { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, Dictionary<string, string>> Models { get; set; } = new(StringComparer.Ordinal);
        public bool AutoRecordOnFault { get; set; }
    }
}
