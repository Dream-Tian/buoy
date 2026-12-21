using System.Diagnostics.CodeAnalysis;
using KoiDial.Live;

namespace KoiDial.Pricing;

/// <summary>一次模型名解析的命中结果（规范 id 来自内嵌价格表）。</summary>
/// <param name="Id">价格表中的规范模型 id；本机免费 provider 没有表内条目时可能为 null（此时 IsFree=true）。</param>
/// <param name="Provider">价格表中的 provider。</param>
/// <param name="Name">价格表中的显示名。</param>
/// <param name="Mode">由模型名后缀（-fast / -ultrafast）选中的速度档。</param>
/// <param name="IsFree">是否免费（免费也属于“有定价”，费用为 0，不是 Unknown）。</param>
public sealed record ResolvedModel(
    string? Id,
    string? Provider,
    string? Name,
    SpeedMode Mode,
    bool IsFree)
{
    /// <summary>规范 id 的别名，便于调用方按自己的命名习惯读取。</summary>
    public string? CanonicalId => Id;

    /// <summary>价格表展示标签：id、id fast、id ultrafast、free。</summary>
    public string Label => Id is null
        ? "free"
        : Mode == SpeedMode.Standard ? Id : Id + " " + Mode.Key();
}

/// <summary>
/// KoiDial 的 API 等价价格簿（Agent Speed MIT；价格表 schema 2、version 17、2026-12-21）。
/// 这是 UI / History / QuotaEstimate 的便捷入口：解析模型、判免费/未知、算一条响应的整数 micro-USD 费用。
/// 内部复用 <see cref="PriceTable"/> 与完整的模型规范化；<see cref="Default"/> 从嵌入的 Pricing/prices.json 读取，
/// 资源缺失或 JSON/校验失败会直接抛异常（启动即暴露，不静默当 unknown）。
/// </summary>
public sealed class ModelPriceBook
{
    private static readonly Lazy<ModelPriceBook> DefaultLazy =
        new(static () => new ModelPriceBook(PriceTable.Bundled));

    /// <summary>随程序嵌入的价格表实例，惰性加载；加载失败会抛异常。</summary>
    public static ModelPriceBook Default => DefaultLazy.Value;

    public ModelPriceBook(PriceTable table)
    {
        ArgumentNullException.ThrowIfNull(table);
        Table = table;
    }

    /// <summary>底层价格表（包含 Models / Tests / Normalize / Resolver 等）。</summary>
    public PriceTable Table { get; }

    /// <summary>解析一个 raw 模型名（只传 model，不带 provider；provider/model 形式会取尾段）。</summary>
    public bool TryResolve(string? model, [NotNullWhen(true)] out ResolvedModel? resolved) =>
        TryResolve(model, null, out resolved);

    /// <summary>
    /// 解析 raw 模型名与数据源 provider。支持精确 id、alias、大小写/空白、provider/model 路径、
    /// 常见 cloud 形式、-fast / -ultrafast、日期/modifier 等 Agent Speed 9.2 规范化。
    /// 未知模型返回 false（不会拿相似模型猜价格）。
    /// </summary>
    public bool TryResolve(
        string? model,
        string? provider,
        [NotNullWhen(true)] out ResolvedModel? resolved)
    {
        var resolution = Table.Resolver.Resolve(model, provider);
        if (resolution.Kind == ResolutionKind.Unknown)
        {
            resolved = null;
            return false;
        }

        if (resolution.Index >= 0 && resolution.Index < Table.Models.Count)
        {
            var entry = Table.Models[resolution.Index];
            resolved = new ResolvedModel(entry.Id, entry.Provider, entry.Name, resolution.Mode, entry.IsFree);
            return true;
        }

        // freeProviders（本机 runtime）匹配但没有表内模型条目的情况：有定价（0），只是没有规范 id。
        resolved = new ResolvedModel(null, provider, null, resolution.Mode, IsFree: true);
        return true;
    }

    /// <summary>
    /// raw 模型名 → 价格表规范 id；找不到返回 null，UI 可用它判断“未定价”。
    /// 免费的本机 provider（freeProviders）没有表内 id 时返回 "free"（已定价，费用 0）。
    /// </summary>
    public string? ResolveModelId(string? model, string? provider = null)
    {
        var resolution = Table.Resolver.Resolve(model, provider);
        return resolution.Kind switch
        {
            ResolutionKind.Unknown => null,
            ResolutionKind.Free when resolution.Index < 0 => "free",
            _ => Table.Models[resolution.Index].Id
        };
    }

    /// <summary>更底层的解析结果（Kind / Index / Mode / Reason）。</summary>
    public ModelResolution Resolve(string? model, string? provider = null) =>
        Table.Resolver.Resolve(model, provider);

    /// <summary>
    /// 一条 <see cref="LiveResponse"/> 的 API 等价费用，整数 micro-USD（$1 = 1,000,000）；免费=0，未知/无价=null。
    /// token 口径：uncached = max(0, Input − CachedInput − CacheWriteInput)，四类分别按价；Output 已含 reasoning。
    /// </summary>
    public long? CostMicroUsd(LiveResponse response) => Table.CostMicroUsd(response);

    /// <summary>带显式 token 数、provider、speed fast 标志的同一计价（微 USD）。</summary>
    public long? CostMicroUsd(
        string? model,
        string? provider,
        in PriceTokenCounts tokens,
        long? endMs = null,
        bool fast = false) =>
        Table.CostMicroUsd(model, provider, tokens, endMs, fast);
}
