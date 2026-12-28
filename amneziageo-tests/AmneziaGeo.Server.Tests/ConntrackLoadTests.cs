using System.Buffers.Binary;
using AmneziaGeo.Server.Awg.Netlink;

namespace AmneziaGeo.Server.Tests;

public sealed class ConntrackLoadTests
{
    private const uint Sequence = 42;
    private const ushort Entry = 0x0100;

    [Fact]
    public void CountsActiveTcpAndRepliedUdpByLowMarkAcrossBothFamilies()
    {
        var counts = new Dictionary<uint, int>();
        var first = Flow(0x10A0A601, 6, 3);
        var second = Flow(0x2000A601, 17, status: 0x0A, family: 10);
        var third = Flow(0xA602, 6, 3, family: 10);
        var done = Status(3, 0);
        var batch = first.Concat(second).ToArray();
        var last = third.Concat(done).ToArray();

        var complete = NetlinkSocket.DumpDone(batch, Sequence, Entry, Count);
        Assert.False(complete);
        complete = NetlinkSocket.DumpDone(last, Sequence, Entry, Count);
        Assert.True(complete);
        Assert.Equal(2, counts.Count);
        Assert.Equal(2, counts[0xA601]);
        Assert.Equal(1, counts[0xA602]);

        void Count(ReadOnlySpan<byte> body) => ConntrackLoad.Count(body, counts);
    }

    [Fact]
    public void IgnoresUnmarkedDyingHalfOpenClosingAndUnansweredConnections()
    {
        var counts = new Dictionary<uint, int>();
        var messages = new[]
        {
            Flow(null, 6, 3),
            Flow(0x00110000, 17),
            Flow(1, 6, 3, status: 0x20A),
            Flow(1, 6, 1),
            Flow(1, 6, 4),
            Flow(1, 6, 7),
            Flow(1, 17, status: 8),
            Flow(1, 1),
            Status(3, 0)
        };
        var batch = messages.SelectMany(item => item).ToArray();
        var complete = NetlinkSocket.DumpDone(batch, Sequence, Entry, body => ConntrackLoad.Count(body, counts));
        Assert.True(complete);
        Assert.Empty(counts);
    }

    [Fact]
    public void RejectsInterruptedFailedOrTruncatedDumpsEvenAfterAValidRecord()
    {
        var valid = Flow(1, 6, 3);
        var interrupted = Flow(1, 17);
        interrupted[6] |= 0x10;
        var badAttribute = Flow(1, 17);
        badAttribute[20] = 0xff;
        var wrongSequence = Flow(1, 17);
        wrongSequence[8]++;
        var messages = new[]
        {
            interrupted,
            Status(3, 0, flags: 0x12),
            Status(3, -5),
            Status(2, -1),
            Status(4, 0),
            valid[..10],
            valid[..^1],
            badAttribute,
            wrongSequence,
            Flow(1, 6)
        };
        foreach (var message in messages)
        {
            var counts = new Dictionary<uint, int>();
            var batch = valid.Concat(message).ToArray();
            Assert.Throws<NetlinkException>(() => NetlinkSocket.DumpDone(batch, Sequence, Entry, body => ConntrackLoad.Count(body, counts)));
        }
    }

    private static byte[] Flow(
        uint? mark,
        byte protocol,
        byte? state = null,
        uint status = 10,
        byte family = 2)
    {
        var writer = new NetlinkWriter();
        writer.Begin(Entry, 2, Sequence, family, 0);
        var tuple = writer.BeginNested(1);
        var proto = writer.BeginNested(2);
        writer.PutU8(1, protocol);
        writer.EndNested(proto);
        writer.EndNested(tuple);
        if (state.HasValue)
        {
            var info = writer.BeginNested(4);
            var tcp = writer.BeginNested(1);
            writer.PutU8(1, state.Value);
            writer.EndNested(tcp);
            writer.EndNested(info);
        }
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, status);
        writer.PutBytes(3, bytes);
        if (mark.HasValue)
        {
            BinaryPrimitives.WriteUInt32BigEndian(bytes, mark.Value);
            writer.PutBytes(8, bytes);
        }
        return writer.ToArray();
    }

    private static byte[] Status(
        ushort kind,
        int status,
        ushort flags = 2)
    {
        var writer = new NetlinkWriter();
        writer.Begin(kind, flags, Sequence, 0, 0);
        var message = writer.ToArray();
        var code = message.AsSpan(16);
        BinaryPrimitives.WriteInt32LittleEndian(code, status);
        return message;
    }
}
