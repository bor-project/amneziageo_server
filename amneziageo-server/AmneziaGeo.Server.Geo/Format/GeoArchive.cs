using System.Security.Cryptography;
using System.Text;
using AmneziaGeo.Server.Geo.Files;

namespace AmneziaGeo.Server.Geo.Format;

public static class GeoArchive
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    private sealed record Entry(ProtoStream Source, long Start, int Length);

    public static async Task<string[]> WriteAsync(
        Stream output,
        string kind,
        IReadOnlyList<GeoSource> sources,
        IGeoFileStore files,
        CancellationToken ct)
    {
        var ip = GeoKind.IsIp(kind);
        var entries = new SortedDictionary<string, Entry>(StringComparer.Ordinal);
        var opened = new List<Stream>();
        try
        {
            var ordered = sources.Where(source => source.IsEnabled && GeoKind.IsIp(source.Kind) == ip)
                .OrderBy(source => source.Position);
            foreach (var source in ordered)
            {
                ct.ThrowIfCancellationRequested();
                var stream = files.OpenRead(source.Name);
                if (stream is null)
                {
                    if (source.Sha256.Length > 0 || source.Size != 0)
                    {
                        throw new InvalidDataException("A downloaded geo source is missing.");
                    }

                    continue;
                }

                opened.Add(stream);
                if (stream.Length is 0 or > GeoDownloader.MaxSize)
                {
                    throw new InvalidDataException("Unexpected geo file size.");
                }

                if (source.Sha256.Length != 0)
                {
                    var hash = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
                    var digest = Convert.ToHexStringLower(hash);
                    if (!digest.Equals(source.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException("The geo file does not match the recorded download.");
                    }

                    stream.Position = 0;
                }

                Collect(stream, ip, entries, ct);
            }

            foreach (var entry in entries.Values)
            {
                ct.ThrowIfCancellationRequested();
                entry.Source.Seek(entry.Start);
                var buffer = entry.Source.Rent(entry.Length);
                try
                {
                    var data = buffer.AsMemory(0, entry.Length);
                    await output.WriteAsync(data, ct).ConfigureAwait(false);
                }
                finally
                {
                    ProtoStream.Return(buffer);
                }
            }

            return [.. entries.Keys];
        }
        finally
        {
            foreach (var stream in opened)
            {
                stream.Dispose();
            }
        }
    }

    private static void Collect(
        Stream input,
        bool ip,
        SortedDictionary<string, Entry> entries,
        CancellationToken ct)
    {
        var reader = new ProtoStream(input);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var hasEntries = false;
        while (reader.Position < input.Length)
        {
            ct.ThrowIfCancellationRequested();
            var start = reader.Position;
            if (!reader.TryReadTag(out var field, out var wire) || field <= 0)
            {
                throw new InvalidDataException("Malformed geo file.");
            }

            if (field != 1 || wire != 2)
            {
                reader.Skip(wire);
                continue;
            }

            var length = reader.ReadLength();
            var body = reader.Position;
            var key = ip ? GeoIpDatabase.Code(reader, length) : GeoSiteDatabase.Code(reader, length);
            reader.Seek(body);
            var buffer = reader.Rent(length);
            try
            {
                var original = buffer.AsSpan(0, length);
                var populated = ValidateEntry(original, ip, key);
                hasEntries = true;
                if (key.Length != 0 && key == key.ToUpperInvariant() && seen.Add(key) && populated)
                {
                    var count = checked((int)(reader.Position - start));
                    entries[key] = new Entry(reader, start, count);
                }
            }
            finally
            {
                ProtoStream.Return(buffer);
            }
        }

        if (reader.Position != input.Length || !hasEntries)
        {
            throw new InvalidDataException("No readable entries in geo file.");
        }
    }

    private static bool ValidateEntry(ReadOnlySpan<byte> data, bool ip, string key)
    {
        var entry = new ProtoReader(data, strict: true);
        var populated = false;
        var named = false;
        while (!entry.End)
        {
            var (field, wire) = entry.ReadTag();
            if (field == 1 && wire == 2)
            {
                var code = entry.ReadBytes();
                if (named || code.IsEmpty || key.Length != 0 && Utf8.GetString(code) != key)
                {
                    throw new InvalidDataException("Invalid geo key.");
                }

                named = true;
            }
            else if (field == 2 && wire == 2)
            {
                var item = entry.ReadBytes();
                if (ip)
                {
                    ValidateRange(item);
                }
                else
                {
                    ValidateDomain(item);
                }

                populated = true;
            }
            else
            {
                entry.Skip(wire);
            }
        }

        if (!named)
        {
            throw new InvalidDataException("Missing geo key.");
        }

        return populated;
    }

    private static void ValidateRange(ReadOnlySpan<byte> data)
    {
        var range = new ProtoReader(data, strict: true);
        var length = 0;
        var prefix = 0UL;
        while (!range.End)
        {
            var (field, wire) = range.ReadTag();
            if (field == 1 && wire == 2)
            {
                var address = range.ReadBytes();
                length = address.Length;
            }
            else if (field == 2 && wire == 0)
            {
                prefix = range.ReadVarint();
            }
            else
            {
                range.Skip(wire);
            }
        }

        if (length is not (4 or 16) || prefix > (ulong)length * 8)
        {
            throw new InvalidDataException("Invalid geo IP range.");
        }
    }

    private static void ValidateDomain(ReadOnlySpan<byte> data)
    {
        var domain = new ProtoReader(data, strict: true);
        var length = 0;
        while (!domain.End)
        {
            var (field, wire) = domain.ReadTag();
            if (field == 1 && wire == 0)
            {
                if (domain.ReadVarint() > 3)
                {
                    throw new InvalidDataException("Unknown geo domain kind.");
                }
            }
            else if (field == 2 && wire == 2)
            {
                var value = domain.ReadBytes();
                length = Utf8.GetCharCount(value);
            }
            else if (field == 3 && wire == 2)
            {
                var attribute = domain.ReadBytes();
                var fields = new ProtoReader(attribute, strict: true);
                while (!fields.End)
                {
                    var (number, type) = fields.ReadTag();
                    if (number == 1 && type == 2)
                    {
                        var name = fields.ReadBytes();
                        Utf8.GetCharCount(name);
                    }
                    else
                    {
                        fields.Skip(type);
                    }
                }
            }
            else
            {
                domain.Skip(wire);
            }
        }

        if (length == 0)
        {
            throw new InvalidDataException("Missing geo domain.");
        }
    }
}
