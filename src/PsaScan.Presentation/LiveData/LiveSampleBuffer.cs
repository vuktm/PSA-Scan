using PsaScan.Core.LiveData;

namespace PsaScan.Presentation.LiveData;

/// <summary>
/// Collects poll cycles on the poller thread and hands them to the UI at most once per <see cref="Interval"/>:
/// only the latest value of each reading is kept (intermediate ones are dropped), but min/max cover every value.
/// Thread-safe; the UI side calls <see cref="Drain"/>.
/// </summary>
internal sealed class LiveSampleBuffer
{
    public static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(200);

    private readonly object _gate = new();
    private readonly Dictionary<string, LiveSample> _latest = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (double Min, double Max)> _range = new(StringComparer.Ordinal);
    private DateTimeOffset _lastPush = DateTimeOffset.MinValue;
    private bool _scheduled;

    /// <summary>Stores a cycle. True when the caller should now dispatch one UI update (which must call <see cref="Drain"/>).</summary>
    public bool Offer(IReadOnlyList<LiveSample> cycle, DateTimeOffset now)
    {
        lock (_gate)
        {
            foreach (var s in cycle)
            {
                _latest[s.ReadingId] = s;
                if (s.Value is { Status: ValueStatus.Ok, Number: double d })
                    _range[s.ReadingId] = _range.TryGetValue(s.ReadingId, out var r) ? (Math.Min(r.Min, d), Math.Max(r.Max, d)) : (d, d);
            }
            if (_scheduled || now - _lastPush < Interval) return false;
            _scheduled = true;
            _lastPush = now;
            return true;
        }
    }

    /// <summary>The latest sample of each reading since the last drain, with the min/max seen so far.</summary>
    public List<(LiveSample Sample, double? Min, double? Max)> Drain()
    {
        lock (_gate)
        {
            _scheduled = false;
            var result = new List<(LiveSample, double?, double?)>(_latest.Count);
            foreach (var s in _latest.Values)
            {
                var has = _range.TryGetValue(s.ReadingId, out var r);
                result.Add((s, has ? r.Min : null, has ? r.Max : null));
            }
            _latest.Clear();
            return result;
        }
    }
}
