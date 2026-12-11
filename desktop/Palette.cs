using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace LyricsStudio;

internal sealed partial class StudioWindow
{
    private readonly SolidColorBrush canvasFill = new();
    private readonly SolidColorBrush cardFill = new();
    private readonly SolidColorBrush chromeFill = new();
    private readonly SolidColorBrush cardStroke = new();
    private readonly SolidColorBrush mutedText = new();
    private readonly SolidColorBrush accentInk = new();
    private readonly SolidColorBrush accentFill = new();
    private readonly SolidColorBrush accentHover = new();
    private readonly SolidColorBrush accentPressed = new();
    private readonly SolidColorBrush accentText = new();
    private readonly SolidColorBrush selectionFill = new();
    private readonly SolidColorBrush selectionHover = new();
    private readonly FontIcon themeIcon = new() { FontFamily = new FontFamily("Segoe UI Symbol"), FontSize = 15 };
    private readonly List<(TextBlock Badge, Border Circle, TextBlock Label)> workflowSteps = [];

    private ListViewItem NavigationItem(int index)
    {
        var row = new Grid { ColumnSpacing = 8, MinHeight = 34 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(23) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var rail = new Border { Width = 2, HorizontalAlignment = HorizontalAlignment.Center, Background = cardStroke };
        if (index == 0) { rail.Height = 21; rail.VerticalAlignment = VerticalAlignment.Bottom; }
        if (index == Names.Length - 1) { rail.Height = 21; rail.VerticalAlignment = VerticalAlignment.Top; }
        row.Children.Add(rail);
        var badge = Caption((index + 1).ToString(), 11);
        badge.HorizontalAlignment = HorizontalAlignment.Center;
        badge.VerticalAlignment = VerticalAlignment.Center;
        var circle = new Border { Width = 22, Height = 22, CornerRadius = new CornerRadius(11),
            BorderBrush = cardStroke, BorderThickness = new Thickness(1), Background = chromeFill, Child = badge,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(circle);
        var label = Caption(Names[index], 14);
        label.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(label, 1);
        row.Children.Add(label);
        workflowSteps.Add((badge, circle, label));

        var item = new ListViewItem { Content = row, MinHeight = 42, Padding = new Thickness(18, 0, 6, 0),
            HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
        AutomationProperties.SetName(item, Names[index]);
        StyleSelection(item);
        return item;
    }

    private void UpdateWorkflowNavigation()
    {
        for (int i = 0; i < workflowSteps.Count; i++)
        {
            var (badge, circle, label) = workflowSteps[i];
            bool active = i == navigation.SelectedIndex;
            var requirement = WorkflowRequirement(i);
            badge.Foreground = active ? accentText : mutedText;
            circle.Background = active ? accentFill : chromeFill;
            circle.BorderBrush = active ? accentInk : cardStroke;
            if (active || requirement is not null) label.Foreground = active ? accentInk : mutedText;
            else label.ClearValue(TextBlock.ForegroundProperty);
            var item = (ListViewItem)navigation.Items[i];
            ToolTipService.SetToolTip(item, requirement?.Message ?? Names[i]);
            AutomationProperties.SetName(item, Names[i]);
        }
    }

    private void StyleSelection(ListViewItem item)
    {
        item.Resources["ListViewItemSelectionIndicatorBrush"] = accentInk;
        item.Resources["ListViewItemSelectionIndicatorPointerOverBrush"] = accentInk;
        item.Resources["ListViewItemSelectionIndicatorPressedBrush"] = accentInk;
        item.Resources["ListViewItemBackgroundSelected"] = selectionFill;
        item.Resources["ListViewItemBackgroundSelectedPointerOver"] = selectionHover;
        item.Resources["ListViewItemBackgroundSelectedPressed"] = selectionFill;
    }

    private void StyleAccent(Button button)
    {
        button.Resources["AccentButtonBackground"] = accentFill;
        button.Resources["AccentButtonBackgroundPointerOver"] = accentHover;
        button.Resources["AccentButtonBackgroundPressed"] = accentPressed;
        button.Resources["AccentButtonForeground"] = accentText;
        button.Resources["AccentButtonForegroundPointerOver"] = accentText;
        button.Resources["AccentButtonForegroundPressed"] = accentText;
        button.Style = (Style)Application.Current.Resources["StudioPrimaryButton"];
    }

    private void UpdatePalette()
    {
        bool dark = shell.ActualTheme == ElementTheme.Dark;
        canvasFill.Color = PaletteColor(dark ? 0x17191F : 0xF3F5F8);
        chromeFill.Color = PaletteColor(dark ? 0x1D2028 : 0xF9FAFC);
        cardFill.Color = PaletteColor(dark ? 0x20232C : 0xFFFFFF);
        cardStroke.Color = PaletteColor(dark ? 0x303541 : 0xDCE1EA);
        mutedText.Color = PaletteColor(dark ? 0xABB4C6 : 0x515C70);
        accentInk.Color = PaletteColor(dark ? 0xA8AFFF : 0x4C53B5);
        accentFill.Color = PaletteColor(dark ? 0xA2AAFA : 0x4E56B4);
        accentHover.Color = PaletteColor(dark ? 0xB2B9FF : 0x444BA4);
        accentPressed.Color = PaletteColor(dark ? 0x929BEF : 0x393F8C);
        accentText.Color = PaletteColor(dark ? 0x151932 : 0xFFFFFF);
        selectionFill.Color = PaletteColor(dark ? 0x303750 : 0xE7EAFC);
        selectionHover.Color = PaletteColor(dark ? 0x39415D : 0xDDE2FA);
        var track = PaletteColor(dark ? 0x151821 : 0xEDF0F6);
        var peaks = PaletteColor(dark ? 0x929FF0 : 0x5865B8);
        var playhead = PaletteColor(dark ? 0xFFB382 : 0xAA4124);
        var titleText = PaletteColor(dark ? 0xECEEF5 : 0x1F2633);

        if (new AccessibilitySettings().HighContrast)
        {
            var colors = new UISettings();
            canvasFill.Color = chromeFill.Color = cardFill.Color = track = colors.GetColorValue(UIColorType.Background);
            mutedText.Color = accentInk.Color = cardStroke.Color = peaks = playhead = titleText =
                colors.GetColorValue(UIColorType.Foreground);
            accentFill.Color = accentHover.Color = accentPressed.Color = selectionFill.Color = selectionHover.Color = track;
            accentText.Color = titleText;
        }

        shell.Background = canvasFill;
        wave.SetPalette(track, peaks, mutedText.Color, playhead, PaletteColor(dark ? 0x68CABC : 0x187D71),
            PaletteColor(dark ? 0xFF768B : 0xC6264E), PaletteColor(dark ? 0xE6D46D : 0x856300));
        themeIcon.Glyph = dark ? "☀" : "☽";
        if (!AppWindowTitleBar.IsCustomizationSupported()) return;
        AppWindow.TitleBar.BackgroundColor = chromeFill.Color;
        AppWindow.TitleBar.InactiveBackgroundColor = chromeFill.Color;
        AppWindow.TitleBar.ButtonBackgroundColor = chromeFill.Color;
        AppWindow.TitleBar.ButtonInactiveBackgroundColor = chromeFill.Color;
        AppWindow.TitleBar.ForegroundColor = titleText;
        AppWindow.TitleBar.ButtonForegroundColor = titleText;
        AppWindow.TitleBar.ButtonHoverBackgroundColor = cardStroke.Color;
        AppWindow.TitleBar.ButtonHoverForegroundColor = titleText;
    }

    private static Color PaletteColor(int rgb) => Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
}
