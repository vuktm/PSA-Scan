namespace PsaScan.Presentation.LiveData;

/// <summary>
/// Auto-record's trigger rules (spec 6.7), fed with each <c>01 01</c> answer: the engine light going from off to on,
/// or the stored engine code count rising above the highest seen since Start. The first answer is the baseline.
/// Not thread-safe: one poller thread feeds it.
/// </summary>
internal sealed class FaultTrigger
{
    private bool? _mil;
    private int _highest = -1;

    /// <returns>The marker note when this answer is a trigger, otherwise null.</returns>
    public string? Offer(bool mil, int count)
    {
        var lightOn = _mil == false && mil;
        var newCode = _highest >= 0 && count > _highest;
        var note = (lightOn, newCode) switch
        {
            (true, true) => $"Engine light on, new engine fault (codes {_highest} → {count})",
            (true, false) => "Engine light on",
            (false, true) => $"New engine fault (codes {_highest} → {count})",
            _ => null,
        };
        _mil = mil;
        if (count > _highest) _highest = count;
        return note;
    }
}
