using System.Globalization;
using System.Text;
using System.Text.Json;

namespace PsaScan.Core.LiveData;

public record RecordedReading(string Id, string Name, string? Units, string Source, bool Verified, bool Checked);

public record RecordingHeader(string AppVersion, string? Vin, string Adapter, DateTimeOffset Start, IReadOnlyList<RecordedReading> Readings);

public record Marker(DateTimeOffset Time, string? Note);

public record LiveRecordingFile(RecordingHeader Header, IReadOnlyList<LiveSample> Samples, IReadOnlyList<Marker> Markers, bool WasTruncated,
    string? Name = null);

/// <summary>
/// Writes a <c>.psalive</c> JSON Lines file: a header line, then one line per poll cycle and per marker.
/// Flushed at least once a second (on Add/AddMarker and by a timer on the injected clock) and on dispose, so a
/// crash or unplugged adapter loses at most the last second. Add (poller thread) and AddMarker (UI thread) are thread-safe.
/// </summary>
public sealed class LiveRecordingWriter : IAsyncDisposable
{
    private static readonly TimeSpan FlushEvery = TimeSpan.FromSeconds(1);

    private readonly object _gate = new();
    private readonly StreamWriter _out;
    private readonly TimeProvider _clock;
    private readonly ITimer _timer;
    private DateTimeOffset _lastFlush;
    private bool _dirty;
    private bool _disposed;
    private Exception? _fault;

    /// <summary>Raised once, on the thread that hit the error, when writing fails (disk full, drive removed...). The writer then stops writing.</summary>
    public event Action<Exception>? Faulted;
    public bool IsFaulted { get { lock (_gate) return _fault is not null; } }
    public Exception? Fault { get { lock (_gate) return _fault; } }

    private LiveRecordingWriter(Stream stream, RecordingHeader h, TimeProvider clock)
    {
        _clock = clock;
        _out = new StreamWriter(stream, new UTF8Encoding(false)) { NewLine = "\n" };
        _out.WriteLine(LiveRecording.HeaderLine(h));
        _out.Flush();
        _lastFlush = clock.GetUtcNow();
        _timer = clock.CreateTimer(_ => Tick(), null, FlushEvery, FlushEvery);
    }

    public static LiveRecordingWriter Create(string path, RecordingHeader h, TimeProvider? clock = null) =>
        Create(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read), h, clock);

    /// <summary>Writes to <paramref name="stream"/>, which the writer then owns (disposed with it or if the header fails).</summary>
    public static LiveRecordingWriter Create(Stream stream, RecordingHeader h, TimeProvider? clock = null)
    {
        try { return new LiveRecordingWriter(stream, h, clock ?? TimeProvider.System); }
        catch { stream.Dispose(); throw; }
    }

    public void Add(IReadOnlyList<LiveSample> cycle)
    {
        if (cycle.Count == 0) return;
        WriteLine(LiveRecording.CycleLine(cycle));
    }

    public void AddMarker(Marker m) => WriteLine(LiveRecording.MarkerLine(m));

    /// <summary>
    /// Appends the recording's name (the last name line wins) and flushes. A no-op once the writer has faulted or
    /// been disposed, so a failing disk cannot make naming throw.
    /// </summary>
    public void SetName(string name) => WriteLine(LiveRecording.NameLine(name), flush: true);

    private static bool IsIoError(Exception e) => e is IOException or UnauthorizedAccessException or ObjectDisposedException;

    private void Tick()
    {
        Exception? raised = null;
        lock (_gate)
        {
            if (_disposed || _fault is not null || !_dirty) return;
            try { FlushLocked(); }
            catch (Exception e) when (IsIoError(e)) { raised = SetFault(e); }
        }
        if (raised is not null) Faulted?.Invoke(raised);
    }

    private void WriteLine(string line, bool flush = false)
    {
        Exception? raised = null;
        lock (_gate)
        {
            if (_disposed || _fault is not null) return;
            try
            {
                _out.WriteLine(line);
                _dirty = true;
                if (flush || _clock.GetUtcNow() - _lastFlush >= FlushEvery) FlushLocked();
            }
            catch (Exception e) when (IsIoError(e)) { raised = SetFault(e); }
        }
        if (raised is not null) Faulted?.Invoke(raised);
    }

    private Exception SetFault(Exception e) => _fault = e; // caller holds the lock

    private void FlushLocked()
    {
        _out.Flush();
        _dirty = false;
        _lastFlush = _clock.GetUtcNow();
    }

    public async ValueTask DisposeAsync()
    {
        try { await _timer.DisposeAsync(); } catch { /* timer teardown must not mask the file release */ }
        Exception? raised = null;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            try { if (_fault is null) _out.Flush(); }
            catch (Exception e) when (IsIoError(e)) { raised = SetFault(e); }
            try { _out.Dispose(); }
            catch (Exception e) when (IsIoError(e)) { if (_fault is null) raised = SetFault(e); }
        }
        if (raised is not null) Faulted?.Invoke(raised);
    }
}

public static class LiveRecording
{
    internal static string HeaderLine(RecordingHeader h)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("type", "header");
            w.WriteNumber("version", 1);
            w.WriteString("appVersion", h.AppVersion);
            if (h.Vin is null) w.WriteNull("vin"); else w.WriteString("vin", h.Vin);
            w.WriteString("adapter", h.Adapter);
            w.WriteString("start", h.Start.ToString("O", CultureInfo.InvariantCulture));
            w.WriteStartArray("readings");
            foreach (var r in h.Readings)
            {
                w.WriteStartObject();
                w.WriteString("id", r.Id);
                w.WriteString("name", r.Name);
                if (r.Units is null) w.WriteNull("units"); else w.WriteString("units", r.Units);
                w.WriteString("source", r.Source);
                w.WriteBoolean("verified", r.Verified);
                w.WriteBoolean("checked", r.Checked);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    internal static string CycleLine(IReadOnlyList<LiveSample> cycle)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("type", "cycle");
            w.WriteString("t", cycle[0].Time.ToString("O", CultureInfo.InvariantCulture));
            w.WriteStartArray("samples");
            foreach (var s in cycle)
            {
                w.WriteStartObject();
                w.WriteString("id", s.ReadingId);
                if (s.Raw is null) w.WriteNull("raw"); else w.WriteString("raw", Convert.ToHexString(s.Raw));
                w.WriteString("status", s.Value.Status.ToString());
                if (s.Value.Number is double d) w.WriteNumber("num", d); else w.WriteNull("num");
                if (s.Value.Text is null) w.WriteNull("text"); else w.WriteString("text", s.Value.Text);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    internal static string MarkerLine(Marker m)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("type", "marker");
            w.WriteString("t", m.Time.ToString("O", CultureInfo.InvariantCulture));
            if (m.Note is null) w.WriteNull("note"); else w.WriteString("note", m.Note);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    internal static string NameLine(string name)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("type", "name");
            w.WriteString("name", name);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private const int MaxFileNameLength = 80;

    /// <summary>
    /// A file name stem (no extension) for a recording name: <c>\ / : * ? " &lt; &gt; |</c> and control characters are
    /// removed, the result is trimmed (also of trailing dots) and cut to 80 characters; "recording" if nothing is left.
    /// </summary>
    public static string SuggestFileName(string name)
    {
        var sb = new StringBuilder();
        foreach (var c in name ?? "")
            if (!char.IsControl(c) && "\\/:*?\"<>|".IndexOf(c) < 0) sb.Append(c);
        var s = sb.ToString().Trim();
        if (s.Length > MaxFileNameLength) s = s[..MaxFileNameLength];
        s = s.TrimEnd(' ', '.').TrimStart();
        return s.Length == 0 ? "recording" : s;
    }

    /// <summary>Reads a recording. A broken last line sets WasTruncated; a broken earlier line or header throws.</summary>
    public static LiveRecordingFile Read(string path)
    {
        string[] lines;
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var sr = new StreamReader(fs, Encoding.UTF8))
            lines = sr.ReadToEnd().Split('\n');
        // a trailing newline yields an empty final element
        var count = lines.Length;
        while (count > 0 && lines[count - 1].Trim('\r', '\0').Length == 0 && lines[count - 1].Length == 0) count--;

        if (count == 0) throw new InvalidDataException("Recording is empty (no header).");
        RecordingHeader header;
        try { header = ParseHeader(lines[0]); }
        catch (Exception e) when (e is JsonException or InvalidDataException or KeyNotFoundException or InvalidOperationException or FormatException)
        { throw new InvalidDataException("Recording has a missing or invalid header (line 1).", e); }

        var byId = header.Readings.ToDictionary(r => r.Id, r => r.Units);
        var samples = new List<LiveSample>();
        var markers = new List<Marker>();
        var truncated = false;
        string? name = null;
        for (var i = 1; i < count; i++)
        {
            var line = lines[i].TrimEnd('\r');
            if (line.Length == 0) continue;
            try { ParseLine(line, byId, samples, markers, ref name); }
            catch (Exception e) when (e is JsonException or InvalidDataException or KeyNotFoundException or InvalidOperationException or FormatException)
            {
                if (i == count - 1) { truncated = true; break; }
                throw new InvalidDataException($"Recording line {i + 1} is not valid.", e);
            }
        }
        return new LiveRecordingFile(header, samples, markers, truncated, name);
    }

    private static RecordingHeader ParseHeader(string line)
    {
        using var doc = JsonDocument.Parse(line);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || root.GetProperty("type").GetString() != "header")
            throw new InvalidDataException("First line is not a header.");
        var readings = new List<RecordedReading>();
        foreach (var r in root.GetProperty("readings").EnumerateArray())
            readings.Add(new RecordedReading(r.GetProperty("id").GetString()!, r.GetProperty("name").GetString()!,
                OptStr(r, "units"), r.GetProperty("source").GetString()!, r.GetProperty("verified").GetBoolean(), r.GetProperty("checked").GetBoolean()));
        return new RecordingHeader(root.GetProperty("appVersion").GetString()!, OptStr(root, "vin"), root.GetProperty("adapter").GetString()!,
            ParseTime(root.GetProperty("start")), readings);
    }

    private static string? OptStr(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static DateTimeOffset ParseTime(JsonElement e) =>
        DateTimeOffset.Parse(e.GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private static void ParseLine(string line, Dictionary<string, string?> units, List<LiveSample> samples, List<Marker> markers, ref string? name)
    {
        using var doc = JsonDocument.Parse(line);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Line is not an object.");
        switch (root.GetProperty("type").GetString())
        {
            case "cycle":
            {
                var t = ParseTime(root.GetProperty("t"));
                var batch = new List<LiveSample>();
                foreach (var s in root.GetProperty("samples").EnumerateArray())
                {
                    var id = s.GetProperty("id").GetString()!;
                    var status = Enum.Parse<ValueStatus>(s.GetProperty("status").GetString()!);
                    byte[]? raw = s.TryGetProperty("raw", out var rv) && rv.ValueKind == JsonValueKind.String ? Convert.FromHexString(rv.GetString()!) : null;
                    double? num = s.TryGetProperty("num", out var nv) && nv.ValueKind == JsonValueKind.Number ? nv.GetDouble() : null;
                    units.TryGetValue(id, out var u);
                    batch.Add(new LiveSample(t, id, raw, new DecodedValue(id, status, num, OptStr(s, "text"), u)));
                }
                samples.AddRange(batch);
                break;
            }
            case "marker":
                markers.Add(new Marker(ParseTime(root.GetProperty("t")), OptStr(root, "note")));
                break;
            case "name":
                name = root.GetProperty("name").GetString();
                break;
            default:
                break; // unknown type: forward compatibility
        }
    }

    public static void ExportCsv(LiveRecordingFile f, TextWriter w)
    {
        var readings = f.Header.Readings;
        var cols = new List<string> { "time" };
        cols.AddRange(readings.Select(r => r.Units is null ? r.Name : $"{r.Name} ({r.Units})"));
        cols.Add("marker");
        w.Write(string.Join(",", cols.Select(Esc)));
        w.WriteLine();

        var index = new Dictionary<string, int>();
        for (var i = 0; i < readings.Count; i++) index.TryAdd(readings[i].Id, i);

        // group samples into cycles by consecutive equal time
        var cycles = new List<(DateTimeOffset T, string[] Cells)>();
        foreach (var s in f.Samples)
        {
            if (cycles.Count == 0 || cycles[^1].T != s.Time) cycles.Add((s.Time, new string[readings.Count]));
            if (index.TryGetValue(s.ReadingId, out var col)) cycles[^1].Cells[col] = Cell(s.Value);
        }

        var markers = f.Markers.OrderBy(m => m.Time).ToList();
        var mi = 0;
        foreach (var (t, cells) in cycles)
        {
            var notes = new List<string>();
            while (mi < markers.Count && markers[mi].Time <= t) notes.Add(markers[mi++].Note ?? "marker");
            WriteRow(w, t, cells, string.Join("; ", notes));
        }
        var empty = new string[readings.Count];
        for (; mi < markers.Count; mi++)
            WriteRow(w, markers[mi].Time, empty, markers[mi].Note ?? "marker");
    }

    private static void WriteRow(TextWriter w, DateTimeOffset t, string[] cells, string marker)
    {
        var parts = new List<string> { t.ToString("O", CultureInfo.InvariantCulture) };
        parts.AddRange(cells.Select(c => Esc(c ?? "")));
        parts.Add(Esc(marker));
        w.Write(string.Join(",", parts));
        w.WriteLine();
    }

    private static string Cell(DecodedValue v) => v.Status switch
    {
        ValueStatus.Ok when v.Number is double d => d.ToString("R", CultureInfo.InvariantCulture),
        ValueStatus.Ok => v.Text ?? "",
        ValueStatus.NoAnswer => "no answer",
        ValueStatus.DecodeError => "decode error",
        ValueStatus.WrongModel => "wrong model?",
        _ => "",
    };

    private static string Esc(string s) =>
        s.AndAny(',', '"', '\n', '\r') ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;

    private static bool AndAny(this string s, params char[] c) => s.IndexOfAny(c) >= 0;
}
