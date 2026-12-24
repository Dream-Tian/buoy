using System.Globalization;
using System.Text.Json;
using KoiDial.Live;

namespace KoiDial.Pricing;

/// <summary>
/// KoiDial 的 API 等价价格表：基于 Agent Speed（MIT）的 prices-schema-2.json（v15），
/// 并经 2026-12-17 的本地补充、别名修正、2026-12-21 的 Codex Auto Review 定价与
/// 2026-12-24 的 Kimi K3.2 Flash 定价；schema 2、version 18、updated 2026-12-24。
/// 口径见其 METRICS 9。
/// 价格用整数 micro-USD / 百万 token 保存，避免浮点误差。
/// </summary>
public sealed class PriceTable
{
    public const string BundledResourceName = "KoiDial.Pricing.prices.json";
    public const int SupportedSchema = 2;

    private static readonly Lazy<PriceTable> BundledLazy = new(LoadBundled);

    private PriceTable(
        int schema,
        int version,
        string updated,
        IReadOnlyDictionary<string, PriceProvider> providers,
        PriceNormalization normalize,
        IReadOnlyList<PriceModel> models,
        IReadOnlyList<UnknownModelRule> unknown,
        IReadOnlyList<PriceTableTest> tests)
    {
        Schema = schema;
        Version = version;
        Updated = updated;
        Providers = providers;
        Normalize = normalize;
        Models = models;
        Unknown = unknown;
        Tests = tests;
        Resolver = new ModelResolver(normalize, models, unknown);
    }

    /// <summary>随程序内置的价格表（schema 2、version 18、updated 2026-12-24）。</summary>
    public static PriceTable Bundled => BundledLazy.Value;

    public int Schema { get; }
    public int Version { get; }
    public string Updated { get; }
    public IReadOnlyDictionary<string, PriceProvider> Providers { get; }
    public PriceNormalization Normalize { get; }
    public IReadOnlyList<PriceModel> Models { get; }
    public IReadOnlyList<UnknownModelRule> Unknown { get; }
    public IReadOnlyList<PriceTableTest> Tests { get; }
    public ModelResolver Resolver { get; }

    /// <summary>一条响应在官方 API 列表价下的费用（整数 micro-USD）；免费为 0，未知为 null。</summary>
    public long? CostMicroUsd(
        string? model,
        string? provider,
        in PriceTokenCounts tokens,
        long? endMs = null,
        bool fast = false)
    {
        var resolution = Resolver.Resolve(model, provider);
        if (resolution.Kind == ResolutionKind.Free)
        {
            return 0;
        }

        if (resolution.Kind == ResolutionKind.Unknown
            || resolution.Index < 0
            || resolution.Index >= Models.Count)
        {
            return null;
        }

        var pricing = Models[resolution.Index].PricingFor(endMs, resolution.ModeFor(fast));
        return pricing is null ? null : ResponseCost.MicroUsd(ResponseCost.PicoUsd(tokens, pricing).Pico);
    }

    /// <summary>
    /// 用 <see cref="LiveResponse"/> 的 token 字段算一条响应的 API 等价费用。
    /// LiveResponse 没带 provider / fast / 1h cache-write 信息，因此这些都按 0/false 处理。
    /// </summary>
    public long? CostMicroUsd(LiveResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        var tokens = new PriceTokenCounts(
            response.InputTokens,
            response.CachedInputTokens,
            response.CacheWriteInputTokens,
            0,
            response.OutputTokens,
            response.ReasoningTokens);
        return CostMicroUsd(response.Model, null, tokens, response.EndMs, fast: false);
    }

    /// <summary>按解析结果找模型条目；免费模型和"没有该速度档价格"的已解析模型都可能返回同一个条目。</summary>
    public PriceModel? Entry(string? model, string? provider)
    {
        var index = Resolver.Resolve(model, provider).Index;
        return index >= 0 && index < Models.Count ? Models[index] : null;
    }

    public string Label(ModelResolution resolution) => resolution.Kind switch
    {
        ResolutionKind.Priced => resolution.Mode == SpeedMode.Standard
            ? Models[resolution.Index].Id
            : Models[resolution.Index].Id + " " + resolution.Mode.Key(),
        ResolutionKind.Free => "free",
        _ => "unknown",
    };

    public static PriceTable Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return Parse(document.RootElement);
    }

    public static PriceTable Load(ReadOnlySpan<byte> utf8)
    {
        using var document = JsonDocument.Parse(utf8.ToArray());
        return Parse(document.RootElement);
    }

    private static PriceTable LoadBundled()
    {
        using var stream = typeof(PriceTable).Assembly.GetManifestResourceStream(BundledResourceName)
            ?? throw new InvalidOperationException("内置价格表资源没有嵌入：" + BundledResourceName);
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        var table = Load(memory.ToArray().AsSpan());
        if (table.Schema != SupportedSchema)
        {
            throw new InvalidOperationException($"内置价格表 schema 应为 {SupportedSchema}，实际 {table.Schema}");
        }

        return table;
    }

    private static PriceTable Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new FormatException("价格表根节点不是对象");
        }

        var schema = root.TryGetProperty("schema", out var schemaEl) ? schemaEl.GetInt32() : 1;
        if (schema is < 1 or > SupportedSchema)
        {
            throw new NotSupportedException($"不支持的价格表 schema：{schema}");
        }

        var version = root.GetProperty("version").GetInt32();
        var updated = root.TryGetProperty("updated", out var updatedEl) ? updatedEl.GetString() ?? string.Empty : string.Empty;

        var providers = new Dictionary<string, PriceProvider>(StringComparer.Ordinal);
        if (root.TryGetProperty("providers", out var providersEl) && providersEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var item in providersEl.EnumerateObject())
            {
                var name = item.Value.TryGetProperty("name", out var n) ? n.GetString() ?? item.Name : item.Name;
                var url = item.Value.TryGetProperty("url", out var u) ? u.GetString() ?? string.Empty : string.Empty;
                providers[item.Name] = new PriceProvider(name, url);
            }
        }

        var normalize = root.TryGetProperty("normalize", out var normalizeEl)
            ? ParseNormalization(normalizeEl)
            : EmptyNormalization;

        var models = new List<PriceModel>();
        if (root.TryGetProperty("models", out var modelsEl) && modelsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in modelsEl.EnumerateArray())
            {
                models.Add(ParseModel(item));
            }
        }

        var unknown = new List<UnknownModelRule>();
        if (root.TryGetProperty("unknown", out var unknownEl) && unknownEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in unknownEl.EnumerateArray())
            {
                var isPrefix = item.TryGetProperty("match", out var match) && match.GetString() == "prefix";
                var value = item.GetProperty("value").GetString() ?? string.Empty;
                var reason = item.TryGetProperty("reason", out var r) ? r.GetString() ?? string.Empty : string.Empty;
                unknown.Add(new UnknownModelRule(isPrefix, value, reason));
            }
        }

        var tests = new List<PriceTableTest>();
        if (root.TryGetProperty("tests", out var testsEl) && testsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in testsEl.EnumerateArray())
            {
                tests.Add(new PriceTableTest(
                    item.TryGetProperty("model", out var m) ? m.GetString() : null,
                    item.TryGetProperty("provider", out var p) ? p.GetString() : null,
                    item.GetProperty("expect").GetString() ?? string.Empty));
            }
        }

        return new PriceTable(schema, version, updated, providers, normalize, models, unknown, tests);
    }

    private static PriceModel ParseModel(JsonElement model)
    {
        var isFree = model.TryGetProperty("free", out var freeEl) && freeEl.ValueKind == JsonValueKind.True;
        var pricing = isFree ? null : ParseModelPricing(model);
        var periods = ParsePeriods(model);
        var fast = TryParseModePricing(model, "fast");
        var ultrafast = TryParseModePricing(model, "ultrafast");
        var aliases = ParseStringList(model, "aliases");

        return new PriceModel(
            model.GetProperty("id").GetString() ?? string.Empty,
            model.TryGetProperty("provider", out var providerEl) ? providerEl.GetString() ?? string.Empty : string.Empty,
            model.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? string.Empty : string.Empty,
            model.TryGetProperty("status", out var statusEl) ? statusEl.GetString() ?? string.Empty : string.Empty,
            isFree,
            pricing,
            periods,
            fast,
            ultrafast,
            aliases,
            model.TryGetProperty("source", out var sourceEl) ? sourceEl.GetString() ?? string.Empty : string.Empty,
            model.TryGetProperty("checked", out var checkedEl) ? checkedEl.GetString() ?? string.Empty : string.Empty,
            model.TryGetProperty("note", out var noteEl) ? noteEl.GetString() : null);
    }

    private static ModelPricing ParseModelPricing(JsonElement element)
    {
        var pricing = ParseTiered(element);
        OffPeakRule? offPeak = null;
        if (element.TryGetProperty("offPeak", out var offPeakEl) && offPeakEl.ValueKind == JsonValueKind.Object)
        {
            offPeak = ParseOffPeak(offPeakEl);
        }

        return new ModelPricing(pricing, offPeak);
    }

    private static TieredPrices ParseTiered(JsonElement element)
    {
        if (!element.TryGetProperty("prices", out var pricesEl) || pricesEl.ValueKind != JsonValueKind.Object)
        {
            throw new FormatException("价格表条目缺少 prices");
        }

        var prices = ParsePriceSet(pricesEl);
        var tiers = new List<PriceTier>();
        if (element.TryGetProperty("tiers", out var tiersEl) && tiersEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var tier in tiersEl.EnumerateArray())
            {
                var above = tier.GetProperty("above").GetInt64();
                tiers.Add(new PriceTier(above, ParsePriceSet(tier)));
            }
        }

        return new TieredPrices(prices, tiers);
    }

    private static PriceSet ParsePriceSet(JsonElement element)
    {
        var input = ParsePrice(element, "input", -1);
        var output = ParsePrice(element, "output", -1);
        if (input < 0 || output < 0)
        {
            throw new FormatException("价格条目必须包含 input 和 output");
        }

        var cached = ParsePrice(element, "cachedInput", input);
        var cacheWrite = ParsePrice(element, "cacheWrite", input);
        var cacheWrite1h = ParsePrice(element, "cacheWrite1h", cacheWrite);
        return new PriceSet(input, cached, cacheWrite, cacheWrite1h, output);
    }

    private static long ParsePrice(JsonElement element, string name, long defaultValue)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return defaultValue;
        }

        var usdPerMillion = value.GetDecimal();
        if (usdPerMillion < 0)
        {
            throw new FormatException(name + " 不能是负数");
        }

        return (long)decimal.Round(usdPerMillion * 1_000_000m, 0, MidpointRounding.AwayFromZero);
    }

    private static IReadOnlyList<PricePeriod> ParsePeriods(JsonElement element)
    {
        var result = new List<PricePeriod>();
        if (!element.TryGetProperty("periods", out var periodsEl) || periodsEl.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var item in periodsEl.EnumerateArray())
        {
            long? from = null;
            long? to = null;
            if (item.TryGetProperty("from", out var fromEl))
            {
                from = UtcDay.InstantMs(fromEl.GetString()) ?? throw new FormatException("periods.from 无效");
            }

            if (item.TryGetProperty("to", out var toEl))
            {
                to = UtcDay.InstantMs(toEl.GetString()) ?? throw new FormatException("periods.to 无效");
            }

            result.Add(new PricePeriod(from, to, ParseModelPricing(item)));
        }

        return result;
    }

    private static ModePricing? TryParseModePricing(JsonElement model, string name)
    {
        if (!model.TryGetProperty(name, out var modeEl) || modeEl.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return new ModePricing(ParseTiered(modeEl), ParsePeriods(modeEl));
    }

    private static OffPeakRule ParseOffPeak(JsonElement element)
    {
        var windows = new List<(int Start, int End)>();
        if (element.TryGetProperty("peakUtc", out var windowsEl) && windowsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in windowsEl.EnumerateArray())
            {
                var text = item.GetString() ?? string.Empty;
                var dash = text.IndexOf('-');
                if (dash > 0
                    && TryParseClock(text[..dash], out var start)
                    && TryParseClock(text[(dash + 1)..], out var end)
                    && start < end)
                {
                    windows.Add((start, end));
                }
            }
        }

        var weekdays = new HashSet<int>();
        if (element.TryGetProperty("peakWeekdays", out var weekdaysEl) && weekdaysEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in weekdaysEl.EnumerateArray())
            {
                weekdays.Add(item.GetInt32());
            }
        }

        var dates = new HashSet<string>(StringComparer.Ordinal);
        foreach (var date in ParseStringList(element, "offPeakDates"))
        {
            dates.Add(date);
        }

        return new OffPeakRule(windows, weekdays, dates, ParseTiered(element));
    }

    private static bool TryParseClock(string text, out int minutes)
    {
        minutes = 0;
        var parts = text.Split(':');
        if (parts.Length != 2
            || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var hour)
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var minute))
        {
            return false;
        }

        minutes = hour * 60 + minute;
        return hour is >= 0 and <= 24 && minute is >= 0 and < 60 && minutes <= 24 * 60;
    }

    private static PriceNormalization ParseNormalization(JsonElement normalize)
    {
        return new PriceNormalization(
            ParseStringList(normalize, "freeProviders"),
            ParseStringList(normalize, "cloudSuffixes"),
            ParseStringList(normalize, "bedrockRegions"),
            ParseStringList(normalize, "bedrockVendors"),
            ParseStringList(normalize, "freeSuffixes"),
            ParseStringList(normalize, "variantSuffixes"),
            ParseStringList(normalize, "fastSuffixes"),
            ParseStringList(normalize, "ultrafastSuffixes"),
            ParseRewrites(normalize),
            ParseStringList(normalize, "dateSuffixPrefixes"),
            ParseModifiers(normalize),
            ParseStringList(normalize, "dotHyphenPrefixes"));
    }

    private static IReadOnlyList<string> ParseStringList(JsonElement element, string name)
    {
        var result = new List<string>();
        if (element.TryGetProperty(name, out var valueEl) && valueEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in valueEl.EnumerateArray())
            {
                if (item.GetString() is { } text)
                {
                    result.Add(text);
                }
            }
        }

        return result;
    }

    private static IReadOnlyList<(string Prefix, string To)> ParseRewrites(JsonElement normalize)
    {
        var result = new List<(string Prefix, string To)>();
        if (normalize.TryGetProperty("rewrites", out var rewrites) && rewrites.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in rewrites.EnumerateArray())
            {
                result.Add((item.GetProperty("prefix").GetString() ?? string.Empty,
                    item.GetProperty("to").GetString() ?? string.Empty));
            }
        }

        return result;
    }

    private static IReadOnlyList<(string Prefix, IReadOnlyList<string> Suffixes)> ParseModifiers(JsonElement normalize)
    {
        var result = new List<(string Prefix, IReadOnlyList<string> Suffixes)>();
        if (normalize.TryGetProperty("modifierSuffixes", out var modifiers) && modifiers.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in modifiers.EnumerateArray())
            {
                result.Add((item.GetProperty("prefix").GetString() ?? string.Empty, ParseStringList(item, "suffixes")));
            }
        }

        return result;
    }

    private static readonly PriceNormalization EmptyNormalization = new(
        [], [], [], [], [], [], [], [], [], [], [], []);
}
