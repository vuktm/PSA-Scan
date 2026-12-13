using System.Collections.ObjectModel;
using FluentAssertions;
using PsaScan.Core.LiveData;
using PsaScan.Presentation.LiveData;

namespace PsaScan.Presentation.Tests;

public class InjectorBalanceTests
{
    private static readonly string[] Ids = { "c1", "c2", "c3", "c4" };
    private static readonly DateTimeOffset T0 = new(2026, 12, 12, 9, 0, 0, TimeSpan.Zero);

    private static LiveReadingRowViewModel Row(string id) => new(id, id, "mg", "Engine", false, false, null, null);

    private static void Set(LiveReadingRowViewModel row, double v) =>
        row.Show(new DecodedValue(row.Id, ValueStatus.Ok, v, null, "mg"), null, null);

    private static InjectorBalanceViewModel Vm(ObservableCollection<LiveReadingRowViewModel> rows, IReadOnlyList<string>? ids = null) =>
        new(rows, () => ids ?? Ids);

    private static ObservableCollection<LiveReadingRowViewModel> FourRows() => new(Ids.Select(Row));

    [Fact]
    public void Visible_only_when_all_four_rows_are_present()
    {
        var rows = new ObservableCollection<LiveReadingRowViewModel>(Ids.Take(3).Select(Row));
        var vm = Vm(rows);
        vm.IsVisible.Should().BeFalse();

        rows.Add(Row("c4"));
        vm.IsVisible.Should().BeTrue();

        rows.RemoveAt(0);
        vm.IsVisible.Should().BeFalse();
    }

    [Fact]
    public void A_tie_for_furthest_flags_every_tied_cylinder_and_a_tie_at_zero_flags_none()
    {
        var rows = FourRows();
        var vm = Vm(rows);
        Set(rows[0], 1.5); Set(rows[1], 0.2); Set(rows[2], -1.5); Set(rows[3], 1.5);
        vm.Bars.Select(b => b.IsFurthest).Should().Equal(true, false, true, true);

        foreach (var r in rows) Set(r, 0);
        vm.Bars.Should().OnlyContain(b => !b.IsFurthest);
    }

    [Fact]
    public void Never_visible_for_a_model_without_an_entry()
    {
        var vm = new InjectorBalanceViewModel(FourRows(), () => null);
        vm.IsVisible.Should().BeFalse();
        vm.Bars.Should().BeEmpty();
    }

    [Fact]
    public void Bars_follow_the_rows_and_the_furthest_from_zero_is_flagged()
    {
        var rows = FourRows();
        var vm = Vm(rows);
        Set(rows[0], 0.1); Set(rows[1], 1.5); Set(rows[2], -0.2); Set(rows[3], 0.2);

        vm.Bars.Select(b => b.Value).Should().Equal(0.1, 1.5, -0.2, 0.2);
        vm.Bars.Select(b => b.IsFurthest).Should().Equal(false, true, false, false);
        vm.Bars.Select(b => b.Cylinder).Should().Equal(1, 2, 3, 4);
        vm.Bars[1].Units.Should().Be("mg");

        Set(rows[2], -3.0); // a negative one can be the furthest
        vm.Bars.Select(b => b.IsFurthest).Should().Equal(false, false, true, false);
        vm.Scale.Should().Be(3.0);
    }

    [Fact]
    public void Scale_never_drops_below_one_so_tiny_values_do_not_fill_the_panel()
    {
        var rows = FourRows();
        var vm = Vm(rows);
        Set(rows[0], 0.05); Set(rows[1], -0.02); Set(rows[2], 0.0); Set(rows[3], 0.01);
        vm.Scale.Should().Be(1.0);
        vm.Bars[0].Fraction.Should().BeApproximately(0.05, 1e-9);
        vm.Bars[1].Fraction.Should().BeApproximately(-0.02, 1e-9);
    }

    [Fact]
    public void No_answer_gives_an_empty_bar_that_is_never_the_furthest()
    {
        var rows = FourRows();
        var vm = Vm(rows);
        Set(rows[0], 0.1); Set(rows[1], 1.5); Set(rows[2], 0.2); Set(rows[3], 0.3);
        rows[1].Show(new DecodedValue("c2", ValueStatus.NoAnswer, null, null, "mg"), null, null);

        vm.Bars[1].Value.Should().BeNull();
        vm.Bars[1].Fraction.Should().Be(0);
        vm.Bars[1].IsFurthest.Should().BeFalse();
        vm.Bars[3].IsFurthest.Should().BeTrue("the largest of the readings that did answer");
    }

    [Fact]
    public void Wrong_model_and_decode_error_are_empty_bars_too()
    {
        var rows = FourRows();
        var vm = Vm(rows);
        rows[0].Show(new DecodedValue("c1", ValueStatus.WrongModel, null, null, "mg"), null, null);
        rows[1].Show(new DecodedValue("c2", ValueStatus.DecodeError, null, null, "mg"), null, null);
        vm.Bars[0].Value.Should().BeNull();
        vm.Bars[1].Value.Should().BeNull();
    }

    [Fact]
    public void Nothing_is_flagged_when_every_value_is_zero()
    {
        var rows = FourRows();
        var vm = Vm(rows);
        foreach (var r in rows) Set(r, 0);
        vm.Bars.Should().OnlyContain(b => !b.IsFurthest);
    }

    [Fact]
    public void Reset_rows_empty_the_bars_and_changes_are_announced()
    {
        var rows = FourRows();
        var vm = Vm(rows);
        var raised = 0;
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(InjectorBalanceViewModel.Bars)) raised++; };
        Set(rows[0], 1.0);
        raised.Should().BeGreaterThan(0);
        rows[0].Reset();
        vm.Bars[0].Value.Should().BeNull();
    }

    [Fact]
    public void Replay_drives_the_bars()
    {
        var header = new RecordingHeader("1.0", null, "ELM327", T0,
            Ids.Select(id => new RecordedReading(id, id, "mg", "engine", false, false)).ToList());
        var samples = new List<LiveSample>();
        for (var s = 0; s < 10; s++)
            for (var i = 0; i < 4; i++)
                samples.Add(new LiveSample(T0.AddSeconds(s), Ids[i], null,
                    new DecodedValue(Ids[i], ValueStatus.Ok, i == 2 ? s : 0.1, null, "mg")));
        var file = new LiveRecordingFile(header, samples, new List<Marker>(), false);
        var rows = new ObservableCollection<LiveReadingRowViewModel>(
            file.Header.Readings.Select(h => new LiveReadingRowViewModel(h.Id, h.Name, h.Units, "", false, false, null, null)));
        var vm = Vm(rows);
        using var replay = new ReplayViewModel("r.psalive", file, rows.ToList(), TimeProvider.System, a => a());

        replay.Position = 1;
        vm.Bars[2].Value.Should().Be(9);
        vm.Bars[2].IsFurthest.Should().BeTrue();
        replay.Position = 0;
        vm.Bars[2].Value.Should().Be(0);
    }

    [Fact]
    public async Task Live_view_model_shows_the_panel_for_the_Injectors_preset_and_hides_it_for_Basics()
    {
        using var rig = new Rig(realDatabase: true, live: true);
        var vm = rig.LiveData;
        vm.InjectorBalance.IsVisible.Should().BeFalse();

        vm.ChooseModelCommand.Execute("EDC17C10_BR2");
        await vm.ApplyPresetCommand.ExecuteAsync("Injectors");
        vm.InjectorBalance.IsVisible.Should().BeTrue();
        vm.InjectorBalance.Bars.Should().HaveCount(4);

        foreach (var r in vm.Rows.ToList()) vm.RemoveRowCommand.Execute(r);
        vm.InjectorBalance.IsVisible.Should().BeFalse();
        await vm.ApplyPresetCommand.ExecuteAsync("Basics");
        vm.InjectorBalance.IsVisible.Should().BeFalse();
    }

    [Fact]
    public void Presets_file_lists_injectorBalance_per_model_and_it_is_not_a_preset()
    {
        var presets = LivePresets.Load(Path.Combine(Rig.B78Folder, "live-presets.json"));
        presets.Names.Should().NotContain("injectorBalance");
        presets.InjectorBalanceIds("EDC17C10_BR2").Should().Equal(presets.IdsFor("Injectors", "EDC17C10_BR2").Take(4));
        presets.InjectorBalanceIds("SOME_OTHER").Should().BeNull();
        presets.InjectorBalanceIds(null).Should().BeNull();
    }
}
