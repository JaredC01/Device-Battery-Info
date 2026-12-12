using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace DeviceBatteryInfo.Sources.KdeConnect;

internal static class MdnsMessage
{
    private const ushort TypeA = 1;
    private const ushort TypePtr = 12;
    private const ushort TypeTxt = 16;
    private const ushort TypeSrv = 33;
    private const ushort TypeAaaa = 28;

    public static byte[] Query(string name)
    {
        var query = new List<byte>(64) { 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0 };
        foreach (var label in name.TrimEnd('.').Split('.'))
        {
            query.Add((byte)label.Length);
            query.AddRange(Encoding.ASCII.GetBytes(label));
        }

        query.AddRange([0, 0, (byte)TypePtr, 0, 1]);
        return [.. query];
    }

    // KDE Connect on Linux sends no A record, so the sender stands in for it.
    public static IReadOnlyList<MdnsRecord> Parse(ReadOnlySpan<byte> packet, IPAddress? sender = null)
    {
        var records = ParseRecords(packet);
        if (
            sender is not { AddressFamily: AddressFamily.InterNetwork }
            || packet.Length < 12
            || (packet[2] & 0x80) == 0
        )
        {
            return records;
        }

        var resolved = records
            .OfType<MdnsAddress>()
            .Select(a => a.Name.TrimEnd('.'))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unresolved = records
            .OfType<MdnsService>()
            .Select(s => s.Host)
            .Where(host => !resolved.Contains(host.TrimEnd('.')))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return [.. records, .. unresolved.Select(host => new MdnsAddress(host, sender))];
    }

    private static List<MdnsRecord> ParseRecords(ReadOnlySpan<byte> packet)
    {
        var records = new List<MdnsRecord>();
        if (packet.Length < 12)
        {
            return records;
        }

        var questions = BinaryPrimitives.ReadUInt16BigEndian(packet[4..]);
        var answers =
            BinaryPrimitives.ReadUInt16BigEndian(packet[6..])
            + BinaryPrimitives.ReadUInt16BigEndian(packet[8..])
            + BinaryPrimitives.ReadUInt16BigEndian(packet[10..]);
        var offset = 12;

        try
        {
            for (var i = 0; i < questions; i++)
            {
                ReadName(packet, ref offset);
                offset += 4;
            }

            for (var i = 0; i < answers; i++)
            {
                var name = ReadName(packet, ref offset);
                if (offset + 10 > packet.Length)
                {
                    break;
                }

                var type = BinaryPrimitives.ReadUInt16BigEndian(packet[offset..]);
                var length = BinaryPrimitives.ReadUInt16BigEndian(packet[(offset + 8)..]);
                var start = offset + 10;
                if (start + length > packet.Length)
                {
                    break;
                }

                var data = packet.Slice(start, length);
                var cursor = start;
                MdnsRecord? record = type switch
                {
                    TypePtr => new MdnsPointer(name, ReadName(packet, ref cursor)),
                    TypeSrv when length >= 7 => SrvRecord(name, packet, start),
                    TypeTxt => new MdnsText(name, TxtEntries(data)),
                    TypeA when length == 4 => new MdnsAddress(name, new IPAddress(data)),
                    TypeAaaa when length == 16 => new MdnsAddress(name, new IPAddress(data)),
                    _ => null,
                };
                if (record is not null)
                {
                    records.Add(record);
                }

                offset = start + length;
            }
        }
        catch (FormatException)
        {
            return records;
        }

        return records;
    }

    private static MdnsService SrvRecord(string name, ReadOnlySpan<byte> packet, int start)
    {
        var port = BinaryPrimitives.ReadUInt16BigEndian(packet[(start + 4)..]);
        var cursor = start + 6;
        return new MdnsService(name, ReadName(packet, ref cursor), port);
    }

    private static List<string> TxtEntries(ReadOnlySpan<byte> data)
    {
        var entries = new List<string>();
        for (var i = 0; i < data.Length; )
        {
            var length = data[i];
            if (i + 1 + length > data.Length)
            {
                break;
            }

            entries.Add(Encoding.UTF8.GetString(data.Slice(i + 1, length)));
            i += 1 + length;
        }

        return entries;
    }

    private static string ReadName(ReadOnlySpan<byte> packet, ref int offset)
    {
        var labels = new List<string>();
        var position = offset;
        var jumped = false;
        for (var hops = 0; ; hops++)
        {
            if (position >= packet.Length || hops > 64)
            {
                throw new FormatException("Malformed DNS name.");
            }

            var length = packet[position];
            if (length == 0)
            {
                position++;
                break;
            }

            if ((length & 0xC0) == 0xC0)
            {
                if (position + 1 >= packet.Length)
                {
                    throw new FormatException("Truncated DNS name pointer.");
                }

                if (!jumped)
                {
                    offset = position + 2;
                    jumped = true;
                }

                position = ((length & 0x3F) << 8) | packet[position + 1];
                continue;
            }

            if (position + 1 + length > packet.Length)
            {
                throw new FormatException("Truncated DNS label.");
            }

            labels.Add(Encoding.UTF8.GetString(packet.Slice(position + 1, length)));
            position += 1 + length;
        }

        if (!jumped)
        {
            offset = position;
        }

        return string.Join('.', labels);
    }
}
