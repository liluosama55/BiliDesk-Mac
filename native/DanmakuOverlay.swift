import AppKit
import AVFoundation
import QuartzCore

struct DanmakuEntry: Decodable {
    var time: Double
    var text: String
    var mode: Int
    var color: UInt32
    var isOwn: Bool? = nil
    var dmid: String? = nil
}
struct DanmakuOptions: Decodable, Equatable {
    var areaPercent: Int
    var opacityPercent: Int
    var fontScalePercent: Int
    var speedLevel: Int
    var colorful: Bool
    var textEffect: String? = nil
    var pillBackground: Bool? = nil
}
struct DanmakuPayload: Decodable {
    var cid: Int64
    var items: [DanmakuEntry]
    var options: DanmakuOptions
}
struct LiveEmoteInfo: Decodable {
    var key: String
    var url: String
    var width: Int? = nil
    var height: Int? = nil
    var isSticker: Bool? = nil
}
struct LiveEmoticonItem: Decodable {
    var emoji: String
    var unique: String
    var url: String
    var width: Int
    var height: Int
    var isSticker: Bool
    var unlocked: Bool
    var unlockHint: String? = nil
}
struct LiveEmoticonPackage: Decodable {
    var id: Int
    var name: String
    var type: Int
    var coverUrl: String
    var items: [LiveEmoticonItem]
}
struct LiveEmoticonsResponse: Decodable {
    var ok: Bool
    var error: String? = nil
    var packages: [LiveEmoticonPackage]? = nil
}
struct LiveSuperChatItem: Decodable, Equatable {
    var id: Int64
    var userName: String
    var userFace: String
    var message: String
    var price: Int
    var startTime: Int64
    var endTime: Int64
    var duration: Int
    var bgColor: String
    var bgBottomColor: String
    var medalName: String? = nil
    var medalLevel: Int? = nil
    var medalColor: UInt32? = nil
}
struct LiveDanmakuItem: Decodable {
    var id: Int64
    var text: String
    var mode: Int
    var color: UInt32
    var userName: String? = nil
    var medalName: String? = nil
    var medalLevel: Int? = nil
    var medalColor: UInt32? = nil
    var isSuperChat: Bool? = nil
    var superChatPrice: Int? = nil
    var stickerUrl: String? = nil
    var stickerWidth: Int? = nil
    var stickerHeight: Int? = nil
    var emotes: [String: LiveEmoteInfo]? = nil
    var userFace: String? = nil
    var scBgColor: String? = nil
    var scBgBottomColor: String? = nil
}
struct LiveRoomSnapshot: Decodable {
    var roomId: Int64
    var anchorName: String
    var anchorFace: String
    var areaName: String
    var roomTitle: String
    var liveStartTime: Int64
    var watchedText: String
}
struct LiveDanmakuBatch: Decodable {
    var nextSeq: Int64
    var connected: Bool
    var status: String
    var items: [LiveDanmakuItem]
    var options: DanmakuOptions
    var room: LiveRoomSnapshot? = nil
    var superChats: [LiveSuperChatItem]? = nil
}

/// Rasterize each caption once and animate it on the CoreAnimation GPU render server
/// (`CABasicAnimation` on a clock-synced `contentLayer`).
/// Main thread only spawns/retires layers at low frequency — zero per-frame CPU position mutations,
/// so scrolling stays locked to hardware VSync (60/120Hz) even under heavy UI/layout load.
@MainActor
final class DanmakuOverlay: NSView {
    struct Glyph {
        let start: Double
        let end: Double
        let text: NSAttributedString
        let width: CGFloat
        let height: CGFloat
        let y: CGFloat
        let mode: Int
        let isOwn: Bool
        var entry: DanmakuEntry? = nil
        let timestampSeek: (seconds: Double, label: String)?
    }
    private struct LiveGlyph {
        let id: Int
        let glyph: Glyph
    }
    private struct Reservation { let mode: Int; let ready: Double; let end: Double }

    // Matches upstream BiliDesk DanmakuMotion.ScrollSecondsByLevel / FixedSecondsByLevel
    private static let scrollSecondsByLevel: [Double] = [12.0, 10.0, 8.0, 6.5, 5.0]
    private static let fixedSecondsByLevel: [Double] = [6.0, 5.0, 4.0, 3.5, 3.0]

    private let contentLayer = CALayer()
    private var source: DanmakuPayload?
    private var localOwnEntries: [DanmakuEntry] = []
    private var glyphs: [Glyph] = []
    var onSeekTimestamp: ((Double, String) -> Void)?
    private var isLiveMode = false
    private var liveGlyphs: [LiveGlyph] = []
    private var liveReservations: [Reservation?] = []
    private var nextLiveId = 1
    private var options = DanmakuOptions(areaPercent: 25, opacityPercent: 80, fontScalePercent: 100, speedLevel: 2, colorful: true)
    private var speed: CGFloat = 150
    private var clock = -1.0
    private var maxLifetime = 0.0
    private var scheduledSize = NSSize.zero
    private var rasterScale: CGFloat = 2
    private let padding: CGFloat = 4
    private var activeLayers: [Int: CALayer] = [:]
    private var images: [Int: CGImage] = [:]
    private var imageBytes = 0
    private weak var player: AVPlayer?
    private var syncTimer: Timer?
    private var contentRate: Double = 0
    private var contentClockInitialized = false

    var enabled = true {
        didSet {
            isHidden = !enabled
            if enabled {
                startClock()
            } else {
                endHover()
                stopClock()
            }
            render(time: max(0, currentContentTime()), force: true)
        }
    }
    private(set) var drawnCount = 0
    private(set) var renderedFrameCount = 0
    override var isFlipped: Bool { true }
    override var isOpaque: Bool { false }
    override var wantsUpdateLayer: Bool { true }
    override func updateLayer() { } // No AppKit text repainting/trails; GPU sublayers own the captions.
    var onAction: ((String, [String: Any]) async throws -> Void)?
    var onToast: ((String) -> Void)?
    private let pill = NSView()
    private let likeButton = NSButton()
    private var liked = Set<String>()
    private var pending = Set<String>()
    private var reportMenu: NSMenu?
    private var hover: (index: Int, rect: NSRect)?
    var hoverFrame: NSRect? { pill.isHidden ? nil : pill.frame }

    private func setupPill() {
        pill.wantsLayer = true
        pill.layer?.backgroundColor = NSColor(white: 0.07, alpha: 0.88).cgColor
        pill.layer?.cornerRadius = 17
        pill.layer?.borderWidth = 0.75
        pill.layer?.borderColor = NSColor.white.withAlphaComponent(0.2).cgColor
        pill.isHidden = true
        addSubview(pill)
        for (index, button) in [likeButton, NSButton(), NSButton()].enumerated() {
            button.isBordered = false
            button.font = .systemFont(ofSize: 12, weight: .medium)
            button.title = [" 点赞", " 复制", " 举报"][index]
            button.image = NSImage(systemSymbolName: ["hand.thumbsup", "doc.on.doc", "exclamationmark.triangle"][index], accessibilityDescription: nil)
            button.imagePosition = .imageLeading
            button.contentTintColor = .white
            button.tag = index
            button.target = self
            button.action = #selector(performAction(_:))
            pill.addSubview(button)
        }
    }

    private func refreshLike() {
        let id = hover.flatMap { glyphs[$0.index].entry?.dmid } ?? ""
        let selected = liked.contains(id)
        likeButton.isEnabled = !pending.contains(id)
        likeButton.image = NSImage(systemSymbolName: selected ? "hand.thumbsup.fill" : "hand.thumbsup", accessibilityDescription: nil)
        likeButton.contentTintColor = selected ? NSColor(srgbRed: 1, green: 0.42, blue: 0.61, alpha: 1) : .white
    }

    // Layer-local time includes previous hover delays, unlike the shared media clock.
    private func captionRect(_ index: Int, at now: Double) -> NSRect? {
        guard let caption = activeLayers[index], glyphs.indices.contains(index) else { return nil }
        let g = glyphs[index]
        let t = caption.speed == 0 ? caption.timeOffset : now - caption.beginTime
        guard t >= g.start, t < g.end else { return nil }
        return NSRect(x: x(g, time: t), y: g.y, width: g.width, height: g.height).insetBy(dx: -padding, dy: -padding)
    }

    func trackHover(_ point: NSPoint, bottomInset: CGFloat = 0) {
        guard reportMenu == nil else { return }
        let limit = bounds.height - bottomInset
        guard enabled, !isLiveMode, bounds.contains(point), point.y < limit, limit >= 42 else {
            endHover()
            return
        }
        if let hover {
            if hover.rect.contains(point) || pill.frame.insetBy(dx: 0, dy: -5).contains(point) { return }
            endHover()
        }
        let now = currentContentTime()
        for (index, caption) in activeLayers {
            guard let rect = captionRect(index, at: now), rect.contains(point) else { continue }
            CATransaction.begin()
            CATransaction.setDisableActions(true)
            caption.timeOffset = now - caption.beginTime
            caption.speed = 0
            caption.zPosition = 1
            CATransaction.commit()
            hover = (index, rect)
            let w = min(212, bounds.width)
            let left = min(bounds.width - w, max(0, rect.intersection(bounds).midX - w / 2))
            let top = rect.maxY + 38 <= limit ? rect.maxY + 4 : max(0, min(limit - 34, rect.minY - 38))
            pill.frame = NSRect(x: left, y: top, width: w, height: 34)
            for (i, button) in pill.subviews.enumerated() {
                button.frame = NSRect(x: CGFloat(i) * w / 3, y: 0, width: w / 3, height: 34)
            }
            refreshLike()
            pill.isHidden = false
            return
        }
    }

    func endHover() {
        reportMenu?.cancelTracking()
        reportMenu = nil
        if let hover, let caption = activeLayers[hover.index] {
            CATransaction.begin()
            CATransaction.setDisableActions(true)
            caption.beginTime = currentContentTime() - caption.timeOffset
            caption.timeOffset = 0
            caption.speed = 1
            caption.zPosition = 0
            CATransaction.commit()
        }
        hover = nil
        pill.isHidden = true
    }

    func resetHoverForSeek() {
        clearActiveLayersOnly()
        clock = -1
    }

    @objc private func performAction(_ sender: NSButton) {
        guard let hover, let entry = glyphs[hover.index].entry else { return }
        if sender.tag == 1 {
            NSPasteboard.general.clearContents()
            let copied = NSPasteboard.general.setString(entry.text, forType: .string)
            onToast?(copied ? "已复制弹幕" : "复制失败")
        } else if sender.tag == 0 {
            submit(reason: nil)
        } else {
            let menu = NSMenu()
            for (reason, title) in [(1,"违法违禁"), (2,"色情低俗"), (9,"刷屏"), (7,"引战"), (8,"剧透"), (6,"垃圾广告"), (4,"人身攻击")] {
                let item = menu.addItem(withTitle: title, action: #selector(report(_:)), keyEquivalent: "")
                item.tag = reason
                item.target = self
            }
            reportMenu = menu
            menu.popUp(positioning: nil, at: .zero, in: sender)
            reportMenu = nil
            endHover()
        }
    }

    @objc private func report(_ item: NSMenuItem) { submit(reason: item.tag) }

    private func submit(reason: Int?) {
        guard let hover, let cid = source?.cid, let id = glyphs[hover.index].entry?.dmid,
              let value = Int64(id), value > 0 else { onToast?("这条弹幕暂无 ID，暂时只能复制"); return }
        guard let onAction else { onToast?("请先登录主程序"); return }
        var body: [String: Any] = ["cid": cid, "dmid": id]
        let adding = !liked.contains(id)
        if let reason {
            body["reason"] = reason
            body["content"] = ""
        } else {
            guard pending.insert(id).inserted else { return }
            body["op"] = adding ? 1 : 2
            refreshLike()
        }
        Task {
            defer {
                if reason == nil { pending.remove(id); refreshLike() }
            }
            do {
                try await onAction(reason == nil ? "danmaku-like" : "danmaku-report", body)
                guard source?.cid == cid else { return }
                if reason != nil { onToast?("举报已提交") }
                else if adding { liked.insert(id); onToast?("已点赞") }
                else { liked.remove(id); onToast?("已取消点赞") }
            } catch {
                if source?.cid == cid { onToast?(error.localizedDescription) }
            }
        }
    }

    override func hitTest(_ point: NSPoint) -> NSView? {
        guard enabled, !isLiveMode else { return nil }
        let local = convert(point, from: superview)
        if !pill.isHidden, pill.frame.contains(local) { return pill.hitTest(local) }
        guard onSeekTimestamp != nil else { return nil }
        return hitTimestampGlyph(at: local) != nil ? self : nil
    }

    override func mouseUp(with event: NSEvent) {
        let local = convert(event.locationInWindow, from: nil)
        if let hit = hitTimestampGlyph(at: local), let ts = hit.timestampSeek {
            onSeekTimestamp?(ts.seconds, ts.label)
        }
    }

    private func hitTimestampGlyph(at local: NSPoint) -> Glyph? {
        let now = currentContentTime()
        for idx in activeLayers.keys {
            guard idx >= 0 && idx < glyphs.count else { continue }
            let g = glyphs[idx]
            if g.timestampSeek != nil, captionRect(idx, at: now)?.contains(local) == true { return g }
        }
        return nil
    }

    private static let timestampRegex = try? NSRegularExpression(pattern: "(?<![0-9])(\\d{1,2})[:：](\\d{2})(?:[:：](\\d{2}))?(?![0-9])", options: [])

    private static func parseFirstTimestamp(in text: String) -> (seconds: Double, label: String, range: NSRange)? {
        guard let regex = timestampRegex else { return nil }
        let ns = text as NSString
        let matches = regex.matches(in: text, range: NSRange(location: 0, length: ns.length))
        for m in matches {
            let a = Int(ns.substring(with: m.range(at: 1))) ?? -1
            let b = Int(ns.substring(with: m.range(at: 2))) ?? -1
            if m.range(at: 3).location != NSNotFound {
                let c = Int(ns.substring(with: m.range(at: 3))) ?? -1
                guard a >= 0, a <= 23, b >= 0, b < 60, c >= 0, c < 60 else { continue }
                let secs = Double(a * 3600 + b * 60 + c)
                return (secs, String(format: "%d:%02d:%02d", a, b, c), m.range)
            } else {
                guard a >= 0, a <= 180, b >= 0, b < 60 else { continue }
                let secs = Double(a * 60 + b)
                return (secs, String(format: "%02d:%02d", a, b), m.range)
            }
        }
        return nil
    }

    override init(frame frameRect: NSRect) {
        super.init(frame: frameRect)
        wantsLayer = true
        layer?.backgroundColor = NSColor.clear.cgColor
        layer?.masksToBounds = true
        layer?.isGeometryFlipped = true
        autoresizingMask = [.width, .height]

        contentLayer.backgroundColor = NSColor.clear.cgColor
        contentLayer.masksToBounds = true
        // Do NOT set isGeometryFlipped = true here: parent `self.layer` already flips Y (top-down),
        // so flipping `contentLayer` again would invert Y back to bottom-up.
        contentLayer.frame = bounds
        contentLayer.autoresizingMask = [.layerWidthSizable, .layerHeightSizable]
        contentLayer.speed = 0
        contentLayer.timeOffset = 0
        layer?.addSublayer(contentLayer)
        setupPill()
    }
    required init?(coder: NSCoder) { super.init(coder: coder) }
    deinit { syncTimer?.invalidate() }

    override func layout() {
        super.layout()
        CATransaction.begin()
        CATransaction.setDisableActions(true)
        contentLayer.frame = bounds
        CATransaction.commit()
    }

    func attach(to player: AVPlayer) { self.player = player; startClock() }

    override func viewDidMoveToWindow() {
        super.viewDidMoveToWindow()
        stopClock()
        if window != nil { startClock() }
    }

    override func viewDidChangeBackingProperties() {
        super.viewDidChangeBackingProperties()
        scheduledSize = .zero
    }

    // MARK: - CoreAnimation GPU Clock (`contentLayer` local time == media/live seconds)

    private func parentMediaTime() -> Double {
        if let root = layer {
            return root.convertTime(CACurrentMediaTime(), from: nil)
        }
        return CACurrentMediaTime()
    }

    private func currentContentTime() -> Double {
        guard contentClockInitialized else { return max(0, clock) }
        if contentRate == 0 {
            return max(0, contentLayer.timeOffset)
        }
        let t = contentLayer.convertTime(CACurrentMediaTime(), from: nil)
        return t.isFinite ? max(0, t) : max(0, clock)
    }

    private func setContentClock(time: Double, rate: Double) {
        let clampedTime = max(0, time.isFinite ? time : 0)
        let clampedRate = (rate.isFinite && rate > 0) ? rate : 0
        let parentNow = parentMediaTime()
        CATransaction.begin()
        CATransaction.setDisableActions(true)
        contentLayer.beginTime = parentNow
        contentLayer.timeOffset = clampedTime
        contentLayer.speed = Float(clampedRate)
        CATransaction.commit()
        contentRate = clampedRate
        contentClockInitialized = true
        clock = clampedTime
    }

    private func startClock() {
        guard syncTimer == nil, enabled, window != nil, player != nil else { return }
        if !contentClockInitialized {
            let initialRate: Double = (player?.rate ?? 0) != 0 ? (isLiveMode ? 1.0 : Double(player?.rate ?? 1)) : 0
            let initialTime = isLiveMode ? max(0, clock) : max(0, player?.currentTime().seconds ?? 0)
            setContentClock(time: initialTime, rate: initialRate)
        }
        // Lightweight 20Hz scheduler: spawns/retires GPU-animated layers and syncs pause/rate/seek.
        // Actual per-frame motion is interpolated on the WindowServer GPU compositor at native 60/120Hz VSync.
        let timer = Timer(timeInterval: 0.05, repeats: true) { [weak self] _ in
            MainActor.assumeIsolated {
                self?.syncTick()
            }
        }
        timer.tolerance = 0.005
        syncTimer = timer
        RunLoop.main.add(timer, forMode: .common)
    }

    private func stopClock() {
        syncTimer?.invalidate()
        syncTimer = nil
        if contentClockInitialized && contentRate != 0 {
            setContentClock(time: currentContentTime(), rate: 0)
        }
    }

    private func syncTick() {
        guard enabled, window?.isMiniaturized == false, let player else { return }
        if isLiveMode {
            // Live mode: pure monotonic GPU wall-clock, never pulled by HLS media timestamps.
            // Only freeze/resume when the user pauses/resumes playback.
            let targetRate: Double = player.rate != 0 ? 1.0 : 0.0
            if !contentClockInitialized {
                setContentClock(time: max(0, clock), rate: targetRate)
            } else if targetRate != contentRate {
                setContentClock(time: currentContentTime(), rate: targetRate)
            }
            render(time: currentContentTime())
        } else {
            let raw = player.currentTime().seconds
            guard raw.isFinite else { return }
            let targetRate = Double(player.rate)
            if !contentClockInitialized {
                setContentClock(time: raw, rate: targetRate)
            } else if targetRate != contentRate {
                // Pause / resume / playback speed change
                setContentClock(time: raw, rate: targetRate)
            } else if targetRate == 0 {
                // Paused: follow manual scrubbing immediately
                if abs(raw - contentLayer.timeOffset) > 0.05 {
                    resetHoverForSeek()
                    setContentClock(time: raw, rate: 0)
                }
            } else {
                // Playing: let GPU clock glide freely; only resync on seek / buffer stall (> 0.30s)
                let cur = currentContentTime()
                if abs(raw - cur) > 0.30 {
                    resetHoverForSeek()
                    setContentClock(time: raw, rate: targetRate)
                }
            }
            render(time: currentContentTime())
        }
    }

    // MARK: - Public API

    func load(_ payload: DanmakuPayload) {
        isLiveMode = false
        liveGlyphs.removeAll()
        liveReservations.removeAll()
        var merged = payload
        if !localOwnEntries.isEmpty {
            for own in localOwnEntries {
                let dup = merged.items.contains { abs($0.time - own.time) <= 1.5 && $0.text == own.text }
                if !dup { merged.items.append(own) }
            }
        }
        source = merged
        options = payload.options
        scheduledSize = .zero
        clock = -1
        renderedFrameCount = 0
        let startTime = max(0, player?.currentTime().seconds ?? 0)
        let rate = Double(player?.rate ?? 0)
        setContentClock(time: startTime, rate: rate)
        render(time: startTime, force: true)
    }

    var currentOptions: DanmakuOptions { options }

    func updateOptions(_ newOptions: DanmakuOptions) {
        let oldSpeedLevel = options.speedLevel
        options = newOptions
        if var existing = source {
            existing.options = newOptions
            source = existing
        }
        let now = isLiveMode ? currentContentTime() : max(0, player?.currentTime().seconds ?? max(0, clock))
        if isLiveMode && newOptions.speedLevel != oldSpeedLevel && bounds.width > 0 {
            let fixedDur = fixedDurationSeconds()
            liveGlyphs = liveGlyphs.compactMap { item in
                let g = item.glyph
                if now >= g.end { return nil }
                let oldTotal = max(0.05, g.end - g.start)
                let p = max(0, min(0.999, (now - g.start) / oldTotal))
                let newDur = (g.mode == 4 || g.mode == 5) ? fixedDur : scrollDurationSeconds(for: g.width)
                let newStart = now - p * newDur
                let newEnd = newStart + newDur
                let updated = Glyph(start: newStart, end: newEnd, text: g.text, width: g.width, height: g.height, y: g.y, mode: g.mode, isOwn: g.isOwn, timestampSeek: g.timestampSeek)
                return LiveGlyph(id: item.id, glyph: updated)
            }
        }
        scheduledSize = .zero
        clearActiveLayersOnly()
        render(time: now, force: true)
    }

    func syncLiveOptions(_ newOptions: DanmakuOptions) {
        guard isLiveMode, newOptions != options else { return }
        updateOptions(newOptions)
    }

    private func clearActiveLayersOnly() {
        endHover()
        CATransaction.begin()
        CATransaction.setDisableActions(true)
        for layer in activeLayers.values { layer.removeFromSuperlayer() }
        CATransaction.commit()
        activeLayers.removeAll()
        images.removeAll()
        imageBytes = 0
    }

    func addLocalVodDanmaku(text: String, time: Double, mode: Int = 1, color: UInt32 = 0xFFFFFF) {
        guard !isLiveMode, time.isFinite, !text.isEmpty else { return }
        let entry = DanmakuEntry(time: max(0, time), text: text, mode: mode, color: color, isOwn: true)
        localOwnEntries.append(entry)
        if var existing = source {
            existing.items.append(entry)
            source = existing
        } else {
            source = DanmakuPayload(cid: 0, items: [entry], options: options)
        }
        scheduledSize = .zero
        render(time: max(0, time), force: true)
    }

    func configureLive(options: DanmakuOptions? = nil) {
        clear()
        isLiveMode = true
        if let options { self.options = options }
        scheduledSize = .zero
        let rate: Double = (player?.rate ?? 1) != 0 ? 1.0 : 0.0
        setContentClock(time: 0, rate: rate)
        startClock()
    }

    private func scrollDurationSeconds(for width: CGFloat) -> Double {
        let lvl = min(4, max(0, options.speedLevel))
        let baseScroll = Self.scrollSecondsByLevel[lvl]
        // Uniform pixel speed across all captions in this window width so captions never overtake each other,
        // while keeping average crossing time aligned with upstream ScrollSecondsByLevel (12s..5s).
        let pxPerSec = max(90, (bounds.width + 200) / CGFloat(baseScroll))
        speed = pxPerSec
        return Double((bounds.width + width) / pxPerSec)
    }

    private func fixedDurationSeconds() -> Double {
        let lvl = min(4, max(0, options.speedLevel))
        return Self.fixedSecondsByLevel[lvl]
    }

    func pushLive(_ items: [LiveDanmakuItem], options: DanmakuOptions? = nil) {
        guard isLiveMode else { return }
        if let options { self.options = options }
        let options = self.options
        guard bounds.width > 0, bounds.height > 0, !items.isEmpty else { return }
        if !contentClockInitialized {
            let rate: Double = (player?.rate ?? 1) != 0 ? 1.0 : 0.0
            setContentClock(time: 0, rate: rate)
        }
        rasterScale = max(1, window?.backingScaleFactor ?? 2)
        let fontSize = CGFloat(min(300, max(50, options.fontScalePercent))) * 0.25
        let font = NSFont(name: "PingFangSC-Medium", size: fontSize) ?? NSFont.systemFont(ofSize: fontSize, weight: .medium)
        let line = ceil(fontSize * 1.4) + padding * 2
        let rows = max(1, min(80, Int(max(1, bounds.height - 28) / line)))
        let areaRows = max(1, Int(Double(rows) * Double(min(100, max(25, options.areaPercent))) / 100))
        if scheduledSize != bounds.size || liveReservations.count != rows {
            scheduledSize = bounds.size
            liveReservations = [Reservation?](repeating: nil, count: rows)
        }
        let now = currentContentTime()
        let fixedDur = fixedDurationSeconds()
        for entry in items {
            guard !entry.text.isEmpty, entry.text.count <= 300 else { continue }
            let kind: Int
            switch entry.mode { case 1,2,3: kind = 1; case 4,5,6: kind = entry.mode; default: kind = 1 }
            let rgb = options.colorful ? (entry.color & 0xFFFFFF) : 0xFFFFFF
            let color = NSColor(srgbRed: CGFloat((rgb >> 16) & 255)/255, green: CGFloat((rgb >> 8) & 255)/255, blue: CGFloat(rgb & 255)/255, alpha: 1)
            let overlayText = entry.isSuperChat == true ? "[SC] \(entry.text)" : entry.text
            let text = NSAttributedString(string: overlayText, attributes: [.font: font, .foregroundColor: color])
            let width = ceil(text.size().width), height = ceil(text.size().height)
            let duration = (kind == 4 || kind == 5) ? fixedDur : scrollDurationSeconds(for: width)
            let candidates = kind == 4 ? Array((rows - areaRows..<rows).reversed()) : Array(0..<areaRows)
            guard let row = candidates.first(where: { index in
                guard let previous = liveReservations[index] else { return true }
                return now >= (previous.mode == kind && (kind == 1 || kind == 6) ? previous.ready : previous.end)
            }) else { continue }
            let end = now + duration
            liveReservations[row] = Reservation(mode: kind, ready: now + Double((width + 30) / max(1, speed)), end: end)
            let glyph = Glyph(start: now, end: end, text: text, width: width, height: height, y: 14 + CGFloat(row) * line, mode: kind, isOwn: false, timestampSeek: nil)
            let id = nextLiveId; nextLiveId += 1
            liveGlyphs.append(LiveGlyph(id: id, glyph: glyph))
        }
        if liveGlyphs.count > 240 {
            let overflow = liveGlyphs.count - 240
            for item in liveGlyphs.prefix(overflow) {
                activeLayers.removeValue(forKey: item.id)?.removeFromSuperlayer()
                images.removeValue(forKey: item.id)
            }
            liveGlyphs.removeFirst(overflow)
        }
        render(time: now, force: true)
    }

    func clear() {
        endHover()
        liked.removeAll()
        isLiveMode = false
        liveGlyphs.removeAll()
        liveReservations.removeAll()
        source = nil
        localOwnEntries.removeAll()
        glyphs.removeAll()
        images.removeAll()
        imageBytes = 0
        drawnCount = 0
        renderedFrameCount = 0
        clock = -1
        contentClockInitialized = false
        contentRate = 0
        CATransaction.begin()
        CATransaction.setDisableActions(true)
        for value in activeLayers.values { value.removeFromSuperlayer() }
        contentLayer.speed = 0
        contentLayer.timeOffset = 0
        CATransaction.commit()
        activeLayers.removeAll()
    }

    // Also used by deterministic tests.
    func update(time: Double) {
        setContentClock(time: time, rate: 0)
        render(time: time, force: true)
    }

    private func schedule() {
        guard let source, bounds.width > 0, bounds.height > 0 else { return }
        scheduledSize = bounds.size
        rasterScale = max(1, window?.backingScaleFactor ?? 2)
        glyphs.removeAll(keepingCapacity: true)
        clearActiveLayersOnly()
        maxLifetime = 0
        let fontSize = CGFloat(min(300, max(50, options.fontScalePercent))) * 0.25
        let font = NSFont(name: "PingFangSC-Medium", size: fontSize) ?? NSFont.systemFont(ofSize: fontSize, weight: .medium)
        let line = ceil(fontSize * 1.4) + padding * 2
        let rows = max(1, min(80, Int(max(1, bounds.height - 28) / line)))
        let areaRows = max(1, Int(Double(rows) * Double(min(100, max(25, options.areaPercent))) / 100))
        var reservations = [Reservation?](repeating: nil, count: rows)
        let fixedDur = fixedDurationSeconds()
        // Sorting also handles out-of-order XML and keeps the binary-search render index valid.
        for (_, entry) in source.items.prefix(6000).enumerated().sorted(by: { $0.element.time == $1.element.time ? $0.offset < $1.offset : $0.element.time < $1.element.time }) {
            guard entry.time.isFinite, entry.time >= 0, !entry.text.isEmpty, entry.text.count <= 300 else { continue }
            let kind: Int
            switch entry.mode { case 1,2,3: kind = 1; case 4,5,6: kind = entry.mode; default: continue }
            let rgb = options.colorful ? (entry.color & 0xFFFFFF) : 0xFFFFFF
            let color = NSColor(srgbRed: CGFloat((rgb >> 16) & 255)/255, green: CGFloat((rgb >> 8) & 255)/255, blue: CGFloat(rgb & 255)/255, alpha: 1)
            let isOwn = entry.isOwn == true
            let tsMatch = Self.parseFirstTimestamp(in: entry.text)
            let attr = NSMutableAttributedString()
            if isOwn {
                let badgeFont = NSFont.systemFont(ofSize: max(11, fontSize * 0.78), weight: .bold)
                attr.append(NSAttributedString(string: "[我] ", attributes: [
                    .font: badgeFont,
                    .foregroundColor: NSColor(calibratedRed: 1.0, green: 0.84, blue: 0.0, alpha: 1.0)
                ]))
            }
            let bodyAttr = NSMutableAttributedString(string: entry.text, attributes: [.font: font, .foregroundColor: color])
            if let ts = tsMatch {
                bodyAttr.addAttributes([
                    .foregroundColor: NSColor(calibratedRed: 0.40, green: 0.85, blue: 1.0, alpha: 1.0),
                    .underlineStyle: NSUnderlineStyle.single.rawValue
                ], range: ts.range)
            }
            attr.append(bodyAttr)
            let text: NSAttributedString = attr
            let width = ceil(text.size().width) + (isOwn ? 10 : 0), height = ceil(text.size().height) + (isOwn ? 4 : 0)
            let duration = (kind == 4 || kind == 5) ? fixedDur : scrollDurationSeconds(for: width)
            let candidates = kind == 4 ? Array((rows - areaRows..<rows).reversed()) : Array(0..<areaRows)
            guard let row = candidates.first(where: { index in
                guard let previous = reservations[index] else { return true }
                return entry.time >= (previous.mode == kind && (kind == 1 || kind == 6) ? previous.ready : previous.end)
            }) else { continue }
            let end = entry.time + duration
            reservations[row] = Reservation(mode: kind, ready: entry.time + Double((width + 30) / max(1, speed)), end: end)
            let seekInfo: (Double, String)? = tsMatch.map { ($0.seconds, $0.label) }
            glyphs.append(Glyph(start: entry.time, end: end, text: text, width: width, height: height, y: 14 + CGFloat(row) * line, mode: kind, isOwn: isOwn, entry: entry, timestampSeek: seekInfo))
            maxLifetime = max(maxLifetime, duration)
        }
    }

    private func x(_ g: Glyph, time: Double) -> CGFloat {
        switch g.mode {
        case 4, 5: return max(0, (bounds.width - g.width) / 2)
        case 6:
            let total = max(0.001, g.end - g.start)
            let p = max(0, min(1, (time - g.start) / total))
            return -g.width + CGFloat(p) * (bounds.width + g.width)
        default:
            let total = max(0.001, g.end - g.start)
            let p = max(0, min(1, (time - g.start) / total))
            return bounds.width - CGFloat(p) * (bounds.width + g.width)
        }
    }

    private func makeAnimatedLayer(key: Int, glyph g: Glyph, currentTime: Double) -> CALayer? {
        guard let contents = image(forKey: key, glyph: g) else { return nil }
        let baseOpacity = Float(min(100, max(20, options.opacityPercent))) / 100
        let caption = CALayer()
        caption.contents = contents
        caption.contentsScale = rasterScale
        caption.shouldRasterize = true
        caption.rasterizationScale = rasterScale
        caption.opacity = baseOpacity
        caption.bounds = CGRect(x: 0, y: 0, width: g.width + padding * 2, height: g.height + padding * 2)
        caption.anchorPoint = .zero
        caption.position = CGPoint(x: x(g, time: currentTime) - padding, y: g.y - padding)

        let duration = max(0.05, g.end - g.start)
        if g.mode == 4 || g.mode == 5 {
            // Fixed top/bottom caption: hold full baseOpacity, linearly fade out over the final 0.6s
            let fadeSec = min(0.6, duration * 0.4)
            let fadeStartFraction = NSNumber(value: max(0, (duration - fadeSec) / duration))
            let fade = CAKeyframeAnimation(keyPath: "opacity")
            fade.values = [baseOpacity, baseOpacity, 0.0]
            fade.keyTimes = [0.0, fadeStartFraction, 1.0]
            fade.beginTime = g.start
            fade.duration = duration
            fade.fillMode = .both
            fade.isRemovedOnCompletion = false
            caption.add(fade, forKey: "dmFade")
        } else {
            // Rolling caption: pure linear GPU position.x animation from right edge to -width (or reverse for mode 6)
            let startX = (g.mode == 6 ? -g.width : bounds.width) - padding
            let endX = (g.mode == 6 ? bounds.width : -g.width) - padding
            let slide = CABasicAnimation(keyPath: "position.x")
            slide.fromValue = startX
            slide.toValue = endX
            slide.beginTime = g.start
            slide.duration = duration
            slide.timingFunction = CAMediaTimingFunction(name: .linear)
            slide.fillMode = .both
            slide.isRemovedOnCompletion = false
            caption.add(slide, forKey: "dmSlide")
        }

        contentLayer.addSublayer(caption)
        return caption
    }

    private func image(forKey key: Int, glyph g: Glyph) -> CGImage? {
        if let found = images[key] { return found }
        let size = NSSize(width: g.width + padding * 2, height: g.height + padding * 2)
        guard size.width * rasterScale <= 16384,
              let bitmap = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: Int(ceil(size.width * rasterScale)), pixelsHigh: Int(ceil(size.height * rasterScale)), bitsPerSample: 8, samplesPerPixel: 4, hasAlpha: true, isPlanar: false, colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0),
              let context = NSGraphicsContext(bitmapImageRep: bitmap) else { return nil }
        NSGraphicsContext.saveGraphicsState(); NSGraphicsContext.current = context
        context.cgContext.clear(CGRect(x: 0, y: 0, width: bitmap.pixelsWide, height: bitmap.pixelsHigh))
        context.cgContext.scaleBy(x: rasterScale, y: rasterScale)
        context.cgContext.setShouldAntialias(true)
        if options.pillBackground == true {
            let box = CGRect(origin: .zero, size: size).insetBy(dx: 0, dy: 1)
            NSColor.black.withAlphaComponent(0.48).setFill()
            NSBezierPath(roundedRect: box, xRadius: box.height / 2, yRadius: box.height / 2).fill()
        }
        if g.isOwn {
            let box = CGRect(x: padding, y: padding, width: g.width, height: g.height)
            let path = CGPath(roundedRect: box.insetBy(dx: 0.75, dy: 0.75), cornerWidth: 6, cornerHeight: 6, transform: nil)
            context.cgContext.setStrokeColor(NSColor(calibratedRed: 1.0, green: 0.84, blue: 0.0, alpha: 0.92).cgColor)
            context.cgContext.setLineWidth(1.5)
            context.cgContext.addPath(path)
            context.cgContext.strokePath()
        }
        // Draw behind the original attributed runs so badges, links and colors stay intact.
        let origin = NSPoint(x: padding + (g.isOwn ? 5 : 0), y: padding + (g.isOwn ? 2 : 0))
        let effect = options.textEffect ?? "heavy_ink"
        if effect != "none" {
            let ink = NSMutableAttributedString(attributedString: g.text)
            let range = NSRange(location: 0, length: ink.length)
            ink.addAttributes([.foregroundColor: NSColor.black, .underlineColor: NSColor.black], range: range)
            if effect == "shadow" {
                ink.draw(at: NSPoint(x: origin.x + 2, y: origin.y - 2))
            } else {
                let width: CGFloat = effect == "outline" ? 6 : 12
                ink.addAttributes([.strokeColor: NSColor.black, .strokeWidth: -width], range: range)
                ink.draw(at: origin)
                // AppKit strokes glyphs but not the timestamp underline.
                if g.timestampSeek != nil {
                    ink.draw(at: NSPoint(x: origin.x, y: origin.y - 1))
                }
            }
        }
        g.text.draw(at: origin)
        NSGraphicsContext.restoreGraphicsState()
        guard let result = bitmap.cgImage else { return nil }
        let bytes = result.bytesPerRow * result.height
        if images.count >= 256 || imageBytes + bytes > 33_554_432 { images.removeAll(keepingCapacity: true); imageBytes = 0 }
        images[key] = result; imageBytes += bytes; return result
    }

    private func render(time: Double, force: Bool = false) {
        guard time.isFinite else { return }
        if isLiveMode {
            let sizeChanged = scheduledSize != bounds.size
            if sizeChanged {
                scheduledSize = bounds.size
                liveReservations.removeAll()
                clearActiveLayersOnly()
            }
            guard force || sizeChanged || abs(time - clock) > 0.00001 else { return }
            clock = max(0, time)
            CATransaction.begin(); CATransaction.setDisableActions(true)
            defer { CATransaction.commit() }
            var visible = Set<Int>()
            var kept: [LiveGlyph] = []
            kept.reserveCapacity(liveGlyphs.count)
            for item in liveGlyphs {
                let g = item.glyph
                if clock >= g.end {
                    images.removeValue(forKey: item.id)
                    continue
                }
                kept.append(item)
                if enabled && visible.count < 160 && clock >= g.start - 0.05 {
                    if activeLayers[item.id] == nil {
                        if let caption = makeAnimatedLayer(key: item.id, glyph: g, currentTime: clock) {
                            activeLayers[item.id] = caption
                        } else {
                            continue
                        }
                    }
                    visible.insert(item.id)
                }
            }
            liveGlyphs = kept
            for key in Array(activeLayers.keys) where !visible.contains(key) {
                activeLayers.removeValue(forKey: key)?.removeFromSuperlayer()
            }
            drawnCount = visible.count
            renderedFrameCount += 1
            return
        }

        let sizeChanged = scheduledSize != bounds.size
        if sizeChanged { schedule() }
        guard force || sizeChanged || abs(time - clock) > 0.00001 else { return }
        clock = max(0, time)
        CATransaction.begin(); CATransaction.setDisableActions(true)
        defer { CATransaction.commit() }
        var visible = Set<Int>()
        if enabled {
            // Pre-spawn captions up to 0.15s ahead; `anim.beginTime = g.start` + `fillMode = .both`
            // holds them right outside the edge until their exact sub-millisecond VSync entry time.
            let lookahead = clock + 0.15
            var lo = 0, hi = glyphs.count
            while lo < hi { let mid = (lo + hi) / 2; if glyphs[mid].start <= lookahead { lo = mid + 1 } else { hi = mid } }
            var index = lo - 1
            while index >= 0 && visible.count < 160 {
                let g = glyphs[index]
                if clock - g.start > maxLifetime { break }
                if clock < g.end {
                    if activeLayers[index] == nil {
                        if let caption = makeAnimatedLayer(key: index, glyph: g, currentTime: clock) {
                            activeLayers[index] = caption
                        } else {
                            index -= 1
                            continue
                        }
                    }
                    visible.insert(index)
                }
                index -= 1
            }
        }
        // Keep paused and delayed captions even after their original schedule expires.
        for (index, caption) in activeLayers where enabled && (caption.speed == 0 || caption.beginTime > 0) {
            if caption.speed == 0 || clock - caption.beginTime < glyphs[index].end { visible.insert(index) }
        }
        for index in Array(activeLayers.keys) where !visible.contains(index) {
            activeLayers.removeValue(forKey: index)?.removeFromSuperlayer()
        }
        drawnCount = visible.count
        renderedFrameCount += 1
    }

    /// Measured caption rectangles (excluding shadow padding), for deterministic overlap tests.
    func collisionCount() -> Int {
        let rects = activeLayers.keys.map { i -> NSRect in let g = glyphs[i]; return NSRect(x: x(g, time: clock), y: g.y, width: g.width, height: g.height).intersection(bounds) }.filter { !$0.isEmpty }
        var count = 0
        for i in rects.indices { for j in rects.indices where j > i { if rects[i].intersects(rects[j]) { count += 1 } } }
        return count
    }

    func snapshotPNG() -> Data? {
        guard bounds.width > 0, bounds.height > 0,
              let bitmap = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: Int(bounds.width * rasterScale), pixelsHigh: Int(bounds.height * rasterScale), bitsPerSample: 8, samplesPerPixel: 4, hasAlpha: true, isPlanar: false, colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0), let context = NSGraphicsContext(bitmapImageRep: bitmap) else { return nil }
        context.cgContext.clear(CGRect(x: 0, y: 0, width: bitmap.pixelsWide, height: bitmap.pixelsHigh))
        context.cgContext.translateBy(x: 0, y: CGFloat(bitmap.pixelsHigh))
        context.cgContext.scaleBy(x: rasterScale, y: -rasterScale)
        if let pres = layer?.presentation() {
            pres.render(in: context.cgContext)
        } else {
            layer?.render(in: context.cgContext)
        }
        return bitmap.representation(using: .png, properties: [:])
    }
}
