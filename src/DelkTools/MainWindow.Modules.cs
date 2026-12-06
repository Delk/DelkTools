using System.Windows.Controls;
using DelkTools.Modules.Files;
using DelkTools.Modules.Management;
using DelkTools.Modules.SystemTools;

namespace DelkTools;

public partial class MainWindow
{
    private int BackgroundJobs => ManagedServices.Instance.RunningCount
        + (_pages[1] is DiskPage { IsBusy: true } ? 1 : 0)
        + (_pages[3] is OrganizerPage { IsBusy: true } ? 1 : 0)
        + (_pages[6] is ProjectPage projects ? projects.RunningCount + (projects.IsBusy ? 1 : 0) : 0)
        + (_pages[7] is UpdatesPage { IsBusy: true } ? 1 : 0);

    partial void RegisterTools()
    {
        _factories[0] = () => new SystemPage();
        _factories[1] = () => new DiskPage();
        _factories[3] = () => new OrganizerPage();
        _factories[4] = () => new ClipboardPage();
        _factories[5] = () => new ServicePage();
        _factories[6] = () => new ProjectPage();
        _factories[7] = () => new UpdatesPage();
    }

    partial void AttachTools()
    {
        _pages[3] ??= _factories[3]!();
        _pages[7] ??= _factories[7]!();
        var clipboard = (ClipboardPage)(_pages[4] ??= _factories[4]!());
        clipboard.ShowRequested += OpenClipboard;
        clipboard.Attach(this);
        ManagedServices.Instance.UnexpectedExit += Notify;
        if (App.Arguments.Contains("--service-autostart"))
            _ = Task.Run(ManagedServices.Instance.StartConfiguredServices);
    }

    partial void ReleaseTools()
    {
        ManagedServices.Instance.UnexpectedExit -= Notify;
        if (_pages[4] is ClipboardPage clipboard) clipboard.ShowRequested -= OpenClipboard;
        if (_pages[3] is OrganizerPage organizer) organizer.Stop();
    }

    partial void SyncSystem()
    {
        if (_pages[0] is not SystemPage system) return;
        system.IntervalSeconds = Math.Clamp(_settings.Interval, 1, 30);
        system.IsPaused = _paused;
    }

    private void OpenClipboard() => ShowPage(4);

    private async Task PrepareVerificationPage(UserControl page)
    {
        if (page is ServicePage services)
        {
            await services.VerifyFixtureAsync();
            return;
        }
        if (page is UpdatesPage updates)
        {
            await updates.VerifyInventoryAsync();
            return;
        }
        if (page is ProjectPage projects)
        {
            var sourceDirectory = App.Arguments.SkipWhile(arg => arg != "--source-root").Skip(1).FirstOrDefault();
            if (sourceDirectory != null) await projects.VerifyPopulateAsync(sourceDirectory);
            return;
        }
        if (page is not DiskPage && page is not OrganizerPage) return;
        var directory = Path.Combine(Environment.GetEnvironmentVariable("DELKTOOLS_TEST_DATA")!, "扫描样本");
        if (!Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
            Directory.CreateDirectory(Path.Combine(directory, "资料"));
            Directory.CreateDirectory(Path.Combine(directory, "归档"));
            await File.WriteAllBytesAsync(Path.Combine(directory, "资料", "样本.dat"), new byte[840 * 1024]);
            await File.WriteAllBytesAsync(Path.Combine(directory, "归档", "样本副本.dat"), new byte[840 * 1024]);
            await File.WriteAllTextAsync(Path.Combine(directory, "演示记录.txt"), "DelkTools 自测目录。");
            await File.WriteAllBytesAsync(Path.Combine(directory, "增量备份.zip"), new byte[1340 * 1024]);
        }
        if (page is DiskPage disk) await disk.ScanFolderAsync(directory);
        if (page is OrganizerPage organizer) await organizer.PreviewFolderAsync(directory);
    }
}
