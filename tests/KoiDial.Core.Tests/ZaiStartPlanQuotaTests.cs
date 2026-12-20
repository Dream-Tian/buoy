using System.Text.Json;
using KoiDial.Platform;

namespace KoiDial.Core.Tests;

public sealed class ZaiStartPlanQuotaTests
{
    private const string Marker = "billing/balance 请求完成";

    private static string Record(string providerId = "account:zai-start-plan",
        object? totalUnits = null, object? usedUnits = null, object? remainingUnits = null,
        long serverTime = 1_797_745_305, long expiresAt = 1_797_814_800,
        string planName = "ZCODE WEEKEND BUILD", string model = "GLM-5.4")
    {
        if (totalUnits is null && usedUnits is null && remainingUnits is null)
        {
            totalUnits = 100_000_000d;
            usedUnits = 59_676_725d;
            remainingUnits = 40_323_275d;
        }

        var balance = new Dictionary<string, object?>
        {
            ["show_name"] = model,
            ["unit_type"] = "token",
            ["total_units"] = totalUnits,
            ["used_units"] = usedUnits,
            ["remaining_units"] = remainingUnits,
            ["expires_at"] = expiresAt,
            ["period_end"] = expiresAt,
            ["capabilities"] = new[] { "model:glm-5.4" }
        };
        var response = new
        {
            code = 0,
            providerId,
            payload = new
            {
                code = 0,
                msg = "",
                data = new
                {
                    server_time = serverTime,
                    plans = new[]
                    {
                        new { plan_id = "zcode-v3-start-plan-1218-e38c", name = planName, status = "active" }
                    },
                    balances = new[] { balance }
                }
            }
        };
        return $"[2026-12-20 13:41:09.268] [info] [usage-stats] {Marker} {JsonSerializer.Serialize(response)}";
    }

    private static string LogFile(LiveTestHome home, string date)
    {
        var directory = Path.Combine(home.Root, ".zcode", "v2", "logs");
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, date + ".log");
    }

    [Fact]
    public void Reads_the_latest_start_plan_balance_from_zcode_logs()
    {
        using var home = new LiveTestHome();
        File.WriteAllLines(LogFile(home, "2026-12-19.log"),
        [
            Record(usedUnits: 1d, remainingUnits: 99_999_999d, serverTime: 1_797_600_000),
            "normal line"
        ]);
        File.WriteAllLines(LogFile(home, "2026-12-20.log"),
        [
            "normal line",
            Record(),
            "another line after the record"
        ]);

        var snapshot = new ZaiStartPlanQuotaClient(home.Root).ReadLatest();

        Assert.NotNull(snapshot);
        Assert.Equal("Z.ai", snapshot.ProviderLabel);
        Assert.Equal("ZCODE WEEKEND BUILD", snapshot.PlanName);
        Assert.Equal(1_797_745_305, snapshot.CapturedAtUnixSeconds);
        var bucket = Assert.Single(snapshot.Buckets);
        Assert.Equal("GLM-5.4", bucket.ModelName);
        Assert.Equal("token", bucket.UnitType);
        Assert.Equal(100_000_000d, bucket.TotalUnits);
        Assert.Equal(59_676_725d, bucket.UsedUnits);
        Assert.Equal(40_323_275d, bucket.RemainingUnits);
        Assert.Equal(1_797_814_800, bucket.ExpiresAtUnixSeconds);
        Assert.Equal(59.676725d, bucket.UsedPercent, 6);
        Assert.Equal(40.323275d, bucket.RemainingPercent, 6);
    }

    [Fact]
    public void Returns_null_when_the_logs_directory_does_not_exist()
    {
        using var home = new LiveTestHome();
        Assert.Null(new ZaiStartPlanQuotaClient(home.Root).ReadLatest());
    }

    [Fact]
    public void Ignores_coding_plan_records_and_malformed_lines()
    {
        using var home = new LiveTestHome();
        var codingPlan = Record(providerId: "account:zai-individual-coding-plan");
        File.WriteAllLines(LogFile(home, "2026-12-20.log"),
        [
            codingPlan,
            "[info] billing/balance 请求完成 {not-json",
            "[info] billing/balance 请求完成",
            "[info] billing/balance 请求完成 {}"
        ]);

        Assert.Null(new ZaiStartPlanQuotaClient(home.Root).ReadLatest());
    }

    [Fact]
    public void Parses_bigmodel_start_plan_and_string_numbers()
    {
        using var home = new LiveTestHome();
        var record = Record(providerId: "account:bigmodel-start-plan", totalUnits: "100000000",
            usedUnits: "59676725", remainingUnits: "40323275", model: "GLM-5.4");
        File.WriteAllLines(LogFile(home, "2026-12-20.log"), [record]);

        var snapshot = new ZaiStartPlanQuotaClient(home.Root).ReadLatest();

        Assert.NotNull(snapshot);
        Assert.Equal("BigModel", snapshot.ProviderLabel);
        var bucket = Assert.Single(snapshot.Buckets);
        Assert.Equal(100_000_000d, bucket.TotalUnits);
        Assert.Equal(59_676_725d, bucket.UsedUnits);
        Assert.Equal(40_323_275d, bucket.RemainingUnits);
    }

    [Fact]
    public void Missing_one_balance_side_is_derived_from_the_others()
    {
        var line = Record(totalUnits: 100_000_000d, usedUnits: null, remainingUnits: 40_323_275d);
        Assert.True(ZaiStartPlanQuotaClient.TryParseLine(line, out var snapshot));
        var bucket = Assert.Single(snapshot!.Buckets);
        Assert.Equal(59_676_725d, bucket.UsedUnits);
        Assert.Equal(40_323_275d, bucket.RemainingUnits);
    }

    [Fact]
    public void Falls_back_to_the_log_timestamp_when_server_time_is_missing()
    {
        // 把 data.server_time 去掉，确认用行首时间兜底。
        var withoutServerTime = Record().Replace("\"server_time\":1797745305,", string.Empty);
        Assert.True(ZaiStartPlanQuotaClient.TryParseLine(withoutServerTime, out var snapshot));
        var loggedAt = new DateTime(2026, 12, 20, 13, 41, 9, 268, DateTimeKind.Local);
        Assert.Equal(new DateTimeOffset(loggedAt).ToUnixTimeSeconds(), snapshot!.CapturedAtUnixSeconds);
    }

    [Fact]
    public void Remaining_falls_back_to_period_end_when_expires_at_is_missing()
    {
        var json = Record().Replace("\"expires_at\":1797814800", "\"expires_at\":0");
        Assert.True(ZaiStartPlanQuotaClient.TryParseLine(json, out var snapshot));
        Assert.Equal(1_797_814_800, Assert.Single(snapshot!.Buckets).ExpiresAtUnixSeconds);
    }

    [Fact]
    public void Non_start_plan_provider_without_provider_id_is_rejected()
    {
        var json = Record().Replace("\"providerId\":\"account:zai-start-plan\",", string.Empty);
        Assert.False(ZaiStartPlanQuotaClient.TryParseLine(json, out _));
    }

}
