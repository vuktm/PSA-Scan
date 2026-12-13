using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using PsaScan.Core.LiveData;

namespace PsaScan.Presentation.LiveData;

public readonly record struct HistoryPoint(DateTimeOffset Time, double Value);

/// <summary>The numeric values of one reading for the graph: the last 60 s live, or everything in replay.</summary>
public sealed class ReadingHistory
{
    public static readonly TimeSpan LiveWindow = TimeSpan.FromSeconds(60);

    private readonly List<HistoryPoint> _points = new();
    private readonly TimeSpan? _window;

    /// <param name="window">Points older than this (behind the newest point) are dropped; null keeps all.</param>
    public ReadingHistory(TimeSpan? window) => _window = window;

    /// <summary>Raised after the points change (on the UI thread).</summary>
    public event EventHandler? Changed;

    public IReadOnlyList<HistoryPoint> Points => _points.ToList();

    internal void Add(DateTimeOffset time, double value)
    {
        _prefixOf = null;
        _points.Add(new HistoryPoint(time, value));
        if (_window is { } w)
        {
            var cut = 0;
            while (cut < _points.Count && _points[cut].Time < time - w) cut++;
            if (cut > 0) _points.RemoveRange(0, cut);
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    internal void Set(IEnumerable<HistoryPoint> points)
    {
        _prefixOf = null;
        _points.Clear();
        _points.AddRange(points);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The list this history was last set to a prefix of (replay), so moving on only adds or trims the difference.</summary>
    private List<HistoryPoint>? _prefixOf;

    /// <summary>Replay: shows the first <paramref name="count"/> points of <paramref name="source"/>. No event if nothing changed.</summary>
    internal void SetPrefix(List<HistoryPoint> source, int count)
    {
        if (ReferenceEquals(_prefixOf, source))
        {
            if (count == _points.Count) return;
            if (count > _points.Count) _points.AddRange(source.GetRange(_points.Count, count - _points.Count));
            else _points.RemoveRange(count, _points.Count - count);
        }
        else
        {
            _points.Clear();
            _points.AddRange(source.GetRange(0, count));
            _prefixOf = source;
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    internal void Clear() => Set(Array.Empty<HistoryPoint>());
}

/// <summary>One line of the live data table.</summary>
public partial class LiveReadingRowViewModel : ObservableObject
{
    public const string NoValue = "–";

    public LiveReadingRowViewModel(string id, string name, string? units, string moduleName, bool verified, bool isChecked,
        ReadingDefinition? definition, TimeSpan? historyWindow)
    {
        Id = id;
        Name = name;
        Units = units ?? "";
        ModuleName = moduleName;
        Verified = verified;
        this.isChecked = isChecked;
        Definition = definition;
        History = new ReadingHistory(historyWindow);
    }

    public string Id { get; }
    public string Name { get; }
    public string Units { get; }
    public string ModuleName { get; }
    public bool Verified { get; }

    /// <summary>The catalog entry; null for a replayed reading this version does not know.</summary>
    public ReadingDefinition? Definition { get; }

    public ReadingHistory History { get; }

    /// <summary>Added by a preset as "rail pressure": swapped for the PID the car supports.</summary>
    internal bool FromRailPreset { get; set; }

    [ObservableProperty] private string valueText = NoValue;
    [ObservableProperty] private double? min;
    [ObservableProperty] private double? max;
    [ObservableProperty] private ValueStatus? status;
    /// <summary>The decoded number when the value is Ok and numeric; otherwise null.</summary>
    [ObservableProperty] private double? number;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsUnverified))]
    private bool isChecked;

    /// <summary>Shows ⚠: from the public list and not yet checked on this car.</summary>
    public bool IsUnverified => !Verified && !IsChecked;

    /// <summary>The before/after figures while the replay is compared with a second recording; null otherwise.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCompared))]
    private ComparisonRow? comparison;

    public bool IsCompared => Comparison is not null;

    /// <summary>Added for a reading that only the compared recording (B) has; removed when the comparison closes.</summary>
    internal bool OnlyInComparison { get; init; }

    private bool _isGraphed;

    /// <summary>Ticked for the graph. Changed only by the page's view-model (which limits it to 4).</summary>
    public bool IsGraphed
    {
        get => _isGraphed;
        internal set => SetProperty(ref _isGraphed, value);
    }

    internal void Show(DecodedValue v, double? min, double? max)
    {
        Number = v.Status == ValueStatus.Ok ? v.Number : null; // before Status, so a change of status sees the number
        Status = v.Status;
        ValueText = Format(v);
        Min = min;
        Max = max;
    }

    internal void Reset()
    {
        Number = null;
        Status = null;
        ValueText = NoValue;
        Min = null;
        Max = null;
        History.Clear();
    }

    public static string Format(DecodedValue v) => v.Status switch
    {
        ValueStatus.Ok when v.Text is not null => v.Text, // enum / bool names ("Active"), raw text or bytes
        ValueStatus.Ok when v.Number is double d => d.ToString("0.##", CultureInfo.CurrentCulture),
        ValueStatus.Ok => NoValue,
        ValueStatus.NoAnswer => "no answer",
        ValueStatus.WrongModel => "wrong model?",
        _ => "decode error",
    };
}
