using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using PsaScan.Presentation.LiveData;
using ScottPlot;
using ScottPlot.Avalonia;
using Color = ScottPlot.Color;

namespace PsaScan.App.Views;

/// <summary>
/// The Live data graph: up to four readings, each with its own Y axis (two left, two right), the last 60 s live or the
/// whole recording in replay. Drawn with ScottPlot; redraws are coalesced to one per UI pass however many points arrive.
/// </summary>
public sealed class LiveGraph : UserControl
{
    /// <summary>Line colours, in tick order. Mid-tone, so each reads on both the light and the dark card.</summary>
    public static readonly IReadOnlyList<string> Palette = new[] { "#3B82F6", "#F28C28", "#14B8A6", "#C060E0" };

    /// <summary>The graph's solid background: white in the light theme, black in the dark one.</summary>
    public const string BackgroundKey = "SystemControlBackgroundAltHighBrush";

    public static readonly StyledProperty<IEnumerable<LiveReadingRowViewModel>?> SeriesProperty =
        AvaloniaProperty.Register<LiveGraph, IEnumerable<LiveReadingRowViewModel>?>(nameof(Series));

    public static readonly StyledProperty<ReplayViewModel?> ReplayProperty =
        AvaloniaProperty.Register<LiveGraph, ReplayViewModel?>(nameof(Replay));

    private readonly AvaPlot _plot = new();
    private readonly TextBlock _hint;
    private readonly List<LiveReadingRowViewModel> _watched = new();
    private INotifyCollectionChanged? _collection;
    private ReplayViewModel? _replay;
    private ComparisonViewModel? _comparison;
    private bool _redrawPosted;

    public LiveGraph()
    {
        _plot.UserInputProcessor.Disable(); // a read-out, not a chart editor: no pan/zoom or right-click menu
        _hint = new TextBlock
        {
            Text = "Tick up to 4 readings in the table to graph them.",
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            Margin = new Thickness(16),
        };
        _hint.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("TextSecondaryBrush"));
        Content = new Panel { Children = { _plot, _hint } };
        ActualThemeVariantChanged += (_, _) => ScheduleRedraw();
        Redraw();
    }

    public IEnumerable<LiveReadingRowViewModel>? Series
    {
        get => GetValue(SeriesProperty);
        set => SetValue(SeriesProperty, value);
    }

    /// <summary>Set while a recording is replayed: the X axis then spans the whole recording.</summary>
    public ReplayViewModel? Replay
    {
        get => GetValue(ReplayProperty);
        set => SetValue(ReplayProperty, value);
    }

    /// <summary>The readings drawn by the last redraw, in colour order (for tests and the legend).</summary>
    public IReadOnlyList<string> DrawnSeries { get; private set; } = Array.Empty<string>();

    /// <summary>The readings drawn dashed from the compared recording (B) by the last redraw.</summary>
    public IReadOnlyList<string> DrawnComparisonSeries { get; private set; } = Array.Empty<string>();

    /// <summary>The ScottPlot plot (for tests and screenshots).</summary>
    public Plot Plot => _plot.Plot;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SeriesProperty)
        {
            if (_collection is not null) _collection.CollectionChanged -= OnSeriesChanged;
            _collection = change.NewValue as INotifyCollectionChanged;
            if (_collection is not null) _collection.CollectionChanged += OnSeriesChanged;
            Rewatch();
        }
        else if (change.Property == ReplayProperty)
        {
            if (_replay is not null) _replay.PropertyChanged -= OnReplayChanged;
            _replay = change.NewValue as ReplayViewModel;
            if (_replay is not null) _replay.PropertyChanged += OnReplayChanged;
            WatchComparison(_replay?.Comparison);
        }
    }

    private void OnReplayChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ReplayViewModel.Comparison)) WatchComparison(_replay?.Comparison);
    }

    /// <summary>B is drawn whole; it moves only when the alignment changes.</summary>
    private void WatchComparison(ComparisonViewModel? comparison)
    {
        if (_comparison is not null) _comparison.PropertyChanged -= OnComparisonChanged;
        _comparison = comparison;
        if (_comparison is not null) _comparison.PropertyChanged += OnComparisonChanged;
        ScheduleRedraw();
    }

    private void OnComparisonChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ComparisonViewModel.OffsetB)) ScheduleRedraw();
    }

    private void OnSeriesChanged(object? sender, NotifyCollectionChangedEventArgs e) => Rewatch();

    private void Rewatch()
    {
        foreach (var r in _watched) r.History.Changed -= OnHistoryChanged;
        _watched.Clear();
        if (Series is { } series) _watched.AddRange(series.Take(LiveDataViewModel.MaxGraphed));
        foreach (var r in _watched) r.History.Changed += OnHistoryChanged;
        ScheduleRedraw();
    }

    private void OnHistoryChanged(object? sender, EventArgs e) => ScheduleRedraw();

    /// <summary>Many points can arrive at once (replay scrubbing): draw once, after them.</summary>
    private void ScheduleRedraw()
    {
        if (_redrawPosted) return;
        _redrawPosted = true;
        Dispatcher.UIThread.Post(() =>
        {
            _redrawPosted = false;
            Redraw();
        }, DispatcherPriority.Background);
    }

    /// <summary>Longest legend label with up to three lines.</summary>
    public const int LegendMax = 30;

    /// <summary>Longest legend label with four lines: four Y axes leave a narrow plot, and the legend sits inside it.</summary>
    public const int LegendMaxFour = 22;

    /// <summary>
    /// The legend labels for the graphed readings, short enough for the plot and told apart from each other:
    /// "name (units)" when every one fits. Otherwise a long one drops its units (they are on the line's own axis, in its
    /// colour), loses the words every graphed name starts with ("…cylinder 2" for the four injectors) and keeps the end
    /// of what is left. If two labels still come out the same (or one is just the end of another), each keeps its start and end ("Left bank…sensor reading"),
    /// and as a last resort the words from where the names differ ("…soot in the particle…").
    /// </summary>
    public static IReadOnlyList<string> LegendLabels(IReadOnlyList<(string Name, string Units)> series, int? max = null)
    {
        var limit = max ?? (series.Count >= LiveDataViewModel.MaxGraphed ? LegendMaxFour : LegendMax);
        var full = series.Select(s => s.Units.Length > 0 ? $"{s.Name} ({s.Units})" : s.Name).ToList();
        if (full.All(f => f.Length <= limit)) return full;
        var names = series.Select(s => s.Name).ToList();
        var stripped = StripSharedWords(names);

        var attempts = new Func<int, string>[]
        {
            i => KeepEnd(stripped[i], limit),
            i => StartAndEnd(names[i], limit),
            i => FromDifference(names, i, limit),
        };
        List<string> labels = full;
        foreach (var attempt in attempts)
        {
            labels = full.Select((f, i) => f.Length <= limit ? f : attempt(i)).ToList();
            if (TellApart(labels)) break;
        }
        return labels;
    }

    /// <summary>All different, and no "…end" label is just the end of another ("…in the particle filter").</summary>
    private static bool TellApart(IReadOnlyList<string> labels)
    {
        if (labels.Distinct(StringComparer.Ordinal).Count() != labels.Count) return false;
        var cores = labels.Select(l => l.TrimStart('…')).ToList();
        return !labels.Where((l, i) => l.StartsWith('…')
            && cores.Where((_, j) => j != i).Any(c => c.EndsWith(cores[i], StringComparison.Ordinal))).Any();
    }

    private static string[] Words(string text) => text.Split(' ', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>Leading words all the names share (at least two) become "…" plus the last of them: "…cylinder 2".</summary>
    private static IReadOnlyList<string> StripSharedWords(IReadOnlyList<string> names)
    {
        if (names.Count < 2) return names;
        var words = names.Select(Words).ToList();
        var shared = 0;
        while (words.All(w => w.Length > shared + 1) && words.All(w => w[shared] == words[0][shared])) shared++;
        if (shared < 2) return names;
        return words.Select(w => "…" + string.Join(' ', w.Skip(shared - 1))).ToList();
    }

    /// <summary>"…" and the end of the text (from a word start if it can), at most <paramref name="max"/> characters.</summary>
    private static string KeepEnd(string text, int max)
    {
        if (text.Length <= max) return text;
        var core = text.StartsWith('…') ? text[1..] : text;
        return "…" + Tail(core, max - 1);
    }

    /// <summary>The end of <paramref name="text"/>, at most <paramref name="length"/> characters, from a word start if it can.</summary>
    private static string Tail(string text, int length)
    {
        if (text.Length <= length) return text;
        var start = text.Length - length;
        if (text[start - 1] != ' ')
        {
            var space = text.IndexOf(' ', start);
            if (space >= 0 && space < text.Length - 1) start = space + 1;
        }
        return text[start..];
    }

    private static string StartAndEnd(string text, int max)
    {
        if (text.Length <= max) return text;
        var head = text[..((max - 1) / 2)];
        var space = head.LastIndexOf(' ');
        if (space > 0) head = head[..space];
        return head + "…" + Tail(text, max - 1 - head.Length);
    }

    /// <summary>From the first word where this name differs from the others whose labels collided, cut to fit.</summary>
    private static string FromDifference(IReadOnlyList<string> names, int index, int max)
    {
        var mine = Words(names[index]);
        var first = 0;
        for (var j = 0; j < names.Count; j++)
        {
            if (j == index) continue;
            var other = Words(names[j]);
            var k = 0;
            while (k < mine.Length - 1 && k < other.Length && mine[k] == other[k]) k++;
            first = Math.Max(first, k);
        }
        var rest = (first > 0 ? "…" : "") + string.Join(' ', mine.Skip(first));
        if (rest.Length <= max) return rest;
        var cut = rest[..(max - 1)];
        var space = cut.LastIndexOf(' ');
        if (space > 1) cut = cut[..space];
        return cut + "…";
    }

    private Color ThemeColor(string key, string fallback) =>
        this.TryFindResource(key, ActualThemeVariant, out var r) && r is ISolidColorBrush b
            ? new Color(b.Color.R, b.Color.G, b.Color.B, b.Color.A)
            : Color.FromHex(fallback);

    /// <summary>Axes added for the 3rd and 4th line; removed again before each redraw.</summary>
    private readonly List<IYAxis> _extraAxes = new();

    /// <summary>
    /// Redraws on the one plot this control owns: plottables are cleared and the extra Y axes removed, so nothing is
    /// created and thrown away per redraw (AvaPlot.Reset would make and dispose a whole Plot each time).
    /// </summary>
    private void Redraw()
    {
        var text = ThemeColor("TextSecondaryBrush", "#808080");
        var grid = ThemeColor("CardStrokeBrush", "#20808080");
        var plot = _plot.Plot;
        plot.Clear();
        foreach (var extra in _extraAxes) plot.Axes.Remove(extra);
        _extraAxes.Clear();
        // Opaque: ScottPlot draws over its last frame, so a see-through background would leave ghosts of old lines.
        var background = ThemeColor(BackgroundKey, "#FFFFFF");
        plot.FigureBackground.Color = background;
        plot.DataBackground.Color = background;
        plot.Axes.Color(text);
        plot.Grid.MajorLineColor = grid.WithAlpha(Math.Max(grid.A, (byte)40));
        plot.Axes.Bottom.Label.Text = Replay is null ? "seconds (last 60 s)" : "seconds from start";
        plot.Axes.Bottom.Label.FontSize = 12;
        foreach (var side in new IYAxis[] { plot.Axes.Left, plot.Axes.Right }) side.Label.Text = "";

        var rows = _watched.ToList();
        var newest = rows.SelectMany(r => r.History.Points).Select(p => p.Time).DefaultIfEmpty().Max();
        var start = Replay?.Start;
        var drawn = new List<string>();
        var drawnB = new List<string>();
        var comparison = Replay?.Comparison;
        var legends = LegendLabels(rows.Select(r => (r.Name, r.Units)).ToList());
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            var colour = Color.FromHex(Palette[i]);
            var axis = i switch
            {
                0 => (ScottPlot.IYAxis)plot.Axes.Left,
                1 => plot.Axes.Right,
                2 => plot.Axes.AddLeftAxis(),
                _ => plot.Axes.AddRightAxis(),
            };
            if (i >= 2) _extraAxes.Add(axis);
            axis.Label.Text = row.Units; // the names are in the legend above the plot
            axis.Label.ForeColor = colour;
            axis.Label.FontSize = 12;
            axis.TickLabelStyle.ForeColor = colour;

            var points = row.History.Points;
            var xs = points.Select(p => ((p.Time - (start ?? newest)).TotalSeconds)).ToArray();
            var ys = points.Select(p => p.Value).ToArray();
            var legend = legends[i];
            if (xs.Length > 0)
            {
                var line = plot.Add.ScatterLine(xs, ys, colour);
                line.LineWidth = 2;
                line.LegendText = legend;
                line.Axes.YAxis = axis;
            }
            // The compared recording (B): the same colour and axis, dashed, whole (the slider moves A only).
            var allYs = ys;
            if (comparison?.RowFor(row.Id) is { InB: true } && start is { } a0 && comparison.PointsB(row.Id) is { Count: > 0 } pointsB)
            {
                var ysB = pointsB.Select(p => p.Value).ToArray();
                var lineB = plot.Add.ScatterLine(pointsB.Select(p => (p.Time - a0).TotalSeconds).ToArray(), ysB, colour);
                lineB.LineWidth = 2;
                lineB.LinePattern = LinePattern.Dashed;
                lineB.Axes.YAxis = axis;
                if (xs.Length == 0) lineB.LegendText = legend + " (B)";
                allYs = ys.Concat(ysB).ToArray();
                drawnB.Add(row.Id);
            }
            if (allYs.Length > 0)
            {
                var (lo, hi) = (allYs.Min(), allYs.Max());
                var pad = hi > lo ? (hi - lo) * 0.08 : Math.Max(Math.Abs(hi) * 0.1, 1);
                plot.Axes.SetLimitsY(lo - pad, hi + pad, axis);
            }
            drawn.Add(row.Id);
        }
        if (comparison is not null) plot.Axes.SetLimitsX(comparison.XMinSeconds, Math.Max(comparison.XMinSeconds + 1, comparison.XMaxSeconds));
        else if (Replay is { } replay) plot.Axes.SetLimitsX(0, Math.Max(1, replay.Duration.TotalSeconds));
        else plot.Axes.SetLimitsX(-ReadingHistory.LiveWindow.TotalSeconds, 0);

        plot.Legend.IsVisible = false;
        if (rows.Count > 0)
        {
            plot.ShowLegend(Alignment.UpperLeft);
            plot.Legend.BackgroundColor = background.WithAlpha(200);
            plot.Legend.OutlineColor = grid;
            plot.Legend.FontColor = ThemeColor("TextPrimaryBrush", "#202020");
            plot.Legend.FontSize = 12;
        }

        DrawnSeries = drawn;
        DrawnComparisonSeries = drawnB;
        _hint.IsVisible = rows.Count == 0;
        _plot.Refresh();
    }
}
