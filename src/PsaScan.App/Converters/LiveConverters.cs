using System.Globalization;
using Avalonia.Data.Converters;
using PsaScan.Core.LiveData;
using PsaScan.Presentation.LiveData;

namespace PsaScan.App.Converters;

/// <summary>Display converters for the Live data page and its dialogs.</summary>
public static class LiveConverters
{
    /// <summary>"no answer", "decode error", "wrong model?": shown quieter than a value.</summary>
    public static readonly FuncValueConverter<ValueStatus?, bool> IsProblem = new(s => s is not null and not ValueStatus.Ok);
    public static readonly FuncValueConverter<ValueStatus?, bool> IsNotProblem = new(s => s is null or ValueStatus.Ok);

    /// <summary>Injector balance: the furthest bar's value is bold.</summary>
    public static readonly FuncValueConverter<bool, Avalonia.Media.FontWeight> BoldIf =
        new(b => b ? Avalonia.Media.FontWeight.Bold : Avalonia.Media.FontWeight.Normal);

    /// <summary>Min / max: blank until there is a number.</summary>
    public static readonly FuncValueConverter<double?, string> Number =
        new(d => d is double v ? v.ToString("0.##", CultureInfo.CurrentCulture) : "");

    /// <summary>02:14, or 1:02:14 past an hour.</summary>
    public static readonly FuncValueConverter<TimeSpan, string> Elapsed = new(t => FormatElapsed(t));

    public static readonly FuncValueConverter<bool, string> RecordLabel = new(recording => recording ? "■ Stop recording" : "● Record");

    public static readonly FuncValueConverter<bool, string> PlayLabel = new(playing => playing ? "❚❚ Pause" : "▶ Play");

    public static readonly FuncValueConverter<double, string> Rate =
        new(r => r.ToString("0.#", CultureInfo.CurrentCulture) + " readings/s");

    public static readonly FuncValueConverter<Marker?, string> MarkerLabel = new(m => m is null ? ""
        : "⚑ " + (m.Note ?? m.Time.ToLocalTime().ToString("HH:mm:ss", CultureInfo.CurrentCulture)));

    public static readonly FuncValueConverter<AddReadingsModule?, string> ModuleNote = new(m => m?.Note ?? "");
    public static readonly FuncValueConverter<AddReadingsModule?, bool> HasModuleNote = new(m => !string.IsNullOrEmpty(m?.Note));

    public static readonly FuncValueConverter<ReplayViewModel?, string> ReplayTitle = new(r => r is null ? ""
        : $"Replay: {r.FileName}" + (r.WasTruncated ? " (the last line was cut off)" : ""));

    public static readonly FuncValueConverter<ReplayViewModel?, string> ReplayLength = new(r => r is null ? "" : FormatElapsed(r.Duration));

    public static string FormatElapsed(TimeSpan t) =>
        t.TotalHours >= 1
            ? ((int)t.TotalHours).ToString(CultureInfo.InvariantCulture) + t.ToString(@"\:mm\:ss", CultureInfo.InvariantCulture)
            : t.ToString(@"mm\:ss", CultureInfo.InvariantCulture);
}
