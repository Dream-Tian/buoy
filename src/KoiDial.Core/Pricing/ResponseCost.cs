namespace KoiDial.Pricing;

/// <summary>一条响应参与计价的 token 数（缓存读取/写入是 Input 的子集，口径同 Agent Speed METRICS 3.2）。</summary>
public readonly record struct PriceTokenCounts(
    long Input,
    long CachedInput = 0,
    long CacheWriteInput = 0,
    long CacheWrite1hInput = 0,
    long Output = 0,
    long ReasoningOutput = 0)
{
    public long Total => Input + Output;
}

/// <summary>METRICS 9.3 的逐类计费：输入按缓存读取/写入、未缓存输入和输出分开，1h 缓存写入是 cacheWrite 的子集。</summary>
public static class ResponseCost
{
    public const long MaxClassTokens = 100_000_000;

    /// <summary>精确 pico-USD 和命中的 tier（null 表示基础价）。</summary>
    public static (long Pico, int? Tier) PicoUsd(in PriceTokenCounts tokens, TieredPrices pricing)
    {
        var (prices, tier) = pricing.Select(tokens.Input);
        var write = Math.Max(0, tokens.CacheWriteInput);
        var write1h = Math.Min(Math.Max(0, tokens.CacheWrite1hInput), write);
        var cached = Math.Max(0, tokens.CachedInput);
        var uncached = Clamp(Math.Max(0, tokens.Input - cached - write));
        var pico = uncached * prices.Input
                   + Clamp(cached) * prices.CachedInput
                   + Clamp(write - write1h) * prices.CacheWrite
                   + Clamp(write1h) * prices.CacheWrite1h
                   + Clamp(Math.Max(0, tokens.Output)) * prices.Output;
        return (pico, tier);
    }

    /// <summary>pico-USD → micro-USD，四舍五入（价格非负）。</summary>
    public static long MicroUsd(long pico) => (pico + 500_000) / 1_000_000;

    private static long Clamp(long value) => Math.Min(Math.Max(0, value), MaxClassTokens);
}
