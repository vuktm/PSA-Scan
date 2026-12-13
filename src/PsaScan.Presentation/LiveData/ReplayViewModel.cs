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
    private readonly DateTimeOffset[] _cycleTimes;
    private readonly Dictionary<string, Track> _tracks = new(StringComparer.Ordinal);
    private readonly TimeProvider _clock;
    private readonly Action<Action> _dispatch;
    private readonly Func<Task<string?>>? _pickRecording;
    private readonly Action<string>? _report;
    private ITimer? _timer;

    /// <summary>
    /// One reading's samples, indexed once so that a position change is a few binary searches per row
    /// (a 30-minute recording of 60 readings scrubs smoothly).
    /// </summary>
    private sealed class Track
    {
        /// <summary>Cycle index of each sample, ascending; <see cref="Values"/> in the same order.</summary>
        public readonly List<int> SampleCycles = new();
        public readonly List<DecodedValue> Values = new();
        /// <summary>Cycle index of each numeric value; <see cref="Points"/>, <see cref="MinUpTo"/>, <see cref="MaxUpTo"/> in the same order.</summary>
        public readonly List<int> PointCycles = new();
        public readonly List<HistoryPoint> Points = new();
        public readonly List<double> MinUpTo = new();
        public readonly List<double> MaxUpTo = new();
    }

    /// <param name="pickRecording">Asks for the recording to compare with (Compare with…); null = cancelled.</param>
    /// <param name="report">Shows a message in the page's status line (a recording that would not open).</param>
    public ReplayViewModel(string path, LiveRecordingFile file, IReadOnlyList<LiveReadingRowViewModel> rows,
        TimeProvider clock, Action<Action> dispatch, Func<Task<string?>>? pickRecording = null, Action<string>? report = null)
    {
        _pickRecording = pickRecording;
        _report = report;
        Path = path;
        File = file;
        _rows = rows;
        _clock = clock;
        _dispatch = dispatch;
        var cycles = file.Samples.GroupBy(s => s.Time).OrderBy(g => g.Key).ToList();
        _cycleTimes = cycles.Select(g => g.Key).ToArray();
        for (var c = 0; c < cycles.Count; c++)
        {
            foreach (var s in cycles[c])
            {
                if (!_tracks.TryGetValue(s.ReadingId, out var t)) _tracks[s.ReadingId] = t = new Track();
                t.SampleCycles.Add(c);
                t.Values.Add(s.Value);
                if (s.Value is not { Status: ValueStatus.Ok, Number: double d }) continue;
                var n = t.Points.Count;
                t.PointCycles.Add(c);
                t.Points.Add(new HistoryPoint(cycles[c].Key, d));
                t.MinUpTo.Add(n == 0 ? d : Math.Min(t.MinUpTo[n - 1], d));
                t.MaxUpTo.Add(n == 0 ? d : Math.Max(t.MaxUpTo[n - 1], d));
            }
        }
        Start = _cycleTimes.Length > 0 ? _cycleTimes[0] : file.Header.Start;
        End = _cycleTimes.Length > 0 ? _cycleTimes[^1] : Start;
        Markers = file.Markers.OrderBy(m => m.Time).ToList();
        Apply();
    }

    public string Path { get; }
    public string FileName => System.IO.Path.GetFileName(Path);
    /// <summary>The recording's name, or its file name when it has none.</summary>
    public string Label => string.IsNullOrWhiteSpace(File.Name) ? FileName : File.Name;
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

    /// <summary>The recording this one is compared with; null when not comparing.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsComparing))]
    private ComparisonViewModel? comparison;

    public bool IsComparing => Comparison is not null;

    [RelayCommand]
    private async Task CompareWithAsync()
    {
        if (_pickRecording is null) return;
        string? path;
        LiveRecordingFile b;
        try
        {
            path = await _pickRecording();
            if (string.IsNullOrEmpty(path)) return;
            b = LiveRecording.Read(path);
        }
        catch (Exception ex)
        {
            _report?.Invoke($"Could not open the recording: {ex.Message}");
            return;
        }
        var c = new ComparisonViewModel(File, Label);
        c.Load(b, string.IsNullOrWhiteSpace(b.Name) ? System.IO.Path.GetFileName(path) : b.Name);
        Comparison = c;
    }

    [RelayCommand]
    private void CloseComparison() => Comparison = null;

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
        var cycle = LastAtOrBefore(_cycleTimes, at); // -1 = before the first cycle

        foreach (var row in _rows)
        {
            var shown = _tracks.TryGetValue(row.Id, out var t) ? CountUpTo(t.SampleCycles, cycle) : 0;
            if (t is null || shown == 0)
            {
                row.Reset();
                continue;
            }
            var points = CountUpTo(t.PointCycles, cycle);
            row.Show(t.Values[shown - 1], points > 0 ? t.MinUpTo[points - 1] : null, points > 0 ? t.MaxUpTo[points - 1] : null);
            row.History.SetPrefix(t.Points, points);
        }
    }

    /// <summary>Index of the last time at or before <paramref name="at"/>, or -1.</summary>
    private static int LastAtOrBefore(DateTimeOffset[] times, DateTimeOffset at)
    {
        int lo = 0, hi = times.Length; // first index with time > at
        while (lo < hi)
        {
            var mid = (lo + hi) >>> 1;
            if (times[mid] <= at) lo = mid + 1;
            else hi = mid;
        }
        return lo - 1;
    }

    /// <summary>How many of the ascending <paramref name="cycles"/> are at or before <paramref name="cycle"/>.</summary>
    private static int CountUpTo(List<int> cycles, int cycle)
    {
        int lo = 0, hi = cycles.Count;
        while (lo < hi)
        {
            var mid = (lo + hi) >>> 1;
            if (cycles[mid] <= cycle) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    public void Dispose() => Pause();
}
