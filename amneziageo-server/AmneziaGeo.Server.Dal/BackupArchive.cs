using System.Buffers.Binary;
using System.Buffers.Text;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;

namespace AmneziaGeo.Server.Dal;

internal sealed class BackupArchive : IDisposable
{
    private static ReadOnlySpan<byte> Magic => "AGBK0001"u8;
    private const int Chunk = 128 * 1024;
    private const int MaxSecret = 64 * 1024 * 1024;
    private const int Tag = 16;
    private const int Salt = 16;
    private readonly Stream _stream;
    private readonly byte[] _nonce = new byte[12];
    private readonly AesGcm _cipher;
    private long _position;

    /// <summary>
    /// ctor
    /// </summary>
    private BackupArchive(
        Stream stream,
        byte[] header,
        string password)
    {
        _stream = stream;
        var salt = header.AsSpan(Magic.Length, Salt);
        var algorithm = HashAlgorithmName.SHA256;
        var key = Rfc2898DeriveBytes.Pbkdf2(password, salt, 600_000, algorithm, 32);
        try
        {
            _cipher = new AesGcm(key, Tag);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    public void Dispose() => _cipher.Dispose();

    internal static BackupArchive Write(
        Stream stream,
        Stream database,
        string password,
        CancellationToken ct)
    {
        var header = new byte[Magic.Length + Salt + sizeof(long)];
        Magic.CopyTo(header);
        var salt = header.AsSpan(Magic.Length, Salt);
        RandomNumberGenerator.Fill(salt);
        var size = header.AsSpan(Magic.Length + Salt);
        BinaryPrimitives.WriteInt64BigEndian(size, database.Length);
        stream.Write(header);
        var archive = new BackupArchive(stream, header, password);
        try
        {
            var clear = new byte[Chunk];
            var cipher = new byte[Chunk];
            var tag = new byte[Tag];
            while (database.Position < database.Length)
            {
                ct.ThrowIfCancellationRequested();
                var remaining = database.Length - database.Position;
                var count = (int)Math.Min(remaining, Chunk);
                var input = clear.AsSpan(0, count);
                var output = cipher.AsSpan(0, count);
                database.ReadExactly(input);
                archive.Advance();
                archive._cipher.Encrypt(archive._nonce, input, output, tag, header);
                stream.Write(output);
                stream.Write(tag);
                CryptographicOperations.ZeroMemory(input);
            }

            return archive;
        }
        catch
        {
            archive.Dispose();
            throw;
        }
    }

    internal static BackupArchive Read(
        Stream stream,
        Stream database,
        string password,
        CancellationToken ct)
    {
        var header = new byte[Magic.Length + Salt + sizeof(long)];
        stream.ReadExactly(header);
        var size = header.AsSpan(Magic.Length + Salt);
        var remaining = BinaryPrimitives.ReadInt64BigEndian(size);
        if (!header.AsSpan().StartsWith(Magic) || remaining <= 0 || remaining > PortableBackup.MaxBytes)
        {
            throw new InvalidDataException("Invalid backup header.");
        }

        var archive = new BackupArchive(stream, header, password);
        try
        {
            var clear = new byte[Chunk];
            var cipher = new byte[Chunk];
            var tag = new byte[Tag];
            while (remaining > 0)
            {
                ct.ThrowIfCancellationRequested();
                var count = (int)Math.Min(remaining, Chunk);
                var input = cipher.AsSpan(0, count);
                var output = clear.AsSpan(0, count);
                stream.ReadExactly(input);
                stream.ReadExactly(tag);
                archive.Advance();
                archive._cipher.Decrypt(archive._nonce, input, tag, output, header);
                database.Write(output);
                CryptographicOperations.ZeroMemory(output);
                remaining -= count;
            }

            return archive;
        }
        catch
        {
            archive.Dispose();
            throw;
        }
    }

    internal string WriteSecret(IDataProtector protector, string stored)
    {
        var bytes = Base64Url.DecodeFromChars(stored);
        var clear = protector.Unprotect(bytes);
        try
        {
            if (clear.Length > MaxSecret)
            {
                throw new InvalidDataException("Protected setting too large.");
            }

            var cipher = new byte[clear.Length];
            var tag = new byte[Tag];
            Advance();
            _cipher.Encrypt(_nonce, clear, cipher, tag, bytes);
            var length = new byte[sizeof(int)];
            BinaryPrimitives.WriteInt32BigEndian(length, cipher.Length);
            _stream.Write(length);
            _stream.Write(cipher);
            _stream.Write(tag);
            return stored;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clear);
        }
    }

    internal string ReadSecret(IDataProtector protector, string stored)
    {
        var bytes = Base64Url.DecodeFromChars(stored);
        var length = new byte[sizeof(int)];
        _stream.ReadExactly(length);
        var count = BinaryPrimitives.ReadInt32BigEndian(length);
        if (count < 0 || count > MaxSecret || count > _stream.Length - _stream.Position - Tag)
        {
            throw new InvalidDataException("Invalid protected setting size.");
        }

        var cipher = new byte[count];
        var tag = new byte[Tag];
        _stream.ReadExactly(cipher);
        _stream.ReadExactly(tag);
        var clear = new byte[count];
        try
        {
            Advance();
            _cipher.Decrypt(_nonce, cipher, tag, clear, bytes);
            var encrypted = protector.Protect(clear);
            return Base64Url.EncodeToString(encrypted);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clear);
        }
    }

    private void Advance()
    {
        var counter = _nonce.AsSpan(4);
        _position = checked(_position + 1);
        BinaryPrimitives.WriteInt64BigEndian(counter, _position);
    }
}
