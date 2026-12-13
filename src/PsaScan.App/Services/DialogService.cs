using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using PsaScan.App.Views;
using PsaScan.Presentation.LiveData;

namespace PsaScan.App.Services;

/// <summary>Shows the app's boxes and dialogs (Yes/No, errors, Add readings, recording name, replay picker), over the main window when it is open.</summary>
public sealed class DialogService
{
    private readonly Func<Window?> _owner;
    private readonly Func<string, ConfirmDialog.Kind, Task<bool>> _show;
    private bool _errorOpen;

    /// <param name="owner">The window to show boxes over, or null when none is open.</param>
    /// <param name="show">Shows one box and returns its result; tests pass their own, the app uses real dialogs.</param>
    public DialogService(Func<Window?> owner, Func<string, ConfirmDialog.Kind, Task<bool>>? show = null)
    {
        _owner = owner;
        _show = show ?? ((message, kind) => ShowDialogAsync(new ConfirmDialog(message, kind)));
    }

    /// <summary>Asks a Yes/No question. True only if the user picks Yes.</summary>
    public Task<bool> ConfirmAsync(string message) =>
        _show(message, ConfirmDialog.Kind.YesNo);

    /// <summary>
    /// Shows an error with an OK button. While one error box is open, further errors are only
    /// written to the trace log, so a fault that repeats cannot flood the screen with pop-ups.
    /// </summary>
    public async Task ShowErrorAsync(string message)
    {
        if (_errorOpen)
        {
            Trace.TraceError($"PSA Scan error (not shown, another error box is open): {message}");
            return;
        }
        _errorOpen = true;
        try
        {
            await _show(message, ConfirmDialog.Kind.Error);
        }
        finally
        {
            _errorOpen = false;
        }
    }

    /// <summary>The Add readings dialog. True = Add (the picks are in <paramref name="vm"/>.SelectedIds).</summary>
    public async Task<bool> ShowAddReadingsAsync(AddReadingsViewModel vm)
    {
        var dialog = new AddReadingsDialog(vm);
        return await ShowAsync(dialog, () => dialog.ShowDialog<bool>(_owner()!), () => false);
    }

    /// <summary>The name box shown when a recording stops: the name typed, or null (Cancel keeps the suggestion).</summary>
    public async Task<string?> AskRecordingNameAsync(string suggestion)
    {
        var dialog = new RecordingNameDialog(suggestion);
        return await ShowAsync(dialog, () => dialog.ShowDialog<string?>(_owner()!), () => dialog.Result);
    }

    /// <summary>Asks for a recording to replay, starting in <paramref name="folder"/>. Null = cancelled.</summary>
    public async Task<string?> PickRecordingAsync(string folder)
    {
        var top = _owner() ?? throw new InvalidOperationException("The main window is not open.");
        Directory.CreateDirectory(folder);
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Replay a recording",
            AllowMultiple = false,
            SuggestedStartLocation = await top.StorageProvider.TryGetFolderFromPathAsync(folder),
            FileTypeFilter = new[]
            {
                new FilePickerFileType("PSA Scan recordings") { Patterns = new[] { "*.psalive" } },
                new FilePickerFileType("All files") { Patterns = new[] { "*" } },
            },
        });
        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }

    public async Task<string?> PickTrafficLogAsync()
    {
        var top = _owner() ?? throw new InvalidOperationException("The main window is not open.");
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open a PSA Scan traffic log",
            AllowMultiple = false,
            FileTypeFilter = new[] { new FilePickerFileType("Traffic log") { Patterns = new[] { "*.json" } } },
        });
        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }

    private Task<bool> ShowDialogAsync(ConfirmDialog dialog) =>
        ShowAsync(dialog, () => dialog.ShowDialog<bool>(_owner()!), () => dialog.Result);

    /// <summary>Modal over the main window; with no main window yet (e.g. a startup failure), on its own until closed.</summary>
    private async Task<T> ShowAsync<T>(Window dialog, Func<Task<T>> modal, Func<T> resultOnceClosed)
    {
        if (_owner() is { IsVisible: true })
            return await modal();

        var closed = new TaskCompletionSource();
        dialog.Closed += (_, _) => closed.TrySetResult();
        dialog.Show();
        await closed.Task;
        return resultOnceClosed();
    }
}
