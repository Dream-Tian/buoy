using System.Diagnostics;
using KoiDial.History;

// 只在临时目录生成模拟快照。比较同一台机器的前后结果，不在 CI 中断言耗时。
var root = Directory.CreateTempSubdirectory("koidial-sync-bench-");
try
{
    foreach (var count in new[] { 1_000, 10_000 })
    {
        var folder = new UsageSyncFolder(root.CreateSubdirectory(count.ToString()).FullName);
        var local = Guid.NewGuid().ToString("N");
        var remote = Guid.NewGuid().ToString("N");
        const long now = 1_797_652_800_000;
        var step = 29L * 86_400_000 / count;
        var spend = Enumerable.Range(0, count).Select(i => new UsageSyncQuotaSpend(
            now - step * i, "gpt-5.4", 15250, 4096, 0, 500, 100)).ToArray();
        var observations = spend.SelectMany(row => new[] { 300, 10080 }.Select(minutes =>
            new UsageSyncQuotaObservation("codex", minutes, 10,
                (row.EndMs / (minutes * 60000L) + 1) * (minutes * 60000L), row.EndMs, "plus"))).ToArray();
        var quota = new UsageSyncQuota(new string('0', 64), spend, observations);
        var sorted = UsageSyncQuotaData.Normalize(quota)!;
        var row = new DailyUsageRow("2026-12-19", "codex", "model-a", 1, 80, 0, 0, 20, 0, 20, 1000, 1, 0);
        folder.PublishAndRead(remote, "Device B", [row with { Model = "model-b" }], 480, now, quota: quota);
        var initial = folder.PublishAndRead(local, "Device A", [row], 480, now, quota: quota);
        var bytes = new FileInfo(Path.Combine(folder.DevicesPath, $"device-{local}.json")).Length;
        Console.WriteLine($"2 devices, {count} responses + {observations.Length} observations, {bytes} bytes/device");
        Validate(initial.Read);
        var revision = initial.Local.Revision;
        void Publish(UsageSyncQuota input, bool change)
        {
            if (change) row = row with { Requests = row.Requests + 1 };
            var result = folder.PublishAndRead(local, "Device A", [row], 480, now + row.Requests, quota: input);
            if (change) revision++;
            if (result.Wrote != change || result.Local.Revision != revision || result.Local.Rows.Single() != row)
                throw new InvalidOperationException("Unexpected snapshot write or revision.");
            Validate(result.Read);
        }

        void Validate(UsageSyncReadResult result)
        {
            if (result.Devices.Count != 2 || result.Warnings.Count != 0 ||
                result.Devices.Any(d => d.Quota?.Spend.Count != count || d.Quota.Observations.Count != observations.Length))
                throw new InvalidOperationException("Incomplete snapshot.");
        }

        Measure("Read, cold", () => Validate(new UsageSyncFolder(folder.RootPath).Read()), 5);
        Measure("Read, unchanged", () => Validate(folder.Read()));
        Measure("PublishAndRead, unchanged (descending)", () => Publish(quota, false));
        Measure("PublishAndRead, unchanged (sorted)", () => Publish(sorted, false));
        Measure("PublishAndRead, local change", () => Publish(sorted, true), 5);
    }
}
finally
{
    root.Delete(recursive: true);
}

// 同一批历史行分别全表扫描和按日索引查询，包含上一段对比，排除 UI 绘图。
var through = new DateOnly(2026, 12, 19);
var rows = Enumerable.Range(0, 730).SelectMany(offset => Enumerable.Range(0, 32).Select(model =>
    new DailyUsageRow(DailyUsageTime.FormatDay(through.AddDays(-offset)), model % 2 == 0 ? "codex" : "claude",
        $"model-{model}", 1, 80, 0, 0, 20, 0, 20, 1000, 1, 0))).ToArray();
var dates = new DailyUsageIndex(rows);
Console.WriteLine($"History: {rows.Length} rows over 730 days");
Measure("Build day index", () => _ = new DailyUsageIndex(rows));
foreach (var length in new[] { 7, 30, 90 })
{
    var start = through.AddDays(1 - length);
    var prevStart = start.AddDays(-length);
    var prevEnd = start.AddDays(-1);
    var current = DailyUsageReports.Build(rows, start, through, "codex");
    var previous = DailyUsageReports.Build(rows, prevStart, prevEnd, "codex");
    if (DailyUsageCsv.Build(current) != DailyUsageCsv.Build(dates.Report(start, through, "codex"))
        || DailyUsageCsv.Build(previous) != DailyUsageCsv.Build(dates.Report(prevStart, prevEnd, "codex")))
        throw new InvalidOperationException("Indexed report differs.");
    Measure($"Build, {length} days + prior period", () =>
    {
        DailyUsageReports.Build(rows, start, through, "codex");
        DailyUsageReports.Build(rows, prevStart, prevEnd, "codex");
    }, 20);
    Measure($"Indexed, {length} days + prior period", () =>
    {
        dates.Report(start, through, "codex");
        dates.Report(prevStart, prevEnd, "codex");
    }, 20);
}

static void Measure(string title, Action run, int count = 10)
{
    run();
    var times = new double[count];
    var bytes = GC.GetAllocatedBytesForCurrentThread();
    for (var i = 0; i < times.Length; i++)
    {
        var started = Stopwatch.GetTimestamp();
        run();
        times[i] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
    }
    bytes = GC.GetAllocatedBytesForCurrentThread() - bytes;
    Array.Sort(times);
    var median = (times[(count - 1) / 2] + times[count / 2]) / 2;
    Console.WriteLine($"  {title,-40}  mean {times.Average(),8:F2} ms  median {median,8:F2} ms  {bytes / (count * 1024d),10:F1} KiB/op");
}
