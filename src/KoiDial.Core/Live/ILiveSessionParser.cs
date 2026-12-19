namespace KoiDial.Live;

/// <summary>两种会话解析器共用的最小接口，供 Reader 持有和重置。</summary>
internal interface ILiveSessionParser
{
    long MalformedLines { get; }

    /// <summary>
    /// true 表示同一 key 的后续记录是更新（Claude 的多行消息、Agent Speed 4.4 的 upsert）：
    /// 用新值覆盖旧事件；false 表示重复 key 直接跳过（Codex / DSH）。
    /// </summary>
    bool UpsertsResponses => false;

    string SaveState();

    void RestoreState(string json);

    /// <summary>同步解析，返回后行缓冲即会被复用。不得保留原始内存或其中的 JSON 元素。</summary>
    void ApplyLine(ReadOnlyMemory<byte> line, Action<LiveResponse> emit);

    LiveAgent Snapshot();
}
