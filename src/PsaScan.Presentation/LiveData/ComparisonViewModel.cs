using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using PsaScan.Core.LiveData;

namespace PsaScan.Presentation.LiveData;

public enum ComparisonAlignment { FromStart, AtMarker }

/// <summary>
/// One reading's before/after figures. Min/max/avg are over the Ok numeric samples of the whole recording; null when the
/// reading is not in that recording or has no numeric values (text readings, only "no answer").
/// </summary>
public sealed record ComparisonRow(string Id, string Name, string Units,
    double? MinA, double? MaxA, double? AvgA, double? MinB, double? MaxB, double? AvgB, bool InA, bool InB)
{
    /// <summary>Shown where a figure does not exist.</summary>
    public const string Missing = "—";

    public double? DiffMin => MinB - MinA;
    public double? DiffMax => MaxB - MaxA;
    public double? DiffAvg => AvgB - AvgA;

    public string MinAText => Text(MinA);
    public string MaxAText => Text(MaxA);
    public string AvgAText => Text(AvgA);
    public string MinBText => Text(MinB);
    public string MaxBText => Text(MaxB);
    public string AvgBText => Text(AvgB);
    public string DiffAvgText
    {
        get
        {
            if (DiffAvg is not double d) return Missing;
            var t = Text(d);
            return t == "0" || t.StartsWith('-') ? t : "+" + t;
        }
    }

    /// <summary>Fewer decimals as the number grows, so the narrow columns are not cut off (2118.53 → 2118.5, 83049.2 → 83049).</summary>
    private static string Text(double? v)
    {
        if (v is not double d) return Missing;
        var rounded = Math.Round(d, Math.Abs(d) >= 1000 ? 0 : Math.Abs(d) >= 100 ? 1 : 2, MidpointRounding.AwayFromZero);
        if (rounded == 0) rounded = 0; // no "-0"
        return rounded.ToString("0.##", CultureInfo.CurrentCulture);
    }
}

/// <summary>
/// Before/after comparison of the replayed recording (A) with a second one (B): per-reading stats, computed once when
/// B is loaded, and B's numeric values placed on A's timeline, either from each recording's start or lined up at a
/// chosen ⚑ marker in each. The replay slider keeps driving A; B is drawn whole.
/// </summary>
public sealed partial class ComparisonViewModel : ObservableObject
{
    private readonly LiveRecordingFile _a;
    private readonly DateTimeOffset _startA;
    private readonly TimeSpan _durationA;
    private DateTimeOffset _startB;
    private TimeSpan _durationB;
    /// <summary>B's numeric values per reading, as seconds from B's start.</summary>
    private readonly Dictionary<string, List<(double Seconds, double Value)>> _pointsB = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ComparisonRow> _rowById = new(StringComparer.Ordinal);

    public ComparisonViewModel(LiveRecordingFile a, string labelA)
    {
        _a = a;
        LabelA = labelA;
        (_startA, _durationA) = Span(a);
        MarkersA = a.Markers.OrderBy(m => m.Time).ToList();
        selectedMarkerA = MarkersA.FirstOrDefault();
    }

    public string LabelA { get; }
    public string LabelB { get; private set; } = "";
    public string Title => $"A: {LabelA}  vs  B: {LabelB}";

    public IReadOnlyList<Marker> MarkersA { get; }
    public IReadOnlyList<Marker> MarkersB { get; private set; } = Array.Empty<Marker>();
    public bool HasMarkersA => MarkersA.Count > 0;
    public bool HasMarkersB => MarkersB.Count > 0;
    public bool CanAlignAtMarker => HasMarkersA && HasMarkersB;

    /// <summary>Every reading of A (in A's order), then those only in B.</summary>
    public IReadOnlyList<ComparisonRow> Rows { get; private set; } = Array.Empty<ComparisonRow>();

    public ComparisonRow? RowFor(string id) => _rowById.GetValueOrDefault(id);

    [ObservableProperty] private ComparisonAlignment alignment;
    [ObservableProperty] private Marker? selectedMarkerA;
    [ObservableProperty] private Marker? selectedMarkerB;

    /// <summary>Added to B's time from its start to put it on A's timeline (markerA − markerB when lined up at markers).</summary>
    [ObservableProperty] private TimeSpan offsetB;

    /// <summary>For the "At marker" radio button.</summary>
    public bool IsAtMarker
    {
        get => Alignment == ComparisonAlignment.AtMarker;
        set => Alignment = value ? ComparisonAlignment.AtMarker : ComparisonAlignment.FromStart;
    }

    /// <summary>For the "From start" radio button.</summary>
    public bool IsFromStart
    {
        get => Alignment == ComparisonAlignment.FromStart;
        set => Alignment = value ? ComparisonAlignment.FromStart : ComparisonAlignment.AtMarker;
    }

    /// <summary>The graph's X range in seconds from A's start: both recordings fit.</summary>
    public double XMinSeconds => Math.Min(0, OffsetB.TotalSeconds);
    public double XMaxSeconds => Math.Max(_durationA.TotalSeconds, (OffsetB + _durationB).TotalSeconds);

    partial void OnAlignmentChanged(ComparisonAlignment value)
    {
        OnPropertyChanged(nameof(IsAtMarker));
        OnPropertyChanged(nameof(IsFromStart));
        Realign();
    }

    partial void OnSelectedMarkerAChanged(Marker? value) => Realign();
    partial void OnSelectedMarkerBChanged(Marker? value) => Realign();

    partial void OnOffsetBChanged(TimeSpan value)
    {
        OnPropertyChanged(nameof(XMinSeconds));
        OnPropertyChanged(nameof(XMaxSeconds));
    }

    private void Realign() =>
        OffsetB = Alignment == ComparisonAlignment.AtMarker && SelectedMarkerA is { } ma && SelectedMarkerB is { } mb
            ? (ma.Time - _startA) - (mb.Time - _startB)
            : TimeSpan.Zero;

    /// <summary>Loads B and works out the stats (once; alignment does not change them).</summary>
    public void Load(LiveRecordingFile b, string labelB)
    {
        LabelB = labelB;
        (_startB, _durationB) = Span(b);
        MarkersB = b.Markers.OrderBy(m => m.Time).ToList();

        _pointsB.Clear();
        foreach (var s in b.Samples.OrderBy(s => s.Time))
        {
            if (Numeric(s.Value) is not double v) continue;
            if (!_pointsB.TryGetValue(s.ReadingId, out var list)) _pointsB[s.ReadingId] = list = new();
            list.Add(((s.Time - _startB).TotalSeconds, v));
        }

        var statsA = Stats(_a);
        var statsB = Stats(b);
        var rows = new List<ComparisonRow>();
        var inB = b.Header.Readings.ToDictionary(r => r.Id, StringComparer.Ordinal);
        foreach (var r in _a.Header.Readings)
        {
            var hasB = inB.ContainsKey(r.Id);
            rows.Add(Row(r, statsA.GetValueOrDefault(r.Id), hasB ? statsB.GetValueOrDefault(r.Id) : default, true, hasB));
        }
        var inA = _a.Header.Readings.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var r in b.Header.Readings.Where(r => !inA.Contains(r.Id)))
            rows.Add(Row(r, default, statsB.GetValueOrDefault(r.Id), false, true));
        Rows = rows;
        _rowById.Clear();
        foreach (var r in rows) _rowById[r.Id] = r;

        SelectedMarkerB = MarkersB.FirstOrDefault();
        foreach (var p in new[] { nameof(LabelB), nameof(Title), nameof(MarkersB), nameof(HasMarkersB), nameof(CanAlignAtMarker), nameof(Rows) })
            OnPropertyChanged(p);
        Realign();
        OnPropertyChanged(nameof(XMaxSeconds));
    }

    /// <summary>B's numeric values for a reading on A's timeline (A's start + B's time from its start + <see cref="OffsetB"/>).</summary>
    public IReadOnlyList<HistoryPoint> PointsB(string id) =>
        _pointsB.TryGetValue(id, out var list)
            ? list.Select(p => new HistoryPoint(_startA + TimeSpan.FromSeconds(p.Seconds) + OffsetB, p.Value)).ToList()
            : Array.Empty<HistoryPoint>();

    private static ComparisonRow Row(RecordedReading r, (double Min, double Max, double Avg)? a, (double Min, double Max, double Avg)? b, bool inA, bool inB) =>
        new(r.Id, r.Name, r.Units ?? "", a?.Min, a?.Max, a?.Avg, b?.Min, b?.Max, b?.Avg, inA, inB);

    /// <summary>Ok numeric values only: a status, or a text value (enum names), has no number to average.</summary>
    private static double? Numeric(DecodedValue v) =>
        v is { Status: ValueStatus.Ok, Number: double d, Text: null } ? d : null;

    private static Dictionary<string, (double Min, double Max, double Avg)?> Stats(LiveRecordingFile f)
    {
        var result = new Dictionary<string, (double Min, double Max, double Avg)?>(StringComparer.Ordinal);
        foreach (var g in f.Samples.GroupBy(s => s.ReadingId))
        {
            var values = g.Select(s => Numeric(s.Value)).OfType<double>().ToList();
            result[g.Key] = values.Count == 0 ? null : (values.Min(), values.Max(), values.Average());
        }
        return result;
    }

    /// <summary>First to last cycle, as the replay measures it; the header's start for a recording with no samples.</summary>
    private static (DateTimeOffset Start, TimeSpan Duration) Span(LiveRecordingFile f)
    {
        if (f.Samples.Count == 0) return (f.Header.Start, TimeSpan.Zero);
        var first = f.Samples.Min(s => s.Time);
        return (first, f.Samples.Max(s => s.Time) - first);
    }
}
