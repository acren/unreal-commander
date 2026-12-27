using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using RuntimeExecutionTaskMetrics = LocalAutomation.Runtime.ExecutionTaskMetrics;

namespace LocalAutomation.Avalonia.Controls;

/// <summary>
/// Renders shared execution metric pills and raises filter clicks from the WARN and ERR badge affordances.
/// </summary>
public partial class ExecutionMetricsStrip : UserControl
{
    /// <summary>
    /// Identifies the raw execution metrics bound into the shared strip.
    /// </summary>
    public static readonly StyledProperty<RuntimeExecutionTaskMetrics> MetricsProperty =
        AvaloniaProperty.Register<ExecutionMetricsStrip, RuntimeExecutionTaskMetrics>(nameof(Metrics));

    /// <summary>
    /// Identifies the inherited WARN filter state shared by every metric strip in the selected workspace.
    /// </summary>
    public static readonly AttachedProperty<bool> IsWarningFilterActiveProperty =
        AvaloniaProperty.RegisterAttached<ExecutionMetricsStrip, Control, bool>(
            "IsWarningFilterActive",
            inherits: true);

    /// <summary>
    /// Identifies the inherited ERR filter state shared by every metric strip in the selected workspace.
    /// </summary>
    public static readonly AttachedProperty<bool> IsErrorFilterActiveProperty =
        AvaloniaProperty.RegisterAttached<ExecutionMetricsStrip, Control, bool>(
            "IsErrorFilterActive",
            inherits: true);

    /// <summary>
    /// Identifies the routed event raised when a WARN badge is clicked.
    /// </summary>
    public static readonly RoutedEvent<RoutedEventArgs> WarningFilterClickedEvent =
        RoutedEvent.Register<ExecutionMetricsStrip, RoutedEventArgs>(
            nameof(WarningFilterClicked),
            RoutingStrategies.Bubble);

    /// <summary>
    /// Identifies the routed event raised when an ERR badge is clicked.
    /// </summary>
    public static readonly RoutedEvent<RoutedEventArgs> ErrorFilterClickedEvent =
        RoutedEvent.Register<ExecutionMetricsStrip, RoutedEventArgs>(
            nameof(ErrorFilterClicked),
            RoutingStrategies.Bubble);

    /// <summary>
    /// Raised when the WARN badge is clicked anywhere this strip is used.
    /// </summary>
    public event EventHandler<RoutedEventArgs> WarningFilterClicked
    {
        add => AddHandler(WarningFilterClickedEvent, value);
        remove => RemoveHandler(WarningFilterClickedEvent, value);
    }

    /// <summary>
    /// Raised when the ERR badge is clicked anywhere this strip is used.
    /// </summary>
    public event EventHandler<RoutedEventArgs> ErrorFilterClicked
    {
        add => AddHandler(ErrorFilterClickedEvent, value);
        remove => RemoveHandler(ErrorFilterClickedEvent, value);
    }

    /// <summary>
    /// Creates the shared execution metrics strip.
    /// </summary>
    public ExecutionMetricsStrip()
    {
        InitializeComponent();
    }

    /// <summary>
    /// Gets or sets the raw execution metrics displayed by the strip.
    /// </summary>
    public RuntimeExecutionTaskMetrics Metrics
    {
        get => GetValue(MetricsProperty);
        set => SetValue(MetricsProperty, value);
    }

    /// <summary>
    /// Gets or sets whether the WARN badge should render in the active filter state.
    /// </summary>
    public bool IsWarningFilterActive
    {
        get => GetIsWarningFilterActive(this);
        set => SetIsWarningFilterActive(this, value);
    }

    /// <summary>
    /// Gets or sets whether the ERR badge should render in the active filter state.
    /// </summary>
    public bool IsErrorFilterActive
    {
        get => GetIsErrorFilterActive(this);
        set => SetIsErrorFilterActive(this, value);
    }

    /// <summary>
    /// Reads the inherited WARN filter state from any control in the metric-strip subtree.
    /// </summary>
    public static bool GetIsWarningFilterActive(Control control)
    {
        ArgumentNullException.ThrowIfNull(control);
        return control.GetValue(IsWarningFilterActiveProperty);
    }

    /// <summary>
    /// Writes the inherited WARN filter state to a control that owns metric-strip descendants.
    /// </summary>
    public static void SetIsWarningFilterActive(Control control, bool value)
    {
        ArgumentNullException.ThrowIfNull(control);
        control.SetValue(IsWarningFilterActiveProperty, value);
    }

    /// <summary>
    /// Reads the inherited ERR filter state from any control in the metric-strip subtree.
    /// </summary>
    public static bool GetIsErrorFilterActive(Control control)
    {
        ArgumentNullException.ThrowIfNull(control);
        return control.GetValue(IsErrorFilterActiveProperty);
    }

    /// <summary>
    /// Writes the inherited ERR filter state to a control that owns metric-strip descendants.
    /// </summary>
    public static void SetIsErrorFilterActive(Control control, bool value)
    {
        ArgumentNullException.ThrowIfNull(control);
        control.SetValue(IsErrorFilterActiveProperty, value);
    }

    /// <summary>
    /// Raises the WARN filter routed event while leaving the actual filter policy outside the visual control.
    /// </summary>
    private void WarningFilter_Click(object? sender, RoutedEventArgs e)
    {
        RaiseEvent(new RoutedEventArgs(WarningFilterClickedEvent, this));
        e.Handled = true;
    }

    /// <summary>
    /// Raises the ERR filter routed event while leaving the actual filter policy outside the visual control.
    /// </summary>
    private void ErrorFilter_Click(object? sender, RoutedEventArgs e)
    {
        RaiseEvent(new RoutedEventArgs(ErrorFilterClickedEvent, this));
        e.Handled = true;
    }
}
