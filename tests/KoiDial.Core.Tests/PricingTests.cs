using KoiDial.Live;
using KoiDial.Pricing;

namespace KoiDial.Core.Tests;

public sealed class PricingTests
{
    [Fact]
    public void Bundled_price_table_loads_and_has_expected_models()
    {
        var table = PriceTable.Bundled;
        Assert.Equal(2, table.Schema);
        Assert.Equal(18, table.Version);
        Assert.Equal("2026-12-24", table.Updated);
        Assert.Equal(217, table.Models.Count);
        Assert.True(table.Models.Count > 200);
        Assert.True(table.Tests.Count > 100);
    }

    [Fact]
    public void Resolver_matches_every_case_shipped_with_the_price_table()
    {
        var table = PriceTable.Bundled;
        var failures = new List<string>();
        foreach (var test in table.Tests)
        {
            var resolution = table.Resolver.Resolve(test.Model, test.Provider);
            var actual = table.Label(resolution);
            if (!string.Equals(actual, test.Expect, StringComparison.Ordinal))
            {
                failures.Add($"{test.Model} [{test.Provider ?? "-"}] => {actual}, expected {test.Expect}");
            }
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    [Fact]
    public void Csv_supplement_models_and_deepseek_1214_alias_are_priced()
    {
        var book = ModelPriceBook.Default;

        // 2026-12-17 CSV：Alibaba 国际 USD 档、Z.AI 国际 USD 档、MiniMax 与 Doubao。
        Assert.Equal("qwen4-max", book.ResolveModelId("qwen4-max", "alibaba"));
        Assert.Equal("qwen3.8-plus", book.ResolveModelId("qwen3.8-plus", "alibaba"));
        Assert.Equal("qwen4-35b-a3b", book.ResolveModelId("qwen4-35b-a3b", "alibaba"));
        Assert.Equal("glm-5.4", book.ResolveModelId("glm-5.4", "zhipu"));
        Assert.Equal("minimax-m4", book.ResolveModelId("minimax-m4", "minimax"));
        Assert.Equal("doubao-seed-2-1-pro", book.ResolveModelId("doubao-seed-2-1-pro", "bytedance"));
        Assert.Equal("doubao-seed-2-1-turbo", book.ResolveModelId("doubao-seed-2.1-turbo", "bytedance"));
        Assert.Equal("doubao-seed-2-1-lite", book.ResolveModelId("doubao-seed-2-1-lite", "bytedance"));

        // 1M uncached input + 1M cached input + 1M output（全部价格为 CSV 的 USD/百万 token 档）。
        Assert.Equal(6_075_000, book.CostMicroUsd("qwen4-max", "alibaba",
            new PriceTokenCounts(2_000_000, CachedInput: 1_000_000, Output: 1_000_000)));
        Assert.Equal(6_060_000, book.CostMicroUsd("glm-5.4", "zhipu",
            new PriceTokenCounts(2_000_000, CachedInput: 1_000_000, Output: 1_000_000)));
        Assert.Equal(1_910_000, book.CostMicroUsd("qwen3.8-plus", "alibaba",
            new PriceTokenCounts(1_000_000, Output: 1_000_000)));
        Assert.Equal(420_000, book.CostMicroUsd("qwen4-35b-a3b", "alibaba",
            new PriceTokenCounts(1_000_000, Output: 1_000_000)));
        Assert.Equal(5_360_000, book.CostMicroUsd("doubao-seed-2-1-pro", "bytedance",
            new PriceTokenCounts(1_000_000, Output: 1_000_000)));
        Assert.Equal(3_900_000, book.CostMicroUsd("minimax-m4", "minimax",
            new PriceTokenCounts(1_000_000, Output: 1_000_000)));

        // DeepSeek 2026-12-14 更新（1214）沿用 deepseek-flash 的同一档价格。
        Assert.Equal("deepseek-flash", book.ResolveModelId("deepseek-v4.1-flash-1214"));
        Assert.Equal("deepseek-flash", book.ResolveModelId("deepseek/deepseek-v4.1-flash-1214"));
        var peakMs = new DateTimeOffset(2026, 12, 17, 8, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        Assert.Equal(300_000, book.CostMicroUsd("deepseek-v4.1-flash-1214", "deepseek",
            new PriceTokenCounts(1_000_000), peakMs));
        Assert.Equal(150_000, book.CostMicroUsd("deepseek-v4.1-flash-1214", "deepseek",
            new PriceTokenCounts(1_000_000), new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds()));
    }

    [Fact]
    public void Costs_an_uncached_response_at_the_list_price()
    {
        // gpt-6.1-sol: $2 input / $10 output per million tokens.
        var table = PriceTable.Bundled;
        var cost = table.CostMicroUsd("gpt-6.1-sol", "openai", new PriceTokenCounts(1_000, 0, 0, 0, 500));
        Assert.Equal(7_000, cost); // $0.002 + $0.005 = $0.007
    }

    [Fact]
    public void Cached_input_is_billed_separately_from_uncached_input()
    {
        // gpt-6.1-sol: $2 input, $0.10 cached input, $10 output.
        var table = PriceTable.Bundled;
        var tokens = new PriceTokenCounts(1_000, CachedInput: 600, Output: 500);
        var cost = table.CostMicroUsd("gpt-6.1-sol", null, tokens);
        // 400 * 2 + 600 * 0.1 + 500 * 10 = 800 + 60 + 5000 = 5860 micro-USD
        Assert.Equal(5_860, cost);
    }

    [Fact]
    public void Long_context_tier_replaces_the_whole_response_price()
    {
        var table = PriceTable.Bundled;
        var below = table.CostMicroUsd("claude-haiku-5-5", "anthropic",
            new PriceTokenCounts(100_000, Output: 0));
        var above = table.CostMicroUsd("claude-haiku-5-5", "anthropic",
            new PriceTokenCounts(100_001, Output: 0));
        Assert.Equal(10_000, below);   // 100k * $0.10/M = $0.01
        Assert.Equal(50_001, above);   // tier at >100k: 100001 * $0.50/M, rounded to micro-USD
    }

    [Fact]
    public void Codex_auto_review_uses_its_short_and_long_context_prices()
    {
        var table = PriceTable.Bundled;
        var highContext = table.Entry("codex-auto-review", "openai");
        Assert.NotNull(highContext);
        Assert.Equal("Codex Auto Review", highContext.Name);

        // 短上下文（输入 ≤272K）：100k 输入中 80k 缓存读、10k 缓存写、500 输出。
        // 10,000×$0.20 + 80,000×$0.02 + 10,000×$0.25 + 500×$1.20 = $0.0067。
        var shortCost = table.CostMicroUsd("codex-auto-review", "openai",
            new PriceTokenCounts(100_000, CachedInput: 80_000, CacheWriteInput: 10_000, Output: 500));
        Assert.Equal(6_700, shortCost);

        // 长上下文（输入 >272K）整条响应改用高档价：
        // 90,000×$0.40 + 200,000×$0.04 + 10,000×$0.50 + 500×$1.80 = $0.0499。
        var longCost = table.CostMicroUsd("codex-auto-review", "openai",
            new PriceTokenCounts(300_000, CachedInput: 200_000, CacheWriteInput: 10_000, Output: 500));
        Assert.Equal(49_900, longCost);

        var boundary = table.CostMicroUsd("codex-auto-review", "openai",
            new PriceTokenCounts(272_000));
        var overBoundary = table.CostMicroUsd("codex-auto-review", "openai",
            new PriceTokenCounts(272_001));
        Assert.Equal(54_400, boundary);
        Assert.Equal(108_800, overBoundary);
    }

    [Fact]
    public void Kimi_k3_2_flash_uses_flat_prices_and_both_cache_write_ttls()
    {
        var table = PriceTable.Bundled;
        var model = table.Entry("kimi-k3.2-flash", "moonshot");
        Assert.NotNull(model);
        Assert.Equal("Kimi K3.2 Flash", model.Name);
        Assert.Equal("kimi-k3.2-flash", ModelPriceBook.Default.ResolveModelId("k3.2-flash"));

        var prices = model.Pricing!.Base.Prices;
        Assert.Equal(300_000, prices.Input);          // $0.30 / M
        Assert.Equal(6_000, prices.CachedInput);      // $0.006 / M，输入价的 2%
        Assert.Equal(300_000, prices.CacheWrite);     // 5 分钟缓存写：$0.30 / M
        Assert.Equal(600_000, prices.CacheWrite1h);   // 1 小时缓存写：$0.60 / M
        Assert.Equal(1_200_000, prices.Output);       // $1.20 / M
        Assert.Empty(model.Pricing.Base.Tiers);

        // 五类混用：700k 未缓存输入 + 200k 缓存读 + 60k 5 分钟缓存写 + 40k 1 小时缓存写 + 100k 输出。
        // 700,000×$0.30 + 200,000×$0.006 + 60,000×$0.30 + 40,000×$0.60 + 100,000×$1.20 = $0.3732。
        var cost = table.CostMicroUsd("kimi-k3.2-flash", "moonshot",
            new PriceTokenCounts(1_000_000, CachedInput: 200_000, CacheWriteInput: 100_000,
                CacheWrite1hInput: 40_000, Output: 100_000));
        Assert.Equal(373_200, cost);
    }

    [Fact]
    public void Free_models_cost_zero_and_unknown_models_have_no_price()
    {
        var table = PriceTable.Bundled;
        var free = table.CostMicroUsd("glm-4.7-flash", null, new PriceTokenCounts(100, 0, 0, 0, 100));
        var unknown = table.CostMicroUsd("not-a-real-model-xyz", null, new PriceTokenCounts(100, 0, 0, 0, 100));
        Assert.Equal(0, free);
        Assert.Null(unknown);
    }

    [Fact]
    public void LiveResponse_overload_uses_the_normalized_token_fields()
    {
        var table = PriceTable.Bundled;
        var response = new LiveResponse(
            "key", "codex", "agent", null, "gpt-6.1-sol",
            StartMs: 1_000, EndMs: 5_000,
            InputTokens: 1_000, CachedInputTokens: 600, CacheWriteInputTokens: 0,
            OutputTokens: 500, ReasoningTokens: 0, FirstContentMs: null, Final: true);
        Assert.Equal(5_860, table.CostMicroUsd(response));
    }

    [Fact]
    public void Off_peak_and_period_prices_are_applied_by_end_time()
    {
        var table = PriceTable.Bundled;
        // deepseek-flash: 2026-09-25 is an off-peak date (prices are half).
        var offPeakMs = new DateTimeOffset(2026, 9, 25, 8, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var regularMs = new DateTimeOffset(2026, 10, 13, 8, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var tokens = new PriceTokenCounts(1_000_000, Output: 0);
        var offPeak = table.CostMicroUsd("deepseek-flash", "deepseek", tokens, offPeakMs);
        var regular = table.CostMicroUsd("deepseek-flash", "deepseek", tokens, regularMs);
        Assert.Equal(150_000, offPeak);  // $0.15/M
        Assert.Equal(300_000, regular); // $0.30/M
    }

    // ------------------------------------------------------------------
    // 任务要求的 ModelPriceBook 公共入口与手算用例
    // ------------------------------------------------------------------

    private static readonly long EndMs =
        new DateTimeOffset(2026, 12, 17, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

    private static LiveResponse Live(
        string? model,
        long input = 0,
        long cached = 0,
        long cacheWrite = 0,
        long output = 0,
        long? endMs = null) =>
        new("k", "codex", "agent", null, model, StartMs: null, EndMs: endMs ?? EndMs,
            InputTokens: input, CachedInputTokens: cached, CacheWriteInputTokens: cacheWrite,
            OutputTokens: output, ReasoningTokens: 0, FirstContentMs: null, Final: true);

    [Fact]
    public void Model_price_book_default_resolves_the_real_models_and_canonical_ids()
    {
        var book = ModelPriceBook.Default;
        Assert.Same(book, ModelPriceBook.Default);

        Assert.True(book.TryResolve("gpt-6.2-sol", out var sol));
        Assert.Equal("gpt-6.2-sol", sol.Id);
        Assert.Equal("openai", sol.Provider);
        Assert.Equal(SpeedMode.Standard, sol.Mode);
        Assert.False(sol.IsFree);

        Assert.True(book.TryResolve("gpt-6.2-astra", out var astra));
        Assert.Equal("gpt-6.2-astra", astra.Id);
        Assert.True(book.TryResolve("gpt-6.1-sol", out var sol61));
        Assert.Equal("gpt-6.1-sol", sol61.Id);

        Assert.Equal("gpt-6.2-sol", book.ResolveModelId("gpt-6.2-sol"));
        Assert.Equal("gpt-6.2-astra", book.ResolveModelId("gpt-6.2-astra"));
        Assert.Equal("gpt-6.1-sol", book.ResolveModelId("gpt-6.1-sol"));
    }

    [Fact]
    public void Model_price_book_hand_calculates_gpt_6_2_sol_below_the_272k_tier()
    {
        var book = ModelPriceBook.Default;
        // 基础档：uncached = 200k − 100k = 100k；cached = 100k；output = 1000。
        // 100,000×2 + 100,000×0.1 + 1,000×10 = 220,000 micro-USD = $0.22。
        var cost = book.CostMicroUsd(Live("gpt-6.2-sol", input: 200_000, cached: 100_000, output: 1_000));
        Assert.Equal(220_000, cost);
    }

    [Fact]
    public void Model_price_book_tier_above_272k_replaces_all_four_price_classes()
    {
        var book = ModelPriceBook.Default;
        // 300k > 272k ⇒ tier：input 4 / cached 0.2 / cacheWrite 5 / output 15。
        // uncached = 300k−100k−50k = 150k ⇒ 600,000 + 20,000 + 250,000 + 15,000 = 885,000 micro-USD = $0.885。
        var cost = book.CostMicroUsd(Live("gpt-6.2-sol",
            input: 300_000, cached: 100_000, cacheWrite: 50_000, output: 1_000));
        Assert.Equal(885_000, cost);

        // above 是严格小于：恰好 272,000 仍是基础档；272,001 才换档。
        Assert.Equal(544_000, book.CostMicroUsd(Live("gpt-6.2-sol", input: 272_000)));
        Assert.Equal(1_088_004, book.CostMicroUsd(Live("gpt-6.2-sol", input: 272_001)));
    }

    [Fact]
    public void Model_price_book_hand_calculates_gpt_6_2_astra()
    {
        var book = ModelPriceBook.Default;
        // input 100k / cached 80k / cacheWrite 10k / output 500 ⇒ uncached 10k。
        // 10,000×8 + 80,000×0.4 + 10,000×10 + 500×40 = 232,000 micro-USD = $0.232。
        var cost = book.CostMicroUsd(Live("gpt-6.2-astra",
            input: 100_000, cached: 80_000, cacheWrite: 10_000, output: 500));
        Assert.Equal(232_000, cost);
    }

    [Fact]
    public void Model_price_book_unknown_is_null_and_free_is_a_real_zero()
    {
        var book = ModelPriceBook.Default;
        Assert.Null(book.CostMicroUsd(Live("not-a-real-model-at-all", input: 1_000, output: 100)));
        Assert.False(book.TryResolve("not-a-real-model-at-all", out var missing));
        Assert.Null(missing);
        Assert.Null(book.ResolveModelId("not-a-real-model-at-all"));

        var free = book.CostMicroUsd(Live("glm-4.7-flash", input: 1_000, output: 100));
        Assert.Equal(0, free);
        Assert.True(book.TryResolve("glm-4.7-flash", out var freeModel));
        Assert.True(freeModel.IsFree);
        Assert.Equal("glm-4.7-flash", freeModel.Id);
        Assert.Equal("glm-4.7-flash", book.ResolveModelId("glm-4.7-flash"));
    }

    [Fact]
    public void Model_price_book_normalizes_case_whitespace_route_suffix_and_aliases()
    {
        var book = ModelPriceBook.Default;
        Assert.Equal("gpt-6.2-sol", book.ResolveModelId("  GPT-6.2-SOL  "));
        Assert.Equal("gpt-6.2-sol", book.ResolveModelId("openai/gpt-6.2-sol"));
        Assert.Equal("deepseek-flash", book.ResolveModelId("deepseek-v4.1-flash-1017"));

        Assert.True(book.TryResolve("gpt-6.2-sol-fast", out var fast));
        Assert.Equal("gpt-6.2-sol", fast.Id);
        Assert.Equal(SpeedMode.Fast, fast.Mode);
        Assert.Equal(4_000, book.CostMicroUsd(Live("gpt-6.2-sol-fast", input: 1_000)));

        Assert.True(book.TryResolve("openai/gpt-6.2-sol-ultrafast", out var ultrafast));
        Assert.Equal("gpt-6.2-sol", ultrafast.Id);
        Assert.Equal(SpeedMode.Ultrafast, ultrafast.Mode);
        // 2026-12-17 在 2027-03-01 之前的 ultrafast 时段价内：$6/M。
        Assert.Equal(6_000, book.CostMicroUsd(Live("openai/gpt-6.2-sol-ultrafast", input: 1_000)));

        // provider 为 freeProviders 的本机模型：TryResolve 仍是“有定价”（free），但无表内规范 id。
        Assert.True(book.TryResolve("qwen3-coder:30b", "ollama", out var localFree));
        Assert.True(localFree.IsFree);
        Assert.Null(localFree.Id);
        Assert.Equal("free", book.ResolveModelId("qwen3-coder:30b", "ollama"));
    }

    [Fact]
    public void Missing_cached_and_cache_write_prices_fall_back_to_input_price()
    {
        var book = ModelPriceBook.Default;
        // gpt-5.5-pro 只有 input=30 / output=180，没有 cachedInput / cacheWrite ⇒ 都回退 30。
        // uncached 80k×30 + cached 10k×30 + cacheWrite 10k×30 + output 1k×180 = 3,180,000 micro-USD。
        var tokens = new PriceTokenCounts(100_000, CachedInput: 10_000, CacheWriteInput: 10_000, Output: 1_000);
        Assert.Equal(3_180_000, book.CostMicroUsd("gpt-5.5-pro", "openai", tokens, EndMs));
    }

    [Fact]
    public void Each_token_class_is_clamped_at_one_hundred_million()
    {
        var book = ModelPriceBook.Default;
        // 基础输入 200M 先触发 >272k 档；uncached 200M 被 clamp 到 100M × tier input 4 = 400,000,000 micro-USD。
        Assert.Equal(400_000_000, book.CostMicroUsd(Live("gpt-6.2-sol", input: 200_000_000)));
        // 没有大输入时不触发 tier；输出 clamp 到 100M × 基础 output 10 = 1,000,000,000 micro-USD。
        Assert.Equal(1_000_000_000, book.CostMicroUsd(Live("gpt-6.2-sol", output: 200_000_000)));
    }
}
