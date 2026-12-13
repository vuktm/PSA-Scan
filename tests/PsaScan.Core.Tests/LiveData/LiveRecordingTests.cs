using System.Globalization;
using FluentAssertions;
using PsaScan.Core.LiveData;

namespace PsaScan.Core.Tests.LiveData;

public class LiveRecordingTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("psalive").FullName;
    private string P(string n = "r.psalive") => Path.Combine(_dir, n);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private sealed class FakeTimer(Action cb, TimeSpan period, Action<FakeTimer> onDispose) : ITimer
    {
        public TimeSpan Period = period;
        public void Fire() => cb();
        public bool Change(TimeSpan d, TimeSpan p) { Period = p; return true; }
        public void Dispose() => onDispose(this);
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);
        private readonly List<FakeTimer> _timers = new();
        public override DateTimeOffset GetUtcNow() => _now;
        public override long GetTimestamp() => _now.Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var t = new FakeTimer(() => callback(state), period, x => _timers.Remove(x));
            _timers.Add(t);
            return t;
        }
        public void Advance(TimeSpan d) => _now += d;
        public void FireTimers() { foreach (var t in _timers.ToArray()) t.Fire(); }
    }

    private static readonly DateTimeOffset T0 = new(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);

    private static RecordingHeader Header() => new("1.2.3", "VF7ABC", "ELM327", T0, new List<RecordedReading>
    {
        new("rpm", "Engine speed", "rpm", "obd", false, true),
        new("state", "State, \"odd\"", null, "psa-re", true, true),
        new("temp", "Coolant", "°C", "obd", false, true),
    });

    private static LiveSample S(DateTimeOffset t, string id, ValueStatus st, double? n, string? txt, byte[]? raw, string? units = null) =>
        new(t, id, raw, new DecodedValue(id, st, n, txt, units));

    private static IReadOnlyList<LiveSample> Cycle(DateTimeOffset t, double rpm, string state, ValueStatus tempStatus = ValueStatus.Ok) => new[]
    {
        S(t, "rpm", ValueStatus.Ok, rpm, null, new byte[] { 0x0B, 0xB8 }, "rpm"),
        S(t, "state", ValueStatus.Ok, null, state, new byte[] { 0x01 }),
        S(t, "temp", tempStatus, tempStatus == ValueStatus.Ok ? 90.5 : null, null, tempStatus == ValueStatus.NoAnswer ? null : new byte[] { 0x82 }, "°C"),
    };

    private static async Task WriteAsync(string path, params IReadOnlyList<LiveSample>[] cycles)
    {
        await using var w = LiveRecordingWriter.Create(path, Header());
        foreach (var c in cycles) w.Add(c);
    }

    [Fact]
    public async Task Write_then_read_round_trip()
    {
        var c1 = Cycle(T0.AddSeconds(1), 3000, "on");
        var c2 = Cycle(T0.AddSeconds(2), 3100.25, "off", ValueStatus.NoAnswer);
        await using (var w = LiveRecordingWriter.Create(P(), Header()))
        {
            w.Add(c1);
            w.AddMarker(new Marker(T0.AddSeconds(1.5), "rev it"));
            w.Add(c2);
        }
        var f = LiveRecording.Read(P());
        f.WasTruncated.Should().BeFalse();
        f.Header.Should().BeEquivalentTo(Header());
        f.Samples.Should().HaveCount(6);
        f.Samples.Select(s => s.Time).Should().Equal(c1.Concat(c2).Select(s => s.Time));
        f.Samples[0].Value.Number.Should().Be(3000);
        f.Samples[1].Value.Text.Should().Be("on");
        f.Samples[5].Value.Status.Should().Be(ValueStatus.NoAnswer);
        f.Samples[5].Raw.Should().BeNull();
        f.Samples[3].Value.Number.Should().Be(3100.25);
        f.Markers.Should().ContainSingle().Which.Should().Be(new Marker(T0.AddSeconds(1.5), "rev it"));
    }

    [Fact]
    public async Task Truncated_last_line_still_reads()
    {
        await WriteAsync(P(), Cycle(T0.AddSeconds(1), 1000, "a"), Cycle(T0.AddSeconds(2), 2000, "b"));
        File.AppendAllText(P(), "{\"type\":\"cycle\",\"t\":\"2026-12-12T10:00:03.0000000+00:00\",\"samp");
        var f = LiveRecording.Read(P());
        f.WasTruncated.Should().BeTrue();
        f.Samples.Should().HaveCount(6);
    }

    [Fact]
    public async Task Garbage_last_line_is_truncation_but_bad_middle_line_throws()
    {
        await WriteAsync(P(), Cycle(T0.AddSeconds(1), 1000, "a"));
        File.AppendAllText(P(), "\0\0\0garbage");
        LiveRecording.Read(P()).WasTruncated.Should().BeTrue();

        var lines = File.ReadAllLines(P()).ToList();
        lines.Insert(1, "not json");
        File.WriteAllLines(P("mid.psalive"), lines);
        var act = () => LiveRecording.Read(P("mid.psalive"));
        act.Should().Throw<InvalidDataException>().WithMessage("*2*");
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{\"type\":\"cycle\",\"t\":\"2026-12-12T10:00:00+00:00\",\"samples\":[]}")]
    public void Missing_or_invalid_header_throws(string content)
    {
        File.WriteAllText(P(), content);
        var act = () => LiveRecording.Read(P());
        act.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public async Task Unknown_line_types_are_skipped()
    {
        await WriteAsync(P(), Cycle(T0.AddSeconds(1), 1000, "a"));
        var lines = File.ReadAllLines(P()).ToList();
        lines.Insert(1, "{\"type\":\"future\",\"x\":1}");
        File.WriteAllLines(P(), lines);
        var f = LiveRecording.Read(P());
        f.WasTruncated.Should().BeFalse();
        f.Samples.Should().HaveCount(3);
    }

    [Fact]
    public async Task Flushes_within_one_second()
    {
        var clock = new ManualClock();
        var w = LiveRecordingWriter.Create(P(), Header(), clock);
        try
        {
            w.Add(Cycle(T0, 1000, "a"));
            var len1 = ReadShared(P()).Length;
            w.Add(Cycle(T0, 1100, "a"));
            ReadShared(P()).Length.Should().Be(len1, "less than a second since the last flush");
            clock.Advance(TimeSpan.FromSeconds(1.1));
            w.Add(Cycle(T0, 1200, "a"));
            ReadShared(P()).Length.Should().BeGreaterThan(len1);
            var len2 = ReadShared(P()).Length;

            w.AddMarker(new Marker(T0, "m"));
            ReadShared(P()).Length.Should().Be(len2);
            clock.Advance(TimeSpan.FromSeconds(1.1));
            clock.FireTimers(); // quiet recording: the timer flushes
            ReadShared(P()).Length.Should().BeGreaterThan(len2);
            LiveRecording.Read(P()).Markers.Should().HaveCount(1);
        }
        finally { await w.DisposeAsync(); }
    }

    private static string ReadShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var sr = new StreamReader(fs);
        return sr.ReadToEnd();
    }

    [Fact]
    public async Task Concurrent_add_and_marker_keep_file_valid()
    {
        await using (var w = LiveRecordingWriter.Create(P(), Header()))
        {
            var a = Task.Run(() => { for (var i = 0; i < 200; i++) w.Add(Cycle(T0.AddMilliseconds(i), i, "x")); });
            var b = Task.Run(() => { for (var i = 0; i < 200; i++) w.AddMarker(new Marker(T0.AddMilliseconds(i), "n" + i)); });
            await Task.WhenAll(a, b);
        }
        var f = LiveRecording.Read(P());
        f.WasTruncated.Should().BeFalse();
        f.Samples.Should().HaveCount(600);
        f.Markers.Should().HaveCount(200);
    }

    [Fact]
    public async Task Csv_has_one_row_per_cycle_and_marker_column()
    {
        await WriteWithMarkers();
        var f = LiveRecording.Read(P());
        var sw = new StringWriter { NewLine = "\n" };
        LiveRecording.ExportCsv(f, sw);
        var lines = sw.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        lines[0].Should().Be("time,Engine speed (rpm),\"State, \"\"odd\"\"\",Coolant (°C),marker");
        lines.Should().HaveCount(1 + 3 + 1);
        lines[1].Should().Be($"{T0.AddSeconds(1):O},3000,on,90.5,");
        // marker at 1.5 s lands on the next cycle (2 s); null note -> "marker"
        lines[2].Should().Be($"{T0.AddSeconds(2):O},3100.25,off,no answer,marker");
        lines[3].Should().Be($"{T0.AddSeconds(3):O},3200,\"a,b\",decode error,");
        // after the last cycle: own row, empty values
        lines[4].Should().Be($"{T0.AddSeconds(9):O},,,,marker");
    }

    [Fact]
    public async Task Csv_is_culture_invariant_and_uses_wrong_model_word()
    {
        await using (var w = LiveRecordingWriter.Create(P(), Header()))
            w.Add(new[]
            {
                S(T0, "rpm", ValueStatus.Ok, 1234.5, null, new byte[] { 1 }),
                S(T0, "state", ValueStatus.WrongModel, null, null, new byte[] { 1 }),
                S(T0, "temp", ValueStatus.Ok, 1, null, null),
            });
        var old = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("de-DE");
        try
        {
            var sw = new StringWriter { NewLine = "\n" };
            LiveRecording.ExportCsv(LiveRecording.Read(P()), sw);
            sw.ToString().Should().Contain(",1234.5,wrong model?,1,");
        }
        finally { CultureInfo.CurrentCulture = old; }
    }

    private async Task WriteWithMarkers()
    {
        await using var w = LiveRecordingWriter.Create(P(), Header());
        w.Add(Cycle(T0.AddSeconds(1), 3000, "on"));
        w.AddMarker(new Marker(T0.AddSeconds(1.5), null));
        w.Add(Cycle(T0.AddSeconds(2), 3100.25, "off", ValueStatus.NoAnswer));
        w.Add(new[]
        {
            S(T0.AddSeconds(3), "rpm", ValueStatus.Ok, 3200, null, new byte[] { 1 }),
            S(T0.AddSeconds(3), "state", ValueStatus.Ok, null, "a,b", new byte[] { 1 }),
            S(T0.AddSeconds(3), "temp", ValueStatus.DecodeError, null, null, new byte[] { 1 }),
        });
        w.AddMarker(new Marker(T0.AddSeconds(9), null));
    }

    [Fact]
    public async Task Raw_bytes_kept_so_redecode_possible()
    {
        await WriteAsync(P(), Cycle(T0.AddSeconds(1), 3000, "on", ValueStatus.NoAnswer));
        var f = LiveRecording.Read(P());
        f.Samples[0].Raw.Should().Equal(0x0B, 0xB8);
        f.Samples[1].Raw.Should().Equal(0x01);
        f.Samples[2].Raw.Should().BeNull();
        File.ReadAllText(P()).Should().Contain("0BB8");
    }

    private sealed class ThrowingStream : MemoryStream
    {
        public bool Throw;
        public bool Closed;
        public override void Flush() { if (Throw) throw new IOException("disk full"); base.Flush(); }
        public override void Write(byte[] buffer, int offset, int count) { if (Throw) throw new IOException("disk full"); base.Write(buffer, offset, count); }
        public override void Write(ReadOnlySpan<byte> buffer) { if (Throw) throw new IOException("disk full"); base.Write(buffer); }
        protected override void Dispose(bool disposing) { Closed = true; base.Dispose(disposing); }
    }

    [Fact]
    public async Task Io_failure_faults_writer_without_throwing_and_still_disposes()
    {
        var clock = new ManualClock();
        var stream = new ThrowingStream();
        var w = LiveRecordingWriter.Create(stream, Header(), clock);
        var raised = new List<Exception>();
        w.Faulted += raised.Add;

        w.Add(Cycle(T0, 1, "a"));
        stream.Throw = true;
        clock.Advance(TimeSpan.FromSeconds(1.1));
        var act = () => { w.Add(Cycle(T0, 2, "a")); w.AddMarker(new Marker(T0, "m")); clock.FireTimers(); w.Add(Cycle(T0, 3, "a")); };
        act.Should().NotThrow();
        w.IsFaulted.Should().BeTrue();
        w.Fault.Should().BeOfType<IOException>();
        raised.Should().ContainSingle();

        // timer path alone
        var stream2 = new ThrowingStream();
        var clock2 = new ManualClock();
        var w2 = LiveRecordingWriter.Create(stream2, Header(), clock2);
        w2.Add(Cycle(T0, 1, "a"));
        stream2.Throw = true;
        var tick = () => clock2.FireTimers();
        tick.Should().NotThrow();
        w2.IsFaulted.Should().BeTrue();

        await w.DisposeAsync();
        await w2.DisposeAsync();
        stream.Closed.Should().BeTrue();
        stream2.Closed.Should().BeTrue();
        raised.Should().ContainSingle();
    }

    [Fact]
    public async Task Name_line_round_trips()
    {
        await using (var w = LiveRecordingWriter.Create(P(), Header()))
        {
            w.SetName("first");
            w.SetName("C4 Picasso – DPF check");
        }
        var f = LiveRecording.Read(P());
        f.Name.Should().Be("C4 Picasso – DPF check", "the last name line wins");
        f.WasTruncated.Should().BeFalse();
    }

    [Fact]
    public async Task Read_without_name_gives_null()
    {
        await using (LiveRecordingWriter.Create(P(), Header())) { }
        LiveRecording.Read(P()).Name.Should().BeNull();
    }

    [Fact]
    public void SetName_on_faulted_writer_is_noop()
    {
        var w = LiveRecordingWriter.Create(new FailAfterHeaderStream(), Header());
        w.AddMarker(new Marker(T0, "x"));
        w.SetName("late");
        w.IsFaulted.Should().BeTrue();
    }

    private sealed class FailAfterHeaderStream : MemoryStream
    {
        private bool _headerDone;
        public override void Flush() { if (_headerDone) throw new IOException("disk full"); _headerDone = true; }
        public override void Write(byte[] b, int o, int c) { if (_headerDone) throw new IOException("disk full"); base.Write(b, o, c); }
        public override void Write(ReadOnlySpan<byte> b) { if (_headerDone) throw new IOException("disk full"); base.Write(b); }
    }

    [Theory]
    [InlineData("C4 Picasso – DPF check", "C4 Picasso – DPF check")]
    [InlineData("a\\b/c:d*e?f\"g<h>i|j", "abcdefghij")]
    [InlineData("  spaced  ", "spaced")]
    [InlineData("tab\there\u0001x", "tabherex")]
    [InlineData("???", "recording")]
    [InlineData("   ", "recording")]
    [InlineData("", "recording")]
    public void Suggested_file_name_strips_unsafe_chars(string input, string expected) =>
        LiveRecording.SuggestFileName(input).Should().Be(expected);

    [Fact]
    public void Suggested_file_name_is_at_most_80_chars()
    {
        var n = LiveRecording.SuggestFileName(new string('x', 200) + " end");
        n.Length.Should().Be(80);
        LiveRecording.SuggestFileName(new string('x', 79) + " yyy").Should().Be(new string('x', 79), "trailing space is trimmed after cutting");
    }
    [Fact]
    public async Task Past_cycles_written_first_keep_their_times_and_the_flush_still_follows_the_clock()
    {
        // Auto-record writes the buffered last minute first: cycle times before the header start and before "now".
        var clock = new ManualClock();
        var now = clock.GetUtcNow();
        var path = P();
        var w = LiveRecordingWriter.Create(path, Header() with { Start = now.AddSeconds(-60) }, clock);
        for (var s = 60; s >= 1; s--) w.Add(Cycle(now.AddSeconds(-s), 1000 + s, "a"));
        w.AddMarker(new Marker(now.AddSeconds(-0.5), "Engine light on"));

        // The flush follows the clock (1 s after the last), not the (past) cycle times.
        clock.Advance(TimeSpan.FromSeconds(1));
        w.Add(Cycle(now.AddSeconds(1), 900, "b"));
        var f = LiveRecording.Read(Copy(path));
        f.Samples.Select(x => x.Time).Distinct().Should().HaveCount(61).And.BeInAscendingOrder();
        f.Samples[0].Time.Should().Be(now.AddSeconds(-60));
        f.Markers.Should().ContainSingle().Which.Time.Should().Be(now.AddSeconds(-0.5));
        await w.DisposeAsync();
    }

    private string Copy(string path)
    {
        var copy = P(Guid.NewGuid().ToString("N") + ".psalive");
        using (var src = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var dst = File.Create(copy)) src.CopyTo(dst);
        return copy;
    }
}
