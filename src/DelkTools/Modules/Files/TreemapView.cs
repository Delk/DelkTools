using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DelkTools.Modules.Files;

internal sealed class TreemapView : DockPanel
{
    private readonly TextBlock _path = FileUi.Text("扫描后显示占用空间。", "MutedBrush");
    private readonly Button _up;
    private readonly Canvas _canvas = new() { ClipToBounds = true };
    private readonly Stack<IndexedFolder> _ancestors = new();
    private IndexedFolder? _current;

    private sealed record Block(string Name, long Bytes, IndexedFolder? Folder);

    public TreemapView()
    {
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var title = FileUi.Heading("空间矩形树图");
        title.Margin = new Thickness(0, 0, 12, 0);
        header.Children.Add(title);
        _up = FileUi.Button("上一级", (_, _) =>
        {
            if (_ancestors.TryPop(out var parent))
                Navigate(parent);
        });
        _up.IsEnabled = false;
        header.Children.Add(_up);
        header.Children.Add(_path);
        FileUi.AddTop(this, header);
        _canvas.SetResourceReference(Panel.BackgroundProperty, "BackgroundBrush");
        _canvas.SizeChanged += (_, _) => Draw();
        Children.Add(_canvas);
    }

    public void Show(IndexedFolder? root)
    {
        _ancestors.Clear();
        Navigate(root);
    }

    private void Navigate(IndexedFolder? folder)
    {
        _current = folder;
        _up.IsEnabled = _ancestors.Count > 0;
        _path.Text = folder is null ? "扫描后显示占用空间。"
            : $"{FileSafety.FormatBytes(folder.Bytes)}　{folder.Path}";
        _path.ToolTip = folder?.Path;
        Draw();
    }

    private void Draw()
    {
        _canvas.Children.Clear();
        if (_current is not { Bytes: > 0 } folder || _canvas.ActualWidth <= 0 || _canvas.ActualHeight <= 0)
        {
            if (_current is not null)
                _canvas.Children.Add(FileUi.Text("没有可绘制的文件占用。", "MutedBrush"));
            return;
        }

        var children = folder.Children.Where(child => child.Bytes > 0)
            .OrderByDescending(child => child.Bytes).ToArray();
        var blocks = children.Take(23).Select(child => new Block(Path.GetFileName(child.Path), child.Bytes, child)).ToList();
        if (folder.DirectBytes > 0)
            blocks.Add(new Block("直属文件", folder.DirectBytes, null));
        if (children.Length > 23)
            blocks.Add(new Block($"其余 {children.Length - 23:N0} 个文件夹", children.Skip(23).Sum(child => child.Bytes), null));
        var ordered = blocks.OrderByDescending(block => block.Bytes).ToArray();
        Render(ordered, 0, ordered.Length, folder.Bytes, new Rect(0, 0, _canvas.ActualWidth, _canvas.ActualHeight));
    }

    private void Render(Block[] blocks, int start, int end, long bytes, Rect area)
    {
        if (area.Width < 2 || area.Height < 2 || start == end)
            return;
        if (end - start == 1)
        {
            DrawBlock(blocks[start], start, area);
            return;
        }

        long firstBytes = 0;
        var split = start;
        while (split < end - 1 && (split == start || firstBytes < bytes / 2))
            firstBytes += blocks[split++].Bytes;
        var fraction = (double)firstBytes / bytes;
        if (area.Width >= area.Height)
        {
            var width = area.Width * fraction;
            Render(blocks, start, split, firstBytes, new Rect(area.X, area.Y, width, area.Height));
            Render(blocks, split, end, bytes - firstBytes, new Rect(area.X + width, area.Y, area.Width - width, area.Height));
        }
        else
        {
            var height = area.Height * fraction;
            Render(blocks, start, split, firstBytes, new Rect(area.X, area.Y, area.Width, height));
            Render(blocks, split, end, bytes - firstBytes, new Rect(area.X, area.Y + height, area.Width, area.Height - height));
        }
    }

    private void DrawBlock(Block block, int index, Rect rect)
    {
        var brush = index % 3 == 0 ? "AccentBrush" : "CyanBrush";
        var content = new Grid { ClipToBounds = true };
        var fill = new Border { Opacity = 0.15 + 0.035 * (index % 5) };
        fill.SetResourceReference(Border.BackgroundProperty, brush);
        content.Children.Add(fill);
        if (rect.Width >= 58 && rect.Height >= 17)
        {
            var label = FileUi.Text(rect.Width > 118 ? $"{block.Name}  {FileSafety.FormatBytes(block.Bytes)}" : block.Name, brush);
            label.Margin = new Thickness(5, 0, 4, 0);
            content.Children.Add(label);
        }
        var cell = new Border
        {
            Width = Math.Max(1, rect.Width - 1),
            Height = Math.Max(1, rect.Height - 1),
            BorderThickness = new Thickness(1),
            ToolTip = $"{(block.Folder?.Path ?? block.Name)}\n{FileSafety.FormatBytes(block.Bytes)}",
            Child = content
        };
        cell.SetResourceReference(Border.BorderBrushProperty, brush);
        if (block.Folder is { } child && rect.Width > 14 && rect.Height > 12)
        {
            cell.Cursor = System.Windows.Input.Cursors.Hand;
            cell.Focusable = true;
            System.Windows.Automation.AutomationProperties.SetName(cell, $"{block.Name}，展开");
            cell.MouseLeftButtonUp += (_, _) => DrillDown(child);
            cell.KeyDown += (_, e) =>
            {
                if (e.Key == System.Windows.Input.Key.Enter)
                    DrillDown(child);
            };
        }
        Canvas.SetLeft(cell, rect.X);
        Canvas.SetTop(cell, rect.Y);
        _canvas.Children.Add(cell);
    }

    private void DrillDown(IndexedFolder folder)
    {
        if (_current is not { } current)
            return;
        _ancestors.Push(current);
        Navigate(folder);
    }
}
