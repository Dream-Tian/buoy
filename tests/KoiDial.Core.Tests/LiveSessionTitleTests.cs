using System.Text.Json;
using KoiDial.Live;

namespace KoiDial.Core.Tests;

public sealed class LiveSessionTitleTests : IDisposable
{
    private readonly LiveTestHome _home = new();
    private const string Cache = "storages/session_projcache/sessions/";
    private const string TitleFile = Cache + "session-one.json";
    private const string CodexIndex = "session_index.jsonl";

    public void Dispose() => _home.Dispose();

    private void WriteCodex(string id = "one") =>
        _home.WriteCodex($"sessions/{id}.jsonl", [
            LiveTestHome.CodexMeta(_home.T0, id, "/work/shared-project"),
            LiveTestHome.CodexModernUsage(_home.T0 + 5000, "response-" + id, id, "model", 10, 5)]);

    private void WriteDsh(string id = "session-one") =>
        _home.WriteDsh("sessions/shared-project/session-one/session.v4.jsonl", [
            LiveTestHome.DshHeader(_home.T0, id, "/work/shared-project"),
            LiveTestHome.DshAssistantMessage(_home.T0 + 5000, 1, "dsh-1", "model", 10, 7)]);

    private static string Projection(string? title) =>
        JsonSerializer.Serialize(new { record = new { rows = new { title = new { val = title } } } });

    [Fact]
    public async Task Matches_by_source_and_session_not_project_and_keeps_titles_out_of_serialized_data()
    {
        WriteCodex("session-one");
        WriteCodex("two");
        WriteDsh();
        _home.WriteCodex(CodexIndex, [
            """{"id":"two","thread_name":"另一会话"}""",
            """{"id":"session-one","thread_name":"第一次命名"}""",
            "{broken",
            """{"id":"session-one","thread_name":"  重拟项目\n  名称与图标 "}""",
            """{"id":"session-one","thread_name":"""]);
        _home.WriteDsh(TitleFile, [Projection("实现 Zcode Agent 支持")]);

        using var reader = _home.Reader();
        var read = await reader.RefreshAsync(_home.Now, true, true);
        var frame = new LiveSpeedEngine().Compute(read.Responses, read.Agents, _home.Now, _home.Day);
        var sessions = frame.Sources.SelectMany(s => s.Sessions).ToArray();
        Assert.Equal(3, sessions.Length);
        Assert.Equal("重拟项目 名称与图标", sessions.Single(s => s.Agent is { SourceId: "codex", SessionId: "session-one" }).Agent.SessionTitle);
        Assert.Equal("另一会话", sessions.Single(s => s.Agent.SessionId == "two").Agent.SessionTitle);
        Assert.Equal("实现 Zcode Agent 支持", sessions.Single(s => s.Agent.SourceId == "dsh").Agent.SessionTitle);
        Assert.All(sessions, s => Assert.Equal("shared-project", s.Agent.Project));
        Assert.Equal(17, frame.OutputTokensToday);
        Assert.DoesNotContain("SessionTitle", JsonSerializer.Serialize(read));
    }

    [Fact]
    public async Task Metadata_changes_refresh_even_when_watched_logs_are_idle()
    {
        WriteCodex();
        WriteDsh();
        using var reader = new HistoryLogReader(_home.CodexHome, _home.DshHome, watch: true, userHome: _home.Root);
        var original = await reader.ReadLiveAsync(_home.Now, true, true);
        Assert.All(original.Agents, a => Assert.Null(a.SessionTitle));
        var index = _home.WriteCodex(CodexIndex, ["""{"id":"one","thread_name":"标题"}"""]);
        var metadata = _home.WriteDsh(TitleFile, [Projection("DSH 标题")]);
        var named = await reader.ReadLiveAsync(_home.Now + 5000, true, true);
        Assert.Equal(new[] { "标题", "DSH 标题" }, named.Agents.Select(a => a.SessionTitle));

        _home.AppendLines(index, ["""{"id":"one","thread_name":"改名"}"""], _home.Now + 6000);
        _home.WriteDsh(TitleFile, [Projection("新标题")], _home.Now + 6000);
        var renamed = await reader.ReadLiveAsync(_home.Now + 10000, true, true);
        Assert.Equal(new[] { "改名", "新标题" }, renamed.Agents.Select(a => a.SessionTitle));
        Assert.Equal("标题", named.Agents[0].SessionTitle);
        Assert.Equal(0, reader.LastRead.ContentBytes);
        Assert.Equal(original.Responses, renamed.Responses);

        File.Delete(metadata);
        _home.AppendLines(index, ["""{"id":"one","thread_name":"   "}"""], _home.Now + 11000);
        var cleared = await reader.ReadLiveAsync(_home.Now + 15000, true, true);
        Assert.All(cleared.Agents, a => Assert.Null(a.SessionTitle));
    }

    [Theory]
    [InlineData("{unfinished")]
    [InlineData("""{"record":{"rows":{"title":{"val":123},"turnOutline":{"val":"secret"}}}}""")]
    [InlineData("""{"record":{"rows":{"title":{"val":"  "}}}}""")]
    public async Task Missing_or_invalid_metadata_does_not_expose_messages_or_break_usage(string projection)
    {
        WriteCodex();
        WriteDsh();
        _home.WriteCodex(CodexIndex, ["""{"id":"one","first_user_message":"secret","title":"secret"}"""]);
        _home.WriteDsh(TitleFile, [projection]);
        using var reader = _home.Reader();
        var read = await reader.RefreshAsync(_home.Now, true, true);
        Assert.Equal(2, read.Responses.Count);
        Assert.All(read.Agents, a => Assert.Null(a.SessionTitle));
    }

    [Fact]
    public async Task Dsh_session_id_cannot_reference_a_file_outside_the_cache()
    {
        WriteDsh("../other");
        _home.WriteDsh(TitleFile, [Projection("unrelated")]);
        _home.WriteDsh("storages/session_projcache/other.json", [Projection("not a session")]);
        using var reader = _home.Reader();
        var read = await reader.RefreshAsync(_home.Now, false, true);
        Assert.Null(Assert.Single(read.Agents).SessionTitle);
        Assert.Single(read.Responses);
    }
}
