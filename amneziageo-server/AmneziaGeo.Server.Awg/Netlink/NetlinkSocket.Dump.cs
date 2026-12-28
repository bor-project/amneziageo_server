using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace AmneziaGeo.Server.Awg.Netlink;

public sealed partial class NetlinkSocket
{
    private const int DontWait = 0x40;
    private const int ReportTruncation = 0x20;
    private const ushort DumpInterrupted = 0x10;
    private const int HeaderSize = 16;

    internal void Dump(
        byte[] request,
        ushort expected,
        Action<ReadOnlySpan<byte>> visit)
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        var length = (nuint)request.Length;
        var sent = SendBytes(_handle, request, length, DontWait);
        if (sent != request.Length)
        {
            var error = Marshal.GetLastPInvokeError();
            throw new NetlinkException("the netlink dump could not be requested", error);
        }

        var header = request.AsSpan(8);
        var sequence = BinaryPrimitives.ReadUInt32LittleEndian(header);
        var buffer = ArrayPool<byte>.Shared.Rent(ReceiveBufferLength);
        try
        {
            var capacity = (nuint)buffer.Length;
            const int flags = DontWait | ReportTruncation;
            while (true)
            {
                var count = ReceiveBytes(_handle, buffer, capacity, flags);
                if (count < 0)
                {
                    var error = Marshal.GetLastPInvokeError();
                    throw new NetlinkException("the netlink dump could not be read", error);
                }
                if (count == 0 || count > buffer.Length)
                {
                    throw new NetlinkException("the netlink dump was truncated");
                }

                var size = (int)count;
                var batch = buffer.AsSpan(0, size);
                if (DumpDone(batch, sequence, expected, visit))
                {
                    return;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    internal static bool DumpDone(
        ReadOnlySpan<byte> batch,
        uint sequence,
        ushort expected,
        Action<ReadOnlySpan<byte>> visit)
    {
        while (!batch.IsEmpty)
        {
            if (batch.Length < HeaderSize)
            {
                throw new NetlinkException("the netlink dump header is truncated");
            }

            var length = BinaryPrimitives.ReadInt32LittleEndian(batch);
            var aligned = (length + 3) & ~3;
            var type = BinaryPrimitives.ReadUInt16LittleEndian(batch[4..]);
            var flags = BinaryPrimitives.ReadUInt16LittleEndian(batch[6..]);
            var seen = BinaryPrimitives.ReadUInt32LittleEndian(batch[8..]);
            if (length < HeaderSize || length > batch.Length || aligned > batch.Length || seen != sequence)
            {
                throw new NetlinkException("the netlink dump message is invalid");
            }
            if ((flags & DumpInterrupted) != 0)
            {
                throw new NetlinkException("the netlink dump was interrupted");
            }

            var body = batch[HeaderSize..length];
            batch = batch[aligned..];
            if (type is MessageDone or MessageError)
            {
                if (body.Length < sizeof(int))
                {
                    throw new NetlinkException("the netlink dump status is missing");
                }
                var result = BinaryPrimitives.ReadInt32LittleEndian(body);
                if (result != 0)
                {
                    var error = -result;
                    throw new NetlinkException("the kernel refused the netlink dump", error);
                }
                if (type == MessageDone && batch.IsEmpty)
                {
                    return true;
                }
                if (type == MessageError)
                {
                    continue;
                }
            }

            if (type != expected || (flags & FlagMulti) == 0)
            {
                throw new NetlinkException("unexpected netlink dump message");
            }
            visit(body);
        }

        return false;
    }
}
