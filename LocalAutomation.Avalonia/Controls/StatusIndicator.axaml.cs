using Avalonia;
using Avalonia.Controls;

namespace LocalAutomation.Avalonia.Controls;

/// <summary>
/// Renders the shared status language used by runtime tabs and execution-graph nodes so the workspace presents one
/// consistent set of status signals while allowing each host to choose whether the label is shown.
/// </summary>
public partial class StatusIndicator : UserControl
{
    /// <summary>
    /// Identifies the semantic status value rendered by the indicator.
    /// </summary>
    public static readonly StyledProperty<global::LocalAutomation.Avalonia.ExecutionTaskDisplayStatus> StatusProperty =
        AvaloniaProperty.Register<StatusIndicator, global::LocalAutomation.Avalonia.ExecutionTaskDisplayStatus>(nameof(Status), global::LocalAutomation.Avalonia.ExecutionTaskDisplayStatus.Queued);

    /// <summary>
    /// Identifies whether the text label should be shown next to the dot.
    /// </summary>
    public static readonly StyledProperty<bool> ShowLabelProperty =
        AvaloniaProperty.Register<StatusIndicator, bool>(nameof(ShowLabel), true);

    /// <summary>
    /// Identifies the rendered dot size.
    /// </summary>
    public static readonly StyledProperty<double> DotSizeProperty =
        AvaloniaProperty.Register<StatusIndicator, double>(nameof(DotSize), 6);

    /// <summary>
    /// Identifies the label font size.
    /// </summary>
    public static readonly StyledProperty<double> LabelFontSizeProperty =
        AvaloniaProperty.Register<StatusIndicator, double>(nameof(LabelFontSize), 11);

    /// <summary>
    /// Creates the shared status-indicator control.
    /// </summary>
    public StatusIndicator()
    {
        InitializeComponent();
        ApplySemanticState();
    }

    /// <summary>
    /// Gets or sets the semantic status rendered by the control.
    /// </summary>
    public global::LocalAutomation.Avalonia.ExecutionTaskDisplayStatus Status
    {
        get => GetValue(StatusProperty);
        set => SetValue(StatusProperty, value);
    }

    /// <summary>
    /// Gets or sets whether the label should be shown.
    /// </summary>
    public bool ShowLabel
    {
        get => GetValue(ShowLabelProperty);
        set => SetValue(ShowLabelProperty, value);
    }

    /// <summary>
    /// Gets or sets the rendered dot size.
    /// </summary>
    public double DotSize
    {
        get => GetValue(DotSizeProperty);
        set => SetValue(DotSizeProperty, value);
    }

    /// <summary>
    /// Gets or sets the label font size.
    /// </summary>
    public double LabelFontSize
    {
        get => GetValue(LabelFontSizeProperty);
        set => SetValue(LabelFontSizeProperty, value);
    }

    /// <summary>
    /// Reapplies the semantic status classes and label text whenever one of the public state properties changes.
    /// </summary>
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == StatusProperty ||
            change.Property == ShowLabelProperty ||
            change.Property == DotSizeProperty ||
            change.Property == LabelFontSizeProperty)
        {
            ApplySemanticState();
        }
    }

    /// <summary>
    /// Updates the dot classes and label text from the current semantic status while leaving arrangement and animation
    /// fully declarative in XAML styles.
    /// </summary>
    private void ApplySemanticState()
    {
        DotBorder.Width = DotSize;
        DotBorder.Height = DotSize;

        // Tabs and graph nodes share one short label for each status.
        LabelTextBlock.IsVisible = ShowLabel;
        LabelTextBlock.Text = ExecutionTaskStatusDisplay.GetLabel(Status);
        LabelTextBlock.FontSize = LabelFontSize;

        ExecutionStatusClasses.ApplyStatusClasses(DotBorder.Classes, Status);
        ExecutionStatusClasses.ApplyStatusClasses(LabelTextBlock.Classes, Status);
    }
}
