using System.Buffers.Binary;
using System.Net;

namespace DelkTools.Modules.Network;

internal sealed class IpLocationIndex
{
    private readonly Dictionary<(int Width, int Prefix, UInt128 Bits), string> _prefixes = new();
    private int[] _v4 = [];
    private int[] _v6 = [];

    public static IpLocationIndex Read(string path)
    {
        try
        {
            if (new FileInfo(path).Length <= 8 * 1024 * 1024) return Parse(File.ReadLines(path));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return new();
    }

    public static IpLocationIndex Parse(IEnumerable<string> lines)
    {
        var result = new IpLocationIndex();
        foreach (var line in lines.Take(65536))
        {
            var fields = line.Split('\t');
            if (fields.Length != 4) continue;
            var cidr = fields[0].Split('/');
            if (cidr.Length != 2 || !IPAddress.TryParse(cidr[0], out var address) || !int.TryParse(cidr[1], out var prefix)) continue;
            var (width, bits) = ReadAddress(address);
            if (prefix < 0 || prefix > width) continue;
            var label = string.Join(" · ", fields.Skip(1).Select(x => x.Trim()).Where(x => x.Length > 0));
            if (label.Length > 0) result._prefixes[(width, prefix, NetworkBits(bits, width, prefix))] = label[..Math.Min(label.Length, 240)];
        }
        result._v4 = result.GetPrefixes(32);
        result._v6 = result.GetPrefixes(128);
        return result;
    }

    public string? Find(IPAddress address)
    {
        var (width, bits) = ReadAddress(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address);
        foreach (var prefix in width == 32 ? _v4 : _v6)
            if (_prefixes.TryGetValue((width, prefix, NetworkBits(bits, width, prefix)), out var value)) return value;
        return null;
    }

    private int[] GetPrefixes(int width) => _prefixes.Keys.Where(x => x.Width == width)
        .Select(x => x.Prefix).Distinct().OrderDescending().ToArray();

    private static UInt128 NetworkBits(UInt128 bits, int width, int prefix) => prefix == 0 ? 0 : bits >> (width - prefix);

    private static (int Width, UInt128 Bits) ReadAddress(IPAddress address)
    {
        Span<byte> bytes = stackalloc byte[16];
        address.TryWriteBytes(bytes, out var length);
        return length == 4 ? (32, BinaryPrimitives.ReadUInt32BigEndian(bytes)) : (128, BinaryPrimitives.ReadUInt128BigEndian(bytes));
    }
}
