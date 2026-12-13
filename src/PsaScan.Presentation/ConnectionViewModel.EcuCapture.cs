using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PsaScan.Core.Logging;
using PsaScan.Core.Reports;
using PsaScan.Core.Transport;
using PsaScan.Core.Vehicle;

namespace PsaScan.Presentation;

public sealed record EcuCaptureTarget(string Id, string Name);

public sealed record EcuCaptureOptions(
    string Folder,
    Func<ConnectionSettings, EcuCaptureTarget, IDiagnosticChannel> CreateChannel,
    Func<string, Task<bool>> Confirm);

public partial class ConnectionViewModel
{
    private readonly EcuCaptureOptions? _ecuCapture;

    public IReadOnlyList<EcuCaptureTarget> EcuCaptureTargets { get; } = Array.AsReadOnly(new[]
    {
        new EcuCaptureTarget("peugeot-2008-a94-2017-bluehdi100", "Peugeot 2008 (A94) 2017 · 1.6 BlueHDi 100"),
        new EcuCaptureTarget("peugeot-expert-k0", "Peugeot Expert III (K0)")
    });

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CaptureEcuCommand))]
    private EcuCaptureTarget? ecuCaptureTarget;

    [ObservableProperty] private string ecuCaptureStatus = "";
    [ObservableProperty] private string? ecuCaptureFolder;

    private bool CanCaptureEcu() => _ecuCapture is not null && EcuCaptureTarget is { } target && EcuCaptureTargets.Contains(target)
        && !IsConnected && !ConnectCommand.IsRunning && !IsOperationRunning
        && (AdapterKind == AdapterKind.Simulator || (AdapterKind == AdapterKind.Serial && !string.IsNullOrWhiteSpace(PortName)));

    [RelayCommand(CanExecute = nameof(CanCaptureEcu))]
    private async Task CaptureEcuAsync()
    {
        if (!CanCaptureEcu() || _ecuCapture is null || EcuCaptureTarget is not { } target) return;
        using var scope = BeginOperation();
        var settings = new ConnectionSettings(AdapterKind, PortName, Host, Port, BaudRate);
        var simulated = settings.Kind == AdapterKind.Simulator;
        EcuCaptureFolder = null;
        try
        {
            if (!simulated && !await _ecuCapture.Confirm(
                    $"Capture read-only ECU identification for {target.Name}? Confirm the vehicle is stationary and you have permission to test it."))
            {
                EcuCaptureStatus = "ECU capture cancelled";
                return;
            }
            scope.Token.ThrowIfCancellationRequested();
            EcuCaptureStatus = "Reading ECU identification…";
            var log = new TrafficLog();
            var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            var folder = Path.Combine(_ecuCapture.Folder, $"{stamp}-{target.Id}-{Guid.NewGuid():N}");
            Directory.CreateDirectory(folder);

            var logPath = Path.Combine(folder, "traffic.json");
            await File.WriteAllTextAsync(logPath, log.ToJson());
            EcuCaptureFolder = folder;
            EcuCaptureResult result;
            try
            {
                var channel = _ecuCapture.CreateChannel(settings, target);
                result = await EcuIdentificationCapture.RunAsync(channel, log, scope.Token);
            }
            finally
            {
                // Preserve attempted requests even if the operation is cancelled or the adapter fails.
                var tempPath = Path.Combine(folder, "traffic.tmp");
                await File.WriteAllTextAsync(tempPath, log.ToJson());
                File.Move(tempPath, logPath, overwrite: true);
            }
            var adapterSettings = simulated ? "Synthetic recording" : $"{settings.PortName}, {settings.BaudRate} baud";
            await File.WriteAllTextAsync(Path.Combine(folder, "ecu-report.json"),
                EcuIdentificationReport.WriteCapture(log, target.Id, simulated, adapterSettings, result));
            EcuCaptureStatus = result.Outcome == EcuCaptureOutcome.UnresolvedEcu
                ? "Capture saved · ECU model unresolved"
                : $"Capture saved · {result.Detail}";
        }
        catch (OperationCanceledException) when (scope.Token.IsCancellationRequested)
        {
            EcuCaptureStatus = "ECU capture cancelled";
        }
        catch (Exception ex)
        {
            EcuCaptureStatus = $"ECU capture could not finish: {ex.Message}";
        }
    }
}
