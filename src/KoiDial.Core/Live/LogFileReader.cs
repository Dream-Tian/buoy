using System.Security.Cryptography;
using System.Text;
using KoiDial.History;
using KoiDial.Usage;

namespace KoiDial.Live;

// Position 永远停在已提交行的末尾。跨帧的半行只记帧起点和帧内跳过的字节，不落盘文本。
internal sealed record LogCheckpoint(HistoryFileCursor File, long CreatedTicks, string Fingerprint,
    long Position, int Skip, long LineNumber, string? Parser, LiveAgent? Agent, long MalformedFrames,
    long MalformedLines, bool ParentLinkChecked = false);

internal sealed class LogFileReader
{
    private const int SampleLength = 1024;
    // 同一批文件串行读取，复用基础缓冲区。超大压缩帧扩容后的临时数组不跨文件保留。
    private byte[]? _plainBuffer;
    private byte[]? _compressedBuffer;
    internal long BytesRead { get; private set; }
    internal long VerificationBytes { get; private set; }
    internal int Rebuilt { get; private set; }
    internal int Resumed { get; private set; }

    internal static string Hash(string key) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    // 创建时间用于发现同路径替换。再校验文件头和旧文件末尾，防止截断后迅速写回更长的文件。
    private string Fingerprint(FileStream stream, long length)
    {
        Span<byte> sample = stackalloc byte[2 * SampleLength];
        var first = (int)Math.Min(SampleLength, length);
        var last = (int)Math.Min(SampleLength, length - first);
        stream.Position = 0;
        stream.ReadExactly(sample[..first]);
        stream.Position = length - last;
        stream.ReadExactly(sample.Slice(first, last));
        VerificationBytes += first + last;
        return Convert.ToHexString(SHA256.HashData(sample[..(first + last)]));
    }

    internal LogCheckpoint Read(HistoryFileCursor file, long createdTicks, LogCheckpoint? previous,
        SessionIndex index, CancellationToken ct)
    {
        if (file.SourceId == LiveSources.Antigravity)
        {
            var snapshot = AntigravityReader.Read(file.Path, ct);
            index.RemoveFile(file.Path);
            using var databaseWriter = index.CreateWriter(file, false);
            foreach (var response in snapshot.Responses)
                databaseWriter.AddResponse(response, file.Length);
            Rebuilt++;
            return new LogCheckpoint(file, createdTicks, "", 0, 0, 0, null, snapshot.Agent, 0, snapshot.Malformed);
        }

        using var stream = new FileStream(file.Path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
        if (stream.Length < file.Length) throw new EndOfStreamException();
        var compressed = !file.Path.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase);
        var archive = compressed && file.SourceId == LiveSources.Codex;
        var resume = previous != null && !archive && previous.CreatedTicks == createdTicks
            && previous.File.SourceId == file.SourceId && file.Length > previous.File.Length
            && previous.Fingerprint == Fingerprint(stream, previous.File.Length);

        if (!resume)
        {
            index.RemoveFile(file.Path);
            previous = null;
            Rebuilt++;
        }
        else Resumed++;

        long position = previous?.Position ?? 0;
        int skip = previous?.Skip ?? 0;
        long malformed = previous?.MalformedFrames ?? 0;
        long number = previous?.LineNumber ?? 0;
        long lineEnd = position;
        using var writer = index.CreateWriter(file, resume);
        // 旧 API 与实时统计复用一次 JSON 解析。旧投影写入 kind=2，不参与日报聚合。
        var session = Path.GetFileNameWithoutExtension(file.Path);
        void SaveLegacyUsage(System.Text.Json.JsonElement root)
        {
            var source = file.SourceId == LiveSources.WorkBuddyAi
                ? WorkBuddyUsageReader.International : WorkBuddyUsageReader.Domestic;
            if (WorkBuddyUsageReader.ParseUsage(root, session, number, source) is { } usage)
                writer.AddWorkBuddy(usage);
        }

        ILiveSessionParser parser = file.SourceId switch
        {
            LiveSources.Codex => new CodexSessionParser(file.Path, writer.Claim),
            LiveSources.Dsh => new DshSessionParser(file.Path, writer.Claim),
            LiveSources.Claude => new ClaudeSessionParser(file.Path, writer.Claim),
            LiveSources.Qoder => new ClaudeSessionParser(file.Path, writer.Claim, qoder: true),
            LiveSources.Gemini => new GeminiSessionParser(file.Path, writer.Claim),
            LiveSources.Kimi => new KimiSessionParser(file.Path, writer.Claim),
            LiveSources.Grok => new GrokSessionParser(file.Path, writer.Claim),
            LiveSources.Pi => new PiFamilySessionParser(file.Path, writer.Claim, omp: false),
            LiveSources.Omp => new PiFamilySessionParser(file.Path, writer.Claim, omp: true),
            LiveSources.CodeBuddy => new WorkBuddySessionParser(file.Path, file.SourceId),
            LiveSources.WorkBuddy or LiveSources.WorkBuddyAi =>
                new WorkBuddySessionParser(file.Path, file.SourceId) { OnUsage = SaveLegacyUsage },
            LiveSources.CommandCode => new CommandCodeSessionParser(file.Path, writer.Claim),
            _ => throw new NotSupportedException(file.SourceId)
        };
        if (previous?.Parser is { } saved) parser.RestoreState(saved);
        var quota = parser is CodexSessionParser codex ? new CodexQuotaLineScanner(codex) : null;
        var observations = new List<LiveQuotaObservation>();
        var lines = new LiveLineAccumulator();

        Action<LiveResponse> emit = response => writer.AddResponse(response, lineEnd, parser.UpsertsResponses);
        Action<ReadOnlyMemory<byte>> handleLine = HandleLine;
        void HandleLine(ReadOnlyMemory<byte> line)
        {
            ct.ThrowIfCancellationRequested();
            number++;
            parser.ApplyLine(line, emit);
            quota?.Apply(line, observations);
            foreach (var item in observations) writer.AddObservation(item);
            observations.Clear();
        }

        stream.Position = position;
        if (!compressed)
        {
            var buffer = _plainBuffer ??= new byte[64 * 1024];
            while (stream.Position < file.Length)
            {
                ct.ThrowIfCancellationRequested();
                var start = stream.Position;
                var count = (int)Math.Min(buffer.Length, file.Length - start);
                stream.ReadExactly(buffer.AsSpan(0, count));
                BytesRead += count;
                var offset = 0;
                while (offset < count)
                {
                    var chunk = buffer.AsSpan(offset, count - offset);
                    var newline = chunk.IndexOf((byte)'\n');
                    if (newline < 0)
                    {
                        lines.Append(chunk, handleLine);
                        break;
                    }
                    offset += newline + 1;
                    position = lineEnd = start + offset;
                    lines.Append(chunk[..(newline + 1)], handleLine);
                }
            }
            // 兼容没有末尾换行的完整 JSON。半行留给下一次从上个换行重新读取。
            lineEnd = file.Length;
            if (lines.TryFinishJson(handleLine)) position = file.Length;
        }
        else if (archive)
        {
            if (file.Length > int.MaxValue) throw new IOException("Codex archive too large");
            var bytes = new byte[(int)file.Length];
            stream.ReadExactly(bytes);
            BytesRead += bytes.Length;
            lineEnd = position = file.Length;
            if (!LiveZstd.TryDecompressWhole(bytes, LiveZstd.MaxWholeFileDecompressedBytes, out var decoded))
                throw new InvalidDataException("Incomplete Codex archive");
            lines.Append(decoded, handleLine);
            lines.TryFinishJson(handleLine);
        }
        else
        {
            // 逐帧处理，从上次完整行所在帧继续。输入块只保留尚未解压的尾帧。
            var buffer = _compressedBuffer ??= new byte[128 * 1024];
            int pending = 0;
            var frameStart = position;
            var frameEnd = position;
            while (stream.Position < file.Length)
            {
                ct.ThrowIfCancellationRequested();
                if (pending == buffer.Length)
                {
                    if (pending >= 128 * 1024 * 1024) throw new IOException("DSH frame too large");
                    Array.Resize(ref buffer, buffer.Length * 2);
                }
                var start = stream.Position - pending;
                var count = (int)Math.Min(buffer.Length - pending, file.Length - stream.Position);
                stream.ReadExactly(buffer.AsSpan(pending, count));
                BytesRead += count;
                pending += count;
                var consumed = LiveZstd.ScanFrameStream(buffer.AsSpan(0, pending), decoded =>
                {
                    var begin = frameStart == position ? skip : 0;
                    lineEnd = frameEnd;
                    lines.Append(decoded[begin..], handleLine);
                    if (!lines.HasTail)
                    {
                        position = frameEnd;
                        skip = 0;
                    }
                    else
                    {
                        var end = decoded[begin..].LastIndexOf((byte)'\n');
                        if (end < 0) return;
                        position = frameStart;
                        skip = begin + end + 1;
                    }
                }, ref malformed, ct, (a, b) => (frameStart, frameEnd) = (start + a, start + b));
                if (!lines.HasTail) (position, skip) = (start + consumed, 0);
                pending -= consumed;
                if (pending > 0) Buffer.BlockCopy(buffer, consumed, buffer, 0, pending);
            }
            if (pending == 0 && lines.TryFinishJson(handleLine))
                (position, skip) = (file.Length, 0);
        }

        var fingerprint = Fingerprint(stream, file.Length);
        var after = new FileInfo(file.Path);
        if (!after.Exists || after.Length < file.Length || after.CreationTimeUtc.Ticks != createdTicks
            || (after.Length == file.Length && after.LastWriteTimeUtc.Ticks != file.MtimeTicks))
            throw new IOException("Log changed during indexing");

        return new LogCheckpoint(file, createdTicks, fingerprint, position, skip, number,
            parser.SaveState(), parser.Snapshot(), malformed, parser.MalformedLines, ParentLinkChecked: true);
    }
}
