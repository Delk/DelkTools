global using System.IO;
using System.Collections.Specialized;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DelkTools.Modules.SystemTools;

if (args.Contains("--clipboard-window-station"))
{
    ClipboardWindowTest.Run();
    return;
}

var now = DateTimeOffset.UtcNow;
void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
    Console.WriteLine("PASS " + message);
}

Check(ClipboardPrivacy.IsSensitive("我的密码：Abc123454321"), "reject labeled credentials");
Check(ClipboardPrivacy.IsSensitive("ghp_abcdefghijklmnopqrstuvwxyz012345678901"), "reject known token prefix");
Check(ClipboardPrivacy.IsSensitive("4111 1111 1111 1111"), "reject checksum-valid payment card");
Check(!ClipboardPrivacy.IsSensitive("公开记事：2026-12-06 项目讨论"), "retain ordinary text");
Check(ClipboardPrivacy.ShouldExclude("EXAMPLE.EXE", ["example"]), "case-insensitive application exclusion");
var ordinaryText = new DataObject();
ordinaryText.SetText("剪贴板类型验证");
Check(ClipboardPayload.Read(ordinaryText, "test", () => true).GetAwaiter().GetResult() is
    { Kind: ClipboardKind.Text, Text: "剪贴板类型验证" }, "WPF captures local Unicode data object");
Check(ClipboardPayload.Read(ordinaryText, "test", () => false).GetAwaiter().GetResult() is null,
    "WPF discards invalidated clipboard reads");
ordinaryText.SetData(ClipboardPayload.PrivateFormat, new MemoryStream(new byte[4]), false);
Check(ClipboardPayload.Read(ordinaryText, "test", () => true).GetAwaiter().GetResult() is null,
    "WPF honors application privacy marker without writing to system clipboard");
var files = new DataObject();
files.SetFileDropList(new StringCollection { Path.Combine(Path.GetTempPath(), "测试.txt") });
Check(ClipboardPayload.Read(files, "test", () => true).GetAwaiter().GetResult() is { Kind: ClipboardKind.Files, Paths.Length: 1 },
    "WPF captures local file-drop data object");
var image = new DataObject();
image.SetImage(BitmapSource.Create(2, 2, 96, 96, PixelFormats.Bgra32, null, new byte[16], 8));
var png = ClipboardPayload.Read(image, "test", () => true).GetAwaiter().GetResult()?.Png;
Check(png is not null && png.AsSpan(0, 4).SequenceEqual(new byte[] { 137, 80, 78, 71 }),
    "WPF captures and encodes local bitmap data object as PNG");
var old = ClipboardEntry.Create(ClipboardKind.Text, "expired", now.AddDays(-8));
old.IsPinned = true;
var recent = ClipboardEntry.Create(ClipboardKind.Text, "日程安排", now);
var history = new ClipboardArchive { RetentionDays = 7, Entries = [old, recent] };
Check(history.Trim(now) && history.Entries.SequenceEqual([recent]), "honor retention for every item");

var filename = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "clipboard.bin");
try
{
    ClipboardDisk.Store(filename, history);
    Check(!System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(filename)).Contains(recent.Text!), "DPAPI archive ciphertext does not contain known text");
    Check(ClipboardDisk.Load(filename).Entries.Single().Text == recent.Text, "DPAPI archive restores committed history");
    File.WriteAllText(filename, "corrupted");
    try
    {
        ClipboardDisk.Load(filename);
        Check(false, "damaged archive reports failure");
    }
    catch (System.ComponentModel.Win32Exception)
    {
        Check(true, "damaged archive reports failure");
    }
}
finally
{
    Directory.Delete(Path.GetDirectoryName(filename)!, recursive: true);
}

using var sampler = new SystemSampler();
var first = sampler.Sample(true);
Thread.Sleep(550);
var second = sampler.Sample(true);
Check(second.MemoryTotal > 0 && second.MemoryAvailable <= second.MemoryTotal, "Windows memory totals are coherent");
Check(second.CpuPercent is >= 0 and <= 100 && second.Cores.Count > 0, "real sampled CPU totals and logical processors exist");
Check(second.LogicalProcessors > 0 && second.PhysicalCores > 0, "real processor topology exists");
Check(second.Uptime > TimeSpan.Zero && second.Processes.Count > 0, "uptime and live process rows exist");
Check(first.CpuModel.Length > 0, "CPU model exists");
if (args.Contains("--expect-gpu"))
    Check(second.GpuModels.Count > 0, "DXGI returns hardware adapter models");
Console.WriteLine($"CAPABILITIES CPU={second.CpuPercent:F1}% {second.Cores.Count} logical, frequency={second.FrequencyMhz:F0} MHz, GPU={second.GpuPercent:F1}%, disk={second.DiskRead:F0}/{second.DiskWrite:F0} B/s, network={second.NetworkReceive:F0}/{second.NetworkSend:F0} B/s");
Console.WriteLine($"SENSORS {second.Temperatures}");
