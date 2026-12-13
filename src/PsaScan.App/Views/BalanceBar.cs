using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace PsaScan.App.Views;

/// <summary>
/// One bar of the injector balance panel: a faint track, a zero line across the middle, and a bar growing up (positive)
/// or down (negative) by <see cref="Fraction"/> of the half height. Neighbouring bars' zero lines join into one line.
/// </summary>
public sealed class BalanceBar : Control
{
    public static readonly StyledProperty<double> FractionProperty =
        AvaloniaProperty.Register<BalanceBar, double>(nameof(Fraction));

    public static readonly StyledProperty<bool> IsEmptyProperty =
        AvaloniaProperty.Register<BalanceBar, bool>(nameof(IsEmpty));

    public static readonly StyledProperty<bool> IsHighlightedProperty =
        AvaloniaProperty.Register<BalanceBar, bool>(nameof(IsHighlighted));

    static BalanceBar() => AffectsRender<BalanceBar>(FractionProperty, IsEmptyProperty, IsHighlightedProperty);

    /// <summary>-1..1: share of the half height; positive goes up.</summary>
    public double Fraction { get => GetValue(FractionProperty); set => SetValue(FractionProperty, value); }

    /// <summary>No number (no answer, wrong model, decode error): only the track and zero line are drawn.</summary>
    public bool IsEmpty { get => GetValue(IsEmptyProperty); set => SetValue(IsEmptyProperty, value); }

    /// <summary>The bar furthest from zero: drawn in the theme's accent colour.</summary>
    public bool IsHighlighted { get => GetValue(IsHighlightedProperty); set => SetValue(IsHighlightedProperty, value); }

    /// <summary>The rectangle of the filled bar in the control's own coordinates (for tests); empty when nothing is drawn.</summary>
    public Rect BarRect => IsEmpty ? default : Layout(Bounds.Size).Bar;

    private (Rect Track, Rect Bar, double Zero) Layout(Size size)
    {
        var w = Math.Min(44, size.Width * 0.6);
        var x = (size.Width - w) / 2;
        var zero = size.Height / 2;
        var half = Math.Max(0, zero - 2);
        var h = Math.Clamp(Math.Abs(double.IsNaN(Fraction) ? 0 : Fraction), 0, 1) * half;
        var bar = Fraction >= 0 ? new Rect(x, zero - h, w, h) : new Rect(x, zero, w, h);
        return (new Rect(x, 2, w, Math.Max(0, size.Height - 4)), bar, zero);
    }

    private IBrush Resource(string key, IBrush fallback) =>
        this.TryFindResource(key, ActualThemeVariant, out var v) && v is IBrush b ? b : fallback;

    public override void Render(DrawingContext context)
    {
        var (track, bar, zero) = Layout(Bounds.Size);
        var text = Resource("TextSecondaryBrush", Brushes.Gray);
        var stroke = Resource("CardStrokeBrush", Brushes.LightGray);
        context.DrawRectangle(null, new Pen(stroke, 1), track, 3, 3);
        if (!IsEmpty && bar.Height > 0)
        {
            var fill = IsHighlighted ? Resource("SystemControlHighlightAccentBrush", Brushes.DodgerBlue) : text;
            context.DrawRectangle(fill, null, bar, 2, 2);
        }
        context.DrawLine(new Pen(Resource("TextPrimaryBrush", Brushes.Black), 1), new Point(0, zero), new Point(Bounds.Width, zero));
    }
}
