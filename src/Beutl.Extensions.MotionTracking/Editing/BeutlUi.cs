using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Extensibility;
using FluentIcons.Avalonia.Fluent;
using FluentIcons.Common;

namespace Beutl.Extensions.MotionTracking.Editing;

/// <summary>
/// Builds the parts of a tool tab from Beutl's own controls and themes, by the rules of Beutl's
/// docs/development/ui-design.md: values are fields with their names inside, and lines divide sections.
/// </summary>
internal static class BeutlUi
{
    /// <summary>What a tool tab leaves between its edge and its content, and between two fields.</summary>
    public const double Gap = 8;

    /// <summary>Where the text in a field starts and ends, from the edge of the field.</summary>
    public const double FieldTextInset = 11;

    /// <summary>The bar at the top of a tool tab: a title, then actions on the right.</summary>
    public static ToolTabBar ToolBar(Control content) => new() { Content = content };

    /// <summary>The title of a tool bar, on one line and with all of it in the tooltip when it is cut short.</summary>
    public static TextBlock BarTitle()
    {
        var title = new TrimmedTextBlock { TextWrapping = TextWrapping.NoWrap };
        return WithResource(title, StyledElement.ThemeProperty, "ToolTabBarTitleTextBlockTheme");
    }

    /// <summary>An icon-only button with its name as the tooltip, like the buttons in Beutl's tool bars.</summary>
    public static Button IconButton(Icon icon, string name, Action onClick)
    {
        var button = new Button
        {
            VerticalAlignment = VerticalAlignment.Center,
            Content = new FluentIcon { Icon = icon, FontSize = 16 },
        };
        WithResource(button, StyledElement.ThemeProperty, "ToolTabBarIconButtonTheme");
        ToolTip.SetTip(button, name);
        AutomationProperties.SetName(button, name);
        button.Click += (_, _) => onClick();
        return button;
    }

    /// <summary>A button with an icon and a label that fills the width it is given, for the main actions of a panel.</summary>
    public static Button IconTextButton(Icon icon, string label, Action onClick, bool iconAfterLabel = false, string? name = null)
    {
        var button = new Button
        {
            Content = IconAndLabel(icon, label, iconAfterLabel),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
        };
        AutomationProperties.SetName(button, name ?? label);
        if (name != null)
            ToolTip.SetTip(button, name);
        button.Click += (_, _) => onClick();
        return button;
    }

    private static Grid IconAndLabel(Icon icon, string label, bool iconAfterLabel)
    {
        var glyph = new FluentIcon { Icon = icon, FontSize = 16, VerticalAlignment = VerticalAlignment.Center };
        var labelText = new TextBlock
        {
            Text = label,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
        };
        // A horizontal StackPanel measures labels without a width limit, clipping longer translations.
        var content = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions(iconAfterLabel ? "*,Auto" : "Auto,*"),
            ColumnSpacing = 6,
            Children = { glyph, labelText },
        };
        Grid.SetColumn(glyph, iconAfterLabel ? 1 : 0);
        Grid.SetColumn(labelText, iconAfterLabel ? 0 : 1);
        return content;
    }

    public static Button TextButton(string text, Action onClick, bool accent = false)
    {
        var button = new Button { Content = text, VerticalAlignment = VerticalAlignment.Center };
        if (accent)
            button.Classes.Add("accent");
        button.Click += (_, _) => onClick();
        return button;
    }

    /// <summary>Small text in the theme's secondary text colour.</summary>
    public static TextBlock Secondary(string? text = null)
    {
        var block = new TextBlock { Text = text, FontSize = 12, TextWrapping = TextWrapping.Wrap };
        return WithResource(block, TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
    }

    /// <summary>What belongs together, below a line that divides it from what is above and, if it has one, a title.</summary>
    public static Border Section(Control content, string? title = null, bool first = false, Control? titleEnd = null)
    {
        if (title != null)
        {
            TextBlock text = Secondary(title);
            text.Height = 32;
            text.Padding = new Thickness(0, 6, 0, 0);
            var heading = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { text } };
            if (titleEnd != null)
            {
                titleEnd.Margin = new Thickness(0, 0, 4, 0);
                Grid.SetColumn(titleEnd, 1);
                heading.Children.Add(titleEnd);
            }

            content = new StackPanel { Children = { heading, content } };
        }

        var section = new Border
        {
            Padding = title != null ? new Thickness(Gap, 6, Gap, Gap) : new Thickness(Gap),
            BorderThickness = new Thickness(0, first ? 0 : 1, 0, 0),
            Child = content,
        };
        return WithResource(section, Border.BorderBrushProperty, "DividerStrokeColorDefaultBrush");
    }

    /// <summary>A field that opens a list of choices.</summary>
    public static Border ChoiceField(string name, ComboBox box)
    {
        box.Tag = name;
        AutomationProperties.SetName(box, name);
        return Field(WithResource(box, StyledElement.ThemeProperty, "PropertyFieldComboBox"));
    }

    /// <summary>A field that is on or off, which a click anywhere on it changes.</summary>
    public static Border SwitchField(string name, ToggleButton button)
    {
        button.Content = name;
        AutomationProperties.SetName(button, name);
        return Field(WithResource(button, StyledElement.ThemeProperty, "PropertyFieldToggleButton"));
    }

    /// <summary>A field for a number, which a drag anywhere on it changes too.</summary>
    public static NumberSliderEditor<int> NumberField(string name, int minimum, int maximum, int step = 1)
    {
        var editor = new NumberSliderEditor<int>
        {
            Header = name,
            EditorStyle = PropertyEditorStyle.Field,
            Minimum = minimum,
            Maximum = maximum,
            SmallChange = step,
            LargeChange = step * 10,
        };
        AutomationProperties.SetName(editor, name);
        return WithResource(editor, StyledElement.ThemeProperty, "NumberSliderFieldEditorTheme");
    }

    /// <summary>A heading that opens and closes what is below it, on the bare panel.</summary>
    public static StackPanel OpeningRow(string title, Control content)
    {
        var heading = new ToggleButton { Content = title };
        WithResource(heading, StyledElement.ThemeProperty, "PropertyFieldExpanderToggleButton");
        content[!Visual.IsVisibleProperty] = heading[!ToggleButton.IsCheckedProperty];
        return new StackPanel { Spacing = Gap, Children = { heading, content } };
    }

    /// <summary>The box of a field: a faint fill without a border.</summary>
    public static Border Field(Control content) =>
        WithResource(new Border { Child = content }, StyledElement.ThemeProperty, "PropertyFieldBorder");

    public static TextBlock FieldName(string name) =>
        WithResource(new TextBlock { Text = name }, StyledElement.ThemeProperty, "PropertyFieldName");

    /// <summary>Binds a property to a theme resource, so the control follows Beutl's theme and its light/dark switch.</summary>
    public static T WithResource<T>(T control, AvaloniaProperty property, string key)
        where T : Control
    {
        control.Bind(property, control.GetResourceObservable(key));
        return control;
    }
}
