using System.Buffers.Binary;
using System.Net.Sockets;

namespace AmneziaGeo.Server.Api.Xray;

/// <summary>
/// Converts one XUDP session to a fixed VLESS UDP destination.
/// </summary>
internal sealed class XrayStandInDatagrams
{
    private readonly byte[] _initial;
    private readonly byte[] _reply;

    /// <summary>
    /// ctor
    /// </summary>
    private XrayStandInDatagrams(byte[] metadata)
    {
        _initial = metadata;
        _reply = [0, 4, metadata[0], metadata[1], 2, 1];
    }

    internal static async Task<XrayStandInDatagrams?> OpenAsync(
        NetworkStream stream,
        byte[] header,
        CancellationToken ct)
    {
        var size = header.AsSpan(19);
        var length = BinaryPrimitives.ReadUInt16BigEndian(size);
        if (length is not (12 or 20))
        {
            return null;
        }
        var metadata = new byte[length];
        await stream.ReadExactlyAsync(metadata, ct).ConfigureAwait(false);
        if (metadata[2] != 1 || metadata[3] != 1 || metadata[4] != 2 || metadata[7] != 1)
        {
            return null;
        }
        header[18] = 2;
        var destination = header.AsSpan(19);
        metadata.AsSpan(5, 7).CopyTo(destination);
        return new XrayStandInDatagrams(metadata);
    }

    internal async Task ForwardAsync(
        NetworkStream input,
        NetworkStream output,
        bool upstream,
        CancellationToken ct)
    {
        var length = new byte[2];
        var metadata = new byte[12];
        var buffer = new byte[ushort.MaxValue];
        if (!upstream)
        {
            await input.ReadExactlyAsync(length, ct).ConfigureAwait(false);
            if (length[0] != 0 || length[1] != 0)
            {
                return;
            }
            await output.WriteAsync(length, ct).ConfigureAwait(false);
        }

        var initial = true;
        while (!ct.IsCancellationRequested)
        {
            if (upstream && !initial)
            {
                await input.ReadExactlyAsync(length, ct).ConfigureAwait(false);
                var count = BinaryPrimitives.ReadUInt16BigEndian(length);
                if (count is not (4 or 12))
                {
                    return;
                }
                var head = metadata.AsMemory(0, count);
                await input.ReadExactlyAsync(head, ct).ConfigureAwait(false);
                var destination = _initial.AsSpan(4, 8);
                if (metadata[0] != _initial[0] || metadata[1] != _initial[1]
                    || metadata[2] != 2 || metadata[3] != 1
                    || count == 12 && !metadata.AsSpan(4, 8).SequenceEqual(destination))
                {
                    return;
                }
            }

            initial = false;
            await input.ReadExactlyAsync(length, ct).ConfigureAwait(false);
            var size = BinaryPrimitives.ReadUInt16BigEndian(length);
            var packet = buffer.AsMemory(0, size);
            await input.ReadExactlyAsync(packet, ct).ConfigureAwait(false);
            if (!upstream)
            {
                await output.WriteAsync(_reply, ct).ConfigureAwait(false);
            }
            await output.WriteAsync(length, ct).ConfigureAwait(false);
            await output.WriteAsync(packet, ct).ConfigureAwait(false);
        }
    }
}
