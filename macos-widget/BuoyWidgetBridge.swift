import WidgetKit

/// 用量和配额的快照共用本机接口，时间线各自刷新。
@_cdecl("BuoyWidgetReload")
public func buoyWidgetReload(_ kind: UnsafePointer<CChar>?) {
    guard let kind else { return }
    WidgetCenter.shared.reloadTimelines(ofKind: String(cString: kind))
}
