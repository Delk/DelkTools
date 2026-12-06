using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DelkTools.Modules.SystemTools;

internal static class ClipboardWindowTest
{
    internal static void Run()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { RunInPrivateWindowStation(); }
            catch (Exception exception) { failure = exception; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
            throw new InvalidOperationException("Isolated clipboard test failed", failure);
    }

    private static void RunInPrivateWindowStation()
    {
        var station = CreateWindowStation("DelkTools_Test_" + Guid.NewGuid().ToString("N"), 1, 0x02000000, IntPtr.Zero);
        if (station == IntPtr.Zero && Marshal.GetLastWin32Error() == 5)
        {
            // An unnamed station uses the logon session identifier. CWF_CREATE_ONLY rejects any existing station.
            station = CreateWindowStation(null, 1, 0x02000000, IntPtr.Zero);
        }
        if (station == IntPtr.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateWindowStation failed");
        if (!SetProcessWindowStation(station) || GetProcessWindowStation() != station)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "SetProcessWindowStation failed");
        var desktop = CreateDesktop("Default", IntPtr.Zero, IntPtr.Zero, 0, 0x02000000, IntPtr.Zero);
        if (desktop == IntPtr.Zero || !SetThreadDesktop(desktop))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "A private desktop is required");

        var scratch = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Environment.SetEnvironmentVariable("DELKTOOLS_TEST_DATA", scratch);
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var page = new ClipboardPage();
        var window = new Window { Content = page, Width = 1040, Height = 620, ShowInTaskbar = false };
        window.SourceInitialized += (_, _) => page.Attach(window);
        Exception? failure = null;
        window.Loaded += async (_, _) =>
        {
            try
            {
                var grid = (DataGrid)page.FindName("History");
                var status = (TextBlock)page.FindName("Status");
                await Until(() => status.Text.StartsWith("正在记录", StringComparison.Ordinal), "clipboard listener initialized");
                Clipboard.SetText("剪贴板合成测试");
                await Until(() => grid.Items.Count == 1, "real clipboard captures text");
                Clipboard.SetText("password: secret-test");
                await Task.Delay(300);
                Check(grid.Items.Count == 1, "real clipboard excludes marked secrets");

                var optedOut = new DataObject();
                optedOut.SetData("ExcludeClipboardContentFromMonitorProcessing", new MemoryStream(new byte[4]), false);
                optedOut.SetText("应用选择不保留的测试");
                Clipboard.SetDataObject(optedOut, true);
                await Task.Delay(300);
                Check(grid.Items.Count == 1, "real clipboard honors application privacy marker");

                var paths = new StringCollection { Path.Combine(scratch, "example.txt") };
                Clipboard.SetFileDropList(paths);
                await Until(() => grid.Items.Count == 2, "real clipboard captures file lists");
                var image = BitmapSource.Create(4, 4, 96, 96, PixelFormats.Bgra32, null, new byte[64], 16);
                Clipboard.SetImage(image);
                await Until(() => grid.Items.Count == 3, "real clipboard captures images");

                grid.SelectedIndex = 2;
                ((Button)page.FindName("CopyButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(Clipboard.GetText() == "剪贴板合成测试", "real clipboard restores text");
                Check(Clipboard.GetDataObject()!.GetDataPresent("ExcludeClipboardContentFromMonitorProcessing", false),
                    "restored content carries Windows no-history and no-cloud marker");
                ((Button)page.FindName("PauseButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Clipboard.SetText("暂停期间测试");
                await Task.Delay(300);
                Check(grid.Items.Count == 3, "real clipboard recording pauses");
            }
            catch (Exception exception) { failure = exception; }
            finally
            {
                window.Close();
                app.Shutdown();
            }
        };
        try
        {
            app.Run(window);
            if (failure is not null)
                throw failure;
            Check(ClipboardDisk.Load(Path.Combine(scratch, "clipboard.bin")).Entries.Count == 3,
                "clipboard listener encrypted history persists through window close");
        }
        finally
        {
            if (Directory.Exists(scratch))
                Directory.Delete(scratch, recursive: true);
        }
    }

    private static async Task Until(Func<bool> assertion, string description)
    {
        for (var count = 0; count < 100 && !assertion(); count++)
            await Task.Delay(40);
        Check(assertion(), description);
    }

    private static void Check(bool passed, string description)
    {
        if (!passed)
            throw new InvalidOperationException(description);
        Console.WriteLine("PASS " + description);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowStation(string? name, uint flags, uint access, IntPtr attributes);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetProcessWindowStation(IntPtr station);
    [DllImport("user32.dll")] private static extern IntPtr GetProcessWindowStation();
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateDesktop(string name, IntPtr device, IntPtr mode, uint flags, uint access, IntPtr attributes);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetThreadDesktop(IntPtr desktop);
}
