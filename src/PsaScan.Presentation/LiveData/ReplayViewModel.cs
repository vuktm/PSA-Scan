using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PsaScan.Core.LiveData;

namespace PsaScan.Presentation.LiveData;

/// <summary>
/// Plays a <c>.psalive</c> recording into the live page's rows: <see cref="Position"/> (0..1 of the recording's
/// time span) shows each reading's last value at or before that time, with min/max and the graph up to it.
/// </summary>
public sealed partial class ReplayViewModel : ObservableObject, IDisposable
{
    private static readonly TimeSpan PlayTick = TimeSpan.FromMilliseconds(200);

    private readonly IReadOnlyList<LiveReadingRowViewModel> _rows;
    private readonly List<(DateTimeOffset Time, List<LiveSample> Samples)> _cycles;
    private readonly TimeProvider _clock;
    private readonly Action<Action> _dispatch;
    private ITimer? _timer;

    public ReplayViewModel(string path, LiveRecordingFile file, IReadOnlyList<LiveReadingRowViewModel> rows,
        TimeProvider clock, Action<Action> dispatch)
    {
        Path = path;
        File = file;
        _rows = rows;
        _clock = clock;
        _dispatch = dispatch;
        _cycles = file.Samples.GroupBy(s => s.Time).OrderBy(g => g.Key).Select(g => (g.Key, g.ToList())).ToList();
        Start = _cycles.Count > 0 ? _cycles[0].Time : file.Header.Start;
        End = _cycles.Count > 0 ? _cycles[^1].Time : Start;
        Markers = file.Markers.OrderBy(m => m.Time).ToList();
        Apply();
    }

    public string Path { get; }
    public string FileName => System.IO.Path.GetFileName(Path);
    public LiveRecordingFile File { get; }
    public IReadOnlyList<Marker> Markers { get; }
    public DateTimeOffset Start { get; }
    public DateTimeOffset End { get; }
    public TimeSpan Duration => End - Start;
    public bool WasTruncated => File.WasTruncated;

    /// <summary>0 = first cycle, 1 = last cycle.</summary>
    [ObservableProperty] private double position;
    [ObservableProperty] private bool isPlaying;
    [ObservableProperty] private TimeSpan positionTime;

    partial void OnPositionChanged(double value)
    {
        var clamped = Math.Clamp(double.IsNaN(value) ? 0 : value, 0, 1);
        if (clamped != value) { Position = clamped; return; }
        Apply();
    }

    [RelayCommand]
    private void TogglePlay()
    {
        if (IsPlaying) Pause();
        else Play();
    }

    public void Play()
    {
        if (IsPlaying || Duration <= TimeSpan.Zero) return;
        if (Position >= 1) Position = 0;
        IsPlaying = true;
        _timer = _clock.CreateTimer(_ => _dispatch(() => Advance(PlayTick)), null, PlayTick, PlayTick);
    }

    public void Pause()
    {
        IsPlaying = false;
        _timer?.Dispose();
        _timer = null;
    }

    /// <summary>Moves the position on by real playing time; pauses at the end.</summary>
    internal void Advance(TimeSpan elapsed)
    {
        if (!IsPlaying) return;
        var next = Duration <= TimeSpan.Zero ? 1 : Position + elapsed / Duration;
        Position = Math.Min(1, next);
        if (Position >= 1) Pause();
    }

    [RelayCommand]
    private void JumpToMarker(Marker? marker)
    {
        if (marker is null) return;
        Position = Duration <= TimeSpan.Zero ? 0 : Math.Clamp((marker.Time - Start) / Duration, 0, 1);
    }

    private void Apply()
    {
        var at = Start + Duration * Position;
        PositionTime = at - Start;
        var latest = new Dictionary<string, LiveSample>(StringComparer.Ordinal);
        var range = new Dictionary<string, (double Min, double Max)>(StringComparer.Ordinal);
        var history = new Dictionary<string, List<HistoryPoint>>(StringComparer.Ordinal);

        foreach (var (time, samples) in _cycles)
        {
            if (time > at) break;
            foreach (var s in samples)
            {
                latest[s.ReadingId] = s;
                if (s.Value is not { Status: ValueStatus.Ok, Number: double d }) continue;
                range[s.ReadingId] = range.TryGetValue(s.ReadingId, out var r) ? (Math.Min(r.Min, d), Math.Max(r.Max, d)) : (d, d);
                if (!history.TryGetValue(s.ReadingId, out var h)) history[s.ReadingId] = h = new();
                h.Add(new HistoryPoint(time, d));
            }
        }

        foreach (var row in _rows)
        {
            if (!latest.TryGetValue(row.Id, out var s)) { row.Reset(); continue; }
            var has = range.TryGetValue(row.Id, out var r);
            row.Show(s.Value, has ? r.Min : null, has ? r.Max : null);
            row.History.Set(history.TryGetValue(row.Id, out var h) ? h : new List<HistoryPoint>());
        }
    }

    public void Dispose() => Pause();
}
