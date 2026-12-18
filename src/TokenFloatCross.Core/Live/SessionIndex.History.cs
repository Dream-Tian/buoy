using System.Text.Json;
using Buoy.History;
using Buoy.Pricing;

namespace Buoy.Live;

internal sealed partial class SessionIndex
{
    internal DailyUsageSnapshot Snapshot =>
        JsonSerializer.Deserialize<DailyUsageSnapshot>(Get("snapshot")!)!;

    internal void ClearHistory()
    {
        var liveSources = string.Join(",", LiveSources.All.Select((_, index) => "$" + index));
        Execute($"""
            DELETE FROM events WHERE kind IN (0,1);
            DELETE FROM files WHERE json_extract(checkpoint,'$.File.source') IN ({liveSources});
            DELETE FROM dirty;
            DELETE FROM legacy;
            DELETE FROM matched;
            DELETE FROM daily;
            """, LiveSources.All.Cast<object>().ToArray());
        Set("legacy_files", "[]");
        Set("imported_at", "0");
        Set("snapshot", JsonSerializer.Serialize(DailyUsageSnapshot.Empty()));
        ReloadMetadata();
    }

    internal bool ApplyRetention(int retentionDays, long now)
    {
        var cutoff = DailyUsageRetention.CutoffDay(retentionDays, now) is { } date
            ? DailyUsageTime.FormatDay(date) : "";
        if (cutoff == _cutoff) return false;
        if (string.CompareOrdinal(cutoff, _cutoff) < 0)
        {
            // 放宽期限，仍存在的文件下次打开时才重建。已删除文件剩余的有效贡献继续保留。
            _checkpoints = null;
            var liveSources = string.Join(",", LiveSources.All.Select((_, index) => "$" + index));
            Execute($"DELETE FROM files WHERE json_extract(checkpoint,'$.File.source') IN ({liveSources})",
                LiveSources.All.Cast<object>().ToArray());
        }
        else
        {
            Execute("""
                DELETE FROM events WHERE kind<>2 AND day<$0;
                DELETE FROM daily WHERE day<$0;
                DELETE FROM dirty WHERE day<$0;
                DELETE FROM matched WHERE day<$0;
                DELETE FROM legacy WHERE day<$0;
                """, cutoff);
        }
        Set("cutoff", cutoff);
        _cutoff = cutoff;
        return true;
    }

    internal DailyUsageRefreshResult Summarize(IReadOnlyList<HistoryFileCursor> files, int candidates,
        long malformed, PriceTable prices, int retention, long now, bool force, CancellationToken ct)
    {
        var previous = Snapshot;
        var changedDays = Strings("SELECT day FROM dirty").ToArray();
        if (!force && changedDays.Length == 0 && previous.RetentionDays == retention
            && previous.Files.SequenceEqual(files) && candidates == files.Count)
            return new DailyUsageRefreshResult(false, 0, 0, previous);

        foreach (var day in changedDays)
        {
            ct.ThrowIfCancellationRequested();
            // 第一份已成功提交的响应拥有 key。文件消失时仍参与日报，重写时由其它副本接替。
            var current = DailyUsageAggregator.Aggregate(
                Strings("""
                    SELECT e.data FROM events e WHERE e.day=$0 AND e.kind=0 AND NOT EXISTS
                    (SELECT 1 FROM events other WHERE other.kind=0 AND other.id=e.id AND other.rowid<e.rowid)
                    """, day).Select(s => JsonSerializer.Deserialize<LiveResponse>(s)!), prices);

            if (Scalar("SELECT rows_json FROM legacy WHERE day=$0", day) is string json)
            {
                var legacy = JsonSerializer.Deserialize<DailyUsageRow[]>(json)!;
                var matched = DailyUsageAggregator.Aggregate(
                    Strings("SELECT data FROM matched WHERE day=$0", day)
                        .Select(s => JsonSerializer.Deserialize<LiveResponse>(s)!), prices);
                // 已精确还原的日期无需永久保留一整套迁移对照表。
                if (legacy.SequenceEqual(matched))
                    Execute("DELETE FROM legacy WHERE day=$0; DELETE FROM matched WHERE day=$0", day);
                else
                    current = ReconcileMigration(current, legacy, matched);
            }

            if (current.Count == 0) Execute("DELETE FROM daily WHERE day=$0", day);
            else Execute("INSERT OR REPLACE INTO daily VALUES($0,$1)", day, JsonSerializer.Serialize(current));
        }

        Execute("DELETE FROM dirty");
        var rows = Strings("SELECT rows_json FROM daily ORDER BY day")
            .SelectMany(json => JsonSerializer.Deserialize<DailyUsageRow[]>(json)!).ToArray();
        var snapshot = new DailyUsageSnapshot(DailyUsageStore.SchemaVersion, now, retention, rows, files);
        Set("snapshot", JsonSerializer.Serialize(snapshot));
        return new DailyUsageRefreshResult(true, candidates, malformed, snapshot);
    }

    // v1 只有日报，没有原始请求键。保留旧表中无法从旧文件前缀还原的部分，
    // 而新请求始终独立累加。没有任何原始日志也能完整保留那一天。
    private static IReadOnlyList<DailyUsageRow> ReconcileMigration(IReadOnlyList<DailyUsageRow> current,
        IReadOnlyList<DailyUsageRow> legacy, IReadOnlyList<DailyUsageRow> matched)
    {
        var rows = current.ToDictionary(r => (r.SourceId, r.Model));
        var covered = matched.ToDictionary(r => (r.SourceId, r.Model));
        foreach (var old in legacy)
        {
            var key = (old.SourceId, old.Model);
            covered.TryGetValue(key, out var m);
            rows.TryGetValue(key, out var c);
            if (m == old) continue;
            long Sum(long stored, long? known, long? fresh) =>
                Math.Max(0, stored - (known ?? 0)) + (fresh ?? 0);
            rows[key] = old with
            {
                Requests = Sum(old.Requests, m?.Requests, c?.Requests),
                InputTokens = Sum(old.InputTokens, m?.InputTokens, c?.InputTokens),
                CachedInputTokens = Sum(old.CachedInputTokens, m?.CachedInputTokens, c?.CachedInputTokens),
                CacheWriteInputTokens = Sum(old.CacheWriteInputTokens, m?.CacheWriteInputTokens, c?.CacheWriteInputTokens),
                OutputTokens = Sum(old.OutputTokens, m?.OutputTokens, c?.OutputTokens),
                ReasoningTokens = Sum(old.ReasoningTokens, m?.ReasoningTokens, c?.ReasoningTokens),
                MeasuredOutputTokens = Sum(old.MeasuredOutputTokens, m?.MeasuredOutputTokens, c?.MeasuredOutputTokens),
                MeasuredMs = Sum(old.MeasuredMs, m?.MeasuredMs, c?.MeasuredMs),
                CostMicroUsd = Sum(old.CostMicroUsd, m?.CostMicroUsd, c?.CostMicroUsd),
                UnpricedRequests = Sum(old.UnpricedRequests, m?.UnpricedRequests, c?.UnpricedRequests)
            };
        }
        return rows.Values.OrderBy(r => r.SourceId, StringComparer.Ordinal)
            .ThenBy(r => r.Model, StringComparer.Ordinal).ToArray();
    }
}
