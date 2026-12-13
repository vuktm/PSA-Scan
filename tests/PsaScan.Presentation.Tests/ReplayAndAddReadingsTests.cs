using System.Diagnostics;
using FluentAssertions;
using PsaScan.Core.LiveData;
using PsaScan.Presentation.LiveData;

namespace PsaScan.Presentation.Tests;

public class ReplayAndAddReadingsTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 12, 9, 0, 0, TimeSpan.Zero);

    /// <summary>A recording of <paramref name="readings"/> values every 200 ms for <paramref name="duration"/>.</summary>
    private static LiveRecordingFile Synthetic(int readings, TimeSpan duration)
    {
        var ids = Enumerable.Range(0, readings).Select(i => $"test.r{i}").ToList();
        var header = new RecordingHeader("1.0", null, "ELM327", T0,
            ids.Select(id => new RecordedReading(id, id, "u", "test", false, false)).ToList());
        var samples = new List<LiveSample>();
        var cycles = (int)(duration / TimeSpan.FromMilliseconds(200));
        for (var c = 0; c < cycles; c++)
        {
            var t = T0 + TimeSpan.FromMilliseconds(200) * c;
            for (var i = 0; i < ids.Count; i++)
            {
                // every 7th cycle of reading 0 has no answer; the rest are a moving number
                var v = i == 0 && c % 7 == 3
                    ? new DecodedValue(ids[i], ValueStatus.NoAnswer, null, null, "u")
                    : new DecodedValue(ids[i], ValueStatus.Ok, Math.Sin(c / 50.0 + i) * 100 + i, null, "u");
                samples.Add(new LiveSample(t, ids[i], null, v));
            }
        }
        return new LiveRecordingFile(header, samples, new List<Marker>(), false);
    }

    private static List<LiveReadingRowViewModel> RowsFor(LiveRecordingFile file) =>
        file.Header.Readings.Select(h => new LiveReadingRowViewModel(h.Id, h.Name, h.Units, "", false, false, null, null)).ToList();

    [Fact]
    public void Replay_scrubs_a_30_minute_recording_of_60_readings_quickly()
    {
        var file = Synthetic(60, TimeSpan.FromMinutes(30));
        var rows = RowsFor(file);
        using var replay = new ReplayViewModel("big.psalive", file, rows, TimeProvider.System, a => a());

        var sw = Stopwatch.StartNew();
        var random = new Random(1);
        for (var i = 0; i < 100; i++) replay.Position = i % 2 == 0 ? i / 100.0 : random.NextDouble(); // forwards and back
        sw.Stop();

        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2), "scrubbing must stay smooth");
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(0.37)]
    [InlineData(0.5)]
    [InlineData(1.0)]
    public void Replay_shows_the_same_values_after_jumping_back_and_forth(double position)
    {
        var file = Synthetic(3, TimeSpan.FromSeconds(20));
        var rows = RowsFor(file);
        using var replay = new ReplayViewModel("small.psalive", file, rows, TimeProvider.System, a => a());

        replay.Position = 0.9;
        replay.Position = 0.1;
        replay.Position = position;

        var at = replay.Start + replay.Duration * position;
        foreach (var row in rows)
        {
            var upTo = file.Samples.Where(s => s.ReadingId == row.Id && s.Time <= at).ToList();
            var numbers = upTo.Where(s => s.Value.Status == ValueStatus.Ok).Select(s => s.Value.Number!.Value).ToList();
            row.ValueText.Should().Be(LiveReadingRowViewModel.Format(upTo[^1].Value));
            row.Min.Should().Be(numbers.Min());
            row.Max.Should().Be(numbers.Max());
            row.History.Points.Select(p => p.Value).Should().Equal(numbers);
        }
    }

    [Fact]
    public void Add_readings_hides_raw_values_until_asked()
    {
        var items = new[]
        {
            new AddReadingItem("a", "Soot mass", "DPF", true, false),
            new AddReadingItem("b", "Soot raw block", "DPF", true, false, isRaw: true),
        };
        var dialog = new AddReadingsViewModel(new[] { new AddReadingsModule("engine", "Engine", null, items, null) });

        dialog.VisibleReadings.Select(r => r.Id).Should().Equal("a");
        dialog.ShowRawValues = true;
        dialog.VisibleReadings.Select(r => r.Id).Should().Equal("a", "b");
        dialog.SearchText = "raw";
        dialog.VisibleReadings.Select(r => r.Id).Should().Equal("b");
    }

    [Fact]
    public void Add_readings_build_marks_bytes_and_text_readings_as_raw()
    {
        var catalog = Rig.LiveCatalog;
        var car = PsaScan.Core.Database.VehicleDatabase.LoadFrom(Rig.RealData).Profiles.Single(p => p.Id == "citroen-c4-picasso-b78");
        var dialog = AddReadingsViewModel.Build(car, catalog, "EDC17C10_BR2", _ => false, _ => false);
        var all = dialog.Modules.SelectMany(m => m.Readings).ToList();
        all.Should().Contain(r => r.IsRaw).And.Contain(r => !r.IsRaw);
        foreach (var item in all)
        {
            var def = catalog.Find(item.Id)!;
            item.IsRaw.Should().Be(def.Params.Count > 0 && def.Params.All(p => p.Type is ParamType.Bytes or ParamType.Str), item.Id);
        }
    }
}

public class RowFormatTests
{
    [Fact]
    public void Enum_and_bool_values_show_their_names()
    {
        LiveReadingRowViewModel.Format(new DecodedValue("x", ValueStatus.Ok, 1, "Active", null)).Should().Be("Active");
        LiveReadingRowViewModel.Format(new DecodedValue("x", ValueStatus.Ok, 12.345, null, "g")).Should().Be(12.35.ToString(System.Globalization.CultureInfo.CurrentCulture));
        LiveReadingRowViewModel.Format(new DecodedValue("x", ValueStatus.NoAnswer, null, null, "g")).Should().Be("no answer");
    }
}
