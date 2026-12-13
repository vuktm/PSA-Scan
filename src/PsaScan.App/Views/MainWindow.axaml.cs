using System.ComponentModel;
using Avalonia.Controls;
using PsaScan.App.Docs;
using PsaScan.Presentation;

namespace PsaScan.App.Views;

public partial class MainWindow : Window
{
    /// <summary>The longest we wait for the adapter to close and the Docs server to stop before closing the window anyway.</summary>
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(3);

    private ShellViewModel? _shell;
    private DocsSession? _docs;
    private bool _closeStarted;

    /// <summary>For the XAML designer only; the app uses <see cref="MainWindow(ShellViewModel, DocsSession?)"/>.</summary>
    public MainWindow() => InitializeComponent();

    /// <param name="shell">The app's view-models.</param>
    /// <param name="docs">The Docs page's server and viewer; started the first time the Docs page is shown and
    /// stopped when the window closes. Without one the Docs page stays empty.</param>
    public MainWindow(ShellViewModel shell, DocsSession? docs = null)
    {
        InitializeComponent();
        DataContext = _shell = shell;
        _docs = docs;
        DocsView.Session = docs;
        shell.PropertyChanged += OnShellChanged;
        Closed += (_, _) => shell.PropertyChanged -= OnShellChanged;
        ActivateDocsIfShown();
    }

    private void OnShellChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShellViewModel.SelectedNav)) ActivateDocsIfShown();
    }

    private void ActivateDocsIfShown()
    {
        if (_shell?.SelectedNav.Title == "Docs") DocsView.Activate();
        else DocsView.Deactivate();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        // First close request: hold the window open while the connection shuts down cleanly and the Docs
        // server stops (at most 3 seconds), then close for real. A second request while that runs goes straight through.
        if (!_closeStarted && _shell is not null)
        {
            _closeStarted = true;
            e.Cancel = true;
            _ = CloseAfterShutdownAsync(_shell);
            return;
        }
        base.OnClosing(e);
    }

    private async Task CloseAfterShutdownAsync(ShellViewModel shell)
    {
        var close = Observed(shell.ShutdownAsync); // no recording name box while closing
        var stopDocs = Observed(() => _docs?.DisposeAsync().AsTask() ?? Task.CompletedTask);
        try
        {
            await Task.WhenAny(Task.WhenAll(close, stopDocs), Task.Delay(CloseTimeout));
        }
        catch (Exception)
        {
            // Shutting down: nothing useful to tell the user.
        }
        // The user may have forced the window shut meanwhile.
        if (IsVisible) Close();
    }

    /// <summary>Starts a shutdown step; its fault is always observed, even one after the timeout (or a synchronous throw).</summary>
    private static Task Observed(Func<Task> start)
    {
        Task task;
        try
        {
            task = start();
        }
        catch (Exception ex)
        {
            task = Task.FromException(ex);
        }
        _ = task.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        return task;
    }
}
