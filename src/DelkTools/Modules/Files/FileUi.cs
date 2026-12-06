using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using Microsoft.Win32;

namespace DelkTools.Modules.Files;

internal static class FileUi
{
    public static TextBlock Text(string text, string? brush = null)
    {
        var result = new TextBlock
        {
            Text = text,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (brush is not null)
            result.SetResourceReference(TextBlock.ForegroundProperty, brush);
        return result;
    }

    public static TextBlock Heading(string title)
    {
        var result = Text(title, "AccentBrush");
        result.Margin = new Thickness(0, 0, 0, 8);
        result.SetResourceReference(FrameworkElement.StyleProperty, "SectionTitle");
        return result;
    }

    public static Button Button(string title, RoutedEventHandler clicked)
    {
        var button = new Button { Content = title, Margin = new Thickness(0, 0, 6, 0) };
        button.Click += clicked;
        return button;
    }

    public static Border Panel(UIElement child, Thickness? margin = null)
    {
        var border = new Border { Child = child, Padding = new Thickness(10, 8, 10, 8) };
        if (margin is not null)
            border.Margin = margin.Value;
        border.SetResourceReference(FrameworkElement.StyleProperty, "Panel");
        return border;
    }

    public static DockPanel Section(string title, UIElement body)
    {
        var panel = new DockPanel();
        AddTop(panel, Heading(title));
        panel.Children.Add(body);
        return panel;
    }

    public static void AddTop(DockPanel panel, UIElement child)
    {
        DockPanel.SetDock(child, Dock.Top);
        panel.Children.Add(child);
    }

    public static void AddBottom(DockPanel panel, UIElement child)
    {
        DockPanel.SetDock(child, Dock.Bottom);
        panel.Children.Add(child);
    }

    public static TextBox Input(string initial, string help, double? width = null)
    {
        var box = new TextBox { Text = initial, ToolTip = help, Margin = new Thickness(0, 0, 6, 0) };
        AutomationProperties.SetName(box, help);
        if (width is not null)
            box.Width = width.Value;
        return box;
    }

    public static DataGrid Table(params (string Header, string Property, double Width, string? NumericSort)[] columns)
    {
        var result = new DataGrid
        {
            AutoGenerateColumns = false,
            IsReadOnly = true,
            CanUserAddRows = false,
            CanUserDeleteRows = false,
            EnableRowVirtualization = true,
            EnableColumnVirtualization = true,
            SelectionMode = DataGridSelectionMode.Extended,
            SelectionUnit = DataGridSelectionUnit.FullRow,
            HeadersVisibility = DataGridHeadersVisibility.Column,
            ClipboardCopyMode = DataGridClipboardCopyMode.IncludeHeader
        };
        VirtualizingPanel.SetIsVirtualizing(result, true);
        VirtualizingPanel.SetVirtualizationMode(result, VirtualizationMode.Recycling);
        ScrollViewer.SetCanContentScroll(result, true);
        foreach (var (header, property, width, numericSort) in columns)
        {
            var column = new DataGridTextColumn
            {
                Header = header,
                Binding = new Binding(property),
                Width = width <= 0 ? new DataGridLength(-width, DataGridLengthUnitType.Star) : new DataGridLength(width),
                MinWidth = width <= 0 ? 90 : Math.Min(60, width),
                SortMemberPath = numericSort ?? property
            };
            var style = new Style(typeof(TextBlock));
            style.Setters.Add(new Setter(TextBlock.MarginProperty, new Thickness(6, 0, 6, 0)));
            style.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
            style.Setters.Add(new Setter(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center));
            style.Setters.Add(new Setter(FrameworkElement.ToolTipProperty, new Binding(property)));
            if (numericSort is not null)
            {
                style.Setters.Add(new Setter(TextBlock.FontFamilyProperty, new DynamicResourceExtension("MonoFont")));
                style.Setters.Add(new Setter(TextBlock.TextAlignmentProperty, TextAlignment.Right));
            }
            column.ElementStyle = style;
            result.Columns.Add(column);
        }
        return result;
    }

    public static DataGrid IssueTable() => Table(("路径", nameof(ScanIssue.Path), -2, null),
        ("结果", nameof(ScanIssue.Reason), -1, null));

    public static TabItem AddTab(TabControl tabs, string title, UIElement body)
    {
        var tab = new TabItem { Header = title, Content = body };
        tabs.Items.Add(tab);
        return tab;
    }

    public static string? PickFolder(string current)
    {
        var picker = new OpenFolderDialog { Title = "选择文件夹" };
        if (Directory.Exists(current))
            picker.InitialDirectory = current;
        return picker.ShowDialog() == true ? picker.FolderName : null;
    }

    public static void Explore(string path, Action<string> status)
    {
        try
        {
            var args = Directory.Exists(path) ? $"\u0022{path}\u0022" : $"/select,\u0022{path}\u0022";
            Process.Start(new ProcessStartInfo("explorer.exe", args) { UseShellExecute = true });
        }
        catch (Exception ex) when (FileSafety.IsFileError(ex) || ex is System.ComponentModel.Win32Exception)
        {
            status("无法打开资源管理器。");
        }
    }

    public static string ErrorText(Exception error) => error switch
    {
        UnauthorizedAccessException => "没有权限访问此路径。",
        FileNotFoundException or DirectoryNotFoundException => "文件或文件夹不存在。",
        System.ComponentModel.Win32Exception => $"Windows 操作失败（0x{error.HResult:X8}）。",
        ArgumentException { ParamName: not null } => "输入的文件路径或参数无效。",
        _ when FileSafety.IsFileError(error) && error.HResult is unchecked((int)0x80131620) or unchecked((int)0x80070057)
            => error.Message,
        _ => $"操作失败（0x{error.HResult:X8}）。"
    };

    public static Window Dialog(DependencyObject owner, string title, double width, double height)
    {
        var dialog = new Window
        {
            Title = title,
            Width = width,
            Height = height,
            MinWidth = 520,
            MinHeight = 340,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            ResizeMode = ResizeMode.CanResize
        };
        if (Window.GetWindow(owner) is { IsVisible: true } parent)
        {
            dialog.Owner = parent;
            dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        dialog.SetResourceReference(Control.BackgroundProperty, "BackgroundBrush");
        dialog.SetResourceReference(Control.ForegroundProperty, "TextBrush");
        return dialog;
    }
}

