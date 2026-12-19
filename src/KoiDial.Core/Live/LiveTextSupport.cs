namespace KoiDial.Live;

/// <summary>ReadOnlySpan&lt;byte&gt; 不能作 Action&lt;T&gt; 的泛型实参，因此自定义一个委托。</summary>
internal delegate void LiveSpanHandler(ReadOnlySpan<byte> data);

/// <summary>把任意切块的 UTF-8 字节拼成完整行（以 \n 结尾）。不完整尾巴留到下一次 Append。</summary>
/// <remarks>单行上限 32 MiB；超长行丢弃直到下一个换行，保留后续行。坏行由解析器自行跳过。</remarks>
internal sealed class LiveLineAccumulator
{
    public const int MaxLineBytes = 32 * 1024 * 1024;
    private byte[] _line = new byte[4096];
    private int _length;
    private bool _discarding;
    private bool _atFileStart = true;

    public bool HasTail => _length > 0 || _discarding;

    public bool TryFinishJson(Action<ReadOnlyMemory<byte>> onLine)
    {
        if (_length == 0 || _discarding) return false;
        try
        {
            using var json = System.Text.Json.JsonDocument.Parse(_line.AsMemory(0, _length),
                new System.Text.Json.JsonDocumentOptions { MaxDepth = 256 });
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }

        Append("\n"u8, onLine);
        return true;
    }

    public void Append(ReadOnlySpan<byte> data, Action<ReadOnlyMemory<byte>> onLine)
    {
        foreach (var value in data)
        {
            if (value == (byte)'\n')
            {
                if (!_discarding)
                {
                    var length = _length;
                    if (length > 0 && _line[length - 1] == (byte)'\r')
                    {
                        length--;
                    }

                    var start = 0;
                    if (_atFileStart && length >= 3 && _line[0] == 0xEF && _line[1] == 0xBB && _line[2] == 0xBF)
                    {
                        start = 3;
                    }

                    _atFileStart = false;
                    var line = _line.AsMemory(start, length - start);
                    if (!LiveJson.IsBlank(line.Span))
                    {
                        onLine(line);
                    }
                }

                _length = 0;
                _discarding = false;
                continue;
            }

            if (_discarding)
            {
                continue;
            }

            if (_length >= MaxLineBytes)
            {
                _length = 0;
                _discarding = true;
                continue;
            }

            if (_length == _line.Length)
            {
                var next = new byte[Math.Min(MaxLineBytes, checked(_line.Length * 2))];
                Buffer.BlockCopy(_line, 0, next, 0, _length);
                _line = next;
            }

            _line[_length++] = value;
        }
    }
}
