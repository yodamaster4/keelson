using System.ComponentModel;
using System.Windows;
using Microsoft.Win32;

namespace Keelson;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;

    public MainWindow(MainViewModel viewModel, StartupTrace trace, ManualResetEventSlim rendered)
    {
        InitializeComponent();
        Title = $"Keelson {BuildStamp.Version} ({BuildStamp.Commit})";
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        WindowState = WindowState.Normal;
        ShowInTaskbar = true;
        ShowActivated = true;
        _viewModel = viewModel;
        DataContext = viewModel;
        viewModel.BrowseFolder = PickFolder;
        viewModel.BrowseFile = PickFile;
        viewModel.CloseRequested += Close;
        Closing += OnClosing;
        Loaded += (_, _) => trace.Mark("MainWindow Loaded");
        ContentRendered += (_, _) =>
        {
            trace.Mark($"MainWindow ContentRendered IsVisible={IsVisible} WindowState={WindowState} Left={Left:F0} Top={Top:F0} Width={ActualWidth:F0} Height={ActualHeight:F0}");
            Topmost = false;
            rendered.Set();
            viewModel.BeginLoad();
        };
    }

    private string? PickFolder()
    {
        var dialog = new OpenFolderDialog { Title = "Folder for the Keelson image" };
        return dialog.ShowDialog(this) == true ? dialog.FolderName : null;
    }

    private string? PickFile()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Keelson image",
            Filter = "Keelson disk image (*.keelson)|*.keelson|All files (*.*)|*.*"
        };
        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_viewModel.Stage != WorkStage.Running)
            return;
        e.Cancel = true;
        _viewModel.CloseWhenFinished = true;
        _viewModel.CancelCommand.Execute(null);
    }
}
