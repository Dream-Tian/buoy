namespace Buoy.Live;

/// <summary>两种会话解析器共用的最小接口，供 Reader 持有和重置。</summary>
internal interface ILiveSessionParser
{
    long MalformedLines { get; }

    void Reset();

    void ApplyLine(ReadOnlySpan<byte> line, Action<LiveResponse> emit);

    LiveAgent Snapshot();
}
