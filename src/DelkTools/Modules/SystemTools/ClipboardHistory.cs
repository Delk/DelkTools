using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DelkTools.Modules.SystemTools;

internal enum ClipboardKind { Text, Image, Files }

internal sealed class ClipboardEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public ClipboardKind Kind { get; set; }
    public DateTimeOffset CapturedAt { get; set; }
    public string? Text { get; set; }
    public byte[]? Png { get; set; }
    public string[]? Paths { get; set; }
    public string Source { get; set; } = "";
    public bool IsFavorite { get; set; }
    public bool IsPinned { get; set; }
    public string Description { get; set; } = "";

    internal string KindLabel => Kind switch { ClipboardKind.Image => "图片", ClipboardKind.Files => "文件路径", _ => "文本" };
    internal string Preview => Kind switch
    {
        ClipboardKind.Image => Description,
        ClipboardKind.Files => string.Join("；", Paths ?? []),
        _ => (Text ?? "").ReplaceLineEndings(" ").Replace('\t', ' ')
    };
    internal long Size => (Png?.LongLength ?? 0) + 2L * ((Text?.Length ?? 0) + (Paths?.Sum(path => path.Length) ?? 0));

    internal static ClipboardEntry Create(ClipboardKind kind, string text, DateTimeOffset now) =>
        new() { Kind = kind, Text = text, CapturedAt = now };

    internal bool Matches(ClipboardEntry other) => Kind == other.Kind && Kind switch
    {
        ClipboardKind.Text => string.Equals(Text, other.Text, StringComparison.Ordinal),
        ClipboardKind.Files => (Paths ?? []).SequenceEqual(other.Paths ?? [], StringComparer.Ordinal),
        ClipboardKind.Image => Png.AsSpan().SequenceEqual(other.Png),
        _ => false
    };
}

internal sealed class ClipboardArchive
{
    public int RetentionDays { get; set; } = 30;
    public bool Paused { get; set; }
    public string Exclusions { get; set; } = "";
    public uint HotkeyModifiers { get; set; } = 3;
    public uint HotkeyVirtualKey { get; set; } = 0x56; // V
    public List<ClipboardEntry> Entries { get; set; } = [];

    internal bool Trim(DateTimeOffset now)
    {
        var cutoff = now.AddDays(-Math.Clamp(RetentionDays, 1, 3650));
        var changed = Entries.RemoveAll(entry => entry.CapturedAt < cutoff) != 0;
        long bytes = 0;
        var excess = new HashSet<Guid>();
        var count = 0;
        foreach (var entry in Entries.OrderByDescending(entry => entry.IsPinned)
                     .ThenByDescending(entry => entry.IsFavorite).ThenByDescending(entry => entry.CapturedAt))
        {
            bytes += entry.Size;
            if (++count > 200 || bytes > 32 * 1024 * 1024)
                excess.Add(entry.Id);
        }
        return Entries.RemoveAll(entry => excess.Contains(entry.Id)) != 0 || changed;
    }
}

internal static partial class ClipboardPrivacy
{
    private static readonly HashSet<string> PasswordApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "1password", "1password-cli", "bitwarden", "keepass", "keepassxc", "lastpass", "dashlane", "authy", "credentialuibroker"
    };

    internal static bool ShouldExclude(string processName, IEnumerable<string> exclusions)
    {
        var name = NormalizeApp(processName);
        return name.Length != 0 && (PasswordApps.Contains(name) || exclusions.Any(app =>
            string.Equals(NormalizeApp(app), name, StringComparison.OrdinalIgnoreCase)));
    }

    private static string NormalizeApp(string name)
    {
        var file = Path.GetFileName(name.Trim().Trim('"'));
        return file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? file[..^4] : file;
    }

    internal static bool IsSensitive(string value)
    {
        var text = value.Trim();
        if (SecretMarker().IsMatch(text) || OneTimeCode().IsMatch(text) || GeneratedPassword().IsMatch(text))
            return true;
        var digits = text.Replace(" ", "").Replace("-", "");
        if (digits.Length is < 13 or > 19 || !digits.All(char.IsAsciiDigit))
            return false;
        var sum = 0;
        for (var index = digits.Length - 1; index >= 0; index--)
        {
            var digit = digits[index] - '0';
            if ((digits.Length - index) % 2 == 0)
                digit = digit > 4 ? 2 * digit - 9 : 2 * digit;
            sum += digit;
        }
        return sum != 0 && sum % 10 == 0;
    }

    [GeneratedRegex(@"(?i)(?:-----BEGIN (?:[A-Z ]+ )?PRIVATE KEY-----|(?:password|passwd|passphrase|pwd|api[ _-]?key|access[ _-]?token|client[ _-]?secret|secret[ _-]?key|密码|口令|令牌|密钥|验证码)\s*[""']?\s*[:：=]\s*\S+|\b(?:gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|sk-(?:proj-)?[A-Za-z0-9_-]{20,}|AKIA[0-9A-Z]{16}|xox[baprs]-[0-9A-Za-z-]{12,}|eyJ[\w-]+\.eyJ[\w-]+\.[\w-]+)|\b(?:authorization\s*[:：]\s*)?bearer\s+[A-Za-z0-9._-]{12,})", RegexOptions.CultureInvariant)]
    private static partial Regex SecretMarker();

    [GeneratedRegex(@"^[0-9]{4,8}$", RegexOptions.CultureInvariant)]
    private static partial Regex OneTimeCode();

    [GeneratedRegex(@"^(?=.{12,128}$)(?=[!-~]*[a-z])(?=[!-~]*[A-Z])(?=[!-~]*[0-9])(?=[!-~]*[!-/:-@\[-`{-~])[!-~]+$", RegexOptions.CultureInvariant)]
    private static partial Regex GeneratedPassword();
}

internal static class ClipboardDisk
{
    internal static ClipboardArchive Load(string path)
    {
        if (!File.Exists(path))
            return new ClipboardArchive();
        var encrypted = File.ReadAllBytes(path);
        var plaintext = Transform(encrypted, false);
        try
        {
            return JsonSerializer.Deserialize<ClipboardArchive>(plaintext) ?? new ClipboardArchive();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    internal static void Store(string path, ClipboardArchive archive)
    {
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(archive);
        try
        {
            var encrypted = Transform(plaintext, true);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var staging = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(encrypted);
                    stream.Flush(flushToDisk: true);
                }
                File.Move(staging, path, overwrite: true);
            }
            finally
            {
                File.Delete(staging);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private static byte[] Transform(byte[] input, bool encrypt)
    {
        var handle = GCHandle.Alloc(input, GCHandleType.Pinned);
        try
        {
            var inputBlob = new DataBlob { Size = input.Length, Data = handle.AddrOfPinnedObject() };
            var result = encrypt
                ? CryptProtectData(in inputBlob, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out var output)
                : CryptUnprotectData(in inputBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out output);
            if (!result)
                throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                var bytes = new byte[output.Size];
                Marshal.Copy(output.Data, bytes, 0, bytes.Length);
                return bytes;
            }
            finally
            {
                if (!encrypt)
                    for (var index = 0; index < output.Size; index++)
                        Marshal.WriteByte(output.Data, index, 0);
                LocalFree(output.Data);
            }
        }
        finally
        {
            handle.Free();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob { public int Size; public IntPtr Data; }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CryptProtectData(in DataBlob input, string? description, IntPtr entropy, IntPtr reserved,
        IntPtr prompt, uint flags, out DataBlob output);

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CryptUnprotectData(in DataBlob input, IntPtr description, IntPtr entropy, IntPtr reserved,
        IntPtr prompt, uint flags, out DataBlob output);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
