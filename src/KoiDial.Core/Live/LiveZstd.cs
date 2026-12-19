using System.Buffers.Binary;
using ZstdSharp;
using ZstdSharp.Unsafe;

namespace KoiDial.Live;

/// <summary>
/// Zstd 读取辅助：
/// 1) DSH 的 .jsonl.zstd 是「多个独立帧」的追加流，逐帧找边界、逐帧解压；
/// 2) Codex 的 .jsonl.zst 是整份归档，读取时直接整体解压。
/// 坏帧只计 malformed，不抛出到 UI。
/// </summary>
internal static class LiveZstd
{
    public const int MaxFrameOutputBytes = 64 * 1024 * 1024;
    public const int MaxWholeFileDecompressedBytes = 512 * 1024 * 1024;

    private const uint FrameMagic = 0xFD2FB528;
    private const uint SkippableMagic = 0x184D2A50;
    private const uint SkippableMask = 0xFFFFFFF0;

    public enum FrameStatus
    {
        Complete,
        Incomplete,
        Invalid
    }

    public static bool IsZstdMagic(uint value) => value == FrameMagic;

    public static bool IsSkippableMagic(uint value) => (value & SkippableMask) == SkippableMagic;

    /// <summary>当前缓冲是否可能包含一个完整帧。数据不足时返回 Incomplete。</summary>
    public static FrameStatus FindFrame(ReadOnlySpan<byte> data, out int size)
    {
        size = 0;
        if (data.Length < 4)
        {
            return FrameStatus.Incomplete;
        }

        unsafe
        {
            fixed (byte* source = data)
            {
                var result = Methods.ZSTD_findFrameCompressedSize(source, (nuint)data.Length);
                if (Methods.ZSTD_isError(result))
                {
                    return Methods.ZSTD_getErrorCode(result) == ZSTD_ErrorCode.ZSTD_error_srcSize_wrong
                        ? FrameStatus.Incomplete
                        : FrameStatus.Invalid;
                }

                if (result == 0 || result > (nuint)data.Length)
                {
                    return FrameStatus.Invalid;
                }

                size = (int)result;
                return FrameStatus.Complete;
            }
        }
    }

    /// <summary>
    /// 扫描一段从当前文件偏移开始的新字节，把每个完整帧解出来交给 onDecoded，返回消费了多少字节。
    /// 未完整的尾部帧（以及最多 3 个可能是 magic 前缀的字节）不消费，留给下一次读取。
    /// </summary>
    public static int ScanFrameStream(
        ReadOnlySpan<byte> data,
        LiveSpanHandler onDecoded,
        ref long malformedFrames,
        CancellationToken cancellationToken = default,
        Action<int, int>? onFrame = null)
    {
        var position = 0;
        while (position < data.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rest = data[position..];
            if (rest.Length < 4)
            {
                break;
            }

            var magic = BinaryPrimitives.ReadUInt32LittleEndian(rest);
            if (IsZstdMagic(magic) || IsSkippableMagic(magic))
            {
                var status = FindFrame(rest, out var frameSize);
                if (status == FrameStatus.Incomplete)
                {
                    break;
                }

                if (status == FrameStatus.Invalid)
                {
                    malformedFrames++;
                    position++;
                    continue;
                }

                var frame = rest[..frameSize];
                position += frameSize;
                if (IsSkippableMagic(magic))
                {
                    continue;
                }

                onFrame?.Invoke(position - frameSize, position);
                if (!TryDecodeFrame(frame, onDecoded))
                {
                    malformedFrames++;
                }

                continue;
            }

            // 这里不是帧头：丢到下一个可能的 magic 之前。保留最后 3 字节，避免把跨读取边界的 magic 丢掉。
            var nextMagic = IndexOfMagic(rest, 1);
            if (nextMagic < 0)
            {
                malformedFrames++;
                position = data.Length - Math.Min(3, data.Length);
                break;
            }

            malformedFrames++;
            position += nextMagic;
        }

        return position;
    }

    private static int IndexOfMagic(ReadOnlySpan<byte> data, int start)
    {
        for (var i = start; i + 4 <= data.Length; i++)
        {
            var value = BinaryPrimitives.ReadUInt32LittleEndian(data[i..]);
            if (IsZstdMagic(value) || IsSkippableMagic(value))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>解压一个完整帧（帧边界已由 FindFrame 确定）。容量从帧头声明值起，不足时再扩大。</summary>
    public static bool TryDecodeFrame(ReadOnlySpan<byte> frame, LiveSpanHandler onDecoded)
    {
        ReadOnlySpan<byte> output;
        try
        {
            using var decoder = new Decompressor();
            var declared = Decompressor.GetDecompressedSize(frame);
            var capacity = declared is > 0 and <= MaxFrameOutputBytes ? (int)declared : 1024 * 1024;
            if (capacity <= 0)
            {
                capacity = 1024 * 1024;
            }

            while (true)
            {
                try
                {
                    output = decoder.Unwrap(frame, capacity);
                    break;
                }
                catch (Exception exception) when (exception is not OutOfMemoryException && capacity < MaxFrameOutputBytes)
                {
                    capacity = (int)Math.Min(MaxFrameOutputBytes, (long)capacity * 2);
                }
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return false;
        }
        // 解析器的取消或存储异常必须向上传递，不能当成解压失败并跳过该帧。
        onDecoded(output);
        return true;
    }

    /// <summary>整体解压 Codex 的归档 .jsonl.zst；声明大小超过 maxBytes 时放弃，防止一次性占满内存。</summary>
    public static bool TryDecompressWhole(ReadOnlySpan<byte> compressed, long maxBytes, out byte[] decoded)
    {
        decoded = Array.Empty<byte>();
        try
        {
            var declared = Decompressor.GetDecompressedSize(compressed);
            long capacity = declared is > 0 and <= int.MaxValue
                ? (long)declared
                : 1024L * 1024L;
            if (capacity > maxBytes)
            {
                return false;
            }

            using var decoder = new Decompressor();
            while (true)
            {
                try
                {
                    var result = decoder.Unwrap(compressed, (int)capacity);
                    decoded = result.ToArray();
                    return true;
                }
                catch (Exception exception) when (exception is not OutOfMemoryException && capacity < maxBytes)
                {
                    capacity = Math.Min(maxBytes, Math.Min(int.MaxValue, capacity * 2));
                }
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return false;
        }
    }
}
