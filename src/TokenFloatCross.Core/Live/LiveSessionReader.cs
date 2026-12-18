namespace Buoy.Live;

/// <summary>独立实时读取器的兼容入口，桌面应用直接复用 HistoryLogReader.ReadLiveAsync。</summary>
public sealed class LiveSessionReader(string? codexHome = null, string? dshHome = null) : IDisposable
{
    private readonly HistoryLogReader _reader = new(codexHome, dshHome);

    public Task<LiveReadResult> RefreshAsync(long nowMs, bool codexEnabled, bool dshEnabled,
        CancellationToken cancellationToken = default) =>
        _reader.ReadLiveAsync(nowMs, codexEnabled, dshEnabled, cancellationToken);

    public void Dispose() => _reader.Dispose();
}
