import AppKit
import SwiftUI
import WidgetKit

// 在 macOS 上通过 scripts/check-widget.sh 运行，预览和扩展使用相同的 SwiftUI 视图。
@main
struct WidgetChecks {
    @MainActor static func main() throws {
        let date = Calendar.current.date(from: DateComponents(year: 2026, month: 12, day: 18, hour: 16, minute: 30))!
        let example = UsageSnapshot.preview(at: date)
        let window = ChatGptWindowSnapshot(usedPercent: 91, windowSeconds: 7_200,
                                           resetAtUnixSeconds: Int64(date.timeIntervalSince1970) + 300)
        precondition(window.label == "2 小时")
        precondition(WidgetText.percent(window.remaining(at: date)) == "9%")
        precondition(window.remaining(at: date.addingTimeInterval(300)) == nil)
        precondition(ChatGptWindowSnapshot(usedPercent: nil, windowSeconds: nil, resetAtUnixSeconds: nil)
            .remaining(at: date) == nil)
        precondition(WidgetText.cost(0, requests: 5, unpriced: 5) == "—")
        precondition(WidgetText.cost(12, requests: 5, unpriced: 2).hasPrefix("≥$"))
        let legacy = Data("""
        {"totalTokens":20,"requestCount":2,"averageRpm":1.1,"averageTpm":11.0,
        "updatedAtUnixSeconds":1797571200,"isConfigured":true,"hasError":false,"topModels":[],"costUsd":0}
        """.utf8)
        let root = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: root) }
        let old = root.appendingPathComponent("Buoy")
        let current = root.appendingPathComponent("KoiDial")
        for dir in [old, current] { try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true) }
        try Data().write(to: old.appendingPathComponent("device-id.txt"))
        try legacy.write(to: old.appendingPathComponent("widget-snapshot.json"))
        precondition(cachedData(in: root) == legacy)
        try Data().write(to: current.appendingPathComponent("app-settings.json"))
        precondition(cachedData(in: root) == nil)
        let broken = Data("{}".utf8)
        try broken.write(to: current.appendingPathComponent("widget-snapshot.json"))
        precondition(cachedData(in: root) == broken)
        let cached = KoiDialProvider.entry(live: broken, cache: legacy)
        precondition(cached.fromCache && cached.snapshot?.totalTokens == 20)
        let live = KoiDialProvider.entry(live: legacy, cache: broken)
        precondition(!live.fromCache && live.snapshot?.totalTokens == 20)
        precondition(KoiDialProvider.entry(live: nil, cache: broken).snapshot == nil)
        let fixture = try Data(contentsOf: URL(fileURLWithPath: "artifacts/preview/widget-example.json"))
        let published = try JSONDecoder().decode(UsageSnapshot.self, from: fixture)
        precondition(published.chatgptQuota?.primaryWindow?.usedPercent == 40)
        precondition(published.isFiltered == true && published.topModels.first?.unpricedRequests == 1)
        precondition(published.inputTokens == 21 && published.outputTokens == 2 && published.totalTokens == 23)

        let demo = KoiDialEntry(date: date, snapshot: example)
        try render("widgets", content: VStack(spacing: 16) {
            pair(demo, dark: false)
            pair(demo, quota: true, dark: false)
            pair(demo, dark: true)
            pair(demo, quota: true, dark: true)
        })

        var month = UsageSnapshot(totalTokens: 2_741_927_142, requestCount: 124_017,
            averageRpm: 125.15, averageTpm: 2_780_051, updatedAtUnixSeconds: Int64(date.timeIntervalSince1970),
            isConfigured: true, hasError: false, topModels: [
                UsageModel(model: "Claude Code · anthropic/claude-very-long-model-name-20260501",
                           tokens: 1_741_927_142, requests: 100_000, share: 0.635, costUsd: 821.14),
                UsageModel(model: "Codex · local-model", tokens: 1_000_000_000, requests: 24_017,
                           share: 0.365, costUsd: 0, unpricedRequests: 24_017)
            ], costUsd: 821.14, rangeLabel: "最近 30 天", trendTokens: (1...30).map { Double($0 * 7 % 19) },
            unpricedRequests: 24_017, isFiltered: true)
        month.chatgptQuota = ChatGptQuotaSnapshot(message: "", planName: "Plus",
            primaryWindow: window, secondaryWindow: nil)
        let offline = KoiDialEntry(date: date, snapshot: month, fromCache: true)
        let expired = KoiDialEntry(date: date.addingTimeInterval(301), snapshot: month, fromCache: true)
        let empty = KoiDialEntry(date: date, snapshot: nil)
        try render("widget-states", content: VStack(spacing: 16) {
            pair(offline, dark: false)
            pair(expired, quota: true, dark: true)
            pair(empty, dark: false)
            pair(demo, dark: false, height: 150)
            pair(demo, quota: true, dark: false, height: 150)
        })

        if CommandLine.arguments.contains("--live") {
            let data = try Data(contentsOf: URL(string: "http://127.0.0.1:47821/usage.json")!)
            let current = try JSONDecoder().decode(UsageSnapshot.self, from: data)
            precondition(current.inputTokens != nil && current.outputTokens != nil)
            precondition(current.totalTokens == current.inputTokens! + current.outputTokens!)
            precondition(current.updatedAtUnixSeconds > 0 && !current.hasError)
            print("本机用量快照已成功解码，输入与输出之和正确")
        }
        print("WidgetKit 检查通过")
    }

    @MainActor static func pair(_ entry: KoiDialEntry, quota: Bool = false, dark: Bool, height: CGFloat = 164) -> some View {
        HStack(spacing: 16) {
            ForEach([WidgetFamily.systemSmall, .systemMedium], id: \.self) { size in
                WidgetSurface(size: size) { medium in
                    if quota {
                        ChatGptWidgetView(entry: entry, medium: medium)
                    } else {
                        UsageWidgetView(entry: entry, medium: medium)
                    }
                }
                .frame(width: size == .systemSmall ? height : 2 * height + 16, height: height)
                .background(WidgetBackground(dark: dark))
                .clipShape(RoundedRectangle(cornerRadius: 27, style: .continuous))
            }
        }
        .environment(\.colorScheme, dark ? .dark : .light)
    }

    @MainActor static func render(_ name: String, content: some View) throws {
        let renderer = ImageRenderer(content: content.padding(16)
            .background(Color(red: 0.79, green: 0.83, blue: 0.85)))
        renderer.scale = 2
        guard let image = renderer.cgImage,
              let png = NSBitmapImageRep(cgImage: image).representation(using: .png, properties: [:])
        else { fatalError("预览渲染失败") }
        try png.write(to: URL(fileURLWithPath: "artifacts/preview/\(name).png"))
    }
}
