using PsaScan.Core.LiveData;

namespace PsaScan.Presentation.LiveData;

/// <summary>
/// The last <see cref="Span"/> (60 s) of poll cycles, kept while live data runs so auto-record can write the minute
/// before a fault. Bounded by time: a cycle whose time is older than now − 60 s (by the caller's clock) is dropped on
/// every add and snapshot. Thread-safe.
/// </summary>
internal sealed class LiveCycleRing
{
    public static readonly TimeSpan Span = TimeSpan.FromSeconds(60);

    private readonly object _gate = new();
    private readonly Queue<IReadOnlyList<LiveSample>> _cycles = new();

    public int Count { get { lock (_gate) return _cycles.Count; } }

    /// <summary>Adds a (non-empty) cycle; its time is its first sample's, as in a recording.</summary>
    public void Add(IReadOnlyList<LiveSample> cycle, DateTimeOffset now)
    {
        if (cycle.Count == 0) return;
        lock (_gate)
        {
            _cycles.Enqueue(cycle);
            Prune(now);
        }
    }

    /// <summary>The cycles of the last 60 s, oldest first.</summary>
    public List<IReadOnlyList<LiveSample>> Snapshot(DateTimeOffset now)
    {
        lock (_gate)
        {
            Prune(now);
            return _cycles.ToList();
        }
    }

    public void Clear()
    {
        lock (_gate) _cycles.Clear();
    }

    private void Prune(DateTimeOffset now)
    {
        var oldest = now - Span;
        while (_cycles.Count > 0 && _cycles.Peek()[0].Time < oldest) _cycles.Dequeue();
    }
}
