using System.Windows;
using System.Windows.Media.Imaging;

namespace DelkTools.Modules.SystemTools;

internal static class ClipboardPayload
{
    internal const string PrivateFormat = "ExcludeClipboardContentFromMonitorProcessing";
    private const int ImageLimit = 4 * 1024 * 1024;

    internal static async Task<ClipboardEntry?> Read(IDataObject data, string application, Func<bool> isCurrent)
    {
        if (data.GetDataPresent(PrivateFormat, false))
            return null;
        var entry = new ClipboardEntry { CapturedAt = DateTimeOffset.UtcNow, Source = application };
        if (data.GetDataPresent(DataFormats.FileDrop, false) && data.GetData(DataFormats.FileDrop, false) is string[] paths)
        {
            if (paths.Length == 0 || paths.Length > 1000 || paths.Sum(path => (long)path.Length) > 262144 || !isCurrent())
                return null;
            entry.Kind = ClipboardKind.Files;
            entry.Paths = paths;
            return entry;
        }
        var text = data.GetDataPresent(DataFormats.UnicodeText) ? data.GetData(DataFormats.UnicodeText) as string : null;
        if (!string.IsNullOrWhiteSpace(text))
        {
            if (text.Length > 262144 || ClipboardPrivacy.IsSensitive(text) || !isCurrent())
                return null;
            entry.Kind = ClipboardKind.Text;
            entry.Text = text;
            return entry;
        }
        if (!data.GetDataPresent(DataFormats.Bitmap) || data.GetData(DataFormats.Bitmap) is not BitmapSource image ||
            (long)image.PixelWidth * image.PixelHeight > 8_000_000 || !isCurrent())
            return null;
        if (!image.IsFrozen)
        {
            if (!image.CanFreeze)
                return null;
            image.Freeze();
        }
        entry.Kind = ClipboardKind.Image;
        entry.Description = $"{image.PixelWidth} × {image.PixelHeight} 像素";
        entry.Png = await Task.Run(() => EncodeImage(image));
        return entry.Png is null ? null : entry;
    }

    private static byte[]? EncodeImage(BitmapSource sourceImage)
    {
        using var stream = new MemoryStream();
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(sourceImage));
        encoder.Save(stream);
        return stream.Length <= ImageLimit ? stream.ToArray() : null;
    }
}
