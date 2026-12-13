using FluentAssertions;
using System.Globalization;
using PsaScan.Core.LiveData;
using PsaScan.Presentation.LiveData;

namespace PsaScan.Presentation.Tests;

public class ComparisonTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 12, 9, 0, 0, TimeSpan.Zero);

    private static DecodedValue Ok(string id, double v) => new(id, ValueStatus.Ok, v, null, "u");

    /// <summary>One cycle a second; <paramref name="values"/>[id][second] (null = no answer).</summary>
    private static LiveRecordingFile File(DateTimeOffset start, Dictionary<string, double?[]> values, IEnumerable<Marker>? markers = null,
        string? name = null, Dictionary<string, string[]>? texts = null)
    {
        var ids = values.Keys.Concat(texts?.Keys ?? Enumerable.Empty<string>()).ToList();
        var header = new RecordingHeader("1.0", null, "ELM327", start,
            ids.Select(id => new RecordedReading(id, "Name " + id, "u", "test", false, false)).ToList());
        var samples = new List<LiveSample>();
        var seconds = values.Values.Select(v => v.Length).Concat(texts?.Values.Select(v => v.Length) ?? Enumerable.Empty<int>()).Max();
        for (var s = 0; s < seconds; s++)
        {
            var t = start.AddSeconds(s);
            foreach (var (id, vs) in values)
                if (s < vs.Length)
                    samples.Add(new LiveSample(t, id, null, vs[s] is double d ? Ok(id, d) : new DecodedValue(id, ValueStatus.NoAnswer, null, null, "u")));
            foreach (var (id, ts) in texts ?? new())
                if (s < ts.Length)
                    samples.Add(new LiveSample(t, id, null, new DecodedValue(id, ValueStatus.Ok, 1, ts[s], null)));
        }
        return new LiveRecordingFile(header, samples, (markers ?? Array.Empty<Marker>()).ToList(), false, name);
    }

    private static ComparisonViewModel Compare(LiveRecordingFile a, LiveRecordingFile b)
    {
        var c = new ComparisonViewModel(a, "a.psalive");
        c.Load(b, b.Name ?? "b.psalive");
        return c;
    }

    [Fact]
    public void Readings_are_matched_by_id_and_those_in_one_recording_are_flagged()
    {
        var a = File(T0, new() { ["r0"] = new double?[] { 1, 2 }, ["r1"] = new double?[] { 10, 20 } });
        var b = File(T0.AddDays(1), new() { ["r1"] = new double?[] { 30, 50 }, ["r2"] = new double?[] { 5 } });

        var c = Compare(a, b);

        c.Rows.Select(r => (r.Id, r.InA, r.InB)).Should().Equal(("r0", true, false), ("r1", true, true), ("r2", false, true));
        var r1 = c.RowFor("r1")!;
        (r1.MinA, r1.MaxA, r1.AvgA, r1.MinB, r1.MaxB, r1.AvgB).Should().Be((10.0, 20.0, 15.0, 30.0, 50.0, 40.0));
        (r1.DiffMin, r1.DiffMax, r1.DiffAvg).Should().Be((20.0, 30.0, 25.0));
        r1.DiffAvgText.Should().Be("+25");
        var r0 = c.RowFor("r0")!;
        r0.MinBText.Should().Be(ComparisonRow.Missing);
        r0.AvgBText.Should().Be(ComparisonRow.Missing);
        r0.DiffAvg.Should().BeNull();
        r0.DiffAvgText.Should().Be(ComparisonRow.Missing);
        c.RowFor("r2")!.AvgAText.Should().Be(ComparisonRow.Missing);
        c.RowFor("r2")!.AvgBText.Should().Be("5");
    }

    [Theory]
    [InlineData(2118.534, "2119", "+2119")]
    [InlineData(171.91, "171.9", "+171.9")]
    [InlineData(12.346, "12.35", "+12.35")]
    [InlineData(-35364.4, "-35364", "-35364")]
    [InlineData(0.001, "0", "0")]
    [InlineData(-0.001, "0", "0")]
    public void Figures_get_fewer_decimals_as_they_grow(double value, string text, string diffText)
    {
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            new ComparisonRow("r", "R", "u", value, value, value, null, null, null, true, false).AvgAText.Should().Be(text);
            new ComparisonRow("r", "R", "u", null, null, 0, null, null, value, true, true).DiffAvgText.Should().Be(diffText);
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    [Fact]
    public void Stats_use_ok_numeric_values_only()
    {
        var a = File(T0, new() { ["r"] = new double?[] { 10, null, 30, null } },
            texts: new() { ["mode"] = new[] { "Active", "Idle" } });
        var b = File(T0, new() { ["r"] = new double?[] { null, null } }, texts: new() { ["mode"] = new[] { "Idle" } });

        var c = Compare(a, b);

        var r = c.RowFor("r")!;
        (r.MinA, r.MaxA, r.AvgA).Should().Be((10.0, 30.0, 20.0), "the 'no answer' samples are left out");
        (r.MinB, r.MaxB, r.AvgB).Should().Be(((double?)null, (double?)null, (double?)null));
        r.AvgBText.Should().Be(ComparisonRow.Missing);
        var mode = c.RowFor("mode")!;
        (mode.InA, mode.InB).Should().Be((true, true));
        new[] { mode.MinAText, mode.MaxAText, mode.AvgAText, mode.MinBText, mode.MaxBText, mode.AvgBText, mode.DiffAvgText }
            .Should().OnlyContain(t => t == ComparisonRow.Missing, "a text reading has no numeric stats");
    }

    [Fact]
    public void Marker_alignment_shifts_b_by_marker_a_minus_marker_b()
    {
        var a = File(T0, new() { ["r"] = Enumerable.Repeat<double?>(1, 20).ToArray() },
            new[] { new Marker(T0.AddSeconds(3), "x"), new Marker(T0.AddSeconds(10), "hill") });
        var tb = T0.AddHours(5);
        var b = File(tb, new() { ["r"] = Enumerable.Range(0, 8).Select(i => (double?)i).ToArray() },
            new[] { new Marker(tb.AddSeconds(4), "hill") }, name: "After the new injector");

        var c = Compare(a, b);
        c.Title.Should().Be("A: a.psalive  vs  B: After the new injector");
        c.Alignment.Should().Be(ComparisonAlignment.FromStart);
        c.OffsetB.Should().Be(TimeSpan.Zero);
        c.PointsB("r")[0].Time.Should().Be(T0, "from start: both start at A's start");
        (c.XMinSeconds, c.XMaxSeconds).Should().Be((0.0, 19.0));
        c.CanAlignAtMarker.Should().BeTrue();

        c.SelectedMarkerA = c.MarkersA[1];
        c.Alignment = ComparisonAlignment.AtMarker;

        c.OffsetB.Should().Be(TimeSpan.FromSeconds(6), "marker A at 10 s, marker B at 4 s");
        c.PointsB("r").Select(p => (p.Time - T0).TotalSeconds).Should().Equal(Enumerable.Range(6, 8).Select(i => (double)i));
        c.PointsB("r").Select(p => p.Value).Should().Equal(Enumerable.Range(0, 8).Select(i => (double)i));
        c.IsAtMarker.Should().BeTrue();

        c.SelectedMarkerA = c.MarkersA[0]; // 3 s - 4 s: B starts before A
        c.OffsetB.Should().Be(TimeSpan.FromSeconds(-1));
        (c.XMinSeconds, c.XMaxSeconds).Should().Be((-1.0, 19.0), "the X axis spans both");

        c.IsAtMarker = false;
        c.OffsetB.Should().Be(TimeSpan.Zero);
    }

    [Fact]
    public void Marker_alignment_is_off_when_a_recording_has_no_markers()
    {
        var a = File(T0, new() { ["r"] = new double?[] { 1, 2 } }, new[] { new Marker(T0.AddSeconds(1), null) });
        var b = File(T0, new() { ["r"] = new double?[] { 1, 2 } });

        var c = Compare(a, b);

        (c.HasMarkersA, c.HasMarkersB, c.CanAlignAtMarker).Should().Be((true, false, false));
        c.Alignment = ComparisonAlignment.AtMarker;
        c.OffsetB.Should().Be(TimeSpan.Zero, "nothing to line up on");
    }

    private static async Task<string> Write(string folder, string file, LiveRecordingFile rec)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, file);
        await using var w = LiveRecordingWriter.Create(path, rec.Header);
        foreach (var cycle in rec.Samples.GroupBy(s => s.Time)) w.Add(cycle.ToList());
        foreach (var m in rec.Markers) w.AddMarker(m);
        if (rec.Name is { } n) w.SetName(n);
        return path;
    }

    [Fact]
    public async Task Compare_with_adds_columns_and_b_only_rows_and_close_returns_to_normal_replay()
    {
        using var rig = new Rig();
        var vm = rig.LiveData;
        var a = File(T0, new() { ["r0"] = new double?[] { 1, 2, 3 }, ["r1"] = new double?[] { 10, 20, 30 } });
        var b = File(T0.AddDays(1), new() { ["r1"] = new double?[] { 40, 50 }, ["r2"] = new double?[] { 7, 9 } }, name: "After");
        rig.PickedRecording = await Write(rig.RecordingsFolder, "a.psalive", a);
        await vm.OpenReplayCommand.ExecuteAsync(null);
        var replay = vm.Replay!;
        vm.ToggleGraphCommand.Execute(vm.Rows[1]);
        replay.IsComparing.Should().BeFalse();

        rig.PickedRecording = await Write(rig.RecordingsFolder, "b.psalive", b);
        await replay.CompareWithCommand.ExecuteAsync(null);

        replay.IsComparing.Should().BeTrue();
        vm.IsComparing.Should().BeTrue();
        replay.Comparison!.Title.Should().Be("A: a.psalive  vs  B: After");
        vm.Rows.Select(r => r.Id).Should().Equal("r0", "r1", "r2");
        vm.Rows.Select(r => r.Comparison?.Id).Should().Equal("r0", "r1", "r2");
        vm.Rows[1].Comparison!.AvgB.Should().Be(45);
        vm.Rows[2].ValueText.Should().Be(LiveReadingRowViewModel.NoValue, "B only: no A value");

        replay.Position = 0; // the slider still drives A only
        vm.Rows[1].ValueText.Should().Be("10");
        replay.Position = 1;
        vm.Rows[1].ValueText.Should().Be("30");
        vm.Rows[2].ValueText.Should().Be(LiveReadingRowViewModel.NoValue);

        vm.ToggleGraphCommand.Execute(vm.Rows[2]);
        replay.CloseComparisonCommand.Execute(null);

        replay.IsComparing.Should().BeFalse();
        vm.IsComparing.Should().BeFalse();
        vm.Replay.Should().BeSameAs(replay, "still replaying A");
        vm.Rows.Select(r => r.Id).Should().Equal("r0", "r1");
        vm.Rows.Should().OnlyContain(r => r.Comparison == null);
        vm.GraphedRows.Select(r => r.Id).Should().Equal("r1");
    }

    [Fact]
    public async Task Compare_with_cancelled_or_unreadable_leaves_the_replay_alone()
    {
        using var rig = new Rig();
        var vm = rig.LiveData;
        rig.PickedRecording = await Write(rig.RecordingsFolder, "a.psalive", File(T0, new() { ["r0"] = new double?[] { 1 } }));
        await vm.OpenReplayCommand.ExecuteAsync(null);
        var replay = vm.Replay!;

        rig.PickedRecording = null;
        await replay.CompareWithCommand.ExecuteAsync(null);
        replay.IsComparing.Should().BeFalse();

        rig.PickedRecording = Path.Combine(rig.RecordingsFolder, "missing.psalive");
        await replay.CompareWithCommand.ExecuteAsync(null);
        replay.IsComparing.Should().BeFalse();
        vm.StatusText.Should().StartWith("Could not open the recording");
    }

    [Fact]
    public async Task Closing_the_replay_while_comparing_restores_the_live_rows()
    {
        using var rig = new Rig();
        var vm = rig.LiveData;
        await vm.ApplyPresetCommand.ExecuteAsync("Basics");
        var live = vm.Rows.Select(r => r.Id).ToList();
        rig.PickedRecording = await Write(rig.RecordingsFolder, "a.psalive", File(T0, new() { ["r0"] = new double?[] { 1 } }));
        await vm.OpenReplayCommand.ExecuteAsync(null);
        rig.PickedRecording = await Write(rig.RecordingsFolder, "b.psalive", File(T0, new() { ["r9"] = new double?[] { 1 } }));
        await vm.Replay!.CompareWithCommand.ExecuteAsync(null);
        vm.Rows.Should().HaveCount(2);

        vm.CloseReplayCommand.Execute(null);

        vm.IsComparing.Should().BeFalse();
        vm.Rows.Select(r => r.Id).Should().Equal(live);
    }
}
