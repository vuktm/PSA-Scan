using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Logging;
using Avalonia.Threading;
using System.Text.Json;
using PsaScan.Core.Database;
using PsaScan.Core.Logging;
using PsaScan.Presentation;
using static PsaScan.App.Tests.PageTestHelpers;

namespace PsaScan.App.Tests;

public class VehiclePageTests
{
    [AvaloniaFact]
    public async Task Vehicle_IdentificationSimulatorExportsRawCaptureAndUnresolvedReportForBothPeugeots()
    {
        var user = Path.Combine(Path.GetTempPath(), "psascan-capture-" + Guid.NewGuid().ToString("N"));
        var shell = CompositionRoot.Build(TestShell.DataRoot, new NullFileSaver(), _ => throw new InvalidOperationException(),
            a => a(), () => Array.Empty<string>(), userFolder: user);
        var window = ShowWindow(shell, "Vehicle");
        try
        {
            var targets = Find<ComboBox>(window, "EcuCaptureTargetCombo");
            var button = Find<Button>(window, "CaptureEcuButton");
            var kinds = Find<ComboBox>(window, "AdapterTypeCombo");
            kinds.SelectedItem = AdapterKind.Simulator;
            button.IsEffectivelyEnabled.Should().BeFalse("a Peugeot target must be selected");

            var expected = new (string Id, string Raw, string? Reference)[]
            {
                ("peugeot-2008-a94-2017-bluehdi100", "62 F0 FE 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 01 20 08", "012008"),
                ("peugeot-expert-k0", "62 F0 FE 10 20 30 40 50 60", null)
            };
            foreach (var target in expected)
            {
                targets.SelectedItem = shell.Connection.EcuCaptureTargets.Single(t => t.Id == target.Id);
                Dispatcher.UIThread.RunJobs();
                button.IsEffectivelyEnabled.Should().BeTrue();
                await shell.Connection.CaptureEcuCommand.ExecuteAsync(null);

                var folder = shell.Connection.EcuCaptureFolder!;
                var traffic = TrafficLog.FromJson(await File.ReadAllTextAsync(Path.Combine(folder, "traffic.json")));
                traffic.Entries.Where(e => e.Direction == TrafficDirection.Request)
                    .Select(e => $"{e.CanId:X3}:{Convert.ToHexString(e.Data)}").Should().Equal("7E0:0902", "6A8:22F0FE");
                var response = traffic.Entries.Single(e => e.Direction == TrafficDirection.Response && e.CanId == 0x688);
                BitConverter.ToString(response.Data).Replace('-', ' ').Should().Be(target.Raw);
                using var report = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(folder, "ecu-report.json")));
                var root = report.RootElement;
                root.GetProperty("selectedProfile").GetString().Should().Be(target.Id);
                root.GetProperty("source").GetString().Should().Be("simulator");
                root.GetProperty("vinRead").GetBoolean().Should().BeTrue();
                root.GetProperty("ecuModel").ValueKind.Should().Be(JsonValueKind.Null);
                root.GetProperty("status").GetString().Should().Be("unresolved-ecu");
                var reported = root.GetProperty("responses")[0];
                reported.GetProperty("rawResponse").GetString().Should().Be(target.Raw);
                reported.GetProperty("candidateCalibrationReference").GetString().Should().Be(target.Reference);
                shell.Connection.Channel.Should().BeNull();
                shell.Connection.IsConnected.Should().BeFalse();
            }

            await ConnectSimulatorAsync(shell);
            button.IsEffectivelyEnabled.Should().BeFalse("ECU capture always opens its own isolated connection");
        }
        finally
        {
            await shell.Connection.CloseConnectionAsync();
            window.Close();
            if (Directory.Exists(user)) Directory.Delete(user, recursive: true);
        }
    }

    [Fact]
    public async Task Vehicle_SerialIdentificationRequiresConfirmationAndBlocksRegularConnection()
    {
        var user = Path.Combine(Path.GetTempPath(), "psascan-capture-" + Guid.NewGuid().ToString("N"));
        var confirmed = new TaskCompletionSource<bool>();
        string? question = null;
        var channelCalls = 0;
        var shell = CompositionRoot.Build(TestShell.DataRoot, new NullFileSaver(), message =>
            {
                question = message;
                return confirmed.Task;
            }, a => a(), () => new[] { "COM123" }, _ =>
            {
                channelCalls++;
                throw new InvalidOperationException("Serial factory called without confirmation");
            }, userFolder: user);
        try
        {
            shell.Connection.EcuCaptureTarget = shell.Connection.EcuCaptureTargets.Single(t => t.Id == "peugeot-expert-k0");
            var capture = shell.Connection.CaptureEcuCommand.ExecuteAsync(null);
            question.Should().Contain("Expert III").And.Contain("stationary").And.Contain("permission");
            shell.Connection.ConnectCommand.CanExecute(null).Should().BeFalse();
            await shell.Connection.ConnectCommand.ExecuteAsync(null);
            channelCalls.Should().Be(0);
            confirmed.SetResult(false);
            await capture;
            Directory.Exists(Path.Combine(user, "ecu-captures")).Should().BeFalse();
            shell.Connection.ConnectCommand.CanExecute(null).Should().BeTrue();
        }
        finally
        {
            confirmed.TrySetResult(false);
            await shell.Connection.CloseConnectionAsync();
            if (Directory.Exists(user)) Directory.Delete(user, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task Vehicle_SimulatorConnect_ShowsVinAndSelectsB78()
    {
        var shell = TestShell.Build();
        var window = ShowWindow(shell, "Vehicle");

        // Pick Simulator in the adapter list, then press Connect.
        var kinds = Find<ComboBox>(window, "AdapterTypeCombo");
        kinds.SelectedItem = AdapterKind.Simulator;
        Dispatcher.UIThread.RunJobs();
        shell.Connection.AdapterKind.Should().Be(AdapterKind.Simulator);

        await shell.Connection.ConnectCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        Find<TextBlock>(window, "VinText").Text.Should().NotBeNullOrWhiteSpace().And.NotBe("Not read yet");
        ((VehicleProfile)Find<ComboBox>(window, "VehicleCombo").SelectedItem!).Name.Should().Contain("B78");
        Find<TextBlock>(window, "ChipText").Text.Should().Be("Connected – Simulator");
        // Adapter settings are locked while connected.
        kinds.IsEffectivelyEnabled.Should().BeFalse();
        window.Close();
    }

    [AvaloniaFact]
    public void Vehicle_NoPorts_ShowsHelpText()
    {
        var shell = TestShell.Build();
        var window = ShowWindow(shell, "Vehicle");

        var help = Find<TextBlock>(window, "NoPortsHelp");
        help.IsEffectivelyVisible.Should().BeTrue();
        help.Text.Should().Be("No serial ports found – plug in the adapter (Linux: add yourself to the dialout group)");
        window.Close();
    }

    [AvaloniaFact]
    public void Vehicle_SerialFieldsOnlyForSerial()
    {
        var shell = TestShell.Build();
        var window = ShowWindow(shell, "Vehicle");
        var serial = Find<StackPanel>(window, "SerialFields");
        var wifi = Find<StackPanel>(window, "WifiFields");

        shell.Connection.AdapterKind = AdapterKind.Serial;
        Dispatcher.UIThread.RunJobs();
        serial.IsEffectivelyVisible.Should().BeTrue();
        wifi.IsEffectivelyVisible.Should().BeFalse();

        shell.Connection.AdapterKind = AdapterKind.Simulator;
        Dispatcher.UIThread.RunJobs();
        serial.IsEffectivelyVisible.Should().BeFalse();
        wifi.IsEffectivelyVisible.Should().BeFalse();

        shell.Connection.AdapterKind = AdapterKind.WiFi;
        Dispatcher.UIThread.RunJobs();
        serial.IsEffectivelyVisible.Should().BeFalse();
        wifi.IsEffectivelyVisible.Should().BeTrue();
        Find<TextBox>(window, "HostBox").Text.Should().Be(CompositionRoot.DefaultWiFiHost);
        window.Close();
    }

    [AvaloniaFact]
    public async Task Vehicle_NoBindingErrors_AfterConnectAndDisconnect()
    {
        var sink = new BindingErrorSink();
        var previous = Logger.Sink;
        Logger.Sink = sink;
        try
        {
            var shell = TestShell.Build();
            var window = ShowWindow(shell, "Vehicle");
            await ConnectSimulatorAsync(shell);
            await shell.Connection.DisconnectCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();
            window.Close();
        }
        finally
        {
            Logger.Sink = previous;
        }
        sink.Errors.Should().BeEmpty();
    }
}
