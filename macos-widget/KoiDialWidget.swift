import Foundation
import SwiftUI
import WidgetKit

// MARK: - 主程序快照

struct UsageModel: Decodable {
    let model: String
    let tokens: Int64
    let requests: Int64
    let share: Double
    let costUsd: Double
    var unpricedRequests: Int64? = nil
}

struct UsageSnapshot: Decodable {
    let totalTokens: Int64
    let requestCount: Int64
    let averageRpm: Double
    let averageTpm: Double
    let updatedAtUnixSeconds: Int64
    let isConfigured: Bool
    let hasError: Bool
    let topModels: [UsageModel]
    let costUsd: Double
    let rangeLabel: String?
    var chatgptQuota: ChatGptQuotaSnapshot?
    var trendTokens: [Double]?
    // 旧版落盘快照没有这些字段，升级后仍可离线查看。
    var inputTokens: Int64?
    var outputTokens: Int64?
    var unpricedRequests: Int64?
    var isFiltered: Bool?

    var rangeText: String { rangeLabel ?? "今日" }

    static func preview(at date: Date) -> UsageSnapshot {
        let now = Int64(date.timeIntervalSince1970)
        return UsageSnapshot(
            totalTokens: 12_840_000, requestCount: 1_246, averageRpm: 1.47, averageTpm: 15_106,
            updatedAtUnixSeconds: now, isConfigured: true, hasError: false,
            topModels: [
                UsageModel(model: "Codex · gpt-5.2", tokens: 7_447_200, requests: 628, share: 0.58, costUsd: 9.12),
                UsageModel(model: "Claude · sonnet-4.5", tokens: 3_723_600, requests: 414, share: 0.29, costUsd: 6.78),
                UsageModel(model: "DSH · deepseek-v3", tokens: 1_669_200, requests: 204, share: 0.13, costUsd: 1.44)
            ],
            costUsd: 17.34, rangeLabel: "今日",
            chatgptQuota: ChatGptQuotaSnapshot(
                message: "", planName: "Plus",
                primaryWindow: ChatGptWindowSnapshot(usedPercent: 32, windowSeconds: 18_000, resetAtUnixSeconds: now + 4_500),
                secondaryWindow: ChatGptWindowSnapshot(usedPercent: 83, windowSeconds: 604_800, resetAtUnixSeconds: now + 192_000)),
            inputTokens: 12_128_800, outputTokens: 711_200)
    }
}

struct ChatGptWindowSnapshot: Decodable {
    let usedPercent: Double?
    let windowSeconds: Int64?
    let resetAtUnixSeconds: Int64?

    var label: String {
        guard var remaining = windowSeconds, remaining > 0 else { return "当前" }
        if remaining == 604_800 { return "每周" }

        let units: [(Int64, String)] = [(86_400, "天"), (3_600, "小时"), (60, "分钟"), (1, "秒")]
        var parts: [String] = []
        for (unitSeconds, unit) in units {
            // 保留常见的「24 小时」表示；多天周期拆分为天和剩余时长。
            if unitSeconds == 86_400 && remaining < 172_800 { continue }
            if remaining >= unitSeconds {
                parts.append("\(remaining / unitSeconds) \(unit)")
                remaining %= unitSeconds
            }
        }
        return parts.joined(separator: " ")
    }

    func remaining(at date: Date) -> Double? {
        if let resetAtUnixSeconds, Double(resetAtUnixSeconds) <= date.timeIntervalSince1970 { return nil }
        guard let usedPercent else { return nil }
        return (100 - min(100, max(0, usedPercent))) / 100
    }

    func resetText(at date: Date) -> String {
        guard let resetAtUnixSeconds else { return "重置时间未知" }
        let reset = Date(timeIntervalSince1970: Double(resetAtUnixSeconds))
        guard reset > date else { return "等待更新" }
        let format = Calendar.current.isDate(reset, inSameDayAs: date) ? "HH:mm" : "M/d HH:mm"
        return WidgetText.date(reset, format) + " 重置"
    }
}

struct ChatGptQuotaSnapshot: Decodable {
    let message: String
    let planName: String?
    let primaryWindow: ChatGptWindowSnapshot?
    let secondaryWindow: ChatGptWindowSnapshot?

    var windows: [ChatGptWindowSnapshot] { [primaryWindow, secondaryWindow].compactMap { $0 } }
}

// MARK: - 时间线

struct KoiDialEntry: TimelineEntry {
    let date: Date
    let snapshot: UsageSnapshot?
    var fromCache = false
}

struct KoiDialProvider: TimelineProvider {
    func placeholder(in context: Context) -> KoiDialEntry {
        let now = Date()
        return KoiDialEntry(date: now, snapshot: .preview(at: now))
    }

    func getSnapshot(in context: Context, completion: @escaping (KoiDialEntry) -> Void) {
        if context.isPreview {
            completion(placeholder(in: context))
        } else {
            load(completion)
        }
    }

    func getTimeline(in context: Context, completion: @escaping (Timeline<KoiDialEntry>) -> Void) {
        load { entry in
            // 即使系统推迟下一次取数，跨日也不能把昨天标为今日，已过期的窗口不能显示旧额度。
            let midnight = Calendar.current.dateInterval(of: .day, for: entry.date)?.end
            let resets = entry.snapshot?.chatgptQuota?.windows.compactMap(\.resetAtUnixSeconds) ?? []
            var dates = Set(resets.map { Date(timeIntervalSince1970: Double($0)) })
            if let midnight { dates.insert(midnight) }
            let refresh = entry.date.addingTimeInterval(entry.snapshot == nil ? 300 : 900)
            let changes = dates.filter { $0 > entry.date && $0 <= refresh }
            let entries = [entry] + changes.sorted().map {
                KoiDialEntry(date: $0, snapshot: entry.snapshot, fromCache: entry.fromCache)
            }
            completion(Timeline(entries: entries, policy: .after(refresh)))
        }
    }

    private func load(_ completion: @escaping (KoiDialEntry) -> Void) {
        let url = URL(string: "http://127.0.0.1:47821/usage.json")!
        let request = URLRequest(url: url, cachePolicy: .reloadIgnoringLocalCacheData, timeoutInterval: 2)
        URLSession.shared.dataTask(with: request) { data, response, _ in
            let live = (response as? HTTPURLResponse)?.statusCode == 200 ? data : nil
            let entry = Self.entry(live: live, cache: cachedData())
            DispatchQueue.main.async { completion(entry) }
        }.resume()
    }

    static func entry(live: Data?, cache: @autoclosure () -> Data?) -> KoiDialEntry {
        let decoder = JSONDecoder()
        if let live, let snapshot = try? decoder.decode(UsageSnapshot.self, from: live) {
            return KoiDialEntry(date: Date(), snapshot: snapshot)
        }
        let saved = cache().flatMap { try? decoder.decode(UsageSnapshot.self, from: $0) }
        return KoiDialEntry(date: Date(), snapshot: saved, fromCache: saved != nil)
    }
}

private func cachedData() -> Data? {
    // 沙盒的 homeDirectoryForCurrentUser 指向扩展容器，主程序在用户的实际主目录写文件。
    guard let home = getpwuid(getuid())?.pointee.pw_dir else { return nil }
    return cachedData(in: URL(fileURLWithPath: String(cString: home))
        .appendingPathComponent("Library/Application Support"))
}

func cachedData(in root: URL) -> Data? {
    // 与主程序使用相同的目录优先级，避免展示另一个配置目录的旧额度。
    let current = root.appendingPathComponent("KoiDial")
    let legacy = root.appendingPathComponent("Buoy")
    let markers = ["app-settings.json", "device-id.txt", "usage-history.sqlite3", "usage-history.json"]
    func hasProfile(_ folder: URL) -> Bool {
        markers.contains { FileManager.default.fileExists(atPath: folder.appendingPathComponent($0).path) }
    }
    let folder = !hasProfile(current) && hasProfile(legacy) ? legacy : current
    return try? Data(contentsOf: folder.appendingPathComponent("widget-snapshot.json"))
}

// MARK: - 共用样式和格式

private extension Color {
    static let koidial = Color(red: 0.0, green: 0.63, blue: 0.56)
}

enum WidgetText {
    static func date(_ date: Date, _ format: String) -> String {
        let formatter = DateFormatter()
        formatter.locale = Locale(identifier: "zh_CN")
        formatter.dateFormat = format
        return formatter.string(from: date)
    }

    static func compact(_ value: Double) -> String {
        let unit: (Double, String) = value >= 100_000_000 ? (100_000_000, "亿") :
            value >= 10_000 ? (10_000, "万") : (1, "")
        let number = value / unit.0
        let decimals = unit.0 == 1 && number >= 100 ? 0 : 2
        return number.formatted(.number.grouping(.never).precision(.fractionLength(0...decimals))) + unit.1
    }

    static func cost(_ amount: Double, requests: Int64, unpriced: Int64?) -> String {
        if let unpriced, unpriced > 0 && unpriced >= requests { return "—" }
        let prefix = (unpriced ?? 0) > 0 ? "≥$" : "$"
        let digits = amount >= 1_000 ? 0 : amount == 0 || amount >= 1 ? 2 : amount >= 0.01 ? 3 : 4
        return prefix + amount.formatted(.number.precision(.fractionLength(digits)))
    }

    static func percent(_ fraction: Double?) -> String {
        guard let fraction else { return "—" }
        let value = max(0, min(1, fraction)) * 100
        if value > 0 && value < 1 { return "<1%" }
        if value < 100 && value > 99 { return ">99%" }
        return "\(Int(value.rounded()))%"
    }
}

struct WidgetSurface<Content: View>: View {
    @Environment(\.widgetFamily) private var family
    @Environment(\.colorScheme) private var scheme

    var size: WidgetFamily? = nil
    @ViewBuilder let content: (Bool) -> Content

    var body: some View {
        content((size ?? family) == .systemMedium)
            .font(.system(size: 12, weight: .medium))
            .monospacedDigit()
            .lineLimit(1)
            .minimumScaleFactor(0.8)
            .padding(.horizontal, 15)
            .padding(.vertical, 14)
            .frame(maxWidth: .infinity, maxHeight: .infinity)
            .containerBackground(for: .widget) {
                WidgetBackground(dark: scheme == .dark)
            }
    }
}

struct WidgetBackground: View {
    let dark: Bool

    var body: some View {
        LinearGradient(
            colors: dark
                ? [Color(red: 0.09, green: 0.18, blue: 0.19), Color(red: 0.10, green: 0.11, blue: 0.13)]
                : [Color(red: 0.90, green: 0.98, blue: 0.96), .white],
            startPoint: .topLeading, endPoint: .bottomTrailing)
    }
}

private struct WidgetHeader: View {
    let symbol: String
    let title: String
    let status: String?
    var filtered = false

    var body: some View {
        HStack(spacing: 5) {
            Image(systemName: filtered ? "line.3.horizontal.decrease.circle.fill" : symbol)
                .foregroundStyle(Color.koidial)
                .widgetAccentable()
                .accessibilityLabel(filtered ? "已筛选" : "")
            Text(title).font(.system(size: 12, weight: .semibold))
                .minimumScaleFactor(0.7)
            if let status {
                Text(status)
                    .font(.system(size: 10.5, weight: .medium))
                    .foregroundStyle(.secondary)
                    .layoutPriority(1)
            }
        }
        .frame(maxWidth: .infinity, alignment: .leading)
    }
}

private struct Notice: View {
    let title: String
    let detail: String

    var body: some View {
        VStack(alignment: .leading, spacing: 5) {
            Text(title).font(.system(size: 16, weight: .semibold))
            Text(detail)
                .font(.system(size: 12))
                .foregroundStyle(.secondary)
                .lineLimit(3)
                .fixedSize(horizontal: false, vertical: true)
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .leading)
    }
}

private struct Meter: View {
    let fraction: Double
    let color: Color

    var body: some View {
        GeometryReader { proxy in
            Capsule().fill(.primary.opacity(0.1))
            Capsule().fill(color)
                .frame(width: proxy.size.width * max(0, min(1, fraction)))
                .widgetAccentable()
        }
        .accessibilityHidden(true)
    }
}

// MARK: - 用量

struct UsageWidgetView: View {
    let entry: KoiDialEntry
    let medium: Bool

    private var title: String {
        guard let snapshot = entry.snapshot else { return "KoiDial 用量" }
        if snapshot.updatedAtUnixSeconds > 0,
           !Calendar.current.isDate(Date(timeIntervalSince1970: Double(snapshot.updatedAtUnixSeconds)), inSameDayAs: entry.date) {
            return "历史 Token"
        }
        let range = medium ? snapshot.rangeText :
            snapshot.rangeText.replacingOccurrences(of: "最近 ", with: "近").replacingOccurrences(of: " 天", with: "天")
        return "\(range) Token"
    }

    private var status: String? {
        guard let data = entry.snapshot, data.updatedAtUnixSeconds > 0 else { return nil }
        if data.hasError { return "刷新失败" }
        return entry.fromCache ? "缓存" : nil
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            WidgetHeader(symbol: "chart.bar.fill", title: title, status: status,
                         filtered: entry.snapshot?.isFiltered == true)
            if let data = entry.snapshot {
                if data.hasError && data.updatedAtUnixSeconds == 0 {
                    Notice(title: "刷新失败", detail: "打开 KoiDial，重新读取用量历史。")
                } else if !data.isConfigured {
                    Notice(title: "未启用来源", detail: "打开 KoiDial，在设置中选择数据来源。")
                } else if data.requestCount == 0 && data.totalTokens == 0 {
                    Notice(title: "暂无请求", detail: data.isFiltered == true ? "当前筛选没有匹配的记录。" : "有新用量后会自动显示。")
                } else if medium {
                    wide(data)
                } else {
                    compact(data)
                }
            } else {
                Notice(title: "等待同步", detail: "打开 KoiDial，读取本机用量历史。")
            }
        }
    }

    private func total(_ data: UsageSnapshot) -> some View {
        Text(data.totalTokens.formatted(.number))
            .font(.system(size: medium ? 27 : 30, weight: .bold, design: .rounded))
            .minimumScaleFactor(0.55)
            .frame(maxWidth: .infinity, alignment: .leading)
            .accessibilityLabel("\(data.totalTokens) Token")
    }

    private func compact(_ data: UsageSnapshot) -> some View {
        VStack(alignment: .leading, spacing: 0) {
            Spacer(minLength: 3)
            total(data)
            Spacer(minLength: 3)
            if let trend = data.trendTokens, trend.count > 1 {
                DailyBars(values: trend).frame(height: 26)
            } else if let first = data.topModels.first {
                VStack(spacing: 5) {
                    HStack(spacing: 4) {
                        Text(first.model).truncationMode(.middle).foregroundStyle(.secondary)
                        Spacer(minLength: 0)
                        Text(WidgetText.percent(first.share)).layoutPriority(1)
                    }
                    .font(.system(size: 11, weight: .medium))
                    Meter(fraction: first.share, color: .koidial).frame(height: 6)
                }
                .accessibilityElement(children: .combine)
            }
            Spacer(minLength: 5)
            HStack(spacing: 6) {
                metric("请求", data.requestCount.formatted())
                Spacer(minLength: 0)
                metric("API 费用", cost(data), alignment: .trailing)
            }
        }
    }

    private func wide(_ data: UsageSnapshot) -> some View {
        VStack(spacing: 0) {
            HStack(spacing: 16) {
                VStack(alignment: .leading, spacing: 5) {
                    total(data)
                    if let trend = data.trendTokens, trend.count > 1 {
                        DailyBars(values: trend).frame(height: 31)
                    } else if let input = data.inputTokens, let output = data.outputTokens {
                        tokenRow("输入", input)
                        tokenRow("输出", output)
                    } else {
                        Text("输入与输出合计").foregroundStyle(.secondary)
                    }
                }
                .frame(maxWidth: .infinity)
                if !data.topModels.isEmpty {
                    ModelList(models: Array(data.topModels.prefix(3)))
                        .frame(maxWidth: .infinity)
                }
            }
            .frame(maxHeight: .infinity)
            Divider()
            ViewThatFits(in: .horizontal) {
                footer(data, compact: false)
                footer(data, compact: true)
            }
            .padding(.top, 8)
        }
    }

    private func footer(_ data: UsageSnapshot, compact: Bool) -> some View {
        HStack(spacing: 3) {
            inlineMetric("请求", compact ? WidgetText.compact(Double(data.requestCount)) : data.requestCount.formatted())
            Spacer(minLength: 0)
            inlineMetric("RPM", WidgetText.compact(data.averageRpm))
            Spacer(minLength: 0)
            inlineMetric("TPM", WidgetText.compact(data.averageTpm))
            Spacer(minLength: 0)
            inlineMetric("费用", cost(data))
        }
        .font(.system(size: compact ? 10.5 : 12, weight: .semibold, design: .rounded))
    }

    private func inlineMetric(_ label: String, _ value: String) -> some View {
        let caption = Text(label).font(.system(size: 10.5, weight: .medium)).foregroundStyle(.secondary)
        return Text("\(caption) \(value)").minimumScaleFactor(0.72)
    }

    private func tokenRow(_ label: String, _ tokens: Int64) -> some View {
        HStack(spacing: 4) {
            Text(label).foregroundStyle(.secondary)
            Spacer(minLength: 0)
            Text(WidgetText.compact(Double(tokens)))
        }
        .font(.system(size: 11.5, weight: .medium))
        .accessibilityElement(children: .combine)
    }

    private func cost(_ data: UsageSnapshot) -> String {
        WidgetText.cost(data.costUsd, requests: data.requestCount, unpriced: data.unpricedRequests)
    }

    private func metric(_ label: String, _ value: String, alignment: HorizontalAlignment = .leading) -> some View {
        VStack(alignment: alignment, spacing: 2) {
            Text(label).font(.system(size: 10.5, weight: .medium)).foregroundStyle(.secondary)
            Text(value).font(.system(size: 15, weight: .semibold, design: .rounded))
                .minimumScaleFactor(0.7)
        }
        .accessibilityElement(children: .combine)
    }
}

private struct ModelList: View {
    let models: [UsageModel]
    private let colors: [Color] = [.koidial, .indigo, .orange]

    var body: some View {
        VStack(spacing: models.count > 2 ? 4 : 9) {
            ForEach(models.indices, id: \.self) { index in
                let model = models[index]
                VStack(spacing: 1) {
                    HStack(spacing: 4) {
                        Text(model.model).truncationMode(.middle)
                        Spacer(minLength: 0)
                        Text(WidgetText.percent(model.share)).fontWeight(.semibold).layoutPriority(1)
                    }
                    .font(.system(size: 11, weight: .medium))
                    HStack(spacing: 6) {
                        Meter(fraction: model.share, color: colors[index]).frame(height: 5)
                        Text(WidgetText.cost(model.costUsd, requests: model.requests, unpriced: model.unpricedRequests))
                            .font(.system(size: 10))
                            .foregroundStyle(.secondary)
                            .layoutPriority(1)
                    }
                }
                .accessibilityElement(children: .combine)
            }
        }
    }
}

private struct DailyBars: View {
    let values: [Double]

    var body: some View {
        GeometryReader { proxy in
            let peak = max(1, values.max() ?? 0)
            HStack(alignment: .bottom, spacing: values.count > 14 ? 1.5 : 3) {
                ForEach(values.indices, id: \.self) { index in
                    RoundedRectangle(cornerRadius: 2)
                        .fill(Color.koidial.opacity(index == values.count - 1 ? 1 : 0.56))
                        .frame(height: max(1, proxy.size.height * max(0, values[index]) / peak))
                }
            }
            .widgetAccentable()
            .frame(maxHeight: .infinity, alignment: .bottom)
        }
        .accessibilityLabel("每日 Token 用量")
        .accessibilityValue(values.map { WidgetText.compact($0) }.joined(separator: "，"))
    }
}

// MARK: - ChatGPT 配额

struct ChatGptWidgetView: View {
    let entry: KoiDialEntry
    let medium: Bool
    private var quota: ChatGptQuotaSnapshot? { entry.snapshot?.chatgptQuota }

    private var title: String {
        guard medium else { return "ChatGPT 剩余" }
        let plan = quota?.planName.flatMap { $0.isEmpty ? nil : " · " + $0 } ?? ""
        return "ChatGPT 剩余额度" + plan
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            WidgetHeader(symbol: "gauge.with.dots.needle.67percent", title: title,
                         status: entry.fromCache ? "缓存" : nil)
            if let quota, !quota.windows.isEmpty {
                let windows = quota.windows
                if medium {
                    HStack(spacing: 0) {
                        ForEach(windows.indices, id: \.self) { index in
                            if index > 0 { Divider().padding(.vertical, 12) }
                            ring(windows[index]).frame(maxWidth: .infinity)
                        }
                    }
                    .padding(.top, 7)
                    .frame(maxHeight: .infinity)
                } else {
                    ForEach(windows.indices, id: \.self) { index in
                        Spacer(minLength: 5)
                        row(windows[index])
                    }
                    if windows.count == 1 { Spacer(minLength: 0) }
                }
            } else if let quota {
                Notice(title: "额度暂不可用", detail: quota.message.isEmpty ? "打开 KoiDial 重新读取额度。" : quota.message)
            } else if entry.snapshot == nil {
                Notice(title: "等待同步", detail: "打开 KoiDial，读取 ChatGPT 额度。")
            } else {
                Notice(title: "未登录", detail: "请在 Codex 中使用 ChatGPT 账号登录。")
            }
        }
    }

    private func color(_ fraction: Double?) -> Color {
        guard let fraction else { return .secondary }
        if fraction <= 0.1 { return .red }
        return fraction <= 0.3 ? .orange : .koidial
    }

    private func ring(_ window: ChatGptWindowSnapshot) -> some View {
        let value = window.remaining(at: entry.date)
        return VStack(spacing: 5) {
            ZStack {
                Circle().stroke(.primary.opacity(0.1), lineWidth: 7)
                if let value, value > 0 {
                    Circle().trim(from: 0, to: value)
                        .stroke(color(value), style: StrokeStyle(lineWidth: 7, lineCap: .round))
                        .rotationEffect(.degrees(-90))
                        .widgetAccentable()
                }
                Text(WidgetText.percent(value))
                    .font(.system(size: 19, weight: .bold, design: .rounded))
            }
            .padding(4)
            .aspectRatio(1, contentMode: .fit)
            .frame(maxHeight: 72)
            Text(window.label).font(.system(size: 12, weight: .semibold))
            Text(window.resetText(at: entry.date)).font(.system(size: 11)).foregroundStyle(.secondary)
        }
        .accessibilityElement(children: .combine)
    }

    private func row(_ window: ChatGptWindowSnapshot) -> some View {
        let value = window.remaining(at: entry.date)
        return VStack(alignment: .leading, spacing: 4) {
            HStack(alignment: .firstTextBaseline) {
                Text(window.label)
                Spacer(minLength: 2)
                Text(WidgetText.percent(value))
                    .font(.system(size: 16, weight: .bold, design: .rounded))
            }
            Meter(fraction: value ?? 0, color: color(value)).frame(height: 6)
            Text(window.resetText(at: entry.date)).font(.system(size: 10.5)).foregroundStyle(.secondary)
        }
        .accessibilityElement(children: .combine)
    }
}

// 保留原有 kind，已放在桌面的组件可直接接收新版时间线。
// 已有组件依赖原来的 kind。类型名、展示名和跳转链接使用新品牌。
struct KoiDialUsageWidget: Widget {
    var body: some WidgetConfiguration {
        StaticConfiguration(kind: "BuoyUsageWidget", provider: KoiDialProvider()) { entry in
            WidgetSurface { medium in
                UsageWidgetView(entry: entry, medium: medium)
            }
            .widgetURL(URL(string: entry.snapshot?.isConfigured == false ? "koidial://settings" : "koidial://show?from=widget"))
        }
        .configurationDisplayName("KoiDial 用量")
        .description("查看所选时段的 Token、请求、模型和 API 等价费用。")
        .supportedFamilies([.systemSmall, .systemMedium])
        .contentMarginsDisabled()
    }
}

struct KoiDialChatGptWidget: Widget {
    var body: some WidgetConfiguration {
        StaticConfiguration(kind: "BuoyChatGptWidget", provider: KoiDialProvider()) { entry in
            WidgetSurface { medium in
                ChatGptWidgetView(entry: entry, medium: medium)
            }
            .widgetURL(URL(string: "koidial://quota?from=widget"))
        }
        .configurationDisplayName("KoiDial ChatGPT 配额")
        .description("查看 ChatGPT 各窗口的剩余额度与重置时间。")
        .supportedFamilies([.systemSmall, .systemMedium])
        .contentMarginsDisabled()
    }
}

#if !WIDGET_TESTS
@main
@MainActor
struct KoiDialWidgetBundle: WidgetBundle {
    var body: some Widget {
        KoiDialUsageWidget()
        KoiDialChatGptWidget()
    }
}
#endif
