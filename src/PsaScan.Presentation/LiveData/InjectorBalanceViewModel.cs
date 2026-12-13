using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using PsaScan.Core.LiveData;

namespace PsaScan.Presentation.LiveData;

/// <summary>One bar of the injector balance panel.</summary>
/// <param name="Value">The correction; null when the reading has no number (no answer, wrong model, decode error).</param>
public sealed record InjectorBar(int Cylinder, double? Value, string Units, bool IsFurthest)
{
    /// <summary>Value as a share of the panel's scale, -1..1 (0 for an empty bar).</summary>
    public double Fraction { get; init; }

    public string Label => $"Cyl {Cylinder}";

    /// <summary>The number under the bar, or an em dash for an empty bar.</summary>
    public string ValueText => Value is double v ? v.ToString("+0.##;-0.##;0", System.Globalization.CultureInfo.CurrentCulture) : "—";

    /// <summary>The units, on their own line under the number (blank for an empty bar).</summary>
    public string UnitsText => Value is null ? "" : Units;
}

/// <summary>
/// The injector balance panel (spec 6.7): four bars centred on zero for the cylinder 1–4 injector flow-rate
/// corrections, read from the Live data rows. Shown only when all four rows are in the table; no good/bad limits.
/// </summary>
public sealed partial class InjectorBalanceViewModel : ObservableObject
{
    public const string Title = "Injector balance";
    public const string Note = "Corrections the engine applies per cylinder; one far from the others may point to that injector.";

    private readonly ObservableCollection<LiveReadingRowViewModel> _rows;
    private readonly Func<IReadOnlyList<string>?> _ids;
    private readonly List<LiveReadingRowViewModel> _watched = new();

    /// <param name="rows">The page's table rows (live or replay).</param>
    /// <param name="ids">The four reading ids (cylinders 1–4) for the current engine model; null = none known.</param>
    public InjectorBalanceViewModel(ObservableCollection<LiveReadingRowViewModel> rows, Func<IReadOnlyList<string>?> ids)
    {
        _rows = rows;
        _ids = ids;
        rows.CollectionChanged += OnRowsChanged;
        Refresh();
    }

    [ObservableProperty] private bool isVisible;
    [ObservableProperty] private IReadOnlyList<InjectorBar> bars = Array.Empty<InjectorBar>();
    /// <summary>Half-range of the bars: the largest |value|, but never below 1.0 so tiny values do not fill the panel.</summary>
    [ObservableProperty] private double scale = 1.0;

    private void OnRowsChanged(object? sender, NotifyCollectionChangedEventArgs e) => Refresh();

    private void OnRowChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(LiveReadingRowViewModel.Number) or nameof(LiveReadingRowViewModel.Status)) Compute();
    }

    /// <summary>Re-reads which rows are the four injector rows (the engine model or the table changed) and the values.</summary>
    public void Refresh()
    {
        foreach (var r in _watched) r.PropertyChanged -= OnRowChanged;
        _watched.Clear();
        var ids = _ids();
        if (ids is { Count: 4 })
        {
            foreach (var id in ids)
            {
                var row = _rows.FirstOrDefault(r => r.Id == id);
                if (row is null) { _watched.Clear(); break; }
                _watched.Add(row);
            }
        }
        foreach (var r in _watched) r.PropertyChanged += OnRowChanged;
        Compute();
    }

    private void Compute()
    {
        if (_watched.Count != 4)
        {
            IsVisible = false;
            Bars = Array.Empty<InjectorBar>();
            Scale = 1.0;
            return;
        }
        var values = _watched.Select(r => r.Status == ValueStatus.Ok ? r.Number : null).ToList();
        var largest = values.Where(v => v.HasValue).Select(v => Math.Abs(v!.Value)).DefaultIfEmpty(0).Max();
        var scale = Math.Max(largest, 1.0);
        // Every cylinder tied for the largest |correction| is highlighted; all at 0 highlights none.
        bool IsFurthest(double? v) => largest > 0 && v.HasValue && Math.Abs(v.Value) == largest;
        Scale = scale;
        Bars = _watched.Select((r, i) => new InjectorBar(i + 1, values[i], r.Units, IsFurthest(values[i]))
        {
            Fraction = values[i] is double v ? Math.Clamp(v / scale, -1, 1) : 0,
        }).ToList();
        IsVisible = true;
    }
}
