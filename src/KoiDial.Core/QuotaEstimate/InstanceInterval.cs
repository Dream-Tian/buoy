namespace KoiDial.QuotaEstimate;

/// <summary>一个窗口实例的 cap 区间（单位 micro-USD）；Hi 可以是 +∞。</summary>
public readonly record struct InstanceInterval(long R, double Lo, double Hi, double Dp, long T);
