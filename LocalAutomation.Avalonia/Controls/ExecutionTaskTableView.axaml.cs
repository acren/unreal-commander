using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using LocalAutomation.Avalonia.ExecutionGraph;
using LocalAutomation.Avalonia.ViewModels;

namespace LocalAutomation.Avalonia.Controls;

/// <summary>
/// Shows the tasks of one execution graph as an indented table and selects tasks through that graph, so the scoped log
/// follows the table in the same way as the canvas.
/// </summary>
public partial class ExecutionTaskTableView : UserControl
{
    /// <summary>
    /// The height of the heading row, including its bottom line.
    /// </summary>
    public const double HeadingHeight = 53;

    // Supplies the same copy actions as the graph nodes.
    private ExecutionGraphNodeContextMenuController? _nodeContextMenuController;

    /// <summary>
    /// Initializes the task table.
    /// </summary>
    public ExecutionTaskTableView()
    {
        InitializeComponent();
    }

    /// <summary>
    /// Sets the owner of the task context menus. The host must call this before the first tasks are shown.
    /// </summary>
    internal void SetNodeContextMenuController(ExecutionGraphNodeContextMenuController controller)
    {
        _nodeContextMenuController = controller ?? throw new ArgumentNullException(nameof(controller));
    }

    /// <summary>
    /// Moves the heading row over the task rows, so a surrounding page can keep it visible while the table scrolls away.
    /// </summary>
    internal void SetHeadingTransform(ITransform transform)
    {
        Heading.RenderTransform = transform;
    }

    /// <summary>
    /// Scrolls the selected task into view and returns whether the table contains it.
    /// </summary>
    internal bool TryScrollToSelectedTask()
    {
        if (DataContext is not ExecutionGraphViewModel { SelectedNode: { } selectedNode, TaskTable: { } table })
        {
            return false;
        }

        // Column headings are always visible, so only a row can need scrolling.
        if (table.Columns.Any(column => ReferenceEquals(column.Node, selectedNode)))
        {
            return true;
        }

        // Rows outside the viewport have no controls, so the scroll must use the row index.
        int rowIndex = table.Rows.ToList().FindIndex(row => row.Cells.Any(cell => ReferenceEquals(cell.Node, selectedNode)));
        if (rowIndex < 0)
        {
            return false;
        }

        Rows.ScrollIntoView(rowIndex);
        return true;
    }

    /// <summary>
    /// Selects one task of the table's graph.
    /// </summary>
    private void SelectNode(ExecutionNodeViewModel node)
    {
        ((ExecutionGraphViewModel)DataContext!).SelectNode(node);
    }

    /// <summary>
    /// Adds the task context menu once a cell exists, because cells are created from a template.
    /// </summary>
    private void Cell_Loaded(object? sender, RoutedEventArgs e)
    {
        // A cell loads again whenever the table is attached again, but its menu stays valid.
        if (sender is not Control { ContextMenu: null } cell)
        {
            return;
        }

        ExecutionGraphNodeContextMenuController controller = _nodeContextMenuController
            ?? throw new InvalidOperationException($"{nameof(ExecutionTaskTableView)} requires {nameof(ExecutionGraphNodeContextMenuController)} before tasks are shown.");
        controller.Bind(cell, SelectNode);
    }

    /// <summary>
    /// Selects the task of the clicked cell or column heading.
    /// </summary>
    private void Cell_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: ExecutionNodeViewModel node })
        {
            SelectNode(node);
        }
    }

    /// <summary>
    /// Selects the task of a row title. The title of a shared row names several tasks, so it selects none of them.
    /// </summary>
    private void RowTitle_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control { DataContext: ExecutionTaskTableRow { Cells: [{ Node: { } node }] } } &&
            e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            SelectNode(node);
        }
    }

    /// <summary>
    /// Adds the title to the description tooltip only when the row cuts it off, and keeps an empty tooltip closed.
    /// </summary>
    private void RowTitle_ToolTipOpening(object? sender, CancelRoutedEventArgs e)
    {
        Border titleArea = (Border)sender!;
        bool isTitleCutOff = ((TextBlock)titleArea.Child!).TextLayout.TextLines.Any(line => line.HasCollapsed);
        StackPanel tooltipContent = (StackPanel)((ToolTip)ToolTip.GetTip(titleArea)!).Content!;
        tooltipContent.Children[0].IsVisible = isTitleCutOff;

        string description = ((ExecutionTaskTableRow)titleArea.DataContext!).Description;
        e.Cancel = !isTitleCutOff && string.IsNullOrEmpty(description);
    }

    /// <summary>
    /// Requests the warning filter for the clicked task through the event that all metric badges share.
    /// </summary>
    private void WarningCount_Click(object? sender, RoutedEventArgs e)
    {
        ((Control)sender!).RaiseEvent(new RoutedEventArgs(ExecutionMetricsStrip.WarningFilterClickedEvent, sender));
    }

    /// <summary>
    /// Requests the error filter for the clicked task through the event that all metric badges share.
    /// </summary>
    private void ErrorCount_Click(object? sender, RoutedEventArgs e)
    {
        ((Control)sender!).RaiseEvent(new RoutedEventArgs(ExecutionMetricsStrip.ErrorFilterClickedEvent, sender));
    }
}
