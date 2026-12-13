using System.Text.Json;

namespace PsaScan.Presentation.Settings;

/// <summary>
/// Small per-user settings file (<c>settings.json</c>): which live readings are ticked and which ECU model
/// was detected or chosen per VIN and module, and the auto-record on fault toggle. Writes are atomic (temp file + move); a corrupt file is
/// kept as <c>settings.json.bad</c> and the store starts empty.
/// Settings I/O never throws: a file that can't be read starts with defaults, and a save that fails keeps the change
/// in memory (the save is retried on the next change) and is reported once through <see cref="SaveFailed"/>.
/// </summary>
public class UserSettingsStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly object _lock = new();
    private readonly string _folder;
    private readonly string _file;
    private readonly SettingsFiles _files;
    private Data _data;
    private string? _startupProblem;
    private string? _lastSaveError;

    public UserSettingsStore(string folder) : this(folder, new SettingsFiles()) { }

    /// <param name="files">File-system seam (tests).</param>
    internal UserSettingsStore(string folder, SettingsFiles files)
    {
        _folder = folder;
        _file = Path.Combine(folder, "settings.json");
        _files = files;
        _data = Load();
        if (_startupProblem is null && !SafeExists(_file))
        {
            Save(out var error);
            _startupProblem = error;
        }
    }

    /// <summary>
    /// Raised (on the caller's thread, outside the lock) with "Settings couldn't be saved: …" when a save fails after
    /// the last one worked: once per run of failures, not on every change.
    /// </summary>
    public event EventHandler<string>? SaveFailed;

    /// <summary>The message of the last save if it failed; null once a save works again.</summary>
    public string? LastSaveError { get { lock (_lock) return _lastSaveError; } }

    /// <summary>A problem reading or first writing the file when the store was made (null if none); returned once.</summary>
    public string? TakeStartupProblem()
    {
        lock (_lock)
        {
            var p = _startupProblem;
            _startupProblem = null;
            return p;
        }
    }

    public string? ModelFor(string vin, string moduleId)
    {
        lock (_lock)
            return _data.Models.TryGetValue(vin, out var m) && m.TryGetValue(moduleId, out var model) ? model : null;
    }

    public void SetModel(string vin, string moduleId, string model)
    {
        string? failed;
        lock (_lock)
        {
            if (!_data.Models.TryGetValue(vin, out var m)) _data.Models[vin] = m = new();
            m[moduleId] = model;
            failed = Save();
        }
        if (failed is not null) SaveFailed?.Invoke(this, failed);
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
        string? failed = null;
        lock (_lock)
        {
            var changed = value ? _data.Checked.Add(readingId) : _data.Checked.Remove(readingId);
            if (changed) failed = Save();
        }
        if (failed is not null) SaveFailed?.Invoke(this, failed);
    }

    /// <summary>Live data's "Auto-record on fault" toggle. Off by default.</summary>
    public bool AutoRecordOnFault
    {
        get { lock (_lock) return _data.AutoRecordOnFault; }
        set
        {
            string? failed;
            lock (_lock)
            {
                if (_data.AutoRecordOnFault == value) return;
                _data.AutoRecordOnFault = value;
                failed = Save();
            }
            if (failed is not null) SaveFailed?.Invoke(this, failed);
        }
    }

    public IReadOnlyCollection<string> CheckedReadings
    {
        get { lock (_lock) return _data.Checked.OrderBy(x => x, StringComparer.Ordinal).ToList(); }
    }

    private bool SafeExists(string path)
    {
        try { return _files.Exists(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Never throws: anything unreadable gives the defaults (a corrupt file is kept as .bad).</summary>
    private Data Load()
    {
        try
        {
            if (!_files.Exists(_file)) return new Data();
            var d = JsonSerializer.Deserialize<Data>(_files.ReadAllText(_file));
            if (d is null) throw new JsonException("empty");
            d.Checked ??= new();
            d.Models ??= new();
            return d;
        }
        catch (JsonException)
        {
            try { _files.Copy(_file, _file + ".bad"); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return new Data();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // Not overwritten later unless a setting changes: a locked file is not replaced by defaults at startup.
            _startupProblem = $"Settings couldn't be read: {ex.Message}";
            return new Data();
        }
    }

    /// <summary>
    /// Writes the settings (under <see cref="_lock"/>). Returns the message to raise through <see cref="SaveFailed"/>
    /// when this save failed and the last one did not; null otherwise. The in-memory settings are kept either way.
    /// </summary>
    private string? Save() => Save(out _);

    private string? Save(out string? error)
    {
        var temp = Path.Combine(_folder, "settings." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            _files.CreateDirectory(_folder);
            _files.WriteAllText(temp, JsonSerializer.Serialize(_data, Json));
            _files.Move(temp, _file);
            _lastSaveError = error = null;
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            var first = _lastSaveError is null;
            _lastSaveError = error = $"Settings couldn't be saved: {ex.Message}";
            return first ? error : null;
        }
        finally
        {
            try { if (_files.Exists(temp)) _files.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private class Data
    {
        public HashSet<string> Checked { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, Dictionary<string, string>> Models { get; set; } = new(StringComparer.Ordinal);
        public bool AutoRecordOnFault { get; set; }
    }
}

/// <summary>The file operations the settings store uses; overridable so tests can make them fail.</summary>
internal class SettingsFiles
{
    public virtual bool Exists(string path) => File.Exists(path);
    public virtual string ReadAllText(string path) => File.ReadAllText(path);
    public virtual void WriteAllText(string path, string text) => File.WriteAllText(path, text);
    public virtual void Move(string from, string to) => File.Move(from, to, overwrite: true);
    public virtual void Copy(string from, string to) => File.Copy(from, to, overwrite: true);
    public virtual void Delete(string path) => File.Delete(path);
    public virtual void CreateDirectory(string path) => Directory.CreateDirectory(path);
}
