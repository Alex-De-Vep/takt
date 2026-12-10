using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Takt.Windows.Localization;

namespace Takt.Windows.Controls;

internal sealed class SettingsDialog : ContentDialog
{
    internal Grid Body { get; } = new();
    private readonly Grid frame = new() { Padding = new Thickness(20), RowSpacing = 16 };
    private readonly TextBlock heading = new() { FontSize = 24, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button close = new() { Content = new SymbolIcon(Symbol.Cancel), Width = 36, Height = 36, Padding = new Thickness(0) };
    private readonly string titleKey;

    internal SettingsDialog(XamlRoot root, string titleKey = "Settings", Action? goBack = null)
    {
        this.titleKey = titleKey;
        XamlRoot = root;
        Resources["ContentDialogPadding"] = new Thickness(0);
        Resources["ContentDialogMinWidth"] = 0d;
        Resources["ContentDialogMaxWidth"] = 840d;
        Resources["ContentDialogMinHeight"] = 0d;
        Resources["ContentDialogMaxHeight"] = 720d;
        frame.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        frame.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var header = new Grid { ColumnSpacing = 8 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        if (goBack is not null)
        {
            var back = new Button { Content = new SymbolIcon(Symbol.Back), Width = 36, Height = 36, Padding = new Thickness(0) };
            string label = LabelExtension.Get("Back");
            AutomationProperties.SetAutomationId(back, "SettingsBack");
            AutomationProperties.SetName(back, label);
            ToolTipService.SetToolTip(back, label);
            back.Click += (_, _) => { goBack(); Hide(); };
            header.Children.Add(back);
        }
        Grid.SetColumn(heading, 1);
        Grid.SetColumn(close, 2);
        header.Children.Add(heading);
        header.Children.Add(close);
        Grid.SetRow(Body, 1);
        frame.Children.Add(header);
        frame.Children.Add(Body);
        Content = frame;
        close.Click += (_, _) => Hide();
        AutomationProperties.SetAutomationId(close, "SettingsClose");
        AutomationProperties.SetAutomationId(frame, "SettingsFrame");
        ReloadLabels();
        Resize();
        Opened += (_, _) => { Resize(); root.Changed += RootChanged; };
        Closed += (_, _) => root.Changed -= RootChanged;
    }

    internal void ReloadLabels()
    {
        Language = AppLanguage.Culture.Name;
        heading.Text = LabelExtension.Get(titleKey);
        AutomationProperties.SetName(this, heading.Text);
        var label = LabelExtension.Get("Close");
        ToolTipService.SetToolTip(close, label);
        AutomationProperties.SetName(close, label);
    }

    private void RootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => Resize();
    private void Resize()
    {
        double width = Math.Clamp(XamlRoot.Size.Width - 48, 2, 800);
        double height = Math.Clamp(XamlRoot.Size.Height - 64, 2, 560);
        bool hasCommands = !string.IsNullOrEmpty(PrimaryButtonText) || !string.IsNullOrEmpty(SecondaryButtonText);
        double frameHeight = Math.Max(1, height - (hasCommands ? 48 : 2));
        if (frame.Width == width - 2 && frame.Height == frameHeight) return;
        Resources["ContentDialogMinWidth"] = Resources["ContentDialogMaxWidth"] = width;
        Resources["ContentDialogMinHeight"] = Resources["ContentDialogMaxHeight"] = height;
        frame.Width = width - 2;
        frame.Height = frameHeight;
    }
}
