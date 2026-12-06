using System.Runtime.InteropServices;
using System.Text.Json;

namespace DelkTools.Modules.Files;

internal sealed record OrganizerSchedule(bool Enabled, int Minutes, DateTime NextRunUtc, OrganizeOptions Options);
internal sealed record OrganizerSettings(OrganizeOptions LastOptions, OrganizerSchedule? Schedule);

internal static class FileSettings
{
    public static string StorageRoot { get; } = Path.Combine(
        Environment.GetEnvironmentVariable("DELKTOOLS_TEST_DATA") is { Length: > 0 } isolated
            ? isolated
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DelkTools"),
        "文件整理");

    private static string SettingsPath => Path.Combine(StorageRoot, "规则.json");

    public static OrganizerSettings? Load()
    {
        if (!File.Exists(SettingsPath))
            return null;
        return JsonSerializer.Deserialize<OrganizerSettings>(File.ReadAllText(SettingsPath));
    }

    public static void Save(OrganizerSettings settings)
    {
        Directory.CreateDirectory(StorageRoot);
        var temporary = Path.Combine(StorageRoot, $"{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, SettingsPath, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public static string Desktop => Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory,
        Environment.SpecialFolderOption.DoNotVerify);

    public static string Downloads
    {
        get
        {
            var guid = new Guid("374DE290-123F-4565-9164-39C4925E467B");
            const uint doNotVerify = 0x00004000;
            var result = SHGetKnownFolderPath(ref guid, doNotVerify, IntPtr.Zero, out var path);
            try
            {
                return result >= 0 ? Marshal.PtrToStringUni(path) ?? "" : "";
            }
            finally
            {
                Marshal.FreeCoTaskMem(path);
            }
        }
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(ref Guid folderId, uint flags, IntPtr token, out IntPtr path);
}
