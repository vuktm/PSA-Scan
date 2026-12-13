using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using PsaScan.App.Services;
using PsaScan.App.Views;
using PsaScan.Core.Transport;
using PsaScan.Presentation;

namespace PsaScan.App.Tests;

public class LifetimeTests
{
    private sealed class FakeChannel : IDiagnosticChannel
    {
        public string Description => "Fake";
        public bool IsOpen { get; private set; }
        public bool Disposed { get; private set; }
        public Task OpenAsync(CancellationToken ct) { IsOpen = true; return Task.CompletedTask; }
        public Task<byte[]> SendAsync(ushort requestId, ushort responseId, byte[] request, TimeSpan timeout, CancellationToken ct) =>
            Task.FromException<byte[]>(new NoResponseException("none"));
        public ValueTask DisposeAsync() { Disposed = true; IsOpen = false; return ValueTask.CompletedTask; }
    }

    [AvaloniaFact]
    public async Task ClosingWindow_ClosesConnection()
    {
        var channel = new FakeChannel();
        var shell = CompositionRoot.Build(
            TestShell.DataRoot, new NullFileSaver(), _ => Task.FromResult(false),
            action => action(), () => Array.Empty<string>(), _ => channel, userFolder: TestShell.UserFolder);
        var window = new MainWindow(shell);
        window.Show();
        Dispatcher.UIThread.RunJobs();

        shell.Connection.AdapterKind = AdapterKind.Simulator;
        await shell.Connection.ConnectCommand.ExecuteAsync(null);
        shell.Connection.IsConnected.Should().BeTrue();
        channel.Disposed.Should().BeFalse();

        var closed = false;
        window.Closed += (_, _) => closed = true;
        window.Close();

        for (var i = 0; i < 200 && !closed; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }

        channel.Disposed.Should().BeTrue();
        closed.Should().BeTrue();
        shell.Connection.IsConnected.Should().BeFalse();
    }

    [Fact]
    public async Task ErrorBox_IsReentrancyGuarded()
    {
        var shown = 0;
        var gate = new TaskCompletionSource<bool>();
        var dialogs = new DialogService(() => null, (_, _) => { shown++; return gate.Task; });

        var first = dialogs.ShowErrorAsync("one");
        await dialogs.ShowErrorAsync("two");
        await dialogs.ShowErrorAsync("three");
        shown.Should().Be(1);

        gate.SetResult(true);
        await first;

        // Once the box is closed, a new error is shown again.
        await dialogs.ShowErrorAsync("four");
        shown.Should().Be(2);
    }

    [Fact]
    public async Task FileSaver_WritesUtf8WithBom_AndTruncatesLongerFile()
    {
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, new string('x', 500));
            await using (var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write))
                await AvaloniaFileSaver.WriteTextAsync(stream, "Fehler é");

            var bytes = await File.ReadAllBytesAsync(path);
            bytes.Take(3).Should().Equal(0xEF, 0xBB, 0xBF);
            System.Text.Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3).Should().Be("Fehler é");
        }
        finally
        {
            File.Delete(path);
        }
    }
}
