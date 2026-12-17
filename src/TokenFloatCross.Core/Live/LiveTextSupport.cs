namespace Buoy.Live;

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

    public void Reset()
    {
        _length = 0;
        _discarding = false;
        _atFileStart = true;
    }

    public void Append(ReadOnlySpan<byte> data, LiveSpanHandler onLine)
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
                    var line = _line.AsSpan(start, length - start);
                    if (!LiveJson.IsBlank(line))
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

/// <summary>跨文件响应 key 的「先到先得」集合。文件被截断/改写重读时可释放它先前拥有的键。</summary>
internal sealed class LiveDedupe
{
    private readonly Dictionary<string, string> _owner = new(StringComparer.Ordinal);

    public bool TryClaim(string key, string ownerId)
    {
        if (_owner.ContainsKey(key))
        {
            return false;
        }

        _owner.Add(key, ownerId);
        return true;
    }

    public void ReleaseOwner(string ownerId)
    {
        List<string>? keys = null;
        foreach (var (key, owner) in _owner)
        {
            if (string.Equals(owner, ownerId, StringComparison.Ordinal))
            {
                (keys ??= new List<string>()).Add(key);
            }
        }

        if (keys is null)
        {
            return;
        }

        foreach (var key in keys)
        {
            _owner.Remove(key);
        }
    }
}
