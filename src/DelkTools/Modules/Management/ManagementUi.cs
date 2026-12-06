using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using Microsoft.Win32;

namespace DelkTools.Modules.Management;

internal static class ManagementUi
{
    internal static Button Action(string label, RoutedEventHandler handler)
    {
        var button = new Button { Content = label, Margin = new Thickness(0, 0, 5, 5) };
        button.Click += handler;
        return button;
    }

    internal static TextBox Input(string label, double width = double.NaN)
    {
        var field = new TextBox { Width = width, ToolTip = label, Margin = new Thickness(0, 0, 5, 5) };
        System.Windows.Automation.AutomationProperties.SetName(field, label);
        return field;
    }

    internal static TextBox Readout(bool wrap = false)
    {
        var box = new TextBox
        {
            IsReadOnly = true,
            TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
            HorizontalScrollBarVisibility = wrap ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            AcceptsReturn = true,
            VerticalContentAlignment = VerticalAlignment.Top
        };
        box.SetResourceReference(Control.FontFamilyProperty, "MonoFont");
        return box;
    }

    internal static Grid Search(TextBox box, string label)
    {
        var placeholder = Status(label);
        placeholder.IsHitTestVisible = false;
        placeholder.VerticalAlignment = VerticalAlignment.Center;
        placeholder.Margin = new Thickness(8, 0, 6, 5);
        placeholder.TextWrapping = TextWrapping.NoWrap;
        placeholder.TextTrimming = TextTrimming.CharacterEllipsis;
        box.TextChanged += (_, _) => placeholder.Visibility = box.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        var grid = new Grid();
        grid.Children.Add(box);
        grid.Children.Add(placeholder);
        return grid;
    }

    internal static StackPanel Stack(params UIElement[] children)
    {
        var panel = new StackPanel();
        foreach (var child in children) panel.Children.Add(child);
        return panel;
    }

    internal static WrapPanel Toolbar(params UIElement[] children)
    {
        var bar = new WrapPanel();
        foreach (var child in children) bar.Children.Add(child);
        return bar;
    }

    internal static DockPanel DockTop(UIElement content, params UIElement[] headers)
    {
        var panel = new DockPanel();
        foreach (var header in headers)
        {
            DockPanel.SetDock(header, Dock.Top);
            panel.Children.Add(header);
        }
        panel.Children.Add(content);
        return panel;
    }

    internal static Grid Split(UIElement left, UIElement right, double leftWeight = 50)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(leftWeight, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(100 - leftWeight, GridUnitType.Star) });
        Grid.SetColumn(right, 2);
        grid.Children.Add(left);
        grid.Children.Add(right);
        return grid;
    }

    internal static Border Panel(string title, UIElement content)
    {
        var heading = new TextBlock { Text = title };
        heading.SetResourceReference(FrameworkElement.StyleProperty, "SectionTitle");
        var surface = new Border { Child = DockTop(content, heading) };
        surface.SetResourceReference(FrameworkElement.StyleProperty, "Panel");
        return surface;
    }

    internal static TextBlock Status(string text = "")
    {
        var status = new TextBlock
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 6)
        };
        status.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        return status;
    }

    internal static DataGrid Table(params (string Header, string Path, double Weight)[] columns)
    {
        var grid = new DataGrid
        {
            AutoGenerateColumns = false, IsReadOnly = true,
            CanUserAddRows = false, SelectionMode = DataGridSelectionMode.Single
        };
        foreach (var column in columns)
            grid.Columns.Add(new DataGridTextColumn
            {
                Header = column.Header, Binding = new Binding(column.Path),
                Width = new DataGridLength(column.Weight, DataGridLengthUnitType.Star),
                MinWidth = 55
            });
        return grid;
    }

    internal static string? SelectFolder(DependencyObject owner, string title)
    {
        var dialog = new OpenFolderDialog { Title = title };
        return dialog.ShowDialog(Window.GetWindow(owner)) == true ? dialog.FolderName : null;
    }

    internal static bool Confirm(DependencyObject owner, string message, string title) =>
        MessageBox.Show(Window.GetWindow(owner), message, title, MessageBoxButton.YesNo,
            MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    internal static async Task GuardAsync(TextBlock status, Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException) { status.Text = "操作已取消。"; }
        catch (Exception error) { status.Text = "操作失败 · " + ManagementFiles.Redact(error.Message); }
    }

    internal static void Open(string executable, string directory, params string[] arguments)
    {
        var info = new ProcessStartInfo
        {
            FileName = executable, WorkingDirectory = directory, UseShellExecute = true
        };
        foreach (string argument in arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info);
    }
}

internal sealed class ManagementForm : Window
{
    private readonly StackPanel fields = new();

    internal ManagementForm(DependencyObject owner, string title)
    {
        Owner = GetWindow(owner);
        Title = title;
        Width = 590;
        Height = 670;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "BackgroundBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");
        SetResourceReference(FontFamilyProperty, "UiFont");
        var save = ManagementUi.Action("保存", (_, _) => DialogResult = true);
        save.IsDefault = true;
        var cancel = ManagementUi.Action("取消", (_, _) => DialogResult = false);
        cancel.IsCancel = true;
        var actions = ManagementUi.Toolbar(save, cancel);
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        DockPanel.SetDock(actions, Dock.Bottom);
        var root = new DockPanel { Margin = new Thickness(14) };
        root.Children.Add(actions);
        root.Children.Add(new ScrollViewer { Content = fields, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = root;
    }

    internal TextBox Field(string label, string value, int lines = 1, bool folder = false)
    {
        fields.Children.Add(ManagementUi.Status(label));
        var input = ManagementUi.Input(label);
        input.Text = value;
        input.AcceptsReturn = lines > 1;
        input.MinLines = lines;
        input.MaxLines = lines + 2;
        input.VerticalScrollBarVisibility = lines > 1 ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        if (folder)
        {
            var browse = ManagementUi.Action("浏览…", (_, _) =>
            {
                string? folderPath = ManagementUi.SelectFolder(this, "选择文件夹");
                if (folderPath is not null) input.Text = folderPath;
            });
            DockPanel.SetDock(browse, Dock.Right);
            var row = new DockPanel();
            row.Children.Add(browse);
            row.Children.Add(input);
            fields.Children.Add(row);
        }
        else fields.Children.Add(input);
        return input;
    }

    internal CheckBox Flag(string label, bool value)
    {
        var check = new CheckBox { Content = label, IsChecked = value, Margin = new Thickness(0, 4, 0, 6) };
        fields.Children.Add(check);
        return check;
    }
}
