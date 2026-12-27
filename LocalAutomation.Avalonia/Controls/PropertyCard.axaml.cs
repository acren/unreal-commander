using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.PropertyGrid.Controls;
using Avalonia.VisualTree;

namespace LocalAutomation.Avalonia.Controls;

/// <summary>
/// Shows the properties of one object as titled option rows, in the settings and in the operation options.
/// </summary>
public partial class PropertyCard : UserControl
{
    /// <summary>
    /// Identifies the card title property.
    /// </summary>
    public static readonly StyledProperty<string?> TitleProperty =
        AvaloniaProperty.Register<PropertyCard, string?>(nameof(Title));

    /// <summary>
    /// Identifies the property-grid target object rendered inside the card.
    /// </summary>
    public static readonly StyledProperty<object?> PropertyGridTargetProperty =
        AvaloniaProperty.Register<PropertyCard, object?>(nameof(PropertyGridTarget));

    /// <summary>
    /// Identifies the width of the name column. Editors that fill their column start after it.
    /// </summary>
    public static readonly StyledProperty<double> NameWidthProperty =
        AvaloniaProperty.Register<PropertyCard, double>(nameof(NameWidth), 165);

    /// <summary>
    /// Finds the editors that the property grid creates. Their template event does not bubble up to the card.
    /// </summary>
    static PropertyCard()
    {
        TemplateAppliedEvent.AddClassHandler<CheckedListEdit>(
            (list, e) => list.FindAncestorOfType<PropertyCard>()?.ShowListAsRows(list, e.NameScope));

        /* The library template puts a margin around the browse button of a path, and a style cannot override that value.
           Remove this handler when the library lets styles set the margin. */
        TemplateAppliedEvent.AddClassHandler<ButtonEdit>((path, e) =>
        {
            // Only the left gap stays, so the button is as high as the text box and ends in line with the other editors.
            Button browse = e.NameScope.Get<Button>("BrowserButton");
            browse.Margin = new Thickness(4, 0, 0, 0);
            browse.VerticalAlignment = VerticalAlignment.Stretch;
        });

        /* The library sets a font of its own directly on each text box, and a style cannot override that value. Remove this
           handler when the library lets the text boxes inherit their font. */
        TemplateAppliedEvent.AddClassHandler<TextBox>((textBox, _) =>
        {
            if (textBox.FindAncestorOfType<PropertyCard>() is { } card)
            {
                textBox.FontFamily = card.FontFamily;
            }
        });
    }

    /// <summary>
    /// Creates the reusable property card control.
    /// </summary>
    public PropertyCard()
    {
        InitializeComponent();
    }

    /// <summary>
    /// Gets or sets the card title shown above the property grid. A card without a title shows only its rows.
    /// </summary>
    public string? Title
    {
        get => GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    /// <summary>
    /// Gets or sets the object currently presented to the property grid.
    /// </summary>
    public object? PropertyGridTarget
    {
        get => GetValue(PropertyGridTargetProperty);
        set => SetValue(PropertyGridTargetProperty, value);
    }

    /// <summary>
    /// Gets or sets the width of the name column.
    /// </summary>
    public double NameWidth
    {
        get => GetValue(NameWidthProperty);
        set => SetValue(NameWidthProperty, value);
    }

    /// <summary>
    /// Shows the choices of a list as option rows. A list that is the only option of the card gets the full row, because
    /// the card title already names it.
    /// </summary>
    private void ShowListAsRows(CheckedListEdit list, INameScope template)
    {
        /* The library sets these values in its template and on the controls, where styles cannot override them. Its list
           model is internal, so the template itself cannot be replaced. Move this to styles when the model is public. */
        ItemsControl choices = template.Get<ItemsControl>("ItemsPresenter");
        ((Border)choices.Parent!).BorderThickness = new Thickness(0);
        choices.ItemTemplate = (IDataTemplate)this.FindResource("ListChoiceTemplate")!;

        // The library puts 4 px between choices but 8 px between rows. This margin puts the choices in line with the rows.
        choices.Margin = new Thickness(0, -2);

        Grid options = (Grid)list.Parent!;
        if (options.RowDefinitions.Count != 1)
        {
            return;
        }

        foreach (Control name in options.Children.Where(child => child != list))
        {
            name.IsVisible = false;
        }

        Grid.SetColumn(list, 0);
        Grid.SetColumnSpan(list, options.ColumnDefinitions.Count);
    }

    /// <summary>
    /// Loads the compiled Avalonia markup for the property card.
    /// </summary>
    private void InitializeComponent()
    {
        AvaloniaXamlLoader.Load(this);
    }
}
