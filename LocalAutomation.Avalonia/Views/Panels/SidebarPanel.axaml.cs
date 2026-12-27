using System.Collections.Generic;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using LocalAutomation.Avalonia;
using LocalAutomation.Avalonia.ViewModels;

namespace LocalAutomation.Avalonia.Views.Panels;

/// <summary>
/// Hosts navigation between targets, their execution sessions, the application log, and the settings window.
/// </summary>
public partial class SidebarPanel : UserControl
{
    /// <summary>
    /// Initializes the sidebar.
    /// </summary>
    public SidebarPanel()
    {
        InitializeComponent();
    }

    /// <summary>
    /// Gets the shared shell view model backing this panel.
    /// </summary>
    private MainWindowViewModel ViewModel => (MainWindowViewModel)DataContext!;

    /// <summary>
    /// Shows the setup of the clicked target.
    /// </summary>
    private void Target_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: TargetListItemViewModel target })
        {
            ViewModel.ShowTarget(target);
        }
    }

    /// <summary>
    /// Opens the folder picker, adds the chosen folder as a target, and shows its setup.
    /// </summary>
    private async void AddTarget_Click(object? sender, RoutedEventArgs e)
    {
        TopLevel? topLevel = TopLevel.GetTopLevel(this);
        if (topLevel?.StorageProvider == null)
        {
            ViewModel.SetStatus("Folder browsing is not available in this window.");
            return;
        }

        IReadOnlyList<IStorageFolder> folders = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Select target folder",
            AllowMultiple = false
        });

        IStorageFolder? selectedFolder = folders.Count > 0 ? folders[0] : null;
        if (selectedFolder == null)
        {
            return;
        }

        string? path = selectedFolder.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path))
        {
            ViewModel.SetStatus("The selected folder is not available as a local filesystem path.");
            return;
        }

        ViewModel.Target.NewTargetPath = path;
        if (!ViewModel.Target.TryAddTargetFromInput(out string? errorMessage))
        {
            ViewModel.SetStatus(errorMessage!);
            return;
        }

        // Adding a known path selects the existing target, so show the selection rather than assuming a new row.
        ViewModel.ShowTarget(ViewModel.Target.SelectedTarget!);
    }

    /// <summary>
    /// Removes the target whose row owns the clicked button, together with its finished sessions.
    /// </summary>
    private async void RemoveTarget_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: TargetListItemViewModel target })
        {
            await ViewModel.RemoveTargetAsync(target);
        }
    }

    /// <summary>
    /// Shows the clicked execution session.
    /// </summary>
    private void Session_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: RuntimeWorkspaceTabViewModel session })
        {
            ViewModel.ExecutionWorkspace.SelectedRuntimeTab = session;
        }
    }

    /// <summary>
    /// Closes an execution session with a middle click on its row.
    /// </summary>
    private void Session_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsMiddleButtonPressed ||
            sender is not Control { DataContext: RuntimeWorkspaceTabViewModel session })
        {
            return;
        }

        _ = ViewModel.ExecutionWorkspace.CloseRuntimeTabAsync(session);
        e.Handled = true;
    }

    /// <summary>
    /// Closes the execution session whose row owns the clicked button, cancelling active work first when needed.
    /// </summary>
    private void CloseSession_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: RuntimeWorkspaceTabViewModel session })
        {
            _ = ViewModel.ExecutionWorkspace.CloseRuntimeTabAsync(session);
        }
    }

    /// <summary>
    /// Copies the durable log file path of one execution session from its context menu.
    /// </summary>
    private async void CopySessionLogPath_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { Tag: RuntimeWorkspaceTabViewModel session })
        {
            return;
        }

        e.Handled = true;
        if (string.IsNullOrWhiteSpace(session.SessionLogFilePath))
        {
            ViewModel.ExecutionWorkspace.ReportSessionLogPathUnavailable(session);
            return;
        }

        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard == null)
        {
            ViewModel.ExecutionWorkspace.ReportClipboardUnavailable();
            return;
        }

        await clipboard.SetTextAsync(session.SessionLogFilePath);
        ViewModel.ExecutionWorkspace.ReportSessionLogPathCopied(session);
    }

    /// <summary>
    /// Shows the application log.
    /// </summary>
    private void ApplicationLog_Click(object? sender, RoutedEventArgs e)
    {
        ViewModel.ExecutionWorkspace.SelectedRuntimeTab = ViewModel.ExecutionWorkspace.ApplicationLogTab;
    }

    /// <summary>
    /// Opens the shared settings window above the shell.
    /// </summary>
    private async void OpenSettings_Click(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner)
        {
            return;
        }

        SettingsWindow settingsWindow = App.CreateSettingsWindow();
        await settingsWindow.ShowDialog(owner);
    }
}
