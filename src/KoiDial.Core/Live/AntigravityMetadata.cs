using System.Text;

namespace KoiDial.Live;

/// <summary>
/// 只读取 Antigravity 统计所需的 protobuf 字段。每个子消息记录边界，
/// 允许直接在只读 SqliteBlob 上跳过提示词、文件和其它大字段。
/// </summary>
internal readonly record struct AntigravityMetadata
{
    private readonly Stream? _stream;
    private readonly long _start;
    private readonly long _end;

    public AntigravityMetadata(Stream stream) : this(stream, 0, stream.Length) { }

    private AntigravityMetadata(Stream stream, long start, long end) =>
        (_stream, _start, _end) = (stream, start, end);

    private static long ReadVarint(Stream stream, long end)
    {
        ulong result = 0;
        for (int shift = 0; shift < 64 && stream.Position < end; shift += 7)
        {
            int value = stream.ReadByte();
            if (value < 0 || (shift == 63 && value > 1)) break;
            result |= (ulong)(value & 127) << shift;
            if (value < 128) return unchecked((long)result);
        }
        throw new InvalidDataException("Invalid protobuf integer");
    }

    internal readonly record struct Field(int Number, long? Value, AntigravityMetadata Bytes);

    public IEnumerable<Field> Fields()
    {
        if (_stream is not { } stream) yield break;
        var next = _start;
        var budget = 4096;
        while (next < _end)
        {
            if (--budget < 0) throw new InvalidDataException("Too many metadata fields");
            stream.Position = next;
            var tag = ReadVarint(stream, _end);
            if (tag is < 8 or > uint.MaxValue) throw new InvalidDataException("Invalid protobuf tag");
            var number = (int)(tag >> 3);
            var wire = tag & 7;
            if (wire == 0)
            {
                var value = ReadVarint(stream, _end);
                next = stream.Position;
                yield return new Field(number, value, default);
                continue;
            }

            var length = wire switch
            {
                1 => 8,
                2 => ReadVarint(stream, _end),
                5 => 4,
                _ => throw new InvalidDataException("Unsupported metadata wire type")
            };
            var start = stream.Position;
            if (length < 0 || length > _end - start) throw new InvalidDataException("Invalid field length");
            next = start + length;
            if (wire == 2) yield return new Field(number, null, new AntigravityMetadata(stream, start, next));
        }
    }

    public AntigravityMetadata Message(int number) =>
        Fields().LastOrDefault(f => f.Number == number && f.Value == null).Bytes;

    public long Integer(int number) =>
        Fields().LastOrDefault(f => f.Number == number && f.Value != null).Value ?? 0;

    public string? Text()
    {
        if (_stream is not { } stream || _end - _start is <= 0 or > 4096) return null;
        stream.Position = _start;
        var bytes = new byte[_end - _start];
        stream.ReadExactly(bytes);
        var text = Encoding.UTF8.GetString(bytes).Trim();
        return text.Length == 0 ? null : text;
    }

    public long? Timestamp()
    {
        var seconds = Integer(1);
        if (seconds is <= 0 or > 253402300799L) return null;
        var nanos = Integer(2);
        return seconds * 1000 + (nanos is >= 0 and < 1_000_000_000 ? nanos / 1_000_000 : 0);
    }

    public IEnumerable<long> PackedIndices()
    {
        if (_stream is not { } stream || _end - _start > 65536) yield break;
        stream.Position = _start;
        while (stream.Position < _end) yield return ReadVarint(stream, _end);
    }
}
