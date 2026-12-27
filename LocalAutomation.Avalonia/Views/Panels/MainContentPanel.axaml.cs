using Avalonia.Controls;
using Avalonia.Interactivity;
using LocalAutomation.Avalonia.ViewModels;

namespace LocalAutomation.Avalonia.Views.Panels;

/// <summary>
/// Shows the setup of the selected target, or the execution session or application log selected in the sidebar.
/// </summary>
public partial class MainContentPanel : UserControl
{
    /// <summary>
    /// Initializes the main content area.
    /// </summary>
    public MainContentPanel()
    {
        InitializeComponent();
    }

    /// <summary>
    /// Gets the shared shell view model backing this panel.
    /// </summary>
    private MainWindowViewModel ViewModel => (MainWindowViewModel)DataContext!;

    /// <summary>
    /// Executes a target action.
    /// </summary>
    private void TargetAction_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: TargetContextActionViewModel action })
        {
            ViewModel.Target.ExecuteTargetAction(action);
        }
    }

    /// <summary>
    /// Starts the selected operation.
    /// </summary>
    private void Execute_Click(object? sender, RoutedEventArgs e)
    {
        ViewModel.Execute();
    }
}
