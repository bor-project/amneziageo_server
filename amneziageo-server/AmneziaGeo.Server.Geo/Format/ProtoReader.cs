using System.Text;

namespace AmneziaGeo.Server.Geo.Format;

/// <summary>
/// Minimal reader for the protobuf wire format.
/// </summary>
public ref struct ProtoReader
{
    private readonly ReadOnlySpan<byte> _data;
    private readonly bool _strict;
    private int _position;

    /// <summary>
    /// ctor
    /// </summary>
    public ProtoReader(ReadOnlySpan<byte> data)
    {
        _data = data;
        _position = 0;
    }

    /// <summary>
    /// ctor
    /// </summary>
    internal ProtoReader(ReadOnlySpan<byte> data, bool strict) : this(data)
    {
        _strict = strict;
    }

    /// <summary>
    /// True when the whole buffer has been consumed.
    /// </summary>
    public readonly bool End => _position >= _data.Length;

    /// <summary>
    /// Reads the next field tag as its number and wire type.
    /// </summary>
    public (int Field, int WireType) ReadTag()
    {
        var tag = ReadVarint();
        if (_strict && tag is < 8 or > uint.MaxValue)
        {
            throw new InvalidDataException("Malformed protobuf field.");
        }

        return ((int)(tag >> 3), (int)(tag & 0x7));
    }

    /// <summary>
    /// Reads a base-128 varint.
    /// </summary>
    public ulong ReadVarint()
    {
        var value = 0UL;
        var shift = 0;
        while (_position < _data.Length)
        {
            var b = _data[_position++];
            if (_strict && shift == 63 && b > 1)
            {
                throw new InvalidDataException("Malformed protobuf number.");
            }

            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return value;
            }

            shift += 7;
        }

        if (_strict)
        {
            throw new InvalidDataException("Truncated protobuf number.");
        }

        return value;
    }

    /// <summary>
    /// Reads a length-delimited byte slice.
    /// </summary>
    public ReadOnlySpan<byte> ReadBytes()
    {
        var size = ReadVarint();
        if (size > (ulong)(_data.Length - _position))
        {
            throw new InvalidDataException("Malformed protobuf: length-delimited field runs past the buffer.");
        }

        var length = (int)size;
        var slice = _data.Slice(_position, length);
        _position += length;
        return slice;
    }

    /// <summary>
    /// Reads a length-delimited UTF-8 string.
    /// </summary>
    public string ReadString()
    {
        return Encoding.UTF8.GetString(ReadBytes());
    }

    /// <summary>
    /// Skips a field value of the given wire type.
    /// </summary>
    public void Skip(int wireType)
    {
        switch (wireType)
        {
            case 0:
                ReadVarint();
                break;
            case 1:
                _position += 8;
                break;
            case 2:
            {
                if (_strict)
                {
                    ReadBytes();
                    break;
                }

                var length = (int)ReadVarint();
                _position = length < 0 || length > _data.Length - _position
                    ? _data.Length
                    : _position + length;
                break;
            }
            case 5:
                _position += 4;
                break;
            default:
                if (_strict)
                {
                    throw new InvalidDataException("Malformed protobuf wire type.");
                }

                _position = _data.Length;
                break;
        }

        if (_strict && _position > _data.Length)
        {
            throw new InvalidDataException("Truncated protobuf field.");
        }
    }
}
