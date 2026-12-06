using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace DelkTools.Modules.Management;

internal sealed record InstalledSoftware(string Name, string Version, string Publisher, string DisplayIcon);

internal sealed record SoftwareRow(string Name, string Version, string Publisher, ImageSource? Icon, WingetRow? Package, bool Ignored, bool Checked)
{
    public string DisplayVersion => Version.Length == 0 || Version == "Unknown" ? "未知" : Version;
    public string Available => Package?.CanUpdate == true ? Package.Available : "—";
    public string Source => !string.IsNullOrEmpty(Package?.Source) ? Package.Source : "—";
    public string UpdateState => !Checked ? "待检查" : Ignored ? "已忽略" : Package?.CanUpdate == true ? "可更新" :
        string.IsNullOrEmpty(Package?.Source) || Version.Length == 0 || Version == "Unknown" ? "无法检查" : "未报告更新";
    internal string? Key => Package is { Source.Length: > 0, Id.Length: > 0 } ? $"{Package.Source}/{Package.Id}" : null;
}

internal static class SoftwareInventory
{
    private const string Uninstall = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";

    internal static IReadOnlyList<InstalledSoftware> ReadRegistry(CancellationToken token)
    {
        var installed = new List<InstalledSoftware>();
        foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            using var root = RegistryKey.OpenBaseKey(hive, view);
            using var uninstall = root.OpenSubKey(Uninstall);
            if (uninstall is null) continue;
            foreach (string id in uninstall.GetSubKeyNames())
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    using var entry = uninstall.OpenSubKey(id);
                    if (entry?.GetValue("DisplayName") is not string name || string.IsNullOrWhiteSpace(name) ||
                        entry.GetValue("SystemComponent") is 1) continue;
                    installed.Add(new(name, Value(entry, "DisplayVersion"), Value(entry, "Publisher"), Value(entry, "DisplayIcon")));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
            }
        }
        return installed.DistinctBy(item => (item.Name, item.Version)).ToArray();

        static string Value(RegistryKey key, string name) => key.GetValue(name)?.ToString()?.Trim() ?? "";
    }

    internal static async Task<IReadOnlyDictionary<string, string>> ReadPackagedPublishersAsync(CancellationToken token)
    {
        const string script = "[Console]::OutputEncoding=[System.Text.Encoding]::UTF8; Get-AppxPackage | ForEach-Object { $_.PackageFullName + [char]9 + $_.Publisher }";
        try
        {
            CommandResult packages = await ManagementFiles.RunAsync("powershell.exe",
                ["-NoProfile", "-NonInteractive", "-Command", script],
                timeout: TimeSpan.FromSeconds(15), cancellationToken: token).ConfigureAwait(false);
            if (!packages.Success) return new Dictionary<string, string>();
            return packages.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.TrimEnd('\r').Split('\t'))
                .Where(fields => fields.Length == 2).DistinctBy(fields => fields[0], StringComparer.OrdinalIgnoreCase)
                .ToDictionary(fields => fields[0], fields => fields[1].StartsWith("CN=", StringComparison.OrdinalIgnoreCase)
                    ? fields[1].Split(',')[0][3..] : fields[1], StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is TimeoutException or System.ComponentModel.Win32Exception)
        {
            return new Dictionary<string, string>();
        }
    }

    internal static List<SoftwareRow> Merge(IReadOnlyList<InstalledSoftware> installed, IReadOnlyList<WingetRow> packages,
        IReadOnlyDictionary<string, string> publishers, IReadOnlySet<string> ignored, bool updateChecked, CancellationToken token)
    {
        var byName = installed.ToLookup(item => item.Name, StringComparer.OrdinalIgnoreCase);
        var matched = new HashSet<InstalledSoftware>();
        var result = new List<SoftwareRow>();
        var icons = new Dictionary<string, ImageSource?>(StringComparer.OrdinalIgnoreCase);
        ImageSource? genericIcon = LoadGenericIcon();
        foreach (WingetRow package in packages)
        {
            token.ThrowIfCancellationRequested();
            var candidates = byName[package.Name].ToList();
            InstalledSoftware? row = candidates.Find(item => item.Version.Equals(package.Version, StringComparison.OrdinalIgnoreCase))
                ?? (candidates.Count == 1 ? candidates[0] : null);
            if (row is not null) matched.Add(row);
            string? publisher = row?.Publisher ?? "";
            if (publisher.Length == 0 && package.Id.StartsWith("MSIX\\", StringComparison.OrdinalIgnoreCase))
                publishers.TryGetValue(package.Id[5..], out publisher);
            string? identity = package.Source.Length == 0 ? null : $"{package.Source}/{package.Id}";
            result.Add(new(package.Name, package.Version, publisher ?? "", Icon(row?.DisplayIcon), package,
                identity is not null && ignored.Contains(identity), updateChecked));
        }
        foreach (var entry in installed.Where(entry => !matched.Contains(entry)))
        {
            token.ThrowIfCancellationRequested();
            result.Add(new(entry.Name, entry.Version, entry.Publisher, Icon(entry.DisplayIcon), null, false, updateChecked));
        }
        return result.OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

        ImageSource? Icon(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return genericIcon;
            if (!icons.TryGetValue(value, out var icon)) icons[value] = icon = ReadIcon(value);
            return icon ?? genericIcon;
        }
    }

    private static ImageSource? LoadGenericIcon()
    {
        IntPtr handle = LoadIcon(IntPtr.Zero, new IntPtr(32512)); // IDI_APPLICATION is shared by Windows.
        return handle == IntPtr.Zero ? null : CreateImageSource(handle);
    }

    private static ImageSource? ReadIcon(string value)
    {
        int index = 0;
        int comma = value.LastIndexOf(',');
        if (comma > 0 && int.TryParse(value[(comma + 1)..], out int resourceIndex))
        {
            index = resourceIndex;
            value = value[..comma];
        }
        string path = Environment.ExpandEnvironmentVariables(value.Trim().Trim('"'));
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") || !File.Exists(path)) return null;
        var handles = new IntPtr[1];
        try
        {
            if (ExtractIconEx(path, index, null, handles, 1) != 1 || handles[0] == IntPtr.Zero) return null;
            return CreateImageSource(handles[0]);
        }
        catch (Exception error) when (error is ArgumentException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return null;
        }
        finally { if (handles[0] != IntPtr.Zero) DestroyIcon(handles[0]); }
    }

    private static ImageSource CreateImageSource(IntPtr handle)
    {
        var source = Imaging.CreateBitmapSourceFromHIcon(handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
        source.Freeze();
        return source;
    }

    [DllImport("user32.dll", EntryPoint = "LoadIconW")]
    private static extern IntPtr LoadIcon(IntPtr instance, IntPtr name);

    [DllImport("shell32.dll", EntryPoint = "ExtractIconExW", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconEx(string path, int iconIndex, [Out] IntPtr[]? large, [Out] IntPtr[] small, uint count);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr icon);
}
