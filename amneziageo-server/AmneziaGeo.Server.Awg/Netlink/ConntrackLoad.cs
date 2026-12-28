using System.Buffers.Binary;

namespace AmneziaGeo.Server.Awg.Netlink;

/// <summary>
/// Counts active connections by routing mark.
/// </summary>
public static class ConntrackLoad
{
    private const int NetlinkNetfilter = 12;
    private const ushort GetConntrack = 0x0101;
    private const ushort NewConntrack = 0x0100;
    private const ushort RequestDump = 0x0301;
    private const ushort TupleOriginal = 1;
    private const ushort Status = 3;
    private const ushort ProtoInfo = 4;
    private const ushort Mark = 8;
    private const ushort TupleProto = 2;
    private const ushort ProtoNumber = 1;
    private const ushort ProtoInfoTcp = 1;
    private const ushort TcpState = 1;
    private const byte Tcp = 6;
    private const byte Udp = 17;
    private const byte Established = 3;
    private const uint SeenReply = 1 << 1;
    private const uint Dying = 1 << 9;

    public static IReadOnlyDictionary<uint, int> Read()
    {
        if (!OperatingSystem.IsLinux())
        {
            throw new NetlinkException("conntrack requires Linux");
        }

        using var socket = new NetlinkSocket(NetlinkNetfilter);
        var sequence = socket.NextSequence();
        var writer = new NetlinkWriter();
        writer.Begin(GetConntrack, RequestDump, sequence, 0, 0);
        var request = writer.ToArray();
        var counts = new Dictionary<uint, int>();
        socket.Dump(request, NewConntrack, body => Count(body, counts));
        return counts;
    }

    internal static void Count(
        ReadOnlySpan<byte> body,
        Dictionary<uint, int> counts)
    {
        if (body.Length < 4 || body[0] is not (2 or 10) || body[1] != 0)
        {
            throw new NetlinkException("the conntrack header is invalid");
        }

        var attributes = body[4..];
        var markField = Find(attributes, Mark, optional: true);
        if (markField.IsEmpty)
        {
            return;
        }

        var mark = Number(markField) & 0xFFFFu;
        if (mark == 0)
        {
            return;
        }

        var statusField = Find(attributes, Status);
        var status = Number(statusField);
        if ((status & Dying) != 0)
        {
            return;
        }

        var tuple = Find(attributes, TupleOriginal);
        var protocol = Find(tuple, TupleProto);
        var number = Find(protocol, ProtoNumber);
        var active = Octet(number) switch
        {
            Tcp => IsEstablished(attributes),
            Udp => (status & SeenReply) != 0,
            _ => false
        };
        if (active)
        {
            counts.TryGetValue(mark, out var current);
            counts[mark] = current + 1;
        }
    }

    private static bool IsEstablished(ReadOnlySpan<byte> attributes)
    {
        var info = Find(attributes, ProtoInfo);
        var tcp = Find(info, ProtoInfoTcp);
        var state = Find(tcp, TcpState);
        return Octet(state) == Established;
    }

    private static byte Octet(ReadOnlySpan<byte> field) =>
        field.Length == 1 ? field[0] : throw new NetlinkException("the conntrack byte is invalid");

    private static uint Number(ReadOnlySpan<byte> field) =>
        field.Length == 4 ? BinaryPrimitives.ReadUInt32BigEndian(field) : throw new NetlinkException("the conntrack number is invalid");

    private static ReadOnlySpan<byte> Find(
        ReadOnlySpan<byte> attributes,
        ushort wanted,
        bool optional = false)
    {
        var found = ReadOnlySpan<byte>.Empty;
        while (!attributes.IsEmpty)
        {
            if (attributes.Length < 4)
            {
                throw new NetlinkException("the conntrack attribute header is truncated");
            }
            var length = BinaryPrimitives.ReadUInt16LittleEndian(attributes);
            var aligned = (length + 3) & ~3;
            if (length < 4 || aligned > attributes.Length)
            {
                throw new NetlinkException("the conntrack attribute is truncated");
            }
            var type = BinaryPrimitives.ReadUInt16LittleEndian(attributes[2..]) & 0x3FFF;
            if (type == wanted)
            {
                if (!found.IsEmpty || length == 4)
                {
                    throw new NetlinkException("the conntrack attribute is invalid");
                }
                found = attributes[4..length];
            }
            attributes = attributes[aligned..];
        }

        return optional || !found.IsEmpty ? found : throw new NetlinkException("a conntrack attribute is missing");
    }
}
