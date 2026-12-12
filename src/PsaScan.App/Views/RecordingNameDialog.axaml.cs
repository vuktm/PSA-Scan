using Avalonia.Controls;
using Avalonia.Interactivity;

namespace PsaScan.App.Views;

/// <summary>The small box shown when a recording stops: the suggested name, selected so typing replaces it.</summary>
public partial class RecordingNameDialog : Window
{
    /// <summary>For the XAML designer only.</summary>
    public RecordingNameDialog() : this(string.Empty) { }

    public RecordingNameDialog(string suggestion)
    {
        InitializeComponent();
        NameBox.Text = suggestion;
        Opened += (_, _) =>
        {
            NameBox.Focus();
            NameBox.SelectAll();
        };
    }

    /// <summary>The name typed (Save / Enter), or null (Cancel / Esc / closed): the caller keeps the suggestion.</summary>
    public string? Result { get; private set; }

    private void OnOk(object? sender, RoutedEventArgs e)
    {
        Result = NameBox.Text;
        Close(Result);
    }

    private void OnCancel(object? sender, RoutedEventArgs e)
    {
        Result = null;
        Close(null);
    }
}
