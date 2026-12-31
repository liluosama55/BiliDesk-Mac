import AppKit
import AVKit
import AVFoundation
import Foundation
import ImageIO

UserDefaults.standard.register(defaults: ["AppleLanguages": ["zh-Hans"]])

private func playerArguments(_ arguments: [String]) -> [String] {
    var remaining = arguments.makeIterator()
    var result: [String] = []
    while let argument = remaining.next() {
        if argument == "-AppleLanguages" {
            _ = remaining.next()
        } else {
            result.append(argument)
        }
    }
    return result
}

struct Descriptor: Decodable {
    var localDanmaku: DanmakuPayload?
    var localSubtitles: [SubtitleCuePayload]?
    var title: String?
    var videoUrl: String
    var audioUrl: String?
    var referer: String?
    var userAgent: String?
    var bridgeUrl: String?
    var bridgeToken: String?
    var autoAdvance: Bool?
    var navigationLabel: String?
    var volume: Int?
    var fastForwardRate: Float?
    var danmakuAvailable: Bool?
    var danmakuEnabled: Bool?
    var bvid: String?
    var cid: Int64?
    var resumeSeconds: Int64?
    var durationSeconds: Int?
    var qualityQn: Int?
    var qualityOptions: [QualityOption]?
    var backupUrls: [String]?
    var audioBackupUrls: [String]?
    var cacheDirectory: String?
    var progressiveUrl: String?
    var chromeHideSeconds: Double?
    var liveDanmakuUrl: String?
    var liveDanmakuToken: String?
    var cover: String?
    var author: String?
    var audioOnly: Bool?
    var autoOpenComments: Bool?
    var chromeTheme: String?
    var playerUiStyle: String?
    var playerBarCenterItems: [String]?
    var playerBarRightItems: [String]?
    var playerBarShowCenterLabels: Bool?
    var classicBarItems: [String]?
    var classicBarShowLabels: Bool?
}
struct SponsorSegmentItem: Decodable {
    var uuid: String
    var category: String
    var label: String
    var colorHex: String
    var start: Double
    var end: Double
}
struct SponsorSegmentsPayload: Decodable {
    var enabled: Bool
    var bvid: String?
    var cid: Int64?
    var segments: [SponsorSegmentItem]
}
struct QualityOption: Decodable { var qn: Int; var label: String }
struct LivePlayInfoResponse: Decodable {
    var ok: Bool
    var error: String?
    var url: String?
    var actualQn: Int?
    var qualities: [QualityOption]?
    var lines: [String]?
}
struct NavigationItem: Decodable { var index: Int; var title: String; var current: Bool; var cover: String?; var author: String?; var duration: String? }
struct NavigationGroup: Decodable { var kind: String; var title: String; var items: [NavigationItem]; var hasMore: Bool }
struct NavigationState: Decodable { var title: String; var groups: [NavigationGroup] }
struct OnlineViewersPayload: Decodable { var ok: Bool; var bvid: String?; var cid: Int64?; var total: String? }
final class CoverRowCell: NSTableCellView {
    let coverView = NSImageView()
    let titleLabel = NSTextField(wrappingLabelWithString: "")
    let authorLabel = NSTextField(labelWithString: "")
    let durationLabel = NSTextField(labelWithString: "")
    var coverKey = ""
    var thumbnailTask: Task<Void, Never>?
    override init(frame frameRect: NSRect) {
        super.init(frame: frameRect)
        wantsLayer = true; layer?.cornerRadius = 7
        coverView.wantsLayer = true; coverView.layer?.cornerRadius = 8; coverView.layer?.masksToBounds = true
        coverView.layer?.backgroundColor = NSColor(calibratedWhite: 0.22, alpha: 1).cgColor
        coverView.imageScaling = .scaleProportionallyUpOrDown
        titleLabel.maximumNumberOfLines = 2; titleLabel.font = .systemFont(ofSize: 13, weight: .medium)
        titleLabel.lineBreakMode = .byTruncatingTail
        authorLabel.font = .systemFont(ofSize: 11); authorLabel.textColor = .secondaryLabelColor; authorLabel.lineBreakMode = .byTruncatingTail
        durationLabel.font = .monospacedDigitSystemFont(ofSize: 10, weight: .medium); durationLabel.textColor = .white
        durationLabel.drawsBackground = true; durationLabel.backgroundColor = NSColor.black.withAlphaComponent(0.7)
        for child in [coverView, titleLabel, authorLabel, durationLabel] { child.translatesAutoresizingMaskIntoConstraints = false; addSubview(child) }
        NSLayoutConstraint.activate([
            coverView.leadingAnchor.constraint(equalTo: leadingAnchor, constant: 8), coverView.centerYAnchor.constraint(equalTo: centerYAnchor), coverView.widthAnchor.constraint(equalToConstant: 128), coverView.heightAnchor.constraint(equalToConstant: 72),
            titleLabel.leadingAnchor.constraint(equalTo: coverView.trailingAnchor, constant: 10), titleLabel.trailingAnchor.constraint(equalTo: trailingAnchor, constant: -8), titleLabel.topAnchor.constraint(equalTo: coverView.topAnchor, constant: 1), titleLabel.heightAnchor.constraint(equalToConstant: 38),
            authorLabel.leadingAnchor.constraint(equalTo: titleLabel.leadingAnchor), authorLabel.trailingAnchor.constraint(equalTo: titleLabel.trailingAnchor), authorLabel.bottomAnchor.constraint(equalTo: coverView.bottomAnchor, constant: -1),
            durationLabel.trailingAnchor.constraint(equalTo: coverView.trailingAnchor, constant: -4), durationLabel.bottomAnchor.constraint(equalTo: coverView.bottomAnchor, constant: -4)
        ])
        textField = titleLabel
    }
    required init?(coder: NSCoder) { fatalError("init(coder:) is not supported") }
    deinit { thumbnailTask?.cancel() }
}

struct PlayerError: LocalizedError {
    let message: String
    var errorDescription: String? { message }
}

struct ChapterEntry: Decodable {
    let content: String
    let fromMs: Int64
    let toMs: Int64
    let timeText: String
    let imageUrl: String?
}

struct VideoShotPayload: Decodable {
    let imageUrls: [String]
    let indexSeconds: [Int]
    let xLen: Int
    let yLen: Int
    let xSize: Int
    let ySize: Int
}

final class DownloadProgress: NSObject, URLSessionDownloadDelegate, @unchecked Sendable {
    let update: @Sendable (Int64, Int64) -> Void
    init(update: @escaping @Sendable (Int64, Int64) -> Void) { self.update = update }
    func urlSession(_ session: URLSession, downloadTask: URLSessionDownloadTask, didFinishDownloadingTo location: URL) {}
    func urlSession(_ session: URLSession, downloadTask: URLSessionDownloadTask, didWriteData bytesWritten: Int64,
                    totalBytesWritten: Int64, totalBytesExpectedToWrite: Int64) {
        // Preview limits: avoid an unbounded full-download on large DASH videos.
        if totalBytesWritten > 2_147_483_648 || totalBytesExpectedToWrite > 2_147_483_648 {
            downloadTask.cancel()
        }
        update(totalBytesWritten, totalBytesExpectedToWrite)
    }
}

// A second presentation layer rotates only the picture, never AVKit's controls or danmaku.
final class RotatedVideoOverlay: NSView {
    let videoLayer = AVPlayerLayer()
    var quarterTurns = 0
    override init(frame: NSRect) {
        super.init(frame: frame)
        wantsLayer = true
        layer?.backgroundColor = NSColor.black.cgColor
        layer?.masksToBounds = true
        layer?.addSublayer(videoLayer)
        autoresizingMask = [.width, .height]
    }
    required init?(coder: NSCoder) { fatalError("init(coder:) is not supported") }
    override func hitTest(_ point: NSPoint) -> NSView? { nil }
    override func layout() {
        super.layout()
        CATransaction.begin(); CATransaction.setDisableActions(true)
        let sideways = quarterTurns % 2 != 0
        videoLayer.bounds = CGRect(origin: .zero, size: sideways
            ? CGSize(width: bounds.height, height: bounds.width) : bounds.size)
        videoLayer.position = CGPoint(x: bounds.midX, y: bounds.midY)
        videoLayer.setAffineTransform(CGAffineTransform(rotationAngle: -CGFloat(quarterTurns) * .pi / 2))
        CATransaction.commit()
    }
}

final class VerticallyCenteredTextFieldCell: NSTextFieldCell {
    var horizontalInset: CGFloat = 10
    private func adjustedRect(for rect: NSRect) -> NSRect {
        let inset = rect.insetBy(dx: horizontalInset, dy: 0)
        let measuredHeight = cellSize(forBounds: NSRect(x: 0, y: 0, width: max(1, inset.width), height: 1000)).height
        let fontHeight = font.map { ceil($0.ascender - $0.descender + $0.leading) } ?? 16
        let textHeight = min(inset.height, max(measuredHeight, fontHeight))
        let dy = max(0, floor((inset.height - textHeight) / 2))
        return NSRect(x: inset.minX, y: inset.minY + dy, width: inset.width, height: textHeight)
    }
    override func drawingRect(forBounds rect: NSRect) -> NSRect {
        adjustedRect(for: super.drawingRect(forBounds: rect))
    }
    override func edit(withFrame rect: NSRect, in controlView: NSView, editor textObj: NSText, delegate: Any?, event: NSEvent?) {
        super.edit(withFrame: adjustedRect(for: rect), in: controlView, editor: textObj, delegate: delegate, event: event)
    }
    override func select(withFrame rect: NSRect, in controlView: NSView, editor textObj: NSText, delegate: Any?, start selStart: Int, length selLength: Int) {
        super.select(withFrame: adjustedRect(for: rect), in: controlView, editor: textObj, delegate: delegate, start: selStart, length: selLength)
    }
}

final class HorizontalToolbarScrollView: NSScrollView {
    private let fade = CAGradientLayer()

    override func reflectScrolledClipView(_ clip: NSClipView) {
        super.reflectScrolledClipView(clip)
        guard let layer, let documentView else { return }
        let remaining = documentView.bounds.width - clip.bounds.width
        guard remaining > 0 else { layer.mask = nil; return }
        let clear = NSColor.clear.cgColor
        let solid = NSColor.black.cgColor
        let edge = NSNumber(value: Double(min(0.35, 32 / max(1, bounds.width))))
        CATransaction.begin()
        CATransaction.setDisableActions(true)
        fade.frame = bounds
        fade.startPoint = CGPoint(x: 0, y: 0.5)
        fade.endPoint = CGPoint(x: 1, y: 0.5)
        fade.locations = [0, edge, NSNumber(value: 1 - edge.doubleValue), 1]
        fade.colors = [clip.bounds.minX > 0 ? clear : solid, solid, solid,
                       clip.bounds.minX < remaining ? clear : solid]
        layer.mask = fade
        CATransaction.commit()
    }

    override func scrollWheel(with event: NSEvent) {
        guard let doc = documentView else { return }
        let maxX = max(0, doc.bounds.width - contentView.bounds.width)
        guard maxX > 0 else { return }
        let dx = event.scrollingDeltaX
        let dy = event.scrollingDeltaY
        let delta = (abs(dx) >= abs(dy) ? dx : dy) * (event.hasPreciseScrollingDeltas ? 1 : 18)
        let nextX = min(maxX, max(0, contentView.bounds.origin.x - delta))
        contentView.scroll(to: NSPoint(x: nextX, y: 0))
        reflectScrolledClipView(contentView)
    }
}

final class BottomGradientBackdropView: NSView {
    private let gradientLayer = CAGradientLayer()

    override init(frame frameRect: NSRect) {
        super.init(frame: frameRect)
        wantsLayer = true
        gradientLayer.colors = [
            NSColor.black.withAlphaComponent(0.88).cgColor,
            NSColor.black.withAlphaComponent(0.60).cgColor,
            NSColor.black.withAlphaComponent(0.22).cgColor,
            NSColor.clear.cgColor
        ]
        gradientLayer.locations = [0.0, 0.42, 0.76, 1.0]
        gradientLayer.startPoint = CGPoint(x: 0.5, y: 0.0)
        gradientLayer.endPoint = CGPoint(x: 0.5, y: 1.0)
        layer?.addSublayer(gradientLayer)
    }
    required init?(coder: NSCoder) { fatalError() }

    override func layout() {
        super.layout()
        CATransaction.begin()
        CATransaction.setDisableActions(true)
        gradientLayer.frame = bounds
        CATransaction.commit()
    }

    override func hitTest(_ point: NSPoint) -> NSView? { nil }
}

final class BiliProgressBarView: NSView {
    var progress: Double = 0 { didSet { if !isScrubbing { needsDisplay = true } } }
    var buffered: Double = 0 { didSet { needsDisplay = true } }
    var sponsorRanges: [(start: Double, end: Double)] = [] { didSet { needsDisplay = true } }
    var chapterMarks: [Double] = [] { didSet { needsDisplay = true } }
    private(set) var isScrubbing = false
    var onBeginScrub: (() -> Void)?

    func cancelScrubbing() {
        isScrubbing = false
        isHovering = false
        hoverFraction = nil
        onHover?(nil, .zero)
        needsDisplay = true
    }
    private var isHovering = false
    private var hoverFraction: Double?
    private var trackingArea: NSTrackingArea?

    var onSeek: ((Double, Bool) -> Void)?

    override func isAccessibilityElement() -> Bool { true }
    override func accessibilityRole() -> NSAccessibility.Role? { .slider }
    override func accessibilityLabel() -> String? { "播放进度" }
    override func accessibilityMinValue() -> Any? { NSNumber(value: 0) }
    override func accessibilityMaxValue() -> Any? { NSNumber(value: 1) }
    override func accessibilityValue() -> Any? { NSNumber(value: progress) }
    override func accessibilityPerformIncrement() -> Bool { accessibilityStep(0.01) }
    override func accessibilityPerformDecrement() -> Bool { accessibilityStep(-0.01) }

    private func accessibilityStep(_ delta: Double) -> Bool {
        guard !isScrubbing, !isHidden, let onSeek else { return false }
        let next = min(1, max(0, progress + delta))
        guard next != progress else { return false }
        onBeginScrub?()
        progress = next
        onSeek(next, true)
        NSAccessibility.post(element: self, notification: .valueChanged)
        return true
    }
    var onHover: ((Double?, NSPoint) -> Void)?

    override init(frame frameRect: NSRect) {
        super.init(frame: frameRect)
        wantsLayer = true
    }
    required init?(coder: NSCoder) { fatalError() }

    override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }

    override func updateTrackingAreas() {
        super.updateTrackingAreas()
        if let trackingArea { removeTrackingArea(trackingArea) }
        let area = NSTrackingArea(rect: bounds, options: [.mouseEnteredAndExited, .mouseMoved, .activeInKeyWindow, .inVisibleRect], owner: self, userInfo: nil)
        addTrackingArea(area)
        trackingArea = area
    }

    private func fraction(for event: NSEvent) -> Double {
        let pt = convert(event.locationInWindow, from: nil)
        let w = max(1, bounds.width)
        return min(1, max(0, Double(pt.x / w)))
    }

    override func mouseEntered(with event: NSEvent) {
        isHovering = true
        let f = fraction(for: event)
        hoverFraction = f
        onHover?(f, event.locationInWindow)
        needsDisplay = true
    }

    override func mouseMoved(with event: NSEvent) {
        isHovering = true
        let f = fraction(for: event)
        hoverFraction = f
        onHover?(f, event.locationInWindow)
        needsDisplay = true
    }

    override func mouseExited(with event: NSEvent) {
        isHovering = false
        hoverFraction = nil
        if !isScrubbing { onHover?(nil, .zero) }
        needsDisplay = true
    }

    override func mouseDown(with event: NSEvent) {
        onBeginScrub?()
        isScrubbing = true
        let f = fraction(for: event)
        progress = f
        hoverFraction = f
        onSeek?(f, false)
        onHover?(f, event.locationInWindow)
        needsDisplay = true
    }

    override func mouseDragged(with event: NSEvent) {
        guard isScrubbing else { return }
        let f = fraction(for: event)
        progress = f
        hoverFraction = f
        onSeek?(f, false)
        onHover?(f, event.locationInWindow)
        needsDisplay = true
    }

    override func mouseUp(with event: NSEvent) {
        guard isScrubbing else { return }
        let f = fraction(for: event)
        progress = f
        isScrubbing = false
        onSeek?(f, true)
        let pt = convert(event.locationInWindow, from: nil)
        if !bounds.contains(pt) {
            isHovering = false
            hoverFraction = nil
            onHover?(nil, .zero)
        }
        needsDisplay = true
    }

    override func draw(_ dirtyRect: NSRect) {
        let w = bounds.width
        guard w > 4 else { return }
        let active = isHovering || isScrubbing
        let trackH: CGFloat = active ? 5.0 : 3.0
        let trackY = floor((bounds.height - trackH) / 2)
        let r = trackH / 2
        let trackRect = NSRect(x: 0, y: trackY, width: w, height: trackH)

        // Base track
        NSColor.white.withAlphaComponent(0.24).setFill()
        NSBezierPath(roundedRect: trackRect, xRadius: r, yRadius: r).fill()

        // Buffered range
        let bufClamped = min(1, max(0, buffered))
        if bufClamped > 0.001 {
            let bufRect = NSRect(x: 0, y: trackY, width: w * CGFloat(bufClamped), height: trackH)
            NSColor.white.withAlphaComponent(0.42).setFill()
            NSBezierPath(roundedRect: bufRect, xRadius: r, yRadius: r).fill()
        }

        // SponsorBlock segments
        if !sponsorRanges.isEmpty {
            NSColor(srgbRed: 0.18, green: 0.80, blue: 0.44, alpha: 0.78).setFill()
            for seg in sponsorRanges {
                let s = min(1, max(0, seg.start))
                let e = min(1, max(s, seg.end))
                let segW = max(2, w * CGFloat(e - s))
                NSRect(x: w * CGFloat(s), y: trackY, width: segW, height: trackH).fill()
            }
        }

        // Played progress (Bilibili Pink)
        let pink = NSColor(srgbRed: 0.984, green: 0.447, blue: 0.600, alpha: 1.0)
        let progClamped = min(1, max(0, progress))
        if progClamped > 0.0005 {
            let progRect = NSRect(x: 0, y: trackY, width: w * CGFloat(progClamped), height: trackH)
            pink.setFill()
            NSBezierPath(roundedRect: progRect, xRadius: r, yRadius: r).fill()
        }

        // Chapter ticks (enhanced dual-contrast notches with minimum spacing)
        let tickXs = Self.computeChapterTickPositions(marks: chapterMarks, width: w, minGap: 6.0)
        if !tickXs.isEmpty {
            let tickH = active ? trackH + 2.0 : trackH + 1.0
            let tickY = trackY - (tickH - trackH) / 2.0
            for x in tickXs {
                NSColor.black.withAlphaComponent(0.72).setFill()
                NSRect(x: x - 1.25, y: tickY, width: 2.5, height: tickH).fill()
                NSColor.white.withAlphaComponent(0.92).setFill()
                NSRect(x: x - 0.5, y: tickY, width: 1.0, height: tickH).fill()
            }
        }

        // Hover vertical indicator
        if let hf = hoverFraction, active {
            let hx = min(w - 1, max(1, w * CGFloat(hf)))
            NSColor.white.withAlphaComponent(0.85).setFill()
            NSRect(x: hx - 0.75, y: trackY - 2, width: 1.5, height: trackH + 4).fill()
        }

        // Scrubber thumb
        if active {
            let thumbD: CGFloat = isScrubbing ? 13 : 11
            let cx = min(w - thumbD / 2, max(thumbD / 2, w * CGFloat(progClamped)))
            let cy = bounds.height / 2
            let thumbRect = NSRect(x: cx - thumbD / 2, y: cy - thumbD / 2, width: thumbD, height: thumbD)
            NSColor.white.setFill()
            NSBezierPath(ovalIn: thumbRect).fill()
            pink.setStroke()
            let ring = NSBezierPath(ovalIn: thumbRect.insetBy(dx: 0.75, dy: 0.75))
            ring.lineWidth = 1.8
            ring.stroke()
        }
    }

    static func computeChapterTickPositions(marks: [Double], width: CGFloat, minGap: CGFloat = 6.0) -> [CGFloat] {
        guard marks.count >= 2, width > 4 else { return [] }
        var result: [CGFloat] = []
        var lastX: CGFloat = -.greatestFiniteMagnitude
        for mark in marks {
            guard mark.isFinite, mark > 0.002, mark < 0.998 else { continue }
            let x = round(width * CGFloat(mark))
            if x - lastX < minGap { continue }
            lastX = x
            result.append(x)
        }
        return result
    }
}

final class BiliMiniProgressBarView: NSView {
    var progress: Double = 0 { didSet { if abs(progress - oldValue) > 0.0002 { needsDisplay = true } } }
    var buffered: Double = 0 { didSet { if abs(buffered - oldValue) > 0.001 { needsDisplay = true } } }
    var sponsorRanges: [(start: Double, end: Double)] = [] { didSet { needsDisplay = true } }
    var chapterMarks: [Double] = [] { didSet { needsDisplay = true } }

    override init(frame frameRect: NSRect) {
        super.init(frame: frameRect)
        wantsLayer = true
    }
    required init?(coder: NSCoder) { fatalError() }

    override func hitTest(_ point: NSPoint) -> NSView? { nil }

    override func draw(_ dirtyRect: NSRect) {
        let w = bounds.width
        let h = bounds.height
        guard w > 4, h > 0 else { return }

        // Subtle dark backing so the slim bar remains legible on bright scenes too
        NSColor.black.withAlphaComponent(0.28).setFill()
        NSRect(x: 0, y: 0, width: w, height: h).fill()

        let barH: CGFloat = min(h, 3.0)
        NSColor.white.withAlphaComponent(0.24).setFill()
        NSRect(x: 0, y: 0, width: w, height: barH).fill()

        let bufClamped = min(1, max(0, buffered))
        if bufClamped > 0.001 {
            NSColor.white.withAlphaComponent(0.42).setFill()
            NSRect(x: 0, y: 0, width: w * CGFloat(bufClamped), height: barH).fill()
        }

        if !sponsorRanges.isEmpty {
            NSColor(srgbRed: 0.18, green: 0.80, blue: 0.44, alpha: 0.82).setFill()
            for seg in sponsorRanges {
                let s = min(1, max(0, seg.start))
                let e = min(1, max(s, seg.end))
                let segW = max(2, w * CGFloat(e - s))
                NSRect(x: w * CGFloat(s), y: 0, width: segW, height: barH).fill()
            }
        }

        let progClamped = min(1, max(0, progress))
        if progClamped > 0.0005 {
            NSColor(srgbRed: 0.984, green: 0.447, blue: 0.600, alpha: 0.96).setFill()
            NSRect(x: 0, y: 0, width: w * CGFloat(progClamped), height: barH).fill()
        }

        let tickXs = BiliProgressBarView.computeChapterTickPositions(marks: chapterMarks, width: w, minGap: 6.0)
        if !tickXs.isEmpty {
            for x in tickXs {
                NSColor.black.withAlphaComponent(0.75).setFill()
                NSRect(x: x - 1.0, y: 0, width: 2.0, height: h).fill()
                NSColor.white.withAlphaComponent(0.92).setFill()
                NSRect(x: x - 0.5, y: 0, width: 1.0, height: h).fill()
            }
        }
    }
}

final class BiliVolumeSliderView: NSView {
    var value: Float = 0.8 { didSet { needsDisplay = true } }
    var isMuted: Bool = false { didSet { needsDisplay = true } }
    private var isHovering = false
    private(set) var isDragging = false
    func cancelDrag() { isDragging = false; needsDisplay = true }
    private var trackingArea: NSTrackingArea?
    var onChange: ((Float, Bool) -> Void)?

    override func isAccessibilityElement() -> Bool { true }
    override func accessibilityRole() -> NSAccessibility.Role? { .slider }
    override func accessibilityLabel() -> String? { "音量" }
    override func accessibilityMinValue() -> Any? { NSNumber(value: 0) }
    override func accessibilityMaxValue() -> Any? { NSNumber(value: 1) }
    override func accessibilityValue() -> Any? { NSNumber(value: isMuted ? Float(0) : value) }
    override func accessibilityPerformIncrement() -> Bool { accessibilityStep(0.05) }
    override func accessibilityPerformDecrement() -> Bool { accessibilityStep(-0.05) }

    private func accessibilityStep(_ delta: Float) -> Bool {
        guard !isDragging, let onChange else { return false }
        let current: Float = isMuted ? 0 : value
        let next = min(1, max(0, current + delta))
        guard next != current else { return false }
        value = next
        isMuted = next <= 0.001
        onChange(next, true)
        NSAccessibility.post(element: self, notification: .valueChanged)
        return true
    }

    override init(frame frameRect: NSRect) {
        super.init(frame: frameRect)
        wantsLayer = true
    }
    required init?(coder: NSCoder) { fatalError() }

    override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }

    override func updateTrackingAreas() {
        super.updateTrackingAreas()
        if let trackingArea { removeTrackingArea(trackingArea) }
        let area = NSTrackingArea(rect: bounds, options: [.mouseEnteredAndExited, .activeInKeyWindow, .inVisibleRect], owner: self, userInfo: nil)
        addTrackingArea(area)
        trackingArea = area
    }

    private func level(for event: NSEvent) -> Float {
        let pt = convert(event.locationInWindow, from: nil)
        let pad: CGFloat = 5
        let usable = max(1, bounds.width - pad * 2)
        return Float(min(1, max(0, (pt.x - pad) / usable)))
    }

    override func mouseEntered(with event: NSEvent) { isHovering = true; needsDisplay = true }
    override func mouseExited(with event: NSEvent) { isHovering = false; needsDisplay = true }

    override func mouseDown(with event: NSEvent) {
        isDragging = true
        let v = level(for: event)
        value = v
        isMuted = v <= 0.001
        onChange?(v, false)
        needsDisplay = true
    }

    override func mouseDragged(with event: NSEvent) {
        guard isDragging else { return }
        let v = level(for: event)
        value = v
        isMuted = v <= 0.001
        onChange?(v, false)
        needsDisplay = true
    }

    override func mouseUp(with event: NSEvent) {
        guard isDragging else { return }
        let v = level(for: event)
        value = v
        isMuted = v <= 0.001
        isDragging = false
        onChange?(v, true)
        needsDisplay = true
    }

    override func draw(_ dirtyRect: NSRect) {
        let pad: CGFloat = 5
        let trackW = max(1, bounds.width - pad * 2)
        let active = isHovering || isDragging
        let trackH: CGFloat = active ? 4.0 : 3.0
        let trackY = floor((bounds.height - trackH) / 2)
        let r = trackH / 2

        NSColor.white.withAlphaComponent(0.24).setFill()
        NSBezierPath(roundedRect: NSRect(x: pad, y: trackY, width: trackW, height: trackH), xRadius: r, yRadius: r).fill()

        let effective = isMuted ? 0 : min(1, max(0, value))
        let fillW = trackW * CGFloat(effective)
        let pink = NSColor(srgbRed: 0.984, green: 0.447, blue: 0.600, alpha: 1.0)
        if fillW > 0.5 {
            pink.setFill()
            NSBezierPath(roundedRect: NSRect(x: pad, y: trackY, width: fillW, height: trackH), xRadius: r, yRadius: r).fill()
        }

        let thumbD: CGFloat = active ? 11 : 9
        let cx = pad + fillW
        let cy = bounds.height / 2
        let thumbRect = NSRect(x: cx - thumbD / 2, y: cy - thumbD / 2, width: thumbD, height: thumbD)
        NSColor.white.setFill()
        NSBezierPath(ovalIn: thumbRect).fill()
    }
}

struct LiveBufferingPolicy {
    enum Action: Equatable {
        case none
        case showBuffering
        case reconnect
    }

    static let hintAfterSec: Double = 1.2
    static let reconnectAfterSec: Double = 10.0

    private(set) var bufferingSince: Double? = nil
    private(set) var hintShown: Bool = false

    var isBuffering: Bool { bufferingSince != nil }

    mutating func tick(now: Double, buffering: Bool, eligible: Bool) -> Action {
        guard eligible, buffering else {
            reset()
            return .none
        }
        let start = bufferingSince ?? now
        if bufferingSince == nil { bufferingSince = start }
        let age = now - start
        if age >= Self.reconnectAfterSec {
            reset()
            return .reconnect
        }
        if !hintShown && age >= Self.hintAfterSec {
            hintShown = true
            return .showBuffering
        }
        return .none
    }

    mutating func reset() {
        bufferingSince = nil
        hintShown = false
    }
}

@MainActor
final class PlayerApp: NSObject, NSApplicationDelegate, NSWindowDelegate, @preconcurrency AVPlayerViewPictureInPictureDelegate, NSTableViewDataSource, NSTableViewDelegate, NSSearchFieldDelegate {
    var window: NSWindow!
    var pictureInPictureActive = false
    let player = AVPlayer()
    let view = AVPlayerView()
    let rotatedVideo = RotatedVideoOverlay(frame: .zero)
    let rotateButton = NSButton(title: "旋转 0°", target: nil, action: nil)
    let sleepTimerButton = NSButton(title: "", target: nil, action: nil)
    let floatButton = NSButton(title: "", target: nil, action: nil)
    let fullScreenButton = NSButton(title: "全屏", target: nil, action: nil)
    var floatingMenuItem: NSMenuItem?
    var sleepTimerMenu: NSMenu?
    var sleepTimer: Timer?
    var sleepDeadline: Date?
    var sleepStopAfterCurrent = false
    var sleepCloseWindow = false
    let liveRefreshButton = NSButton(title: "刷新", target: nil, action: nil)
    var isLiveRefreshing = false
    let qualityButton = NSButton(title: "画质", target: nil, action: nil)
    let rateButton = NSButton(title: "1×", target: nil, action: nil)
    let subtitleButton = NSButton(title: "字幕", target: nil, action: nil)
    let chapterButton = NSButton(title: "章节", target: nil, action: nil)
    var chapters: [ChapterEntry] = []
    var chapterTask: Task<Void, Never>?
    var lastChapterIndex: Int = -1
    var videoShot: VideoShotPayload?
    var videoShotTask: Task<Void, Never>?
    var spriteCache: [Int: CGImage] = [:]
    var spriteLoading: Set<Int> = []
    let iconHoverPill = NSView()
    let iconHoverLabel = NSTextField(labelWithString: "")
    private var buttonWidths: [NSButton: NSLayoutConstraint] = [:]
    private var barTitles: [NSButton: String] = [:]
    let hoverPreviewPill = NSVisualEffectView()
    let hoverPreviewImage = NSImageView()
    let hoverPreviewLabel = NSTextField(labelWithString: "")
    let bottomGradientBackdrop = BottomGradientBackdropView(frame: .zero)
    let toolbarContainer = NSView()
    let progressBar = BiliProgressBarView(frame: .zero)
    let playPauseButton = NSButton(title: "", target: nil, action: nil)
    let timeLabel = NSTextField(labelWithString: "00:00 / 00:00")
    let volumeButton = NSButton(title: "", target: nil, action: nil)
    let volumeSlider = BiliVolumeSliderView(frame: .zero)
    var primaryLeftStack: NSStackView!
    var primaryRightStack: NSStackView!
    private var scrubGeneration: Int?
    private var hoverTarget: (fraction: Double, windowPoint: NSPoint, sheet: Int?)?
    private var subtitlesExplicitlyOff = false
    private var nativeGroup: AVMediaSelectionGroup?
    private var systemControls = false
    private var isClassicUi: Bool { descriptor?.playerUiStyle?.lowercased() == "classic" }
    private var showingClassicBar = false
    private weak var systemControlsItem: NSMenuItem?
    private weak var videoSingleClick: NSClickGestureRecognizer?
    var pendingSingleClickWork: DispatchWorkItem?
    var lastPlayIconPlaying: Bool?
    let toolbarScroll = HorizontalToolbarScrollView()
    var toolbar: NSStackView!
    var chromeHidden = false
    var chromeHideDelay: Double = 1.5
    var chromeHideMenu: NSMenu?
    var chromeTimer: Timer?
    var activityMonitor: Any?
    let statusPill = NSVisualEffectView()
    let status = NSTextField(wrappingLabelWithString: "正在载入…")
    var observation: NSKeyValueObservation?
    var timer: Timer?
    var monitor: Any?
    var keyUpMonitor: Any?
    var holdTimer: Timer?
    enum HoldSource { case arrow, mouse }
    var holdSource: HoldSource?
    private var mouseHoldOrigin = NSPoint.zero
    private var suppressVideoClick = false
    var boostActive = false
    var rateBeforeBoost: Float = 1.0
    var tempDirectory: URL?
    var task: Task<Void, Never>?
    var cacheTask: Task<Void,Never>?
    var cacheStarted = false
    var cacheDone = false
    var preparedAsset: AVAsset?
    var streamingAssets: [AVURLAsset] = []
    var preloading = false
    var firstFrameSeconds: Double?
    var prepareSeconds: Double = 0
    var videoOutput: AVPlayerItemVideoOutput?
    var startedAt = Date()
    var initialTime: Double?
    var hasFrame = false
    var playbackFailed = false
    var playingSince: Date?
    var trackCounts = (video: 0, audio: 0)
    var finished = false
    var selfTest = false
    let testProgress: Double = {
        guard let raw = ProcessInfo.processInfo.environment["BILIDESK_TEST_PROGRESS"], let value = Double(raw), value.isFinite else { return 0.75 }
        return max(0.75, min(30, value))
    }()
    var downloadProgress: [String: String] = [:]
    var descriptor: Descriptor?
    var descriptorBase: URL?
    var generation = 0
    var danmakuGeneration = 0
    var endObserver: NSObjectProtocol?
    var stallObserver: NSObjectProtocol?
    var navigationTask: Task<Void, Never>?
    let selectButton = NSButton(title: "选集", target: nil, action: nil)
    let nextButton = NSButton(title: "下一集", target: nil, action: nil)
    let detailsButton = NSButton(title: "简介", target: nil, action: nil)
    let commentsButton = NSButton(title: "评论", target: nil, action: nil)
    let liveChatButton = NSButton(title: "实时弹幕", target: nil, action: nil)
    let danmakuButton = NSButton(title: "弹幕", target: nil, action: nil)
    let danmakuSettingsButton = NSButton(title: "", target: nil, action: nil)
    let listenButton = NSButton(title: "听视频", target: nil, action: nil)
    let danmakuInput = NSTextField(string: "")
    let danmakuSendButton = NSButton(title: "", target: nil, action: nil)
    var danmakuSending = false
    var danmakuPopover: NSPopover?
    var isAudioOnlyMode = false
    let listenOverlay = NSView()
    private let listenVolumeLabel = NSTextField(labelWithString: "音量")
    private let listenAuthor = NSTextField(labelWithString: "")
    private let listenTime = NSTextField(labelWithString: "")
    fileprivate let listenProgress = NSSlider(value: 0, minValue: 0, maxValue: 1, target: nil, action: nil)
    private let listenVolume = NSSlider(value: 0, minValue: 0, maxValue: 1, target: nil, action: nil)
    fileprivate let listenPlay = NSButton(title: "播放", target: nil, action: nil)
    private let listenSleep = NSButton(title: "睡眠定时", target: nil, action: nil)
    let listenBackToVideoButton = NSButton(title: "切回视频画面", target: nil, action: nil)
    let listenCoverView = NSImageView()
    let listenTitleLabel = NSTextField(wrappingLabelWithString: "")
    let listenBarsStack = NSStackView()
    var listenBarViews: [NSView] = []
    var listenAnimTimer: Timer?
    let volumeOsd = NSVisualEffectView()
    let volumeOsdLabel = NSTextField(labelWithString: "")
    var volumeOsdHideWork: DispatchWorkItem?
    var volumeSaveWork: DispatchWorkItem?
    var volumeBeforeMute: Float = 0
    var wheelVolumeAccum: CGFloat = 0
    let danmakuOverlay = DanmakuOverlay(frame: .zero)
    var danmakuTask: Task<Void, Never>?
    var danmakuLoaded = false
    var danmakuScreenshotSaved = false
    var danmakuOptionsVersion = 0
    let subtitleOverlay = SubtitleOverlay(frame: .zero)
    var subtitleListTask: Task<Void, Never>?
    var primarySubtitleCueTask: Task<Void, Never>?
    var secondarySubtitleCueTask: Task<Void, Never>?
    var onlineViewersTask: Task<Void, Never>?
    var sponsorTask: Task<Void, Never>?
    var sponsorSegments: [SponsorSegmentItem] = []
    var skippedSponsorUuids: Set<String> = []
    var lastSponsorUndoOrigin: Double?
    let sponsorPill = NSVisualEffectView()
    let sponsorLabel = NSTextField(labelWithString: "")
    let sponsorUndoButton = NSButton(title: "撤回", target: nil, action: nil)
    var sponsorPillHideUntil: Date?
    var subtitleTracks: [SubtitleTrackSummary] = []
    var subtitleHasLogin = true
    var activePrimarySubtitleLan: String?
    var activeSecondarySubtitleLan: String?
    var usingNativeCC = false
    var subtitleMenu: NSMenu?
    var rateMenu: NSMenu?
    var rateMenuItem: NSMenuItem?
    var skipToastUntil: Date?
    var lastProgressSent = Date.distantPast
    var wasPlaying = false
    var resumed = false
    var playbackMode = 0 // 0 single, 1 loop, 2 sequential
    var playbackRate: Float = 1
    var modeMenu: NSMenu?
    var qualityMenu: NSMenu?
    let navigationLabel = NSTextField(labelWithString: "")
    var navigationBusy = false
    var pendingEndGeneration: Int?
    var queueSelfTest = false
    var danmakuSelfTest = false
    var selectionSelfTest = false
    var selectionTestSteps = 0
    var loadedItems = 0
    var endEvents = 0
    var picker: NSView?
    let sidebar = NSVisualEffectView()
    let edgeToggle = NSButton(title: "", target: nil, action: nil)
    let playerThemeButton = NSButton(title: "", target: nil, action: nil)
    let miniProgressBar = BiliMiniProgressBarView(frame: .zero)
    var currentChromeIsLight = false
    let drawerTabs = NSSegmentedControl(labels: ["简介", "评论", "选集"], trackingMode: .selectOne, target: nil, action: nil)
    let detailPanel = DetailPanelView(frame: .zero)
    let commentsPanel = CommentsPanelView(frame: .zero)
    let liveDanmakuPanel = LiveDanmakuPanelView(frame: .zero)
    let episodesContainer = NSView()
    var liveAllLines: [String] = []
    var currentLiveLineIndex = 0
    var liveBufferingPolicy = LiveBufferingPolicy()
    var liveBufferingHintVisible = false
    var liveReconnectCountByHost: [String: Int] = [:]
    var liveTriedLineIndices: Set<Int> = []
    var liveHealthySince: TimeInterval?
    var progressTimer: Timer?
    var activeDrawerTab = 2
    var detailLoadedBvid: String?
    var commentsLoadedBvid: String?
    var detailLoadTask: Task<Void, Never>?
    let sidebarHeader = NSTextField(labelWithString: "选集 / 合集")
    let sidebarClose = NSButton(title: "›", target: nil, action: nil)
    var sidebarBuilt = false
    let coverCache = NSCache<NSString, NSImage>()
    var coverTasks: [String: Task<Void, Never>] = [:]
    var coverDecodeCount = 0
    var sidebarToggleTestPassed = false
    var pickerGroups: [NavigationGroup] = []
    let collectionButton = NSButton(title: "订阅合集", target: nil, action: nil)
    var collectionEpoch = 0
    var collectionMid: Int64 = 0
    var subscribed = false

    @objc func toggleCollection() { refreshCollection(change: true) }
    func refreshCollection(change: Bool = false) {
        collectionEpoch += 1
        let epoch = collectionEpoch
        collectionButton.isEnabled = false
        if !change { collectionButton.isHidden = true }
        guard let bv = descriptor?.bvid, !bv.isEmpty else { return }
        var body: [String: Any] = ["bvid": bv]
        if change { body["subscribe"] = !subscribed; body["mid"] = collectionMid }
        Task {
            do {
                let (data, code) = try await bridgeRequest(path: "collection", body: body)
                guard epoch == collectionEpoch, bv == descriptor?.bvid else { return }
                guard code != 204 else { collectionButton.isHidden = true; return }
                struct Relation: Decodable { let subscribed: Bool; let mid: Int64 }
                let relation = try JSONDecoder().decode(Relation.self, from: data)
                collectionMid = relation.mid
                subscribed = relation.subscribed
                collectionButton.title = subscribed ? "已订阅" : "订阅合集"
                collectionButton.isEnabled = true
                collectionButton.isHidden = false
            } catch {
                if epoch == collectionEpoch && change { setStatus(error.localizedDescription); refreshCollection() }
            }
        }
    }

    func openInlineLink(_ value: String) {
        Task {
            do { _ = try await bridgeRequest(path: "link", body: ["url": value]) }
            catch {
                if let url = URL(string: value), ["http","https"].contains(url.scheme ?? "") { NSWorkspace.shared.open(url) }
            }
        }
    }

    func listenForParts() async {
        struct Selection: Decodable { let part: Int; let bvid: String }
        while !Task.isCancelled {
            do {
                let (data, code) = try await bridgeRequest(path: "pending")
                if code == 204 { continue }
                let selection = try JSONDecoder().decode(Selection.self, from: data)
                while navigationBusy { try await Task.sleep(nanoseconds: 100_000_000) }
                if selection.bvid == descriptor?.bvid {
                    navigate(path: "select", body: ["kind":"parts", "index":selection.part - 1])
                }
            } catch { return }
        }
    }

    let groupSelector = NSPopUpButton()
    let pickerTable = NSTableView()
    let pickerSearch = NSSearchField()
    let pickerProgress = NSTextField(labelWithString: "")
    let pickerRetry = NSButton(title: "重试加载", target: nil, action: nil)
    var pickerItems: [NavigationItem] = []
    var pickerLoadTask: Task<Void, Never>?
    var pickerLoadError: String?
    var fullListSelfTest = false
    var fullListTestStarted = false
    var fullListSelectionSent = false
    var verifiedListCounts: [String: Int] = [:]

    func applicationDidFinishLaunching(_ notification: Notification) {
        let args = playerArguments(Array(CommandLine.arguments.dropFirst()))
        queueSelfTest = args.first == "--self-test-queue"
        selectionSelfTest = args.first == "--self-test-select"
        fullListSelfTest = args.first == "--self-test-full-list"
        danmakuSelfTest = args.first == "--self-test-danmaku"
        selfTest = args.first == "--self-test" || queueSelfTest || selectionSelfTest || fullListSelfTest || danmakuSelfTest
        if selfTest { player.isMuted = true }
        let inputs = selfTest ? Array(args.dropFirst()) : args
        guard inputs.count == 1 else {
            fail("Usage: BiliDeskPlayer [--self-test] descriptor.json (self-test also accepts local MP4)")
            return
        }
        setupWindow()
        timer = Timer(timeInterval: 0.1, repeats: true) { [weak self] _ in
            MainActor.assumeIsolated { self?.tick() }
        }
        RunLoop.main.add(timer!, forMode: .common)
        progressTimer = Timer(timeInterval: 0.033, repeats: true) { [weak self] _ in
            MainActor.assumeIsolated { self?.tickSmoothProgress() }
        }
        RunLoop.main.add(progressTimer!, forMode: .common)
        do {
            let path = URL(fileURLWithPath: inputs[0]).standardizedFileURL
            let descriptor: Descriptor
            if selfTest && path.pathExtension.lowercased() != "json" {
                descriptor = Descriptor(title: "Self-test", videoUrl: path.absoluteString)
            } else {
                descriptor = try JSONDecoder().decode(Descriptor.self, from: Data(contentsOf: path))
            }
            descriptorBase = path.deletingLastPathComponent()
            load(descriptor)
        } catch { fail(error.localizedDescription) }
    }

    func load(_ descriptor: Descriptor, preload: Bool = false, preserveLiveDanmaku: Bool = false) {
        if selfTest { FileHandle.standardError.write(Data("load item: \(loadedItems + 1)\n".utf8)) }
        flushProgress(wait: true)
        cancelInteractions()
        nativeGroup = nil
        let samePart = descriptor.bvid?.isEmpty == false && descriptor.bvid == self.descriptor?.bvid
            && (descriptor.cid ?? 0) > 0 && descriptor.cid == self.descriptor?.cid
        if !samePart { subtitlesExplicitlyOff = false }
        cancelPendingSeek()
        generation += 1
        let version = generation
        wasPlaying = false; resumed = false; lastProgressSent = Date()
        liveBufferingPolicy.reset()
        liveBufferingHintVisible = false
        liveHealthySince = nil
        if !preserveLiveDanmaku { liveTriedLineIndices = [] }
        let oldTask = task, oldCacheTask = cacheTask
        oldTask?.cancel(); oldCacheTask?.cancel(); cacheTask = nil
        for asset in streamingAssets { asset.cancelLoading() }; streamingAssets = []
        preparedAsset = nil; cacheStarted = false; cacheDone = false
        preloading = preload; firstFrameSeconds = nil; prepareSeconds = 0
        observation = nil
        if let endObserver { NotificationCenter.default.removeObserver(endObserver); self.endObserver = nil }
        if let stallObserver { NotificationCenter.default.removeObserver(stallObserver); self.stallObserver = nil }
        player.pause()
        player.replaceCurrentItem(with: nil)
        VideoCache.release()
        let initialPlayback = self.descriptor == nil
        self.descriptor = descriptor
        collectionEpoch += 1
        collectionButton.isHidden = true
        if initialPlayback && descriptor.bridgeUrl != nil && !(descriptor.bvid ?? "").isEmpty {
            Task { await listenForParts() }
        }
        if descriptor.liveDanmakuUrl != nil {
            playbackRate = 1.0
            player.defaultRate = 1.0
            rateButton.title = "倍速"
            for item in rateMenu?.items ?? [] { item.state = item.tag == 100 ? .on : .off }
            rateMenuItem?.isHidden = true
        } else {
            rateMenuItem?.isHidden = false
        }
        if descriptor.liveDanmakuUrl != nil && !preserveLiveDanmaku {
            var lines: [String] = []
            if !descriptor.videoUrl.isEmpty { lines.append(descriptor.videoUrl) }
            for b in descriptor.backupUrls ?? [] where !b.isEmpty && !lines.contains(b) {
                lines.append(b)
            }
            liveAllLines = lines
            currentLiveLineIndex = 0
            liveTriedLineIndices = lines.isEmpty ? [] : [0]
        }
        updateQualityMenu()
        if initialPlayback {
            setVolume(selfTest ? 0 : Float(descriptor.volume ?? 80) / 100)
            playbackMode = descriptor.autoAdvance == true ? 2 : 0
            if let delay = descriptor.chromeHideSeconds, delay.isFinite {
                chromeHideDelay = min(8.0, max(0.5, delay))
            }
            updateModeMenu()
            updateChromeHideMenu()
        }
        hasFrame = false; playbackFailed = false; playingSince = nil; initialTime = nil
        startedAt = Date(); downloadProgress = [:]
        window.title = descriptor.title ?? "BiliDesk Player"
        window.subtitle = descriptor.navigationLabel ?? ""
        navigationLabel.stringValue = descriptor.navigationLabel ?? ""
        applyChromeTheme(descriptor.chromeTheme)
        setStatus("正在载入…")
        updateButtons()
        if initialPlayback && descriptor.autoOpenComments == true && descriptor.liveDanmakuUrl == nil && descriptor.bridgeUrl != nil && !selfTest {
            openDrawer(tab: 1)
        }
        skipToastUntil = nil
        isAudioOnlyMode = descriptor.audioOnly == true
        updateListenOverlay()
        onlineViewersTask?.cancel()
        detailPanel.setOnlineViewers(nil)
        sponsorTask?.cancel()
        sponsorSegments = []
        skippedSponsorUuids = []
        lastSponsorUndoOrigin = nil
        hideSponsorPill()
        if descriptor.bridgeUrl != nil && descriptor.liveDanmakuUrl == nil && !selfTest {
            startOnlineViewersPolling(version: version)
            reloadSponsorSegments(version: version)
        }
        if !preserveLiveDanmaku {
            danmakuGeneration += 1
            danmakuTask?.cancel(); danmakuOverlay.clear(); danmakuLoaded = false; danmakuScreenshotSaved = false
            danmakuButton.isHidden = descriptor.danmakuAvailable != true
            let dmOn = descriptor.danmakuEnabled != false
            danmakuOverlay.enabled = descriptor.danmakuAvailable == true && dmOn
            updateDanmakuButtonStyle()
            if descriptor.liveDanmakuUrl != nil {
                liveDanmakuPanel.reset(fallbackTitle: descriptor.title ?? "直播间")
                reloadDanmaku()
            } else if danmakuOverlay.enabled {
                reloadDanmaku()
            }
        } else if descriptor.liveDanmakuUrl != nil && (!danmakuLoaded || danmakuTask == nil) {
            reloadDanmaku()
        }
        subtitleListTask?.cancel()
        cancelSubtitleCueTasks()
        usingNativeCC = false
        if samePart {
            // Quality/line switches replace the player item, not the subtitle timeline.
            subtitleOverlay.update(time: .nan)
        } else {
            subtitleOverlay.clear()
            subtitleOverlay.enabled = false
            subtitleTracks = []
            activePrimarySubtitleLan = nil
            activeSecondarySubtitleLan = nil
        }
        if let local = descriptor.localSubtitles {
            subtitleTracks = local.map { SubtitleTrackSummary(lan: $0.lan, label: $0.label, isAi: false) }
            if let first = local.first, !subtitlesExplicitlyOff { applySubtitleTrack(first, isSecondary: false) }
        }
        subtitleButton.isHidden = descriptor.bridgeUrl == nil && subtitleTracks.isEmpty
        updateSubtitleMenu()
        chapterTask?.cancel(); chapters = []; lastChapterIndex = -1; chapterButton.isHidden = true
        progressBar.progress = 0
        progressBar.buffered = 0
        progressBar.sponsorRanges = []
        progressBar.chapterMarks = []
        miniProgressBar.progress = 0
        miniProgressBar.buffered = 0
        miniProgressBar.sponsorRanges = []
        miniProgressBar.chapterMarks = []
        lastPlayIconPlaying = nil
        videoShotTask?.cancel(); videoShot = nil; spriteCache = [:]; spriteLoading = []; hoverPreviewPill.isHidden = true
        layoutPlayer()
        if descriptor.bridgeUrl != nil {
            reloadSubtitleList()
            reloadChapters()
            reloadVideoShot()
        }
        detailLoadTask?.cancel(); detailLoadedBvid = nil; commentsLoadedBvid = nil
        commentsPanel.invalidateVideo()
        drawerTabs.setLabel("评论", forSegment: 1)
        if picker != nil && descriptor.bridgeUrl != nil {
            DispatchQueue.main.async { [weak self] in
                guard let self, self.picker != nil else { return }
                if self.activeDrawerTab == 0 { self.loadDetailTabIfNeeded(force: true) }
                else if self.activeDrawerTab == 1 { self.loadCommentsTabIfNeeded(force: true) }
            }
        }
        task = Task { [self] in
            await oldTask?.value; await oldCacheTask?.value
            guard version == generation, !Task.isCancelled else { return }
            if let directory = tempDirectory { try? FileManager.default.removeItem(at: directory); tempDirectory = nil }
            do {
                let asset = try await (preload ? preparePreloaded(descriptor,relativeTo:descriptorBase!) : prepare(descriptor,relativeTo:descriptorBase!))
                try Task.checkCancellation()
                guard version == generation else { return }
                let isHLS = !preload && !VideoCache.hit && (descriptor.progressiveUrl != nil || URL(string:descriptor.videoUrl)?.pathExtension.lowercased() == "m3u8")
                trackCounts = (0,0)
                if !isHLS {
                trackCounts = (try await asset.loadTracks(withMediaType: .video).count,
                               try await asset.loadTracks(withMediaType: .audio).count)
                if descriptor.audioOnly == true {
                    guard trackCounts.audio > 0 else { throw PlayerError(message: "媒体没有音频轨道") }
                } else {
                    guard trackCounts.video > 0 else { throw PlayerError(message: "媒体没有视频轨道") }
                    for track in try await asset.loadTracks(withMediaType: .video) {
                        for format in try await track.load(.formatDescriptions) {
                            if CMFormatDescriptionGetMediaSubType(format) == 0x68657631 {
                                throw PlayerError(message: "该视频采用 hev1，AVKit 可能只播放声音。请关闭播放器，在更新版客户端重新打开以获取 H.264 视频。")
                            }
                        }
                    }
                    if selfTest && trackCounts.audio == 0 { throw PlayerError(message: "Self-test requires an audio track") }
                }
                }
                preparedAsset = asset; prepareSeconds = Date().timeIntervalSince(startedAt)
                let item = AVPlayerItem(asset: asset)
                // Let AVFoundation manage VOD forward buffering and wait for buffer/audio clock readiness;
                // for Live (especially default 10000 原画), request a 5s forward buffer (6s if host reconnected >= 2 times) to absorb CDN jitter.
                item.preferredForwardBufferDuration = descriptor.liveDanmakuUrl != nil
                    ? self.liveForwardBufferSeconds(for: descriptor.videoUrl)
                    : 0
                player.automaticallyWaitsToMinimizeStalling = true
                // Only attach 32BGRA videoOutput during self-tests: attaching 8-bit 32BGRA readback on normal playback
                // interferes with 10-bit HEVC HDR hardware decoding on macOS AVKit.
                if selfTest {
                    let output = AVPlayerItemVideoOutput(pixelBufferAttributes: [kCVPixelBufferPixelFormatTypeKey as String: kCVPixelFormatType_32BGRA])
                    item.add(output)
                    videoOutput = output
                } else {
                    videoOutput = nil
                }
                observation = item.observe(\.status, options: [.initial, .new]) { [weak self] item, _ in
                    let state = item.status
                    let error = item.error?.localizedDescription
                    Task { @MainActor in
                        guard let self, !self.finished, version == self.generation else { return }
                        if state == .failed { self.fail(error ?? "AVPlayerItem failed") }
                        if state == .readyToPlay {
                            if isHLS { self.trackCounts = (item.tracks.filter { $0.assetTrack?.mediaType == .video }.count,item.tracks.filter { $0.assetTrack?.mediaType == .audio }.count) }
                            self.hideStatus()
                            if !self.resumed, let resume = descriptor.resumeSeconds, resume >= 3 {
                                self.resumed = true
                                self.player.seek(to: CMTime(seconds: Double(resume), preferredTimescale: 600)) { [weak self] _ in Task { @MainActor in guard let self, version == self.generation else { return }; self.player.play() } }
                            } else { self.player.play() }
                        }
                    }
                }
                endObserver = NotificationCenter.default.addObserver(forName: .AVPlayerItemDidPlayToEndTime, object: item, queue: .main) { [weak self] _ in
                    Task { @MainActor in
                        guard let self, version == self.generation, !self.finished else { return }
                        self.endEvents += 1; self.startBackgroundCache()
                        if self.sleepStopAfterCurrent { self.triggerSleepStop(); return }
                        if self.playbackMode == 1 { self.player.seek(to: .zero); self.player.play(); return }
                        if self.playbackMode == 2 {
                            if self.navigationBusy { self.pendingEndGeneration = version }
                            else { self.navigate(path: "next", body: [:]) }
                        }
                    }
                }
                stallObserver = NotificationCenter.default.addObserver(forName: .AVPlayerItemPlaybackStalled, object: item, queue: .main) { [weak self] _ in
                    Task { @MainActor in
                        try? await Task.sleep(nanoseconds: 500_000_000)
                        guard let self, version == self.generation, !self.finished, !self.playbackFailed else { return }
                        if self.player.timeControlStatus != .paused && self.player.rate == 0 {
                            self.player.play()
                        }
                    }
                }
                loadedItems += 1
                player.replaceCurrentItem(with: item)
                Task { @MainActor [weak self, weak item] in
                    guard let item, let group = try? await item.asset.loadMediaSelectionGroup(for: .legible),
                          let self, self.generation == version, self.player.currentItem === item else { return }
                    self.nativeGroup = group
                    if self.subtitleOverlay.enabled || self.subtitlesExplicitlyOff { item.select(nil, in: group) }
                    self.usingNativeCC = item.currentMediaSelection.selectedMediaOption(in: group) != nil
                    self.updateSubtitleMenu()
                    self.layoutPlayer()
                }
            } catch is CancellationError { }
              catch { if version == generation && !Task.isCancelled { fail(error.localizedDescription) } }
        }
    }

    func styleCapsuleButton(_ button: NSButton, title: String? = nil, symbol: String? = nil, tooltip: String? = nil) {
        if let title { button.title = title }
        button.isBordered = false
        button.bezelStyle = .regularSquare
        button.font = .systemFont(ofSize: 12, weight: .medium)
        button.contentTintColor = NSColor.white.withAlphaComponent(0.94)
        button.wantsLayer = true
        button.layer?.cornerRadius = 7
        button.layer?.backgroundColor = NSColor.clear.cgColor
        if let symbol, let img = NSImage(systemSymbolName: symbol, accessibilityDescription: title) {
            button.image = img
            button.imagePosition = (title?.isEmpty == false) ? .imageLeading : .imageOnly
            button.imageHugsTitle = true
        }
        if let tooltip { button.toolTip = tooltip }
        button.setContentHuggingPriority(.required, for: .horizontal)
        button.translatesAutoresizingMaskIntoConstraints = false
        let minimum = button.widthAnchor.constraint(greaterThanOrEqualToConstant: button.title.isEmpty ? 28 : 48)
        buttonWidths[button] = minimum
        if symbol != nil { barTitles[button] = button.title }
        NSLayoutConstraint.activate([button.heightAnchor.constraint(equalToConstant: 26), minimum])
    }

    func setStatus(_ message: String) {
        if message.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
            hideStatus()
            return
        }
        status.stringValue = message
        statusPill.isHidden = false
        status.isHidden = false
    }

    func hideStatus() {
        statusPill.isHidden = true
        status.isHidden = true
    }

    func updateDanmakuButtonStyle() {
        let on = danmakuOverlay.enabled
        let pink = NSColor(calibratedRed: 0.984, green: 0.447, blue: 0.600, alpha: 1)
        danmakuButton.contentTintColor = on ? pink : NSColor.white.withAlphaComponent(0.75)
        danmakuButton.layer?.backgroundColor = on
            ? pink.withAlphaComponent(0.22).cgColor
            : NSColor.clear.cgColor
        if let img = NSImage(systemSymbolName: on ? "text.bubble.fill" : "text.bubble", accessibilityDescription: "弹幕") {
            danmakuButton.image = img
        }
    }

    func updateSubtitleButtonStyle() {
        let previousTitle = subtitleButton.title
        let on = subtitleOverlay.enabled || usingNativeCC
        let pink = NSColor(calibratedRed: 0.984, green: 0.447, blue: 0.600, alpha: 1)
        subtitleButton.contentTintColor = on ? pink : NSColor.white.withAlphaComponent(subtitleTracks.isEmpty ? 0.55 : 0.92)
        subtitleButton.layer?.backgroundColor = on
            ? pink.withAlphaComponent(0.22).cgColor
            : NSColor.clear.cgColor
        if let img = NSImage(systemSymbolName: on ? "captions.bubble.fill" : "captions.bubble", accessibilityDescription: "字幕") {
            subtitleButton.image = img
        }
        if activePrimarySubtitleLan != nil && activeSecondarySubtitleLan != nil {
            setBarTitle(subtitleButton, "双语")
        } else if on {
            setBarTitle(subtitleButton, "字幕开")
        } else {
            setBarTitle(subtitleButton, subtitleTracks.isEmpty ? "字幕" : "字幕(\(subtitleTracks.count))")
        }
        if subtitleButton.title != previousTitle { layoutPlayer() }
    }

    func setupWindow() {
        window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 1200, height: 730),
                          styleMask: [.titled, .closable, .miniaturizable, .resizable], backing: .buffered, defer: false)
        window.isReleasedWhenClosed = false
        window.delegate = self
        window.minSize = NSSize(width: 420, height: 260)
        window.appearance = NSAppearance(named: .darkAqua)
        window.backgroundColor = .black
        window.titlebarAppearsTransparent = true
        coverCache.countLimit = 100; coverCache.totalCostLimit = 40 * 1024 * 1024
        window.collectionBehavior = [.fullScreenPrimary]
        window.title = "BiliDesk Player"
        window.center()
        let content = window.contentView!
        content.wantsLayer = true
        content.layer?.backgroundColor = NSColor.black.cgColor
        view.frame = content.bounds
        view.autoresizingMask = []
        view.player = player
        view.controlsStyle = .none
        // AVKit's button opens its own presentation window; use our system-window toggle instead.
        view.showsFullScreenToggleButton = false
        view.allowsPictureInPicturePlayback = true
        view.pictureInPictureDelegate = self
        let singleClick = NSClickGestureRecognizer(target: self, action: #selector(handleVideoSingleClick(_:))); singleClick.numberOfClicksRequired = 1; singleClick.delaysPrimaryMouseButtonEvents = false; view.addGestureRecognizer(singleClick)
        videoSingleClick = singleClick
        let doubleClick = NSClickGestureRecognizer(target: self, action: #selector(handleVideoDoubleClick)); doubleClick.numberOfClicksRequired = 2; doubleClick.delaysPrimaryMouseButtonEvents = false; view.addGestureRecognizer(doubleClick)
        content.addSubview(view)
        let overlayHost = view.contentOverlayView ?? view
        rotatedVideo.frame = overlayHost.bounds
        rotatedVideo.isHidden = true
        overlayHost.addSubview(rotatedVideo)
        danmakuOverlay.frame = overlayHost.bounds
        overlayHost.addSubview(danmakuOverlay)
        subtitleOverlay.frame = overlayHost.bounds
        overlayHost.addSubview(subtitleOverlay, positioned: .above, relativeTo: danmakuOverlay)
        danmakuOverlay.attach(to: player)
        danmakuOverlay.onToast = { [weak self] in self?.showBriefToast($0) }
        danmakuOverlay.onAction = { [weak self] path, body in
            guard let self else { throw CancellationError() }
            let (data, _) = try await self.bridgeRequest(path: path, body: body)
            struct Response: Decodable { let ok: Bool; let message: String }
            let reply = try JSONDecoder().decode(Response.self, from: data)
            if !reply.ok { throw PlayerError(message: reply.message.isEmpty ? "操作失败，请稍后再试" : reply.message) }
        }
        danmakuOverlay.onSeekTimestamp = { [weak self] secs, label in
            self?.seekToTimestamp(secs, label: label)
        }

        sidebar.isHidden = true
        sidebar.material = .hudWindow
        sidebar.blendingMode = .withinWindow
        sidebar.state = .active
        sidebar.wantsLayer = true
        sidebar.appearance = NSAppearance(named: .darkAqua)
        sidebar.layer?.borderWidth = 0.5
        sidebar.layer?.borderColor = NSColor.white.withAlphaComponent(0.12).cgColor
        content.addSubview(sidebar)

        edgeToggle.target = self; edgeToggle.action = #selector(edgeToggleClicked)
        edgeToggle.bezelStyle = .regularSquare
        edgeToggle.wantsLayer = true; edgeToggle.layer?.cornerRadius = 10
        edgeToggle.isBordered = false; edgeToggle.appearance = NSAppearance(named: .darkAqua)
        edgeToggle.layer?.backgroundColor = NSColor(calibratedWhite: 0.1, alpha: 0.74).cgColor
        edgeToggle.layer?.borderWidth = 0.75
        edgeToggle.layer?.borderColor = NSColor.white.withAlphaComponent(0.16).cgColor
        edgeToggle.contentTintColor = .white
        edgeToggle.image = NSImage(systemSymbolName: "chevron.left", accessibilityDescription: "展开侧栏")
        edgeToggle.imagePosition = .imageOnly
        edgeToggle.toolTip = "展开侧栏"; edgeToggle.setButtonType(.momentaryPushIn)
        content.addSubview(edgeToggle)

        playerThemeButton.target = self; playerThemeButton.action = #selector(togglePlayerTheme)
        playerThemeButton.bezelStyle = .regularSquare
        playerThemeButton.wantsLayer = true; playerThemeButton.layer?.cornerRadius = 10
        playerThemeButton.isBordered = false; playerThemeButton.appearance = NSAppearance(named: .darkAqua)
        playerThemeButton.layer?.backgroundColor = NSColor(calibratedWhite: 0.1, alpha: 0.72).cgColor
        playerThemeButton.layer?.borderWidth = 0.75
        playerThemeButton.layer?.borderColor = NSColor.white.withAlphaComponent(0.16).cgColor
        playerThemeButton.contentTintColor = .white
        playerThemeButton.imagePosition = .imageOnly
        playerThemeButton.setButtonType(.momentaryPushIn)
        content.addSubview(playerThemeButton)

        miniProgressBar.isHidden = true
        content.addSubview(miniProgressBar)

        styleCapsuleButton(playPauseButton, title: "", symbol: "play.fill", tooltip: "播放 / 暂停（Space）")
        playPauseButton.target = self; playPauseButton.action = #selector(togglePlayPause)
        timeLabel.font = .monospacedDigitSystemFont(ofSize: 12, weight: .medium)
        timeLabel.textColor = NSColor.white.withAlphaComponent(0.92)
        timeLabel.lineBreakMode = .byTruncatingMiddle
        timeLabel.setContentCompressionResistancePriority(.defaultLow, for: .horizontal)
        timeLabel.setContentHuggingPriority(.required, for: .horizontal)
        styleCapsuleButton(volumeButton, title: "音量", symbol: "speaker.wave.2.fill", tooltip: "静音 / 取消静音（M）")
        volumeButton.target = self; volumeButton.action = #selector(volumeButtonClicked)
        volumeSlider.translatesAutoresizingMaskIntoConstraints = false
        NSLayoutConstraint.activate([
            volumeSlider.widthAnchor.constraint(equalToConstant: 66),
            volumeSlider.heightAnchor.constraint(equalToConstant: 24)
        ])
        volumeSlider.onChange = { [weak self] level, isFinal in
            guard let self else { return }
            self.setVolume(level)
            if isFinal { self.scheduleVolumeSave() }
        }
        styleCapsuleButton(selectButton, title: "选集", symbol: "list.bullet.rectangle", tooltip: "展开 / 收起选集与合集栏")
        styleCapsuleButton(nextButton, title: "下一集", symbol: "forward.end.fill", tooltip: "下一集")
        styleCapsuleButton(liveRefreshButton, title: "刷新", symbol: "arrow.clockwise", tooltip: "刷新直播画面与最新线路（R）")
        liveRefreshButton.isHidden = true
        styleCapsuleButton(qualityButton, title: "画质", symbol: nil, tooltip: "切换清晰度")
        styleCapsuleButton(rateButton, title: "倍速", symbol: nil, tooltip: "调整播放倍速")
        styleCapsuleButton(subtitleButton, title: "字幕", symbol: "captions.bubble", tooltip: "字幕轨道与双语设置")
        styleCapsuleButton(chapterButton, title: "章节", symbol: "list.number", tooltip: "视频章节跳转")
        chapterButton.isHidden = true
        styleCapsuleButton(danmakuButton, title: "弹幕", symbol: "text.bubble.fill", tooltip: "开关弹幕（快捷键 B）")
        styleCapsuleButton(danmakuSettingsButton, title: "弹幕设置", symbol: "slider.horizontal.3", tooltip: "调节弹幕区域 / 透明度 / 字号 / 速度（实时生效）")
        styleCapsuleButton(listenButton, title: "听视频", symbol: "headphones", tooltip: "切换纯音频听视频模式（节省视频流量）")
        let inputCell = VerticallyCenteredTextFieldCell(textCell: "")
        inputCell.isEditable = true
        inputCell.isSelectable = true
        inputCell.usesSingleLineMode = true
        inputCell.isScrollable = true
        inputCell.wraps = false
        inputCell.lineBreakMode = .byTruncatingTail
        inputCell.drawsBackground = false
        inputCell.isBordered = false
        inputCell.isBezeled = false
        inputCell.placeholderString = "发个友善的弹幕见证当下 (按 D)"
        inputCell.font = .systemFont(ofSize: 12, weight: .regular)
        inputCell.textColor = .white
        danmakuInput.cell = inputCell
        danmakuInput.focusRingType = .none
        danmakuInput.wantsLayer = true
        danmakuInput.layer?.backgroundColor = NSColor.white.withAlphaComponent(0.14).cgColor
        danmakuInput.layer?.cornerRadius = 13
        danmakuInput.layer?.borderWidth = 0.5
        danmakuInput.layer?.borderColor = NSColor.white.withAlphaComponent(0.20).cgColor
        danmakuInput.appearance = NSAppearance(named: .darkAqua)
        danmakuInput.translatesAutoresizingMaskIntoConstraints = false
        danmakuInput.widthAnchor.constraint(equalToConstant: 210).isActive = true
        danmakuInput.heightAnchor.constraint(equalToConstant: 26).isActive = true
        danmakuInput.target = self
        danmakuInput.action = #selector(sendDanmaku)
        styleCapsuleButton(danmakuSendButton, title: "发送", symbol: nil, tooltip: "发送弹幕（Enter）")
        danmakuSendButton.layer?.backgroundColor = NSColor(srgbRed: 0.984, green: 0.447, blue: 0.600, alpha: 0.92).cgColor
        danmakuSendButton.layer?.cornerRadius = 12
        danmakuSendButton.contentTintColor = .white
        danmakuSendButton.target = self; danmakuSendButton.action = #selector(sendDanmaku)
        styleCapsuleButton(rotateButton, title: "旋转", symbol: "rotate.right", tooltip: "画面顺时针旋转 90°；连续点击恢复原方向")
        styleCapsuleButton(sleepTimerButton, title: "定时", symbol: "timer", tooltip: "定时停止播放（支持倒计时 / 播完本集）")
        styleCapsuleButton(floatButton, title: "置顶", symbol: "pin", tooltip: "窗口置顶小窗（可带弹幕悬浮在最上层，快捷键 T）")
        styleCapsuleButton(detailsButton, title: "简介", symbol: "info.circle", tooltip: "侧栏查看视频简介、三连互动与相关推荐（I）")
        styleCapsuleButton(commentsButton, title: "评论", symbol: "bubble.left.and.bubble.right", tooltip: "侧栏查看热评、楼中楼与空降时间点（C）")
        styleCapsuleButton(liveChatButton, title: "实时弹幕", symbol: "bubble.left.and.bubble.right.fill", tooltip: "从右侧展开 / 收起实时弹幕列表")
        liveChatButton.isHidden = true
        styleCapsuleButton(fullScreenButton, title: "全屏", symbol: "arrow.up.left.and.arrow.down.right", tooltip: "macOS 系统全屏（F）")

        selectButton.target = self; selectButton.action = #selector(showPicker)
        nextButton.target = self; nextButton.action = #selector(nextClicked)
        liveRefreshButton.target = self; liveRefreshButton.action = #selector(refreshLiveStream)
        qualityButton.target = self; qualityButton.action = #selector(showQualityMenu(_:))
        rateButton.target = self; rateButton.action = #selector(showRateMenu(_:))
        subtitleButton.target = self; subtitleButton.action = #selector(showSubtitleMenu(_:))
        chapterButton.target = self; chapterButton.action = #selector(showChapterMenu(_:))
        danmakuButton.target = self; danmakuButton.action = #selector(toggleDanmaku)
        danmakuSettingsButton.target = self; danmakuSettingsButton.action = #selector(showDanmakuSettingsPopover(_:))
        listenButton.target = self; listenButton.action = #selector(toggleAudioOnlyMode)
        rotateButton.target = self; rotateButton.action = #selector(rotatePicture)
        sleepTimerButton.target = self; sleepTimerButton.action = #selector(showSleepTimerMenu(_:))
        floatButton.target = self; floatButton.action = #selector(toggleFloating(_:))
        detailsButton.target = self; detailsButton.action = #selector(openDetails)
        commentsButton.target = self; commentsButton.action = #selector(openComments)
        liveChatButton.target = self; liveChatButton.action = #selector(toggleLiveDanmakuDrawer)
        fullScreenButton.target = self; fullScreenButton.action = #selector(toggleFullScreen)

        content.addSubview(bottomGradientBackdrop)

        toolbarContainer.appearance = NSAppearance(named: .darkAqua)
        toolbarContainer.wantsLayer = true
        toolbarContainer.layer?.backgroundColor = NSColor.clear.cgColor

        progressBar.onBeginScrub = { [weak self] in self?.scrubGeneration = self?.generation }
        progressBar.onSeek = { [weak self] fraction, isFinal in
            self?.handleProgressBarSeek(fraction: fraction, isFinal: isFinal)
        }
        progressBar.onHover = { [weak self] fraction, winPoint in
            self?.handleProgressBarHover(fraction: fraction, windowPoint: winPoint)
        }
        toolbarContainer.addSubview(progressBar)

        primaryLeftStack = NSStackView(views: [playPauseButton, nextButton, liveRefreshButton, timeLabel])
        primaryLeftStack.orientation = .horizontal
        primaryLeftStack.alignment = .centerY
        primaryLeftStack.spacing = 6
        // NSTextField extends two points past its trailing alignment edge.
        primaryLeftStack.edgeInsets = NSEdgeInsets(top: 0, left: 0, bottom: 0, right: 2)
        primaryLeftStack.translatesAutoresizingMaskIntoConstraints = true
        toolbarContainer.addSubview(primaryLeftStack)

        primaryRightStack = NSStackView()
        primaryRightStack.orientation = .horizontal
        primaryRightStack.alignment = .centerY
        primaryRightStack.spacing = 5
        primaryRightStack.edgeInsets = NSEdgeInsets(top: 0, left: 2, bottom: 0, right: 2)
        primaryRightStack.translatesAutoresizingMaskIntoConstraints = true
        toolbarContainer.addSubview(primaryRightStack)

        toolbar = NSStackView()
        toolbar.orientation = .horizontal
        toolbar.alignment = .centerY
        toolbar.spacing = 6
        toolbar.translatesAutoresizingMaskIntoConstraints = true

        toolbar.edgeInsets = NSEdgeInsets(top: 0, left: 2, bottom: 0, right: 2)
        toolbarScroll.wantsLayer = true
        toolbarScroll.drawsBackground = false
        toolbarScroll.hasHorizontalScroller = false
        toolbarScroll.hasVerticalScroller = false
        toolbarScroll.borderType = .noBorder
        toolbarScroll.horizontalScrollElasticity = .automatic
        toolbarScroll.verticalScrollElasticity = .none
        toolbarScroll.documentView = toolbar
        toolbarContainer.addSubview(toolbarScroll)
        content.addSubview(toolbarContainer)

        statusPill.material = .hudWindow
        statusPill.blendingMode = .withinWindow
        statusPill.state = .active
        statusPill.appearance = NSAppearance(named: .darkAqua)
        statusPill.wantsLayer = true
        statusPill.layer?.cornerRadius = 12
        statusPill.layer?.masksToBounds = true
        statusPill.layer?.borderWidth = 0.75
        statusPill.layer?.borderColor = NSColor.white.withAlphaComponent(0.16).cgColor
        statusPill.translatesAutoresizingMaskIntoConstraints = false

        status.textColor = .white
        status.font = .systemFont(ofSize: 12.5, weight: .medium)
        status.drawsBackground = false
        status.alignment = .center
        status.translatesAutoresizingMaskIntoConstraints = false
        statusPill.addSubview(status)
        content.addSubview(statusPill)
        hoverPreviewPill.material = .hudWindow
        hoverPreviewPill.blendingMode = .withinWindow
        hoverPreviewPill.state = .active
        hoverPreviewPill.appearance = NSAppearance(named: .darkAqua)
        hoverPreviewPill.wantsLayer = true
        hoverPreviewPill.layer?.cornerRadius = 10
        hoverPreviewPill.layer?.masksToBounds = true
        hoverPreviewPill.layer?.borderWidth = 0.75
        hoverPreviewPill.layer?.borderColor = NSColor.white.withAlphaComponent(0.18).cgColor
        hoverPreviewPill.isHidden = true
        hoverPreviewImage.imageScaling = .scaleProportionallyUpOrDown
        hoverPreviewImage.wantsLayer = true
        hoverPreviewImage.layer?.cornerRadius = 6
        hoverPreviewImage.layer?.masksToBounds = true
        hoverPreviewImage.frame = NSRect(x: 6, y: 24, width: 176, height: 99)
        hoverPreviewLabel.textColor = .white
        hoverPreviewLabel.font = .monospacedDigitSystemFont(ofSize: 11, weight: .medium)
        hoverPreviewLabel.alignment = .center
        hoverPreviewLabel.lineBreakMode = .byTruncatingTail
        hoverPreviewLabel.frame = NSRect(x: 6, y: 4, width: 176, height: 16)
        hoverPreviewPill.addSubview(hoverPreviewImage)
        hoverPreviewPill.addSubview(hoverPreviewLabel)
        hoverPreviewPill.frame = NSRect(x: 0, y: 0, width: 188, height: 129)
        content.addSubview(hoverPreviewPill)

        iconHoverPill.wantsLayer = true
        iconHoverPill.layer?.backgroundColor = NSColor.black.withAlphaComponent(0.84).cgColor
        iconHoverPill.layer?.cornerRadius = 7
        iconHoverPill.isHidden = true
        iconHoverLabel.font = .systemFont(ofSize: 12, weight: .medium)
        iconHoverLabel.textColor = .white
        iconHoverLabel.alignment = .center
        iconHoverLabel.lineBreakMode = .byTruncatingTail
        iconHoverPill.addSubview(iconHoverLabel)
        content.addSubview(iconHoverPill)
        setupExtraOverlays(in: content, overlayHost: overlayHost)
        NSLayoutConstraint.activate([
            statusPill.centerXAnchor.constraint(equalTo: view.centerXAnchor),
            statusPill.topAnchor.constraint(equalTo: content.topAnchor, constant: 20),
            statusPill.widthAnchor.constraint(lessThanOrEqualTo: content.widthAnchor, constant: -80),
            status.leadingAnchor.constraint(equalTo: statusPill.leadingAnchor, constant: 14),
            status.trailingAnchor.constraint(equalTo: statusPill.trailingAnchor, constant: -14),
            status.topAnchor.constraint(equalTo: statusPill.topAnchor, constant: 7),
            status.bottomAnchor.constraint(equalTo: statusPill.bottomAnchor, constant: -7)
        ])

        layoutPlayer()
        toolbarContainer.addTrackingArea(NSTrackingArea(rect: .zero,
            options: [.inVisibleRect, .activeInKeyWindow, .mouseEnteredAndExited], owner: self, userInfo: nil))
        window.acceptsMouseMovedEvents = true
        activityMonitor = NSEvent.addLocalMonitorForEvents(matching: [.mouseMoved, .leftMouseDragged, .rightMouseDragged, .scrollWheel, .leftMouseDown, .leftMouseUp, .rightMouseDown, .keyDown]) { [weak self] event in
            guard let self, event.window === self.window else { return event }
            if event.type != .mouseMoved { self.iconHoverPill.isHidden = true }
            self.trackVideoHold(event)
            // Cancel on the second press, even if the user holds it past the click deadline.
            if event.type == .leftMouseDown && event.clickCount == 2 { self.cancelSingleClick() }
            if event.type == .mouseMoved || event.type == .scrollWheel {
                guard let content = self.window.contentView else { return event }
                let loc = content.convert(event.locationInWindow, from: nil)
                if event.type == .mouseMoved {
                    self.updateIconHover(at: loc)
                    let dm = self.danmakuOverlay
                    if self.descriptor?.liveDanmakuUrl == nil, self.view.frame.contains(loc),
                       self.toolbarContainer.isHidden || !self.toolbarContainer.frame.contains(loc) {
                        let inset = self.toolbarContainer.isHidden ? 0 : self.toolbarContainer.convert(self.toolbarContainer.bounds, to: dm).height + 16
                        dm.trackHover(dm.convert(event.locationInWindow, from: nil), bottomInset: inset)
                    } else {
                        dm.endHover()
                    }
                }
                if !content.bounds.contains(loc) {
                    self.hoverPreviewPill.isHidden = true
                    return event.type == .mouseMoved ? nil : event
                }
                // Moving/scrolling inside the right sidebar should not wake up video overlay controls.
                if !self.view.frame.contains(loc) {
                    self.hoverPreviewPill.isHidden = true
                    return event
                }
                if event.type == .scrollWheel {
                    // Scroll wheel on video canvas adjusts volume smoothly (ignore horizontal/toolbar scrolling).
                    if !self.toolbarContainer.isHidden && self.toolbarContainer.frame.contains(loc) {
                        return event
                    }
                    let dy = event.scrollingDeltaY
                    if abs(dy) > abs(event.scrollingDeltaX) && abs(dy) > 0.01 {
                        self.wheelVolumeAccum += event.hasPreciseScrollingDeltas ? dy * 0.004 : dy * 0.04
                        if abs(self.wheelVolumeAccum) >= 0.05 {
                            let step: Float = self.wheelVolumeAccum > 0 ? 0.05 : -0.05
                            self.wheelVolumeAccum = 0
                            self.adjustVolume(by: step)
                        }
                        return nil
                    }
                }
            }
            self.showChromeAndScheduleHide()
            return event
        }
        showChromeAndScheduleHide()
        let menu = NSMenu()
        let appMenuItem = NSMenuItem()
        let appMenu = NSMenu()
        appMenu.addItem(withTitle: "Quit BiliDesk Player", action: #selector(NSApplication.terminate(_:)), keyEquivalent: "q")
        appMenuItem.submenu = appMenu
        menu.addItem(appMenuItem)
        let playbackItem = NSMenuItem(title: "播放", action: nil, keyEquivalent: ""); let playbackMenu = NSMenu(title: "播放"); playbackItem.submenu = playbackMenu; menu.addItem(playbackItem)
        let pip = playbackMenu.addItem(withTitle: "系统控制条（点击画中画按钮，再选此项恢复）", action: #selector(toggleSystemControls(_:)), keyEquivalent: "")
        pip.target = self
        systemControlsItem = pip
        pip.state = (isClassicUi || systemControls) ? .on : .off
        let qualities = NSMenuItem(title: "画质",action:nil,keyEquivalent:""); let qMenu = NSMenu(title:"画质"); qualities.submenu = qMenu; playbackMenu.addItem(qualities); qualityMenu = qMenu
        let subtitlesItem = NSMenuItem(title: "字幕", action: nil, keyEquivalent: ""); let sMenu = NSMenu(title: "字幕"); subtitlesItem.submenu = sMenu; playbackMenu.addItem(subtitlesItem); subtitleMenu = sMenu
        let rates = NSMenuItem(title: "播放倍速", action: nil, keyEquivalent: ""); let rMenu = NSMenu(title: "播放倍速"); rates.submenu = rMenu; playbackMenu.addItem(rates); rateMenu = rMenu; rateMenuItem = rates
        for rate in [50,75,100,125,150,175,200,300] { let item = NSMenuItem(title: "\(Double(rate) / 100)×", action: #selector(changeRate(_:)), keyEquivalent: ""); item.target = self; item.tag = rate; item.state = rate == 100 ? .on : .off; rMenu.addItem(item) }
        let modes = NSMenuItem(title: "播放模式", action: nil, keyEquivalent: ""); let modesMenu = NSMenu(title: "播放模式"); modes.submenu = modesMenu; playbackMenu.addItem(modes); modeMenu = modesMenu
        for (index,title) in ["单集播放", "循环当前", "顺序连播"].enumerated() { let item = NSMenuItem(title: title, action: #selector(changeMode(_:)), keyEquivalent: ""); item.target = self; item.tag = index; modesMenu.addItem(item) }; updateModeMenu()
        let hideItem = NSMenuItem(title: "控制条隐藏速度", action: nil, keyEquivalent: ""); let hMenu = NSMenu(title: "控制条隐藏速度"); hideItem.submenu = hMenu; playbackMenu.addItem(hideItem); chromeHideMenu = hMenu
        for (label, tenths) in [("0.5 秒（极快）", 5), ("1.0 秒（较快）", 10), ("1.5 秒（推荐）", 15), ("2.0 秒", 20), ("3.0 秒", 30), ("5.0 秒", 50)] {
            let item = NSMenuItem(title: label, action: #selector(changeChromeHideDelay(_:)), keyEquivalent: "")
            item.target = self; item.tag = tenths; hMenu.addItem(item)
        }
        updateChromeHideMenu()
        let sleepItem = NSMenuItem(title: "定时停止", action: nil, keyEquivalent: ""); let slMenu = NSMenu(title: "定时停止"); sleepItem.submenu = slMenu; playbackMenu.addItem(sleepItem); sleepTimerMenu = slMenu
        rebuildSleepTimerMenu()
        let floating = NSMenuItem(title: "窗口置顶", action: #selector(toggleFloating(_:)), keyEquivalent: "t"); floating.keyEquivalentModifierMask = []; floating.target = self; playbackMenu.addItem(floating); floatingMenuItem = floating
        NSApp.mainMenu = menu
        updateSubtitleMenu()
        if !selfTest || selectionSelfTest || fullListSelfTest {
            window.makeKeyAndOrderFront(nil)
            NSApp.activate(ignoringOtherApps: true)
        }
        monitor = NSEvent.addLocalMonitorForEvents(matching: .keyDown) { [weak self] event in
            guard let self, event.window === self.window else { return event }
            if let editor = self.window.firstResponder as? NSTextView, editor.isFieldEditor {
                if event.keyCode == 53 { self.window.makeFirstResponder(nil); return nil }
                return event
            }
            switch event.keyCode {
            case 49:
                if !event.isARepeat { self.togglePlayPause() }
            case 123:
                if self.descriptor?.liveDanmakuUrl == nil { self.seek(by: -5) }
            case 124:
                if self.descriptor?.liveDanmakuUrl != nil { break }
                if !event.isARepeat { self.beginHold(.arrow) }
            case 126: self.adjustVolume(by: 0.05)
            case 125: self.adjustVolume(by: -0.05)
            case 46: self.toggleMute() // M -> 静音
            case 11: self.toggleDanmaku() // B -> 开关弹幕
            case 37: self.triggerQuickLikeHotkey() // L -> 点赞
            case 32: self.openCurrentUpSpaceHotkey() // U -> UP 主空间
            case 2: // D -> 聚焦弹幕输入框
                self.showChromeAndScheduleHide()
                if self.danmakuInput.window != nil && !self.danmakuInput.isHiddenOrHasHiddenAncestor {
                    self.danmakuInput.scrollToVisible(self.danmakuInput.bounds)
                    self.window.makeFirstResponder(self.danmakuInput)
                }
            case 3: self.toggleFullScreen()
            case 17: self.toggleFloating(nil) // T -> 窗口置顶
            case 15: // R -> 刷新直播间
                if self.descriptor?.liveDanmakuUrl != nil { self.refreshLiveStream() }
            case 8: self.toggleDrawer(tab: 1) // C -> 评论
            case 34: self.toggleDrawer(tab: 0) // I -> 简介
            case 53:
                if self.window.styleMask.contains(.fullScreen) { self.toggleFullScreen() }
                else if self.picker != nil { self.closePicker() }
                else { return event }
            default: return event
            }
            return nil
        }
        keyUpMonitor = NSEvent.addLocalMonitorForEvents(matching: .keyUp) { [weak self] event in
            guard let self, event.window === self.window, event.keyCode == 124, self.holdSource == .arrow else { return event }
            self.finishHold(commitShortSeek: true)
            return nil
        }
    }

    static func boostRate(configured: Float?, current: Float) -> Float {
        let presets: [Float] = [1.5, 2, 3]
        let target = configured.flatMap { presets.contains($0) ? $0 : nil } ?? 2
        return presets.first { $0 >= target && $0 > current } ?? 3
    }

    static func boostLabel(_ rate: Float) -> String {
        rate == 1.5 ? "1.5×" : "\(Int(rate))×"
    }

    private func beginHold(_ source: HoldSource) {
        guard holdSource == nil, descriptor?.liveDanmakuUrl == nil else { return }
        holdSource = source
        holdTimer = Timer.scheduledTimer(withTimeInterval: 0.28, repeats: false) { [weak self] _ in
            MainActor.assumeIsolated {
                guard let self, self.holdSource == source else { return }
                self.boostActive = true
                if source == .mouse {
                    self.cancelSingleClick()
                    self.suppressVideoClick = true
                }
                self.rateBeforeBoost = self.player.rate
                let rate = Self.boostRate(configured: self.descriptor?.fastForwardRate, current: self.playbackRate)
                self.player.rate = rate
                self.setStatus("▶▶ 正在 \(Self.boostLabel(rate)) 倍速播放（松开恢复）")
                self.skipToastUntil = Date().addingTimeInterval(600)
            }
        }
    }

    private func trackVideoHold(_ event: NSEvent) {
        switch event.type {
        case .leftMouseDown:
            suppressVideoClick = false
            guard event.clickCount == 1, !systemControls, listenOverlay.isHidden,
                  let content = window.contentView else { return }
            let point = content.convert(event.locationInWindow, from: nil)
            guard view.frame.contains(point), toolbarContainer.isHidden || !toolbarContainer.frame.contains(point),
                  let hit = content.hitTest(point), hit === view || hit.isDescendant(of: view),
                  !(hit is NSControl), !hit.isDescendant(of: danmakuOverlay), hit !== danmakuOverlay else { return }
            mouseHoldOrigin = point
            beginHold(.mouse)
        case .leftMouseDragged where holdSource == .mouse:
            guard let point = window.contentView?.convert(event.locationInWindow, from: nil) else { return }
            if hypot(point.x - mouseHoldOrigin.x, point.y - mouseHoldOrigin.y) > 6 {
                finishHold(commitShortSeek: false)
            }
        case .leftMouseUp where holdSource == .mouse:
            finishHold(commitShortSeek: false)
        default: break
        }
    }

    func finishHold(commitShortSeek: Bool) {
        holdTimer?.invalidate()
        holdTimer = nil
        guard let source = holdSource else { return }
        holdSource = nil
        if boostActive {
            boostActive = false
            player.rate = rateBeforeBoost > 0 ? playbackRate : 0
            skipToastUntil = nil
            hideStatus()
        } else if source == .arrow && commitShortSeek {
            seek(by: 5)
        }
    }

    // ---- Phase 4: Extra Overlays, Audio-Only Listen Mode, Volume OSD, SponsorBlock Undo/Markers, Danmaku Popover ----
    private func setupExtraOverlays(in content: NSView, overlayHost: NSView) {
        // 1. Audio-only "听视频" overlay
        listenOverlay.wantsLayer = true
        listenOverlay.layer?.backgroundColor = NSColor(calibratedRed: 0.08, green: 0.09, blue: 0.13, alpha: 0.98).cgColor
        listenOverlay.isHidden = true

        listenCoverView.wantsLayer = true
        listenCoverView.layer?.cornerRadius = 16
        listenCoverView.layer?.masksToBounds = true
        listenCoverView.layer?.backgroundColor = NSColor.white.withAlphaComponent(0.08).cgColor
        listenCoverView.imageScaling = .scaleProportionallyUpOrDown

        listenTitleLabel.font = .systemFont(ofSize: 16, weight: .semibold)
        listenTitleLabel.textColor = .white
        listenTitleLabel.alignment = .center
        listenTitleLabel.maximumNumberOfLines = 2

        listenAuthor.textColor = .secondaryLabelColor
        listenAuthor.lineBreakMode = .byTruncatingTail
        listenTime.font = .monospacedDigitSystemFont(ofSize: 12, weight: .regular)
        listenPlay.target = self
        listenPlay.action = #selector(togglePlayPause)
        listenSleep.target = self
        listenSleep.action = #selector(showListenSleep(_:))
        listenProgress.target = self
        listenProgress.action = #selector(listenSeek)
        listenProgress.isContinuous = false
        listenProgress.setAccessibilityLabel("播放进度")
        listenVolume.target = self
        listenVolume.action = #selector(listenVolumeChanged)
        listenVolume.isContinuous = true
        listenVolume.setAccessibilityLabel("音量")

        listenBarsStack.orientation = .horizontal
        listenBarsStack.alignment = .bottom
        listenBarsStack.spacing = 6
        listenBarViews = (0..<7).map { _ in
            let bar = NSView()
            bar.wantsLayer = true
            bar.layer?.cornerRadius = 2.5
            bar.layer?.backgroundColor = NSColor(calibratedRed: 0.984, green: 0.447, blue: 0.600, alpha: 0.92).cgColor
            bar.translatesAutoresizingMaskIntoConstraints = false
            bar.widthAnchor.constraint(equalToConstant: 5).isActive = true
            let h = bar.heightAnchor.constraint(equalToConstant: 14)
            h.identifier = "barH"
            h.isActive = true
            listenBarsStack.addArrangedSubview(bar)
            return bar
        }

        listenBackToVideoButton.target = self
        listenBackToVideoButton.action = #selector(toggleAudioOnlyMode)
        listenBackToVideoButton.bezelStyle = .rounded
        listenAuthor.alignment = .center
        listenTime.alignment = .center
        listenTitleLabel.lineBreakMode = .byTruncatingTail
        for item: NSView in [listenCoverView, listenBarsStack, listenTitleLabel, listenAuthor,
                             listenProgress, listenTime, listenPlay, listenSleep, listenBackToVideoButton,
                             listenVolumeLabel, listenVolume] {
            listenOverlay.addSubview(item)
        }
        overlayHost.addSubview(listenOverlay, positioned: .below, relativeTo: subtitleOverlay)

        // 2. Center Volume OSD
        volumeOsd.material = .hudWindow
        volumeOsd.blendingMode = .withinWindow
        volumeOsd.state = .active
        volumeOsd.appearance = NSAppearance(named: .darkAqua)
        volumeOsd.wantsLayer = true
        volumeOsd.layer?.cornerRadius = 13
        volumeOsd.layer?.masksToBounds = true
        volumeOsd.layer?.borderWidth = 0.75
        volumeOsd.layer?.borderColor = NSColor.white.withAlphaComponent(0.18).cgColor
        volumeOsd.isHidden = true
        volumeOsdLabel.font = .monospacedDigitSystemFont(ofSize: 15, weight: .semibold)
        volumeOsdLabel.textColor = .white
        volumeOsdLabel.alignment = .center
        volumeOsdLabel.translatesAutoresizingMaskIntoConstraints = false
        volumeOsd.addSubview(volumeOsdLabel)
        NSLayoutConstraint.activate([
            volumeOsdLabel.centerXAnchor.constraint(equalTo: volumeOsd.centerXAnchor),
            volumeOsdLabel.centerYAnchor.constraint(equalTo: volumeOsd.centerYAnchor)
        ])
        content.addSubview(volumeOsd)

        // 3. SponsorBlock Skip + Undo Pill (top-left floating capsule)
        sponsorPill.material = .hudWindow
        sponsorPill.blendingMode = .withinWindow
        sponsorPill.state = .active
        sponsorPill.appearance = NSAppearance(named: .darkAqua)
        sponsorPill.wantsLayer = true
        sponsorPill.layer?.cornerRadius = 11
        sponsorPill.layer?.masksToBounds = true
        sponsorPill.layer?.borderWidth = 0.75
        sponsorPill.layer?.borderColor = NSColor.white.withAlphaComponent(0.20).cgColor
        sponsorPill.translatesAutoresizingMaskIntoConstraints = false
        sponsorPill.isHidden = true

        sponsorLabel.font = .systemFont(ofSize: 12.5, weight: .medium)
        sponsorLabel.textColor = .white
        sponsorLabel.translatesAutoresizingMaskIntoConstraints = false

        sponsorUndoButton.target = self
        sponsorUndoButton.action = #selector(undoLastSponsorSkip)
        sponsorUndoButton.isBordered = false
        sponsorUndoButton.wantsLayer = true
        sponsorUndoButton.layer?.cornerRadius = 7
        sponsorUndoButton.layer?.backgroundColor = NSColor(calibratedRed: 0.984, green: 0.447, blue: 0.600, alpha: 0.85).cgColor
        sponsorUndoButton.font = .systemFont(ofSize: 11.5, weight: .semibold)
        sponsorUndoButton.contentTintColor = .white
        sponsorUndoButton.translatesAutoresizingMaskIntoConstraints = false

        let spStack = NSStackView(views: [sponsorLabel, sponsorUndoButton])
        spStack.orientation = .horizontal
        spStack.alignment = .centerY
        spStack.spacing = 10
        spStack.translatesAutoresizingMaskIntoConstraints = false
        sponsorPill.addSubview(spStack)
        content.addSubview(sponsorPill)
        NSLayoutConstraint.activate([
            sponsorUndoButton.widthAnchor.constraint(greaterThanOrEqualToConstant: 44),
            sponsorUndoButton.heightAnchor.constraint(equalToConstant: 24),
            spStack.topAnchor.constraint(equalTo: sponsorPill.topAnchor, constant: 7),
            spStack.bottomAnchor.constraint(equalTo: sponsorPill.bottomAnchor, constant: -7),
            spStack.leadingAnchor.constraint(equalTo: sponsorPill.leadingAnchor, constant: 12),
            spStack.trailingAnchor.constraint(equalTo: sponsorPill.trailingAnchor, constant: -10),
            sponsorPill.leadingAnchor.constraint(equalTo: content.leadingAnchor, constant: 16),
            sponsorPill.topAnchor.constraint(equalTo: content.topAnchor, constant: 46)
        ])
    }

    private func applyChromeTheme(_ mode: String?) {
        let isLight: Bool
        switch mode {
        case "light":
            isLight = true
        case "system":
            let match = NSApp.effectiveAppearance.bestMatch(from: [.aqua, .darkAqua])
            isLight = (match == .aqua)
        default:
            isLight = false
        }
        currentChromeIsLight = isLight
        let targetAppearance = NSAppearance(named: isLight ? .aqua : .darkAqua)
        window.appearance = targetAppearance
        toolbarContainer.appearance = targetAppearance
        sidebar.appearance = targetAppearance
        edgeToggle.appearance = targetAppearance
        playerThemeButton.appearance = targetAppearance
        statusPill.appearance = targetAppearance
        volumeOsd.appearance = targetAppearance
        sponsorPill.appearance = targetAppearance
        let backdrop = isLight
            ? NSColor(srgbRed: 229.0 / 255.0, green: 229.0 / 255.0, blue: 229.0 / 255.0, alpha: 1.0) // #E5E5E5 neutral dimmed white
            : NSColor.black
        listenOverlay.appearance = targetAppearance
        listenOverlay.layer?.backgroundColor = (isLight ? backdrop : NSColor(white: 0.07, alpha: 1)).cgColor
        listenTitleLabel.textColor = .labelColor
        window.backgroundColor = backdrop
        window.contentView?.layer?.backgroundColor = backdrop.cgColor
        updatePlayerThemeButtonStyle()
    }

    private func updatePlayerThemeButtonStyle() {
        let symbol = currentChromeIsLight ? "moon.stars" : "sun.max"
        let tip = currentChromeIsLight ? "切换到深色播放器主题" : "切换到浅色播放器主题"
        playerThemeButton.image = NSImage(systemSymbolName: symbol, accessibilityDescription: tip)
        playerThemeButton.toolTip = tip
        playerThemeButton.layer?.backgroundColor = (currentChromeIsLight
            ? NSColor(calibratedWhite: 0.96, alpha: 0.86)
            : NSColor(calibratedWhite: 0.1, alpha: 0.72)).cgColor
        playerThemeButton.layer?.borderColor = (currentChromeIsLight
            ? NSColor.black.withAlphaComponent(0.14)
            : NSColor.white.withAlphaComponent(0.16)).cgColor
        playerThemeButton.contentTintColor = currentChromeIsLight ? NSColor(calibratedWhite: 0.16, alpha: 1) : .white
    }

    @objc func togglePlayerTheme() {
        let nextLight = !currentChromeIsLight
        let nextMode = nextLight ? "light" : "dark"
        applyChromeTheme(nextMode)
        setStatus(nextLight ? "播放器主题：浅色" : "播放器主题：深色")
        skipToastUntil = Date().addingTimeInterval(2.0)
        if descriptor?.bridgeUrl != nil {
            Task { [weak self] in
                guard let self else { return }
                _ = try? await self.bridgeRequest(path: "player-theme", body: ["mode": nextMode])
            }
        }
    }

    private func reloadSponsorSegments(version: Int) {
        sponsorTask?.cancel()
        sponsorTask = Task { [weak self] in
            guard let self else { return }
            do {
                let (data, _) = try await self.bridgeRequest(path: "sponsor-segments")
                try Task.checkCancellation()
                guard version == self.generation else { return }
                let payload = try JSONDecoder().decode(SponsorSegmentsPayload.self, from: data)
                guard payload.enabled else { return }
                self.sponsorSegments = payload.segments
            } catch {
                // Silent fallback: SponsorBlock never interrupts playback.
            }
        }
    }

    private func checkSponsorBlock(seconds: Double) {
        guard seconds.isFinite, !sponsorSegments.isEmpty, player.rate > 0 else { return }
        for seg in sponsorSegments {
            if skippedSponsorUuids.contains(seg.uuid) { continue }
            if seconds >= seg.start && seconds < seg.end - 0.35 {
                skippedSponsorUuids.insert(seg.uuid)
                lastSponsorUndoOrigin = seconds
                let target = CMTime(seconds: seg.end, preferredTimescale: 600)
                cancelPendingSeek()
                danmakuOverlay.resetHoverForSeek()
                player.seek(to: target, toleranceBefore: .zero, toleranceAfter: .zero)
                sponsorLabel.stringValue = "已跳过「\(seg.label)」"
                sponsorPill.isHidden = false
                sponsorPillHideUntil = Date().addingTimeInterval(5.5)
                break
            }
        }
    }

    private func hideSponsorPill() {
        sponsorPill.isHidden = true
        sponsorPillHideUntil = nil
    }

    @objc private func undoLastSponsorSkip() {
        guard let origin = lastSponsorUndoOrigin else { hideSponsorPill(); return }
        lastSponsorUndoOrigin = nil
        hideSponsorPill()
        let target = CMTime(seconds: max(0, origin), preferredTimescale: 600)
        cancelPendingSeek()
        danmakuOverlay.resetHoverForSeek()
        player.seek(to: target, toleranceBefore: .zero, toleranceAfter: .zero)
        showBriefToast("已撤回跳过")
    }

    private func setVolume(_ requested: Float) {
        let level = min(1, max(0, requested))
        if level <= 0.001 {
            player.isMuted = true
            player.volume = 0
        } else {
            player.volume = level
            if player.volume > 0.001 { volumeBeforeMute = player.volume }
            player.isMuted = false
        }
        updateVolumeControls()
    }

    fileprivate func adjustVolume(by delta: Float) {
        setVolume((player.isMuted ? 0 : player.volume) + delta)
        showVolumeOsd()
        scheduleVolumeSave()
    }

    private func toggleMute() {
        let muted = player.isMuted || player.volume <= 0.001
        if player.volume > 0.001 && !player.isMuted { volumeBeforeMute = player.volume }
        setVolume(muted ? (volumeBeforeMute > 0.001 ? volumeBeforeMute : 0.1) : 0)
        showVolumeOsd()
        scheduleVolumeSave()
    }

    @objc private func volumeButtonClicked() { toggleMute() }

    private func updateVolumeControls() {
        let muted = player.isMuted || player.volume <= 0.001
        volumeSlider.value = player.volume
        volumeSlider.isMuted = muted
        let symbol: String
        if muted { symbol = "speaker.slash.fill" }
        else if player.volume < 0.35 { symbol = "speaker.wave.1.fill" }
        else if player.volume < 0.70 { symbol = "speaker.wave.2.fill" }
        else { symbol = "speaker.wave.3.fill" }
        volumeButton.image = NSImage(systemSymbolName: symbol, accessibilityDescription: muted ? "取消静音" : "静音")
    }

    @objc func togglePlayPause() {
        if player.rate == 0 {
            if descriptor?.liveDanmakuUrl == nil, let duration = player.currentItem?.duration.seconds,
               duration.isFinite, duration > 0, duration - player.currentTime().seconds <= 0.35 {
                cancelPendingSeek()
                danmakuOverlay.resetHoverForSeek()
                player.seek(to: .zero, toleranceBefore: .zero, toleranceAfter: .zero)
            }
            player.play()
        } else {
            player.pause()
        }
        updatePlaybackControls(force: true)
        showChromeAndScheduleHide()
    }

    @objc func handleVideoSingleClick(_ sender: NSClickGestureRecognizer) {
        guard !suppressVideoClick, !isClassicUi, !systemControls, listenOverlay.isHidden else { return }
        if let parent = danmakuOverlay.superview,
           danmakuOverlay.hitTest(sender.location(in: parent)) != nil {
            return
        }
        if (window.firstResponder as? NSTextView)?.isFieldEditor == true {
            window.makeFirstResponder(nil)
            return
        }
        pendingSingleClickWork?.cancel()
        let work = DispatchWorkItem { [weak self] in
            self?.pendingSingleClickWork = nil
            self?.togglePlayPause()
        }
        pendingSingleClickWork = work
        DispatchQueue.main.asyncAfter(deadline: .now() + NSEvent.doubleClickInterval, execute: work)
    }

    private func cancelSingleClick() {
        pendingSingleClickWork?.cancel()
        pendingSingleClickWork = nil
    }

    @objc func handleVideoDoubleClick() {
        guard !systemControls, listenOverlay.isHidden else { return }
        toggleFullScreen()
    }

    private func setTimeLabel(_ text: String) {
        let previousWidth = timeLabel.intrinsicContentSize.width
        timeLabel.stringValue = text
        timeLabel.toolTip = text
        if previousWidth != timeLabel.intrinsicContentSize.width { layoutPlayer() }
    }

    private func formatDuration(_ seconds: Double) -> String {
        guard seconds.isFinite, seconds >= 0 else { return "00:00" }
        let total = Int(seconds)
        let h = total / 3600
        let m = (total % 3600) / 60
        let s = total % 60
        return h > 0 ? String(format: "%d:%02d:%02d", h, m, s) : String(format: "%02d:%02d", m, s)
    }

    private func handleProgressBarSeek(fraction: Double, isFinal: Bool) {
        guard scrubGeneration == generation, isFinal || progressBar.isScrubbing else { return }
        if isFinal { scrubGeneration = nil }
        guard descriptor?.liveDanmakuUrl == nil,
              let dur = player.currentItem?.duration.seconds,
              dur.isFinite, dur > 0 else { return }
        let targetSec = max(0, min(dur, fraction * dur))
        setTimeLabel("\(formatDuration(targetSec)) / \(formatDuration(dur))")
        showChromeAndScheduleHide()
        if isFinal {
            let cm = CMTime(seconds: targetSec, preferredTimescale: 600)
            cancelPendingSeek()
            danmakuOverlay.resetHoverForSeek()
            player.seek(to: cm, toleranceBefore: .zero, toleranceAfter: .zero)
        }
    }

    private func handleProgressBarHover(fraction: Double?, windowPoint: NSPoint) {
        hoverTarget = nil
        guard !selfTest, let fraction, descriptor?.liveDanmakuUrl == nil,
              let dur = player.currentItem?.duration.seconds, dur.isFinite, dur > 1 else {
            hoverPreviewPill.isHidden = true
            return
        }
        updateHoverPreview(fraction: fraction, windowPoint: windowPoint, duration: dur)
    }

    private func bufferedEnd(_ item: AVPlayerItem, at time: CMTime) -> Double {
        let end = item.loadedTimeRanges.map { $0.timeRangeValue }
            .first { CMTimeRangeContainsTime($0, time: time) }.map { CMTimeRangeGetEnd($0).seconds }
        return end ?? 0
    }

    private func updatePlaybackControls(force: Bool = false) {
        let isLiveMode = descriptor?.liveDanmakuUrl != nil
        let playing = player.rate > 0
        if force || lastPlayIconPlaying != playing {
            lastPlayIconPlaying = playing
            let sym = playing ? "pause.fill" : "play.fill"
            playPauseButton.image = NSImage(systemSymbolName: sym, accessibilityDescription: playing ? "暂停" : "播放")
        }
        if isLiveMode {
            progressBar.isHidden = true
            setTimeLabel("● 直播中")
            return
        }
        progressBar.isHidden = false
        let cur = player.currentTime().seconds
        let dur = player.currentItem?.duration.seconds ?? 0
        if dur.isFinite && dur > 0 {
            if !progressBar.isScrubbing {
                let clampedCur = cur.isFinite ? max(0, min(dur, cur)) : 0
                let frac = clampedCur / dur
                progressBar.progress = frac
                miniProgressBar.progress = frac
                setTimeLabel("\(formatDuration(clampedCur)) / \(formatDuration(dur))")
            }
            if let item = player.currentItem {
                let bufEnd = bufferedEnd(item, at: player.currentTime())
                if bufEnd.isFinite {
                    let bfrac = min(1, max(0, bufEnd / dur))
                    progressBar.buffered = bfrac
                    miniProgressBar.buffered = bfrac
                }
            }
            if progressBar.sponsorRanges.count != sponsorSegments.count {
                let ranges = sponsorSegments.map { (max(0, min(1, $0.start / dur)), max(0, min(1, $0.end / dur))) }
                progressBar.sponsorRanges = ranges
                miniProgressBar.sponsorRanges = ranges
            }
            if progressBar.chapterMarks.count != chapters.count {
                let marks = chapters.map { max(0, min(1, Double($0.fromMs) / 1000.0 / dur)) }
                progressBar.chapterMarks = marks
                miniProgressBar.chapterMarks = marks
            }
        } else if !progressBar.isScrubbing {
            progressBar.progress = 0
            progressBar.buffered = 0
            miniProgressBar.progress = 0
            miniProgressBar.buffered = 0
            setTimeLabel("00:00 / 00:00")
        }
    }

    private func showVolumeOsd() {
        let pct = player.isMuted ? 0 : Int(round(player.volume * 100))
        volumeOsdLabel.stringValue = pct == 0 ? "🔇 静音" : "🔊 \(pct)%"
        volumeOsd.isHidden = false
        volumeOsdHideWork?.cancel()
        let work = DispatchWorkItem { [weak self] in self?.volumeOsd.isHidden = true }
        volumeOsdHideWork = work
        DispatchQueue.main.asyncAfter(deadline: .now() + 1.1, execute: work)
    }

    private func scheduleVolumeSave() {
        guard descriptor?.bridgeUrl != nil else { return }
        volumeSaveWork?.cancel()
        let vol = Int(round((player.isMuted ? 0 : player.volume) * 100))
        let work = DispatchWorkItem { [weak self] in
            guard let self else { return }
            Task { _ = try? await self.bridgeRequest(path: "volume", body: ["volume": vol]) }
        }
        volumeSaveWork = work
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.35, execute: work)
    }

    private func triggerQuickLikeHotkey() {
        guard descriptor?.bridgeUrl != nil else { return }
        if detailLoadedBvid == descriptor?.bvid {
            detailPanel.triggerQuickLike()
        } else {
            Task {
                do {
                    _ = try await self.bridgeRequest(path: "interact", body: ["action": "like", "value": true])
                    self.showBriefToast("已点赞")
                } catch { self.showBriefToast(error.localizedDescription) }
            }
        }
    }

    private func openCurrentUpSpaceHotkey() {
        guard descriptor?.bridgeUrl != nil else { return }
        Task {
            do { _ = try await self.bridgeRequest(path: "open-space", body: [:]) }
            catch { self.showBriefToast("打开 UP 主空间失败") }
        }
    }

    @objc private func toggleAudioOnlyMode() {
        guard let d = descriptor, d.bridgeUrl != nil, let bvid = d.bvid, let cid = d.cid, cid > 0 else { return }
        let targetAudioOnly = !isAudioOnlyMode
        let pos = Int64(max(0, player.currentTime().seconds.isFinite ? player.currentTime().seconds : 0))
        setStatus(targetAudioOnly ? "正在切换到纯音频听视频…" : "正在切回视频画面…")
        Task {
            do {
                let (data, _) = try await self.bridgeRequest(path: "audio-mode", body: [
                    "bvid": bvid, "cid": cid, "audioOnly": targetAudioOnly, "position": pos
                ])
                let next = try JSONDecoder().decode(Descriptor.self, from: data)
                if targetAudioOnly && next.audioOnly != true {
                    self.showBriefToast("没有可用的独立音轨，继续播放视频")
                    return
                }
                self.load(next)
                self.showBriefToast(targetAudioOnly ? "已切换为听视频模式" : "已切回视频画面")
            } catch {
                self.showBriefToast("切换失败：\(error.localizedDescription)")
            }
        }
    }

    @objc private func listenSeek() {
        guard let duration = player.currentItem?.duration.seconds, duration.isFinite, duration > 0 else { return }
        cancelPendingSeek()
        danmakuOverlay.resetHoverForSeek()
        player.seek(to: CMTime(seconds: duration * listenProgress.doubleValue, preferredTimescale: 600),
                    toleranceBefore: .zero, toleranceAfter: .zero)
    }

    @objc private func listenVolumeChanged() {
        setVolume(listenVolume.floatValue)
        scheduleVolumeSave()
    }

    @objc private func showListenSleep(_ sender: NSButton) {
        let menu = NSMenu()
        for minutes in [0, 15, 30, 60, -1] {
            let title = minutes == 0 ? "关闭" : minutes < 0 ? "播完本集自动暂停" : "\(minutes) 分钟"
            let item = menu.addItem(withTitle: title, action: #selector(setListenSleep(_:)), keyEquivalent: "")
            item.target = self
            item.tag = minutes
        }
        menu.popUp(positioning: nil, at: NSPoint(x: 0, y: sender.bounds.height), in: sender)
    }

    @objc private func setListenSleep(_ sender: NSMenuItem) {
        if sender.tag == 0 { cancelSleepTimer(showToast: true); return }
        sleepCloseWindow = false
        if sender.tag < 0 { selectSleepAfterCurrent() }
        else { setSleepTimer(minutes: sender.tag) }
    }

    fileprivate func updateListenProgress(now: Double, duration: Double) {
        listenProgress.isEnabled = duration.isFinite && duration > 0
        if listenProgress.cell?.isHighlighted != true {
            listenProgress.doubleValue = listenProgress.isEnabled && now.isFinite ? now / duration : 0
        }
        listenTime.stringValue = formatDuration(now) + " / " + formatDuration(duration)
    }

    private func refreshListenControls() {
        let duration = player.currentItem?.duration.seconds ?? 0
        let now = player.currentTime().seconds
        updateListenProgress(now: now, duration: duration)
        listenPlay.title = player.rate > 0 ? "暂停" : "播放"
        if listenVolume.cell?.isHighlighted != true {
            listenVolume.floatValue = player.isMuted ? 0 : player.volume
        }
        if let deadline = sleepDeadline {
            listenSleep.title = "定时 " + formatSleepRemaining(max(0, Int(ceil(deadline.timeIntervalSinceNow))))
        } else if sleepStopAfterCurrent {
            listenSleep.title = "播完停 " + formatDuration(duration - now)
        } else {
            listenSleep.title = "睡眠定时"
        }
    }

    private func layoutListenOverlay(in size: NSSize) {
        listenOverlay.frame = NSRect(origin: .zero, size: size)
        let compact = size.width <= 560 || size.height <= 360
        // Reserve space for the floating controls even while hidden; waking them must not cover the slider.
        let bottom: CGFloat = 68
        let height = max(58, size.height - bottom - 38)
        let coverWidth = compact ? 0 : min(size.width * 0.38, height * 16 / 9)
        let gap: CGFloat = compact ? 0 : 24
        let width = min(340, max(0, size.width - coverWidth - gap - 64))
        let left = floor((size.width - coverWidth - gap - width) / 2)
        let x = left + coverWidth + gap
        let mid = bottom + height / 2
        listenCoverView.isHidden = compact
        listenCoverView.frame = NSRect(x: left, y: mid - coverWidth * 9/32, width: coverWidth, height: coverWidth * 9/16)

        let showVolume = height >= 166
        let showAuthor = height >= 144
        let showTitle = height >= 106
        let showTime = height >= 82
        let showBars = !compact && height >= 230
        listenTitleLabel.maximumNumberOfLines = compact ? 1 : 2
        let titleHeight: CGFloat = compact ? 24 : 44
        var total: CGFloat = 58
        if showVolume { total += 28 }
        if showTime { total += 20 }
        if showTitle { total += titleHeight }
        if showAuthor { total += 22 }
        if showBars { total += 42 }
        var y = floor(mid - total / 2)
        func row(_ control: NSView, _ h: CGFloat, _ visible: Bool = true) {
            control.isHidden = !visible
            if visible {
                control.frame = NSRect(x: x, y: y, width: width, height: h)
                y += h
            }
        }
        listenVolume.isHidden = !showVolume
        listenVolumeLabel.isHidden = !showVolume
        if showVolume {
            let w = min(width, 220)
            listenVolumeLabel.frame = NSRect(x: x + (width - w)/2, y: y, width: 40, height: 21)
            listenVolume.frame = NSRect(x: x + (width - w)/2 + 40, y: y, width: max(0, w - 40), height: 23)
            y += 28
        }
        let exit = descriptor?.bridgeUrl != nil
        listenBackToVideoButton.isHidden = !exit
        let narrow = width < 310
        listenBackToVideoButton.title = narrow ? "看视频" : "切回视频画面"
        let playWidth: CGFloat = narrow ? 60 : 74
        let exitWidth: CGFloat = exit ? (narrow ? 74 : 120) : 0
        let sleepWidth = min(140, max(0, width - playWidth - exitWidth))
        let start = x + (width - playWidth - exitWidth - sleepWidth)/2
        listenPlay.frame = NSRect(x: start, y: y, width: playWidth, height: 32)
        listenSleep.frame = NSRect(x: start + playWidth, y: y, width: sleepWidth, height: 32)
        listenBackToVideoButton.frame = NSRect(x: start + playWidth + sleepWidth, y: y, width: exitWidth, height: 32)
        y += 32
        row(listenTime, 20, showTime)
        row(listenProgress, 26)
        row(listenAuthor, 22, showAuthor)
        row(listenTitleLabel, titleHeight, showTitle)
        listenBarsStack.isHidden = !showBars
        if showBars { listenBarsStack.frame = NSRect(x: x + (width - 71)/2, y: y + 6, width: 71, height: 36) }
    }

    fileprivate func updateListenOverlay() {
        cancelSingleClick()
        listenOverlay.isHidden = !isAudioOnlyMode
        listenBackToVideoButton.isHidden = descriptor?.bridgeUrl == nil
        let pink = NSColor(calibratedRed: 0.984, green: 0.447, blue: 0.600, alpha: 1)
        listenButton.contentTintColor = isAudioOnlyMode ? pink : .white
        setBarTitle(listenButton, isAudioOnlyMode ? "看视频" : "听视频")
        listenTitleLabel.stringValue = descriptor?.title ?? ""
        listenAuthor.stringValue = descriptor?.author.map { "UP 主 · " + $0 } ?? ""
        listenCoverView.image = nil
        refreshListenControls()
        listenAnimTimer?.invalidate(); listenAnimTimer = nil
        if isAudioOnlyMode {
            if let cover = descriptor?.cover, !cover.isEmpty {
                Task { [weak self] in
                    guard let self, let img = await self.loadCover(cover, highResolution: true), self.descriptor?.cover == cover else { return }
                    self.listenCoverView.image = img
                }
            }
            listenAnimTimer = Timer.scheduledTimer(withTimeInterval: 0.14, repeats: true) { [weak self] _ in
                MainActor.assumeIsolated {
                    guard let self, self.isAudioOnlyMode else { return }
                    self.refreshListenControls()
                    let playing = self.player.rate > 0
                    for bar in self.listenBarViews {
                        let target: CGFloat = playing ? CGFloat.random(in: 8...34) : 6
                        if let c = bar.constraints.first(where: { $0.identifier == "barH" }) { c.constant = target }
                    }
                }
            }
        }
    }

    private static func colorFromHex(_ hex: String) -> NSColor {
        let s = hex.trimmingCharacters(in: CharacterSet(charactersIn: "#"))
        guard s.count == 6, let v = UInt32(s, radix: 16) else { return .systemGreen }
        return NSColor(calibratedRed: CGFloat((v >> 16) & 0xFF) / 255.0,
                       green: CGFloat((v >> 8) & 0xFF) / 255.0,
                       blue: CGFloat(v & 0xFF) / 255.0, alpha: 0.92)
    }

    @objc private func showDanmakuSettingsPopover(_ sender: NSButton) {
        if let pop = danmakuPopover, pop.isShown { pop.performClose(nil); return }
        var opts = danmakuOverlay.currentOptions
        let vc = NSViewController()
        let root = NSView(frame: NSRect(x: 0, y: 0, width: 290, height: 326))
        root.appearance = NSAppearance(named: .darkAqua)
        vc.view = root

        let stack = NSStackView()
        stack.orientation = .vertical
        stack.alignment = .leading
        stack.spacing = 10
        stack.translatesAutoresizingMaskIntoConstraints = false
        root.addSubview(stack)
        NSLayoutConstraint.activate([
            stack.topAnchor.constraint(equalTo: root.topAnchor, constant: 14),
            stack.leadingAnchor.constraint(equalTo: root.leadingAnchor, constant: 16),
            stack.trailingAnchor.constraint(equalTo: root.trailingAnchor, constant: -16)
        ])

        let header = NSTextField(labelWithString: "弹幕实时设置")
        header.font = .systemFont(ofSize: 13.5, weight: .semibold)
        header.textColor = .white
        stack.addArrangedSubview(header)

        func applyAndPersist() {
            self.danmakuOptionsVersion += 1
            danmakuOverlay.updateOptions(opts)
            let snapshot = opts
            let body: [String: Any] = [
                "areaPercent": snapshot.areaPercent,
                "opacityPercent": snapshot.opacityPercent,
                "fontScalePercent": snapshot.fontScalePercent,
                "speedLevel": snapshot.speedLevel,
                "colorful": snapshot.colorful,
                "textEffect": snapshot.textEffect ?? "heavy_ink",
                "pillBackground": snapshot.pillBackground ?? false
            ]
            if descriptor?.bridgeUrl != nil {
                Task {
                    _ = try? await self.bridgeRequest(path: "danmaku-settings", body: body)
                }
            } else if let rawUrl = descriptor?.liveDanmakuUrl, let base = URL(string: rawUrl),
                      base.scheme == "http", base.host == "127.0.0.1", let token = descriptor?.liveDanmakuToken,
                      let url = URL(string: "live-danmaku/settings", relativeTo: base) {
                Task {
                    var req = URLRequest(url: url)
                    req.httpMethod = "POST"
                    req.timeoutInterval = 10
                    req.setValue("Bearer \(token)", forHTTPHeaderField: "Authorization")
                    req.setValue("application/json", forHTTPHeaderField: "Content-Type")
                    req.httpBody = try? JSONSerialization.data(withJSONObject: body)
                    _ = try? await URLSession.shared.data(for: req)
                }
            }
        }

        func addSlider(_ title: String, min: Double, max: Double, value: Int, suffix: String, onChange: @escaping (Int) -> Void) {
            let lbl = NSTextField(labelWithString: "\(title)：\(value)\(suffix)")
            lbl.font = .systemFont(ofSize: 11.5)
            lbl.textColor = .secondaryLabelColor
            let sl = NSSlider(value: Double(value), minValue: min, maxValue: max, target: nil, action: nil)
            sl.controlSize = .small
            sl.target = ClosureTarget.attach(to: sl) { [weak sl, weak lbl] in
                guard let sl, let lbl else { return }
                let v = Int(round(sl.doubleValue))
                lbl.stringValue = "\(title)：\(v)\(suffix)"
                onChange(v)
                applyAndPersist()
            }
            sl.action = #selector(ClosureTarget.invoke)
            let box = NSStackView(views: [lbl, sl])
            box.orientation = .vertical; box.alignment = .leading; box.spacing = 3
            sl.widthAnchor.constraint(equalToConstant: 256).isActive = true
            stack.addArrangedSubview(box)
        }

        addSlider("显示区域", min: 25, max: 100, value: opts.areaPercent, suffix: "%") { opts.areaPercent = $0 }
        addSlider("不透明度", min: 20, max: 100, value: opts.opacityPercent, suffix: "%") { opts.opacityPercent = $0 }
        addSlider("字号倍率", min: 50, max: 300, value: opts.fontScalePercent, suffix: "%") { opts.fontScalePercent = $0 }

        let speedSeg = NSSegmentedControl(labels: ["最慢", "较慢", "标准", "较快", "最快"], trackingMode: .selectOne, target: nil, action: nil)
        speedSeg.selectedSegment = Swift.min(4, Swift.max(0, opts.speedLevel))
        speedSeg.controlSize = .small
        speedSeg.target = ClosureTarget.attach(to: speedSeg) { [weak speedSeg] in
            guard let speedSeg else { return }
            opts.speedLevel = speedSeg.selectedSegment
            applyAndPersist()
        }
        speedSeg.action = #selector(ClosureTarget.invoke)
        stack.addArrangedSubview(speedSeg)

        let effects = ["heavy_ink", "outline", "shadow", "none"]
        let effect = NSSegmentedControl(labels: ["重墨", "描边", "45° 投影", "关"], trackingMode: .selectOne, target: nil, action: nil)
        effect.selectedSegment = effects.firstIndex(of: opts.textEffect ?? "heavy_ink") ?? 0
        effect.target = ClosureTarget.attach(to: effect) { [weak effect] in
            guard let index = effect?.selectedSegment, effects.indices.contains(index) else { return }
            opts.textEffect = effects[index]
            applyAndPersist()
        }
        effect.action = #selector(ClosureTarget.invoke)
        stack.addArrangedSubview(NSTextField(labelWithString: "弹幕文字效果"))
        stack.addArrangedSubview(effect)
        let pill = NSButton(checkboxWithTitle: "弹幕胶囊底衬", target: nil, action: nil)
        pill.state = opts.pillBackground == true ? .on : .off
        pill.target = ClosureTarget.attach(to: pill) { [weak pill] in
            opts.pillBackground = pill?.state == .on
            applyAndPersist()
        }
        pill.action = #selector(ClosureTarget.invoke)
        stack.addArrangedSubview(pill)

        let colorCheck = NSButton(checkboxWithTitle: "使用原始彩色弹幕", target: nil, action: nil)
        colorCheck.state = opts.colorful ? .on : .off
        colorCheck.target = ClosureTarget.attach(to: colorCheck) { [weak colorCheck] in
            guard let colorCheck else { return }
            opts.colorful = colorCheck.state == .on
            applyAndPersist()
        }
        colorCheck.action = #selector(ClosureTarget.invoke)
        stack.addArrangedSubview(colorCheck)

        let pop = NSPopover()
        pop.behavior = .transient
        pop.appearance = NSAppearance(named: .darkAqua)
        pop.contentViewController = vc
        pop.contentSize = NSSize(width: 290, height: 326)
        pop.show(relativeTo: sender.bounds, of: sender, preferredEdge: .maxY)
        danmakuPopover = pop
    }

    private func cancelInteractions() {
        finishHold(commitShortSeek: false)
        iconHoverPill.isHidden = true
        cancelSingleClick()
        scrubGeneration = nil
        progressBar.cancelScrubbing()
        volumeSlider.cancelDrag()
    }

    // Refresh when returning from Settings, without polling while the player is idle.
    func windowDidBecomeKey(_ notification: Notification) {
        guard !selfTest, descriptor?.bridgeUrl != nil, descriptor?.liveDanmakuUrl == nil else { return }
        let version = generation
        Task { [weak self] in
            guard let self, let (data, _) = try? await self.bridgeRequest(path: "fast-forward-rate"),
                  self.generation == version, self.window.isKeyWindow,
                  let rate = try? JSONDecoder().decode(Float.self, from: data) else { return }
            self.descriptor?.fastForwardRate = rate
        }
    }

    func windowDidResignKey(_ notification: Notification) {
        cancelInteractions()
    }

    func updateQualityMenu() {
        defer { layoutPlayer() }
        qualityMenu?.removeAllItems()
        let isLive = descriptor?.liveDanmakuUrl != nil
        guard descriptor?.bridgeUrl != nil || isLive else {
            qualityButton.isHidden = true
            return
        }
        qualityButton.isHidden = false
        if isLive {
            var currentLabel = "画质"
            let qList = descriptor?.qualityOptions ?? []
            if !qList.isEmpty {
                let hdr = NSMenuItem(title: "直播画质", action: nil, keyEquivalent: "")
                hdr.isEnabled = false
                qualityMenu?.addItem(hdr)
                for quality in qList {
                    let item = NSMenuItem(title: quality.label, action: #selector(changeLiveQuality(_:)), keyEquivalent: "")
                    item.tag = quality.qn
                    item.target = self
                    let isCurrent = descriptor?.qualityQn == quality.qn
                    item.state = isCurrent ? .on : .off
                    if isCurrent { currentLabel = quality.label }
                    qualityMenu?.addItem(item)
                }
            }
            if !liveAllLines.isEmpty {
                if !qList.isEmpty { qualityMenu?.addItem(.separator()) }
                let lineHdr = NSMenuItem(title: "播放线路", action: nil, keyEquivalent: "")
                lineHdr.isEnabled = false
                qualityMenu?.addItem(lineHdr)
                for (idx, _) in liveAllLines.enumerated() {
                    let title = idx == 0 ? "主线路" : "备用线路 \(idx)"
                    let item = NSMenuItem(title: title, action: #selector(changeLiveLine(_:)), keyEquivalent: "")
                    item.tag = idx
                    item.target = self
                    item.state = (idx == currentLiveLineIndex) ? .on : .off
                    qualityMenu?.addItem(item)
                }
                if liveAllLines.count > 1 {
                    let lineShort = currentLiveLineIndex == 0 ? "主线" : "备\(currentLiveLineIndex)"
                    currentLabel = "\(currentLabel)·\(lineShort)"
                }
            }
            qualityButton.title = currentLabel
            return
        }
        var currentLabel = "画质"
        for quality in descriptor?.qualityOptions ?? [] where [16,32,64,74,80,112,116,120,125,126,127].contains(quality.qn) {
            let item = NSMenuItem(title:quality.label,action:#selector(changeQuality(_:)),keyEquivalent:""); item.tag = quality.qn; item.target = self
            let isCurrent = descriptor?.qualityQn == quality.qn
            item.state = isCurrent ? .on : .off
            if isCurrent {
                currentLabel = quality.label.components(separatedBy: " ").first ?? quality.label
            }
            qualityMenu?.addItem(item)
        }
        let automatic = NSMenuItem(title:"自动最高（含 HDR / 4K / 8K）",action:#selector(changeQuality(_:)),keyEquivalent:""); automatic.target = self; automatic.tag = 0; qualityMenu?.addItem(automatic)
        qualityButton.title = currentLabel
    }

    @objc func showQualityMenu(_ sender: NSButton) {
        guard let menu = qualityMenu, menu.items.count > 0 else { return }
        menu.popUp(positioning: nil, at: NSPoint(x: 0, y: sender.bounds.height + 6), in: sender)
    }

    @objc func showRateMenu(_ sender: NSButton) {
        guard let menu = rateMenu else { return }
        menu.popUp(positioning: nil, at: NSPoint(x: 0, y: sender.bounds.height + 6), in: sender)
    }

    @objc func showSleepTimerMenu(_ sender: NSButton) {
        rebuildSleepTimerMenu()
        guard let menu = sleepTimerMenu else { return }
        menu.popUp(positioning: nil, at: NSPoint(x: 0, y: sender.bounds.height + 6), in: sender)
    }

    func rebuildSleepTimerMenu() {
        guard let menu = sleepTimerMenu else { return }
        menu.removeAllItems()
        let active = sleepDeadline != nil || sleepStopAfterCurrent

        let offItem = NSMenuItem(title: "关闭定时", action: #selector(cancelSleepTimerClicked), keyEquivalent: "")
        offItem.target = self
        offItem.state = active ? .off : .on
        menu.addItem(offItem)

        if let deadline = sleepDeadline {
            let rem = max(0, Int(ceil(deadline.timeIntervalSinceNow)))
            let info = NSMenuItem(title: "剩余时间：\(formatSleepRemaining(rem))", action: nil, keyEquivalent: "")
            info.isEnabled = false
            menu.addItem(info)
        }
        menu.addItem(.separator())

        for mins in [15, 30, 45, 60, 90, 120] {
            let item = NSMenuItem(title: "\(mins) 分钟后停止", action: #selector(selectSleepTimerMinutes(_:)), keyEquivalent: "")
            item.target = self
            item.tag = mins
            menu.addItem(item)
        }
        let customItem = NSMenuItem(title: "自定义分钟数…", action: #selector(promptCustomSleepTimer), keyEquivalent: "")
        customItem.target = self
        menu.addItem(customItem)

        let afterCurrent = NSMenuItem(title: "播完当前视频后停止", action: #selector(selectSleepAfterCurrent), keyEquivalent: "")
        afterCurrent.target = self
        afterCurrent.state = sleepStopAfterCurrent ? .on : .off
        afterCurrent.isEnabled = descriptor?.liveDanmakuUrl == nil
        menu.addItem(afterCurrent)

        menu.addItem(.separator())

        let pauseAction = NSMenuItem(title: "到期时：暂停播放", action: #selector(selectSleepAction(_:)), keyEquivalent: "")
        pauseAction.target = self
        pauseAction.tag = 0
        pauseAction.state = sleepCloseWindow ? .off : .on
        menu.addItem(pauseAction)

        let closeAction = NSMenuItem(title: "到期时：关闭播放器", action: #selector(selectSleepAction(_:)), keyEquivalent: "")
        closeAction.target = self
        closeAction.tag = 1
        closeAction.state = sleepCloseWindow ? .on : .off
        menu.addItem(closeAction)
    }

    @objc func cancelSleepTimerClicked() { cancelSleepTimer(showToast: true) }

    @objc func selectSleepTimerMinutes(_ sender: NSMenuItem) {
        setSleepTimer(minutes: max(1, sender.tag))
    }

    @objc func promptCustomSleepTimer() {
        let alert = NSAlert()
        alert.messageText = "自定义定时停止"
        alert.informativeText = "请输入定时停止的分钟数（1 ～ 600 分钟）："
        alert.alertStyle = .informational
        alert.addButton(withTitle: "开始定时")
        alert.addButton(withTitle: "取消")
        let input = NSTextField(frame: NSRect(x: 0, y: 0, width: 180, height: 24))
        input.placeholderString = "例如 20"
        input.stringValue = "20"
        alert.accessoryView = input
        alert.window.initialFirstResponder = input
        let response = alert.runModal()
        guard response == .alertFirstButtonReturn else { return }
        guard let mins = Int(input.stringValue.trimmingCharacters(in: .whitespacesAndNewlines)), mins >= 1, mins <= 600 else {
            showBriefToast("请输入 1 到 600 之间的整数分钟")
            return
        }
        setSleepTimer(minutes: mins)
    }

    @objc func selectSleepAfterCurrent() {
        sleepTimer?.invalidate()
        sleepTimer = nil
        sleepDeadline = nil
        sleepStopAfterCurrent = true
        updateSleepTimerButtonStyle()
        rebuildSleepTimerMenu()
        showBriefToast("已设置：播完当前视频后\(sleepCloseWindow ? "关闭播放器" : "暂停播放")")
    }

    @objc func selectSleepAction(_ sender: NSMenuItem) {
        sleepCloseWindow = sender.tag == 1
        rebuildSleepTimerMenu()
        updateSleepTimerButtonStyle()
        showBriefToast(sleepCloseWindow ? "定时到期后将关闭播放器" : "定时到期后将暂停播放")
    }

    func setSleepTimer(minutes: Int) {
        sleepTimer?.invalidate()
        sleepStopAfterCurrent = false
        sleepDeadline = Date().addingTimeInterval(Double(minutes) * 60)
        sleepTimer = Timer.scheduledTimer(withTimeInterval: 1.0, repeats: true) { [weak self] _ in
            MainActor.assumeIsolated {
                guard let self, let deadline = self.sleepDeadline else { return }
                if Date() >= deadline {
                    self.triggerSleepStop()
                } else {
                    self.updateSleepTimerButtonStyle()
                }
            }
        }
        if let sleepTimer { RunLoop.main.add(sleepTimer, forMode: .common) }
        updateSleepTimerButtonStyle()
        rebuildSleepTimerMenu()
        showBriefToast("已设置 \(minutes) 分钟后\(sleepCloseWindow ? "关闭播放器" : "暂停播放")")
    }

    func cancelSleepTimer(showToast: Bool) {
        let wasActive = sleepDeadline != nil || sleepStopAfterCurrent
        sleepTimer?.invalidate()
        sleepTimer = nil
        sleepDeadline = nil
        sleepStopAfterCurrent = false
        updateSleepTimerButtonStyle()
        rebuildSleepTimerMenu()
        if showToast && wasActive { showBriefToast("已取消定时停止") }
    }

    func triggerSleepStop() {
        let shouldClose = sleepCloseWindow
        sleepTimer?.invalidate()
        sleepTimer = nil
        sleepDeadline = nil
        sleepStopAfterCurrent = false
        updateSleepTimerButtonStyle()
        rebuildSleepTimerMenu()
        flushProgress(wait: shouldClose)
        if shouldClose {
            NSApp.terminate(nil)
        } else {
            player.pause()
            showBriefToast("定时停止已触发，已暂停播放")
        }
    }

    private func formatSleepRemaining(_ seconds: Int) -> String {
        let s = max(0, seconds)
        let h = s / 3600
        let m = (s % 3600) / 60
        let sec = s % 60
        return h > 0 ? String(format: "%d:%02d:%02d", h, m, sec) : String(format: "%02d:%02d", m, sec)
    }

    func updateSleepTimerButtonStyle() {
        let pink = NSColor(srgbRed: 251/255, green: 114/255, blue: 153/255, alpha: 1)
        let oldTitle = sleepTimerButton.title
        if let deadline = sleepDeadline {
            let rem = max(0, Int(ceil(deadline.timeIntervalSinceNow)))
            let text = formatSleepRemaining(rem)
            setBarTitle(sleepTimerButton, text)
            sleepTimerButton.contentTintColor = pink
            sleepTimerButton.layer?.backgroundColor = pink.withAlphaComponent(0.22).cgColor
            sleepTimerButton.toolTip = "定时停止倒计时 \(text)（到期将\(sleepCloseWindow ? "关闭播放器" : "暂停播放")，点击修改或取消）"
        } else if sleepStopAfterCurrent {
            setBarTitle(sleepTimerButton, "播完停")
            sleepTimerButton.contentTintColor = pink
            sleepTimerButton.layer?.backgroundColor = pink.withAlphaComponent(0.22).cgColor
            sleepTimerButton.toolTip = "已设置：播完当前视频后\(sleepCloseWindow ? "关闭播放器" : "暂停播放")（点击修改或取消）"
        } else {
            setBarTitle(sleepTimerButton, "定时")
            sleepTimerButton.contentTintColor = .white
            sleepTimerButton.layer?.backgroundColor = NSColor.white.withAlphaComponent(0.08).cgColor
            sleepTimerButton.toolTip = "定时停止播放（支持倒计时 / 播完本集）"
        }
        if sleepTimerButton.title != oldTitle { layoutPlayer() }
    }

    func reloadChapters() {
        chapterTask?.cancel()
        let version = generation
        chapterTask = Task { [weak self] in
            guard let self else { return }
            do {
                let (data, _) = try await self.bridgeRequest(path: "chapters")
                let list = try JSONDecoder().decode([ChapterEntry].self, from: data)
                guard version == self.generation, !Task.isCancelled else { return }
                self.chapters = list
                self.lastChapterIndex = -1
                self.chapterButton.isHidden = list.isEmpty
                if !list.isEmpty {
                    self.setBarTitle(self.chapterButton, "章节(\(list.count))")
                    self.updateCurrentChapterLabel(seconds: self.player.currentTime().seconds)
                }
                self.layoutPlayer()
            } catch { /* Chapters are optional. */ }
        }
    }

    func updateCurrentChapterLabel(seconds: Double) {
        guard !chapters.isEmpty, seconds.isFinite, seconds >= 0 else { return }
        let ms = Int64(seconds * 1000)
        var idx = -1
        for (i, ch) in chapters.enumerated() where ms >= ch.fromMs && ms < ch.toMs { idx = i; break }
        if idx == lastChapterIndex { return }
        lastChapterIndex = idx
        defer { layoutPlayer() }
        if idx >= 0 {
            let name = chapters[idx].content
            let short = name.count > 10 ? String(name.prefix(10)) + "…" : name
            setBarTitle(chapterButton, short)
            chapterButton.toolTip = "当前章节：\(chapters[idx].timeText) \(name)（点击切换）"
        } else {
            setBarTitle(chapterButton, "章节(\(chapters.count))")
            chapterButton.toolTip = "视频章节跳转"
        }
    }

    @objc func showChapterMenu(_ sender: NSButton) {
        guard !chapters.isEmpty else { return }
        let menu = NSMenu(title: "视频章节")
        let curMs = Int64(max(0, player.currentTime().seconds) * 1000)
        for (i, ch) in chapters.enumerated() {
            let item = NSMenuItem(title: "\(ch.timeText)  \(ch.content)", action: #selector(jumpToChapter(_:)), keyEquivalent: "")
            item.target = self
            item.tag = i
            if curMs >= ch.fromMs && curMs < ch.toMs { item.state = .on }
            menu.addItem(item)
        }
        menu.popUp(positioning: nil, at: NSPoint(x: 0, y: sender.bounds.height + 6), in: sender)
    }

    @objc func jumpToChapter(_ sender: NSMenuItem) {
        let idx = sender.tag
        guard idx >= 0 && idx < chapters.count else { return }
        let ch = chapters[idx]
        let sec = Double(ch.fromMs) / 1000.0
        cancelPendingSeek()
        danmakuOverlay.resetHoverForSeek()
        player.seek(to: CMTime(seconds: sec, preferredTimescale: 600), toleranceBefore: .zero, toleranceAfter: .zero)
        showBriefToast("跳转到章节：\(ch.timeText) \(ch.content)")
    }

    func reloadVideoShot() {
        videoShotTask?.cancel()
        let version = generation
        videoShotTask = Task { [weak self] in
            guard let self else { return }
            do {
                let (data, _) = try await self.bridgeRequest(path: "videoshot")
                guard !data.isEmpty else { return }
                let payload = try JSONDecoder().decode(VideoShotPayload.self, from: data)
                guard version == self.generation, !Task.isCancelled else { return }
                if !payload.imageUrls.isEmpty && !payload.indexSeconds.isEmpty && payload.xLen > 0 && payload.yLen > 0 && payload.xSize > 0 && payload.ySize > 0 {
                    self.videoShot = payload
                }
            } catch { /* Videoshot preview is optional. */ }
        }
    }

    private func positionPreview(windowPoint: NSPoint, size: NSSize, vf: NSRect, dock: NSRect) {
        guard let content = window.contentView, vf.width >= size.width + 24,
              vf.height >= size.height + 16 else {
            hoverPreviewPill.isHidden = true
            hoverTarget = nil
            return
        }
        let point = content.convert(windowPoint, from: nil)
        let x = max(vf.minX + 12, min(vf.maxX - size.width - 12, point.x - size.width / 2))
        let y = max(vf.minY + 8, min(vf.maxY - size.height - 8, dock.maxY + 6))
        hoverPreviewPill.frame = NSRect(origin: NSPoint(x: x, y: y), size: size)
        hoverPreviewPill.isHidden = false
    }

    func updateHoverPreview(fraction: Double, windowPoint: NSPoint, duration dur: Double) {
        let sec = max(0, min(dur, fraction * dur))
        let secInt = Int(sec)
        let timeStr = formatDuration(sec)
        let ms = Int64(sec * 1000)
        if let ch = chapters.first(where: { ms >= $0.fromMs && ms < $0.toMs }) {
            hoverPreviewLabel.stringValue = "\(timeStr) · \(ch.content)"
        } else {
            hoverPreviewLabel.stringValue = timeStr
        }

        if let shot = videoShot, !shot.indexSeconds.isEmpty {
            // Binary search last frame timestamp <= secInt
            var lo = 0, hi = shot.indexSeconds.count - 1, frameIdx = 0
            while lo <= hi {
                let mid = (lo + hi) / 2
                if shot.indexSeconds[mid] <= secInt { frameIdx = mid; lo = mid + 1 } else { hi = mid - 1 }
            }
            let perSheet = max(1, shot.xLen * shot.yLen)
            let sheetIdx = frameIdx / perSheet
            guard sheetIdx >= 0 && sheetIdx < shot.imageUrls.count else { hoverPreviewPill.isHidden = true; return }
            let localIdx = frameIdx % perSheet
            let row = localIdx / max(1, shot.xLen)
            let col = localIdx % max(1, shot.xLen)

            let pillW: CGFloat = 188, pillH: CGFloat = 129
            hoverPreviewImage.isHidden = false
            hoverPreviewImage.frame = NSRect(x: 6, y: 24, width: 176, height: 99)
            hoverPreviewLabel.frame = NSRect(x: 6, y: 4, width: 176, height: 16)
            hoverTarget = (fraction, windowPoint, sheetIdx)
            positionPreview(windowPoint: windowPoint, size: NSSize(width: pillW, height: pillH),
                            vf: view.frame, dock: toolbarContainer.frame)
            hoverPreviewImage.image = nil
            if let cg = spriteCache[sheetIdx] {
                let cropRect = CGRect(x: col * shot.xSize, y: row * shot.ySize, width: shot.xSize, height: shot.ySize)
                if let cropped = cg.cropping(to: cropRect) {
                    hoverPreviewImage.image = NSImage(cgImage: cropped, size: NSSize(width: shot.xSize, height: shot.ySize))
                }
            } else if !spriteLoading.contains(sheetIdx), let url = URL(string: shot.imageUrls[sheetIdx]) {
                spriteLoading.insert(sheetIdx)
                let version = generation
                Task { [weak self] in
                    guard let self else { return }
                    defer { if version == self.generation { self.spriteLoading.remove(sheetIdx) } }
                    var req = URLRequest(url: url); req.timeoutInterval = 8
                    req.setValue("https://www.bilibili.com/", forHTTPHeaderField: "Referer")
                    if let (data, _) = try? await URLSession.shared.data(for: req),
                       let img = NSImage(data: data),
                       let cg = img.cgImage(forProposedRect: nil, context: nil, hints: nil),
                       version == self.generation {
                        if self.spriteCache.count >= 24, let key = self.spriteCache.keys.first {
                            self.spriteCache.removeValue(forKey: key)
                        }
                        self.spriteCache[sheetIdx] = cg
                        if let target = self.hoverTarget, target.sheet == sheetIdx, !self.hoverPreviewPill.isHidden {
                            self.handleProgressBarHover(fraction: target.fraction, windowPoint: target.windowPoint)
                        }
                    }
                }
            }
        } else {
            // Compact time-only preview pill when videoshot sprites are unavailable
            hoverPreviewImage.isHidden = true
            let textW = max(54, min(220, ceil(hoverPreviewLabel.fittingSize.width) + 20))
            let pillH: CGFloat = 26
            hoverPreviewLabel.frame = NSRect(x: 6, y: 5, width: textW - 12, height: 16)
            hoverTarget = (fraction, windowPoint, nil)
            positionPreview(windowPoint: windowPoint, size: NSSize(width: textW, height: pillH),
                            vf: view.frame, dock: toolbarContainer.frame)
        }
    }

    @objc func showSubtitleMenu(_ sender: NSButton) {
        updateSubtitleMenu()
        guard let menu = subtitleMenu else { return }
        menu.popUp(positioning: nil, at: NSPoint(x: 0, y: sender.bounds.height + 6), in: sender)
    }

    func reloadSubtitleList() {
        subtitleListTask?.cancel()
        let version = generation
        subtitleListTask = Task { [weak self] in
            guard let self else { return }
            do {
                let (data, _) = try await self.bridgeRequest(path: "subtitles")
                try Task.checkCancellation()
                guard version == self.generation else { return }
                let payload = try JSONDecoder().decode(SubtitleListPayload.self, from: data)
                self.subtitleTracks = payload.tracks
                self.subtitleHasLogin = payload.hasLogin
                self.updateSubtitleMenu()
            } catch {
                guard version == self.generation else { return }
                self.updateSubtitleMenu()
            }
        }
    }

    func updateSubtitleMenu() {
        guard let menu = subtitleMenu else { return }
        menu.removeAllItems()
        let off = NSMenuItem(title: "关闭字幕", action: #selector(disableSubtitles), keyEquivalent: "")
        off.target = self
        off.state = (!subtitleOverlay.enabled && !usingNativeCC) ? .on : .off
        menu.addItem(off)
        menu.addItem(NSMenuItem.separator())

        if let group = nativeGroup, let item = player.currentItem {
            let selected = item.currentMediaSelection.selectedMediaOption(in: group)
            for (index, option) in group.options.enumerated() {
                let entry = menu.addItem(withTitle: "系统 CC · \(index + 1) · \(option.displayName)", action: #selector(enableNativeCC(_:)), keyEquivalent: "")
                entry.target = self
                entry.representedObject = option
                entry.state = selected == option ? .on : .off
            }
        }
        if subtitleTracks.isEmpty {
            let hint = subtitleHasLogin ? "暂无 B 站自定义字幕" : "登录 B 站账号可获取 AI/CC 字幕"
            let empty = NSMenuItem(title: hint, action: nil, keyEquivalent: "")
            empty.isEnabled = false
            menu.addItem(empty)
        } else {
            let header = NSMenuItem(title: "主字幕（高清叠层）", action: nil, keyEquivalent: "")
            header.isEnabled = false
            menu.addItem(header)
            for track in subtitleTracks {
                let title = track.isAi ? "\(track.label) · AI" : track.label
                let item = NSMenuItem(title: title, action: #selector(selectPrimarySubtitle(_:)), keyEquivalent: "")
                item.target = self
                item.representedObject = track.lan
                item.state = (subtitleOverlay.enabled && activePrimarySubtitleLan == track.lan) ? .on : .off
                menu.addItem(item)
            }

            if subtitleTracks.count >= 2 {
                menu.addItem(NSMenuItem.separator())
                let dualItem = NSMenuItem(title: "副字幕（双语同时显示）", action: nil, keyEquivalent: "")
                let dualMenu = NSMenu(title: "副字幕")
                let dualOff = NSMenuItem(title: "关闭副字幕", action: #selector(clearSecondarySubtitle), keyEquivalent: "")
                dualOff.target = self
                dualOff.state = activeSecondarySubtitleLan == nil ? .on : .off
                dualMenu.addItem(dualOff)
                dualMenu.addItem(NSMenuItem.separator())
                for track in subtitleTracks {
                    let title = track.isAi ? "\(track.label) · AI" : track.label
                    let item = NSMenuItem(title: title, action: #selector(selectSecondarySubtitle(_:)), keyEquivalent: "")
                    item.target = self
                    item.representedObject = track.lan
                    item.state = activeSecondarySubtitleLan == track.lan ? .on : .off
                    dualMenu.addItem(item)
                }
                dualItem.submenu = dualMenu
                menu.addItem(dualItem)
            }

            menu.addItem(NSMenuItem.separator())
            let exportSrtItem = NSMenuItem(title: "导出当前字幕（SRT）…", action: #selector(exportSubtitleSrt), keyEquivalent: "")
            exportSrtItem.target = self
            menu.addItem(exportSrtItem)
            let exportTxtItem = NSMenuItem(title: "导出当前字幕（TXT）…", action: #selector(exportSubtitleTxt), keyEquivalent: "")
            exportTxtItem.target = self
            menu.addItem(exportTxtItem)
        }

        menu.addItem(NSMenuItem.separator())
        let styleItem = NSMenuItem(title: "字幕样式", action: nil, keyEquivalent: "")
        let styleMenu = NSMenu(title: "字幕样式")
        for (label, scale) in [("字号：小", 85), ("字号：标准", 100), ("字号：大", 125), ("字号：特大", 150)] {
            let item = NSMenuItem(title: label, action: #selector(changeSubtitleFontScale(_:)), keyEquivalent: "")
            item.target = self; item.tag = scale
            item.state = abs(Int(round(subtitleOverlay.fontScale * 100)) - scale) <= 2 ? .on : .off
            styleMenu.addItem(item)
        }
        styleMenu.addItem(NSMenuItem.separator())
        for (label, alpha) in [("背景：无底色描边", 0), ("背景：柔和半透明", 62), ("背景：深色护眼", 82)] {
            let item = NSMenuItem(title: label, action: #selector(changeSubtitleBgAlpha(_:)), keyEquivalent: "")
            item.target = self; item.tag = alpha
            item.state = abs(Int(round(subtitleOverlay.backgroundAlpha * 100)) - alpha) <= 3 ? .on : .off
            styleMenu.addItem(item)
        }
        styleItem.submenu = styleMenu
        menu.addItem(styleItem)
        updateSubtitleButtonStyle()
    }

    private func startOnlineViewersPolling(version: Int) {
        onlineViewersTask?.cancel()
        onlineViewersTask = Task { [weak self] in
            while !Task.isCancelled {
                guard let self, version == self.generation else { return }
                do {
                    let (data, _) = try await self.bridgeRequest(path: "online-viewers")
                    try Task.checkCancellation()
                    guard version == self.generation else { return }
                    let payload = try JSONDecoder().decode(OnlineViewersPayload.self, from: data)
                    if payload.ok, let total = payload.total, !total.isEmpty {
                        self.detailPanel.setOnlineViewers(total)
                    }
                } catch {
                    // 保留上次在线人数，等待下一轮刷新
                }
                try? await Task.sleep(nanoseconds: 30_000_000_000)
            }
        }
    }

    @objc func exportSubtitleSrt() {
        exportSubtitles(asSrt: true)
    }

    @objc func exportSubtitleTxt() {
        exportSubtitles(asSrt: false)
    }

    private func exportSubtitles(asSrt: Bool) {
        let lan = activePrimarySubtitleLan ?? subtitleTracks.first?.lan
        guard let targetLan = lan, !targetLan.isEmpty else {
            showBriefToast("当前没有可导出的字幕轨道")
            return
        }
        let version = generation
        let videoTitle = (descriptor?.title ?? "subtitle")
            .replacingOccurrences(of: "/", with: "_")
            .replacingOccurrences(of: ":", with: "_")
            .trimmingCharacters(in: .whitespacesAndNewlines)
        let ext = asSrt ? "srt" : "txt"
        let suggestedName = "\(videoTitle.isEmpty ? "subtitle" : videoTitle)-\(targetLan).\(ext)"

        let presentSavePanel: ([SubtitleCue]) -> Void = { [weak self] cues in
            guard let self, version == self.generation else { return }
            if cues.isEmpty {
                self.showBriefToast("当前字幕轨道为空")
                return
            }
            let content = asSrt ? SubtitleOverlay.formatSrt(cues) : SubtitleOverlay.formatTxt(cues)
            let panel = NSSavePanel()
            panel.title = asSrt ? "导出字幕（SRT）" : "导出字幕（TXT）"
            panel.nameFieldStringValue = suggestedName
            panel.canCreateDirectories = true
            panel.isExtensionHidden = false
            let finish: (NSApplication.ModalResponse) -> Void = { [weak self] resp in
                guard resp == .OK, let url = panel.url else { return }
                do {
                    try content.write(to: url, atomically: true, encoding: .utf8)
                    self?.showBriefToast("已导出字幕：\(url.lastPathComponent)")
                } catch {
                    self?.showBriefToast("字幕导出失败：\(error.localizedDescription)")
                }
            }
            if let win = self.window {
                panel.beginSheetModal(for: win, completionHandler: finish)
            } else {
                finish(panel.runModal())
            }
        }

        if activePrimarySubtitleLan == targetLan && !subtitleOverlay.currentPrimaryCues.isEmpty {
            presentSavePanel(subtitleOverlay.currentPrimaryCues)
            return
        }

        Task { [weak self] in
            guard let self else { return }
            do {
                let (data, _) = try await self.bridgeRequest(path: self.subtitlePath(targetLan))
                guard version == self.generation else { return }
                let payload = try JSONDecoder().decode(SubtitleCuePayload.self, from: data)
                presentSavePanel(payload.cues)
            } catch {
                guard version == self.generation else { return }
                self.showBriefToast("加载字幕失败：\(error.localizedDescription)")
            }
        }
    }

    private func clearNativeCC() {
        if let group = nativeGroup { player.currentItem?.select(nil, in: group) }
    }

    private func cancelSubtitleCueTasks() {
        primarySubtitleCueTask?.cancel()
        secondarySubtitleCueTask?.cancel()
    }

    @objc func disableSubtitles() {
        subtitlesExplicitlyOff = true
        cancelSubtitleCueTasks()
        activePrimarySubtitleLan = nil
        activeSecondarySubtitleLan = nil
        usingNativeCC = false
        subtitleOverlay.clear()
        subtitleOverlay.enabled = false
        clearNativeCC()
        updateSubtitleMenu()
    }

    @objc func enableNativeCC(_ sender: NSMenuItem) {
        guard let group = nativeGroup, let item = player.currentItem,
              let option = sender.representedObject as? AVMediaSelectionOption,
              group.options.contains(where: { $0 === option }) else { return }
        cancelSubtitleCueTasks()
        subtitleOverlay.clear()
        subtitleOverlay.enabled = false
        activePrimarySubtitleLan = nil
        activeSecondarySubtitleLan = nil
        subtitlesExplicitlyOff = false
        usingNativeCC = true
        item.select(option, in: group)
        updateSubtitleMenu()
        setStatus("系统 CC：\(option.displayName)")
        skipToastUntil = Date().addingTimeInterval(2.5)
    }

    @objc func selectPrimarySubtitle(_ sender: NSMenuItem) {
        guard let lan = sender.representedObject as? String else { return }
        loadSubtitleTrack(lan: lan, isSecondary: false)
    }

    @objc func selectSecondarySubtitle(_ sender: NSMenuItem) {
        guard let lan = sender.representedObject as? String else { return }
        loadSubtitleTrack(lan: lan, isSecondary: true)
    }

    @objc func clearSecondarySubtitle() {
        secondarySubtitleCueTask?.cancel()
        activeSecondarySubtitleLan = nil
        subtitleOverlay.setSecondary(cues: [])
        if activePrimarySubtitleLan == nil { subtitleOverlay.enabled = false }
        subtitleOverlay.update(time: player.currentTime().seconds)
        updateSubtitleMenu()
    }

    @objc func changeSubtitleFontScale(_ sender: NSMenuItem) {
        subtitleOverlay.fontScale = CGFloat(sender.tag) / 100.0
        updateSubtitleMenu()
    }

    @objc func changeSubtitleBgAlpha(_ sender: NSMenuItem) {
        subtitleOverlay.backgroundAlpha = CGFloat(sender.tag) / 100.0
        updateSubtitleMenu()
    }

    private func subtitlePath(_ lan: String) -> String {
        let encoded = lan.addingPercentEncoding(withAllowedCharacters: .alphanumerics.union(CharacterSet(charactersIn: "-._~"))) ?? ""
        return "subtitle?lan=\(encoded)"
    }

    fileprivate func applySubtitleTrack(_ payload: SubtitleCuePayload, isSecondary: Bool) {
        guard !payload.cues.isEmpty else {
            showBriefToast("该字幕轨道暂无内容")
            return
        }
        subtitlesExplicitlyOff = false
        usingNativeCC = false
        clearNativeCC()
        if isSecondary {
            activeSecondarySubtitleLan = payload.lan
            subtitleOverlay.setSecondary(cues: payload.cues)
        } else {
            activePrimarySubtitleLan = payload.lan
            subtitleOverlay.setPrimary(cues: payload.cues)
        }
        subtitleOverlay.enabled = true
        subtitleOverlay.update(time: player.currentTime().seconds)
        updateSubtitleMenu()
    }

    func loadSubtitleTrack(lan: String, isSecondary: Bool) {
        if let track = descriptor?.localSubtitles?.first(where: { $0.lan == lan }) {
            applySubtitleTrack(track, isSecondary: isSecondary)
            return
        }
        let version = generation
        let request = Task { [weak self] in
            guard let self, !Task.isCancelled else { return }
            do {
                let (data, _) = try await self.bridgeRequest(path: self.subtitlePath(lan))
                try Task.checkCancellation()
                guard version == self.generation else { return }
                let payload = try JSONDecoder().decode(SubtitleCuePayload.self, from: data)
                self.applySubtitleTrack(payload, isSecondary: isSecondary)
            } catch {
                guard !Task.isCancelled, version == self.generation else { return }
                self.showBriefToast("字幕加载失败：\(error.localizedDescription)")
            }
        }
        if isSecondary {
            secondarySubtitleCueTask?.cancel()
            secondarySubtitleCueTask = request
        } else {
            primarySubtitleCueTask?.cancel()
            primarySubtitleCueTask = request
        }
    }

    @objc func changeQuality(_ sender: NSMenuItem) {
        guard let d = descriptor, let bvid = d.bvid, let cid = d.cid,player.currentTime().seconds.isFinite else { return }
        navigate(path:"quality",body:["bvid":bvid,"cid":cid,"qn":sender.tag,"position":max(0,Int64(player.currentTime().seconds))])
    }

    @objc func changeLiveQuality(_ sender: NSMenuItem) {
        let targetQn = sender.tag
        guard let cur = descriptor, let rawUrl = cur.liveDanmakuUrl, let base = URL(string: rawUrl),
              base.scheme == "http", base.host == "127.0.0.1", let token = cur.liveDanmakuToken,
              let url = URL(string: "live-danmaku/playinfo?qn=\(targetQn)", relativeTo: base) else { return }
        let requestGen = generation
        showBriefToast("正在切换直播画质…")
        Task { [weak self] in
            guard let self else { return }
            do {
                var req = URLRequest(url: url)
                req.httpMethod = "GET"
                req.timeoutInterval = 15
                req.setValue("Bearer \(token)", forHTTPHeaderField: "Authorization")
                let (data, response) = try await URLSession.shared.data(for: req)
                guard self.generation == requestGen else { return }
                let code = (response as? HTTPURLResponse)?.statusCode ?? 0
                guard (200...299).contains(code) else {
                    self.showBriefToast("切换画质失败 (\(code))")
                    return
                }
                let info = try JSONDecoder().decode(LivePlayInfoResponse.self, from: data)
                guard self.generation == requestGen else { return }
                guard info.ok, let nextUrl = info.url, !nextUrl.isEmpty else {
                    self.showBriefToast(info.error ?? "切换画质失败")
                    return
                }
                let lines = (info.lines?.isEmpty == false) ? info.lines! : [nextUrl]
                self.liveAllLines = lines
                self.currentLiveLineIndex = 0
                self.liveTriedLineIndices = lines.isEmpty ? [] : [0]
                self.liveHealthySince = nil
                var updated = cur
                updated.videoUrl = lines[0]
                updated.backupUrls = Array(lines.dropFirst())
                updated.qualityQn = info.actualQn ?? targetQn
                if let qs = info.qualities, !qs.isEmpty { updated.qualityOptions = qs }
                self.load(updated, preserveLiveDanmaku: true)
                let qLabel = updated.qualityOptions?.first(where: { $0.qn == updated.qualityQn })?.label ?? sender.title
                self.showBriefToast("已切换画质：\(qLabel)")
            } catch {
                guard self.generation == requestGen else { return }
                self.showBriefToast("切换画质失败：\(error.localizedDescription)")
            }
        }
    }

    func liveForwardBufferSeconds(for urlString: String) -> TimeInterval {
        guard let host = URL(string: urlString)?.host?.lowercased(), !host.isEmpty else { return 5.0 }
        let count = liveReconnectCountByHost[host] ?? 0
        return count >= 2 ? 6.0 : 5.0
    }

    private func recordLiveReconnect(for urlString: String) {
        guard let host = URL(string: urlString)?.host?.lowercased(), !host.isEmpty else { return }
        liveReconnectCountByHost[host, default: 0] += 1
    }

    private func nextUntriedLiveLineIndex() -> Int? {
        guard liveAllLines.count > 1 else { return nil }
        for offset in 1..<liveAllLines.count {
            let idx = (currentLiveLineIndex + offset) % liveAllLines.count
            if !liveTriedLineIndices.contains(idx) { return idx }
        }
        return nil
    }

    private func switchLiveLine(to idx: Int, resetTried: Bool, toast: String?) {
        guard let cur = descriptor, idx >= 0, idx < liveAllLines.count else { return }
        currentLiveLineIndex = idx
        if resetTried {
            liveTriedLineIndices = [idx]
        } else {
            liveTriedLineIndices.insert(idx)
        }
        liveHealthySince = nil
        var updated = cur
        updated.videoUrl = liveAllLines[idx]
        var others = liveAllLines
        others.remove(at: idx)
        updated.backupUrls = others
        updated.progressiveUrl = nil
        hasFrame = false
        playingSince = nil
        load(updated, preserveLiveDanmaku: true)
        if let toast { showBriefToast(toast) }
    }

    private func autoReconnectLiveStream() {
        guard let cur = descriptor, cur.liveDanmakuUrl != nil, !isLiveRefreshing else { return }
        recordLiveReconnect(for: cur.videoUrl)
        liveTriedLineIndices.insert(currentLiveLineIndex)
        if let nextIdx = nextUntriedLiveLineIndex() {
            switchLiveLine(to: nextIdx, resetTried: false, toast: "直播缓冲超时，已自动切换至备用线路 \(nextIdx + 1)/\(liveAllLines.count)")
            return
        }
        liveTriedLineIndices = []
        hasFrame = false
        playingSince = nil
        refreshLiveStream()
    }

    @objc func refreshLiveStream() {
        guard !isLiveRefreshing,
              let cur = descriptor,
              let rawUrl = cur.liveDanmakuUrl,
              let base = URL(string: rawUrl),
              base.scheme == "http", base.host == "127.0.0.1",
              let token = cur.liveDanmakuToken,
              let url = URL(string: "live-danmaku/playinfo?qn=\(cur.qualityQn ?? 0)", relativeTo: base) else { return }
        let requestGen = generation
        isLiveRefreshing = true
        updateButtons()
        showBriefToast("正在刷新直播画面…")
        Task { [weak self] in
            guard let self else { return }
            defer {
                self.isLiveRefreshing = false
                self.updateButtons()
            }
            do {
                var req = URLRequest(url: url)
                req.httpMethod = "GET"
                req.timeoutInterval = 15
                req.setValue("Bearer \(token)", forHTTPHeaderField: "Authorization")
                let (data, response) = try await URLSession.shared.data(for: req)
                guard self.generation == requestGen else { return }
                let code = (response as? HTTPURLResponse)?.statusCode ?? 0
                guard (200...299).contains(code) else {
                    self.showBriefToast("刷新直播失败 (\(code))")
                    return
                }
                let info = try JSONDecoder().decode(LivePlayInfoResponse.self, from: data)
                guard self.generation == requestGen else { return }
                guard info.ok, let nextUrl = info.url, !nextUrl.isEmpty else {
                    self.showBriefToast(info.error ?? "刷新直播失败")
                    return
                }
                let lines = (info.lines?.isEmpty == false) ? info.lines! : [nextUrl]
                self.liveAllLines = lines
                self.currentLiveLineIndex = 0
                self.liveTriedLineIndices = lines.isEmpty ? [] : [0]
                self.liveHealthySince = nil
                var updated = cur
                updated.videoUrl = lines[0]
                updated.backupUrls = Array(lines.dropFirst())
                updated.qualityQn = info.actualQn ?? cur.qualityQn
                if let qs = info.qualities, !qs.isEmpty { updated.qualityOptions = qs }
                self.load(updated, preserveLiveDanmaku: true)
                self.showBriefToast("直播画面已刷新")
            } catch {
                guard self.generation == requestGen else { return }
                self.showBriefToast("刷新直播失败：\(error.localizedDescription)")
            }
        }
    }

    @objc func changeLiveLine(_ sender: NSMenuItem) {
        let idx = sender.tag
        guard idx >= 0, idx < liveAllLines.count else { return }
        if idx == currentLiveLineIndex { return }
        switchLiveLine(to: idx, resetTried: true, toast: idx == 0 ? "已切换至主线路" : "已切换至备用线路 \(idx)")
    }
    @objc func rotatePicture() {
        rotatedVideo.quarterTurns = (rotatedVideo.quarterTurns + 1) % 4
        rotatedVideo.isHidden = rotatedVideo.quarterTurns == 0
        rotatedVideo.videoLayer.player = rotatedVideo.isHidden ? nil : player
        rotatedVideo.needsLayout = true
        rotatedVideo.layoutSubtreeIfNeeded()
        rotateButton.toolTip = "画面旋转 \(rotatedVideo.quarterTurns * 90)°；点击继续顺时针旋转"
        showChromeAndScheduleHide()
    }
    @objc func toggleFullScreen() {
        cancelSingleClick()
        window.toggleFullScreen(nil)
    }

    @objc func toggleSystemControls(_ sender: NSMenuItem) {
        guard !isClassicUi else { return }
        cancelInteractions()
        systemControls.toggle()
        sender.state = systemControls ? .on : .off
        view.controlsStyle = systemControls ? .floating : .none
        view.showsFullScreenToggleButton = false
        showChromeAndScheduleHide()
        layoutPlayer()
    }

    func showChromeAndScheduleHide() {
        if chromeHidden { chromeHidden = false; layoutPlayer() }
        chromeTimer?.invalidate()
        chromeTimer = Timer.scheduledTimer(withTimeInterval: chromeHideDelay, repeats: false) { [weak self] _ in
            MainActor.assumeIsolated {
                guard let self else { return }
                // Do not remove a focused input field or interrupt a drag/menu interaction.
                // In fullscreen, allow idle auto-hide even when the pointer rests on the bottom bar.
                let isFullscreen = self.window.styleMask.contains(.fullScreen)
                let mouse = self.toolbarContainer.convert(self.window.mouseLocationOutsideOfEventStream, from: nil)
                if (!isFullscreen && self.window.isVisible && !self.toolbarContainer.isHidden && self.toolbarContainer.bounds.contains(mouse))
                    || (self.window.firstResponder as? NSTextView)?.isFieldEditor == true
                    || NSEvent.pressedMouseButtons != 0 || self.progressBar.isScrubbing || self.volumeSlider.isDragging {
                    self.showChromeAndScheduleHide(); return
                }
                self.chromeHidden = true; self.layoutPlayer()
            }
        }
    }
    @objc func changeChromeHideDelay(_ sender: NSMenuItem) {
        chromeHideDelay = min(8.0, max(0.5, Double(sender.tag) / 10.0))
        updateChromeHideMenu()
        showChromeAndScheduleHide()
    }
    func updateChromeHideMenu() {
        let currentTenths = Int(round(chromeHideDelay * 10.0))
        for item in chromeHideMenu?.items ?? [] {
            item.state = item.tag == currentTenths ? .on : .off
        }
    }
    @objc func changeRate(_ sender: NSMenuItem) {
        guard descriptor?.liveDanmakuUrl == nil else { return }
        playbackRate = Float(sender.tag) / 100; player.defaultRate = playbackRate; if player.rate != 0 { player.rate = playbackRate }
        defer { layoutPlayer() }
        rateButton.title = sender.tag == 100 ? "倍速" : "\(Double(sender.tag) / 100)×"
        for item in sender.menu?.items ?? [] { item.state = item === sender ? .on : .off }
    }
    @objc func changeMode(_ sender: NSMenuItem) { playbackMode = sender.tag; updateModeMenu() }
    func updateModeMenu() { for item in modeMenu?.items ?? [] { item.state = item.tag == playbackMode ? .on : .off } }
    @objc func toggleFloating(_ sender: Any?) {
        let on = window.level != .floating
        window.level = on ? .floating : .normal
        updateFloatingButtonStyle()
        showBriefToast(on ? "已开启窗口置顶（可缩为带弹幕小窗）" : "已取消窗口置顶")
    }
    func updateFloatingButtonStyle() {
        let on = window?.level == .floating
        floatingMenuItem?.state = on ? .on : .off
        let pink = NSColor(srgbRed: 251/255, green: 114/255, blue: 153/255, alpha: 1)
        floatButton.contentTintColor = on ? pink : .white
        floatButton.layer?.backgroundColor = on
            ? pink.withAlphaComponent(0.22).cgColor
            : NSColor.clear.cgColor
        if let img = NSImage(systemSymbolName: on ? "pin.fill" : "pin", accessibilityDescription: on ? "取消置顶" : "窗口置顶") {
            floatButton.image = img
        }
        floatButton.toolTip = on ? "已置顶（点击或按 T 取消置顶）" : "窗口置顶小窗（可带弹幕悬浮在最上层，快捷键 T）"
    }

    private static let defaultClassic = ["episodes", "next", "quality", "rate", "listen", "subtitle", "chapter",
                                         "danmaku_toggle", "danmaku_settings", "danmaku_input", "details", "comments",
                                         "sleep_timer", "rotate", "pin", "fullscreen"]
    private static let defaultCenter = ["danmaku_toggle", "danmaku_settings", "danmaku_input", "listen",
                                        "episodes", "details", "comments", "sleep_timer", "rotate"]
    private static let defaultRight = ["quality", "rate", "subtitle", "chapter", "volume", "pin", "fullscreen"]
    private lazy var barGroups: [String: [NSView]] = [
        "danmaku_toggle": [danmakuButton], "danmaku_settings": [danmakuSettingsButton],
        "danmaku_input": [danmakuInput, danmakuSendButton], "listen": [listenButton],
        "episodes": [selectButton], "details": [detailsButton], "comments": [commentsButton],
        "sleep_timer": [sleepTimerButton], "rotate": [rotateButton], "quality": [qualityButton],
        "rate": [rateButton], "subtitle": [subtitleButton], "chapter": [chapterButton],
        "volume": [volumeButton, volumeSlider], "pin": [floatButton], "fullscreen": [fullScreenButton]
    ]
    private var centerControls: [NSView] = []
    private var rightControls: [NSView] = []

    // Keep the current caption even while the button is icon-only.
    fileprivate func setBarTitle(_ button: NSButton, _ caption: String) {
        barTitles[button] = caption
        applyBarTitle(button)
    }

    private func applyBarTitle(_ button: NSButton) {
        guard let caption = barTitles[button] else { return }
        let inCenter = centerControls.contains(button)
        let showCenterLabels = descriptor?.playerBarShowCenterLabels ?? true
        let labeled: Bool
        if isClassicUi {
            labeled = descriptor?.classicBarShowLabels ?? true
        } else if button === liveRefreshButton {
            labeled = true
        } else {
            labeled = inCenter ? showCenterLabels : (button === subtitleButton || button === chapterButton)
        }
        let title = labeled ? caption : ""
        let position: NSControl.ImagePosition = title.isEmpty ? .imageOnly : .imageLeading
        if button.title != title { button.title = title }
        if button.imagePosition != position { button.imagePosition = position }
        let minimum: CGFloat = title.isEmpty ? 28 : 48
        if buttonWidths[button]?.constant != minimum { buttonWidths[button]?.constant = minimum }
    }

    private func configureBar(live: Bool) {
        if isClassicUi {
            var middle: [NSView] = live ? [liveRefreshButton] : []
            var seen = Set<String>()
            for id in descriptor?.classicBarItems ?? Self.defaultClassic {
                guard Self.defaultClassic.contains(id), seen.insert(id).inserted else { continue }
                if id == "next" {
                    middle.append(nextButton)
                } else if let group = barGroups[id] {
                    middle.append(contentsOf: group)
                }
            }
            if live { middle.append(liveChatButton) }
            installBar(middle: middle, trailing: [])
            return
        }
        var seen = Set<String>()
        func controls(_ ids: [String]) -> [NSView] {
            ids.flatMap { seen.insert($0).inserted ? (barGroups[$0] ?? []) : [] }
        }
        // Old and partially populated descriptors: explicit IDs win over defaults.
        let center = descriptor?.playerBarCenterItems.map(controls)
        let right = descriptor?.playerBarRightItems.map(controls)
        let middle = (center ?? controls(Self.defaultCenter)) + (live ? [liveChatButton] : [])
        let trailing = right ?? controls(Self.defaultRight)
        installBar(middle: middle, trailing: trailing)
    }

    private func installBar(middle: [NSView], trailing: [NSView]) {
        if isClassicUi != showingClassicBar || middle != centerControls || trailing != rightControls {
            for control in centerControls { toolbar.removeView(control) }
            for control in rightControls { primaryRightStack.removeView(control) }
            // Move shared buttons only after detaching them from the old stack.
            if isClassicUi != showingClassicBar {
                showingClassicBar = isClassicUi
                if isClassicUi {
                    primaryLeftStack.removeView(nextButton)
                    primaryLeftStack.removeView(liveRefreshButton)
                } else {
                    primaryLeftStack.removeView(timeLabel)
                    for control in [nextButton, liveRefreshButton, timeLabel] {
                        primaryLeftStack.addArrangedSubview(control)
                    }
                }
            }
            centerControls = middle
            rightControls = trailing
            for control in middle { toolbar.addArrangedSubview(control) }
            for control in trailing { primaryRightStack.addArrangedSubview(control) }
            toolbarScroll.contentView.scroll(to: .zero)
        }
        if !isClassicUi {
            applyBarTitle(nextButton)
            applyBarTitle(liveRefreshButton)
        }
        // A label-only change must also apply when the button order stays the same.
        for case let button as NSButton in middle + trailing { applyBarTitle(button) }
    }

    @objc func mouseEntered(_ event: NSEvent) {
        guard let content = window.contentView else { return }
        updateIconHover(at: content.convert(event.locationInWindow, from: nil))
    }

    @objc func mouseExited(_ event: NSEvent) {
        danmakuOverlay.endHover()
        iconHoverPill.isHidden = true
    }

    // Use the dock's hit test so clipped controls in the scrolling stack never match.
    func updateIconHover(at point: NSPoint) {
        guard let content = window.contentView, !toolbarContainer.isHidden,
              view.frame.contains(point),
              let button = toolbarContainer.hitTest(point) as? NSButton,
              button.image != nil, button.imagePosition == .imageOnly, button.title.isEmpty else {
            iconHoverPill.isHidden = true
            return
        }
        let text: String
        switch button {
        case playPauseButton: text = "播放/暂停"
        case nextButton: text = "下一集"
        case sleepTimerButton: text = "定时停止"
        case rotateButton: text = "画面旋转"
        case floatButton: text = "窗口置顶"
        case chapterButton: text = "章节"
        case subtitleButton: text = "字幕"
        default: text = barTitles[button] ?? ""
        }
        let limit = view.frame.insetBy(dx: 6, dy: 6)
        guard !text.isEmpty, limit.width > 16, limit.height >= 26 else {
            iconHoverPill.isHidden = true
            return
        }
        let anchor = button.convert(button.bounds, to: content)
        iconHoverLabel.stringValue = text
        let width = min(limit.width, ceil(iconHoverLabel.intrinsicContentSize.width) + 16)
        let x = min(max(limit.minX, anchor.midX - width / 2), limit.maxX - width)
        let y = min(max(limit.minY, anchor.maxY + 6), limit.maxY - 26)
        iconHoverPill.frame = NSRect(x: x, y: y, width: width, height: 26)
        iconHoverLabel.frame = iconHoverPill.bounds.insetBy(dx: 8, dy: 5)
        iconHoverPill.isHidden = false
    }

    private func layoutBar(width: CGFloat, height: CGFloat, hideDock: Bool) {
        let live = descriptor?.liveDanmakuUrl != nil
        let bridge = descriptor?.bridgeUrl != nil
        let danmaku = descriptor?.danmakuAvailable == true
        configureBar(live: live)
        let left: [NSView] = [playPauseButton, nextButton, liveRefreshButton, timeLabel]
        var visible = Set(isClassicUi ? centerControls : left + centerControls + rightControls)
        let availability: [(NSView, Bool)] = [
            (nextButton, bridge), (liveRefreshButton, live),
            (danmakuButton, danmaku), (danmakuSettingsButton, danmaku),
            (danmakuInput, danmaku && (live || bridge)), (danmakuSendButton, danmaku && (live || bridge)),
            (listenButton, bridge), (selectButton, bridge), (detailsButton, bridge), (commentsButton, bridge),
            (chapterButton, !chapters.isEmpty), (subtitleButton, bridge || descriptor?.localSubtitles?.isEmpty == false || nativeGroup?.options.isEmpty == false),
            (rateButton, !live), (qualityButton, !isAudioOnlyMode && (bridge || live) && descriptor?.qualityOptions?.isEmpty == false)
        ]
        for (control, available) in availability where !available { visible.remove(control) }

        // Measure detached children by intrinsic size, never by their previous frame.
        func measure(_ views: [NSView], _ stack: NSStackView) -> CGFloat {
            let items = views.filter { visible.contains($0) }
            guard !items.isEmpty else { return 0 }
            return items.reduce(stack.edgeInsets.left + stack.edgeInsets.right) { sum, control in
                if control === volumeSlider { return sum + 66 }
                if control === danmakuInput { return sum + 210 }
                let minimum: CGFloat = (control as? NSButton)?.title.isEmpty == false ? 48 : 28
                return sum + max(minimum, ceil(control.intrinsicContentSize.width))
            } + CGFloat(items.count - 1) * stack.spacing
        }
        func applyVisibility() {
            for control in left + barGroups.values.flatMap({ $0 }) + [liveChatButton] {
                control.isHidden = !visible.contains(control)
            }
        }
        func fitted(_ stack: NSStackView, _ controls: [NSView]) -> CGFloat {
            guard controls.contains(where: visible.contains) else { return 0 }
            stack.layoutSubtreeIfNeeded()
            return max(measure(controls, stack), ceil(stack.fittingSize.width))
        }
        if isClassicUi {
            applyVisibility()
            let contentWidth = fitted(toolbar, centerControls)
            guard contentWidth > 0 else {
                toolbarContainer.isHidden = true
                toolbarScroll.isHidden = true
                return
            }
            let dockWidth = min(max(160, width - 24), contentWidth + 20)
            toolbarContainer.frame = NSRect(x: (width - dockWidth) / 2, y: 14, width: dockWidth, height: 40)
            toolbarScroll.isHidden = false
            layoutScrollingBar(x: 10, y: 0, viewport: dockWidth - 20, height: 40, contentWidth: contentWidth)
            return
        }
        let core: [NSView] = [volumeButton, floatButton, fullScreenButton]
        let priority: [NSView] = [volumeSlider, chapterButton, subtitleButton, rateButton, qualityButton]
        let extras = rightControls.reversed().filter { !core.contains($0) && !priority.contains($0) }
        let candidates = priority.filter { rightControls.contains($0) } + extras
            + [nextButton, liveRefreshButton] + core.filter { rightControls.contains($0) && $0 !== fullScreenButton }
        func drop(_ control: NSView) {
            visible.remove(control)
            if control === danmakuInput || control === danmakuSendButton {
                visible.remove(danmakuInput)
                visible.remove(danmakuSendButton)
            }
        }
        let budget = width - 10
        for control in candidates where visible.contains(control) {
            if measure(left, primaryLeftStack) + measure(rightControls, primaryRightStack) <= budget { break }
            drop(control)
        }
        applyVisibility()
        var leftW = fitted(primaryLeftStack, left)
        var rightW = fitted(primaryRightStack, rightControls)
        for control in candidates where visible.contains(control) {
            if leftW + rightW <= budget { break }
            drop(control)
            applyVisibility()
            leftW = fitted(primaryLeftStack, left)
            rightW = fitted(primaryRightStack, rightControls)
        }
        leftW = min(leftW, max(0, budget - rightW))
        primaryLeftStack.frame = NSRect(x: 2, y: 2, width: leftW, height: height)
        primaryRightStack.isHidden = rightW == 0
        primaryRightStack.frame = NSRect(x: width - rightW - 2, y: 2, width: rightW, height: height)

        let start = primaryLeftStack.frame.maxX + 6
        let gap = primaryRightStack.frame.minX - 6 - start
        let show = gap >= 88 && width > 400 && centerControls.contains(where: visible.contains)
        if hideDock || !visible.contains(danmakuInput) || (!show && centerControls.contains(danmakuInput)) {
            if let editor = danmakuInput.currentEditor(), window.firstResponder === editor {
                window.makeFirstResponder(nil)
            }
        }
        toolbarScroll.isHidden = !show
        guard show else { return }
        let contentWidth = fitted(toolbar, centerControls)
        let viewport = min(contentWidth, gap)
        let x = start + (gap - viewport) / 2
        layoutScrollingBar(x: x, y: 2, viewport: viewport, height: height, contentWidth: contentWidth)
    }

    private func layoutScrollingBar(x: CGFloat, y: CGFloat, viewport: CGFloat, height: CGFloat, contentWidth: CGFloat) {
        let offset = min(max(0, toolbarScroll.contentView.bounds.minX), contentWidth - viewport)
        toolbarScroll.frame = NSRect(x: x, y: y, width: viewport, height: height)
        toolbar.frame = NSRect(x: 0, y: 0, width: contentWidth, height: height)
        toolbar.layoutSubtreeIfNeeded()
        toolbarScroll.contentView.scroll(to: NSPoint(x: offset, y: 0))
        toolbarScroll.reflectScrolledClipView(toolbarScroll.contentView)
    }

    func layoutPlayer(animated: Bool = false) {
        guard let content = window?.contentView else { return }
        let bounds = content.bounds
        let isLiveMode = descriptor?.liveDanmakuUrl != nil
        let drawerOpen = picker != nil
        let preferredWidth: CGFloat = drawerOpen
            ? (isLiveMode ? min(360, max(300, bounds.width * 0.28)) : min(410, max(340, bounds.width * 0.31)))
            : 0
        let width = min(preferredWidth, max(0, bounds.width - 300))
        let videoWidth = bounds.width - width
        let targetViewFrame = NSRect(x: 0, y: 0, width: videoWidth, height: bounds.height)
        let targetSidebarFrame = NSRect(x: drawerOpen ? videoWidth : bounds.width, y: 0, width: drawerOpen ? width : max(320, sidebar.frame.width), height: bounds.height)
        let targetEdgeFrame = NSRect(x: videoWidth - 30, y: max(0, (bounds.height - 64) / 2), width: 26, height: 64)

        if animated && !selfTest {
            if drawerOpen {
                if sidebar.isHidden {
                    sidebar.frame = NSRect(x: bounds.width, y: 0, width: width, height: bounds.height)
                    sidebar.isHidden = false
                }
            }
            NSAnimationContext.runAnimationGroup({ ctx in
                ctx.duration = 0.22
                ctx.timingFunction = CAMediaTimingFunction(name: .easeOut)
                self.view.animator().frame = targetViewFrame
                self.sidebar.animator().frame = targetSidebarFrame
                self.edgeToggle.animator().frame = targetEdgeFrame
            }, completionHandler: { [weak self] in
                Task { @MainActor in
                    guard let self else { return }
                    if self.picker == nil { self.sidebar.isHidden = true }
                }
            })
        } else {
            // Video always occupies full height (minY == 0) so hiding the floating chrome never shifts the picture.
            view.frame = targetViewFrame
            sidebar.frame = NSRect(x: videoWidth, y: 0, width: width, height: bounds.height)
            sidebar.isHidden = !drawerOpen
            edgeToggle.frame = targetEdgeFrame
        }

        let classic = isClassicUi
        if classic != showingClassicBar {
            cancelInteractions()
            systemControls = false
            systemControlsItem?.state = classic ? .on : .off
            videoSingleClick?.isEnabled = !classic
            view.controlsStyle = classic ? .floating : .none
            view.showsFullScreenToggleButton = false
            let layer = toolbarContainer.layer
            layer?.cornerRadius = classic ? 15 : 0
            layer?.borderWidth = classic ? 0.75 : 0
            layer?.borderColor = classic ? NSColor.white.withAlphaComponent(0.16).cgColor : nil
            layer?.backgroundColor = classic
                ? NSColor(srgbRed: 24/255, green: 26/255, blue: 32/255, alpha: 0.78).cgColor
                : NSColor.clear.cgColor
        }
        let hideDock = chromeHidden || systemControls
        primaryLeftStack.isHidden = classic
        primaryRightStack.isHidden = classic
        bottomGradientBackdrop.isHidden = classic || hideDock
        toolbar?.isHidden = hideDock
        toolbarContainer.isHidden = hideDock
        iconHoverPill.isHidden = true
        if classic || hideDock || isLiveMode { hoverPreviewPill.isHidden = true; hoverTarget = nil }
        let pink = NSColor(calibratedRed: 0.984, green: 0.447, blue: 0.600, alpha: 1)
        let liveDrawerActive = isLiveMode && drawerOpen
        liveChatButton.contentTintColor = liveDrawerActive ? pink : NSColor.white.withAlphaComponent(0.92)
        liveChatButton.layer?.backgroundColor = liveDrawerActive ? pink.withAlphaComponent(0.22).cgColor : NSColor.clear.cgColor
        progressBar.isHidden = classic || isLiveMode
        let showMiniProgress = !classic && !systemControls && chromeHidden && !isLiveMode && listenOverlay.isHidden
        miniProgressBar.isHidden = !showMiniProgress
        miniProgressBar.frame = NSRect(x: 0, y: 0, width: videoWidth, height: 3.5)

        let showThemeBtn = !systemControls && (!chromeHidden || !listenOverlay.isHidden)
        playerThemeButton.isHidden = !showThemeBtn
        playerThemeButton.frame = NSRect(x: max(12, videoWidth - 40), y: max(12, bounds.height - 40), width: 28, height: 28)

        layoutListenOverlay(in: targetViewFrame.size)
        volumeOsd.frame = NSRect(x: floor((videoWidth - 136) / 2), y: floor((bounds.height - 46) / 2), width: 136, height: 46)

        if classic {
            layoutBar(width: videoWidth, height: 40, hideDock: hideDock)
        } else {
            let insetX: CGFloat = 10
            let maxComfortableDockW: CGFloat = 1180
            let dockW = min(maxComfortableDockW, max(160, videoWidth - insetX * 2))
            let dockX = floor((videoWidth - dockW) / 2)
            let progressH: CGFloat = isLiveMode ? 0 : 14
            let primaryH: CGFloat = 40
            let dockH = progressH + primaryH + 4
            let gradientFrame = NSRect(x: 0, y: 0, width: videoWidth, height: dockH + 34)
            let dockFrame = NSRect(x: dockX, y: 4, width: dockW, height: dockH)
            bottomGradientBackdrop.frame = gradientFrame
            toolbarContainer.frame = dockFrame
            progressBar.frame = NSRect(x: 2, y: primaryH + 2, width: dockW - 4, height: progressH)
            layoutBar(width: dockW, height: primaryH, hideDock: hideDock)
        }

        if !hoverPreviewPill.isHidden, let target = hoverTarget {
            positionPreview(windowPoint: target.windowPoint, size: hoverPreviewPill.frame.size,
                            vf: targetViewFrame, dock: toolbarContainer.frame)
        }
        let viewportBounds = NSRect(origin: .zero, size: targetViewFrame.size)
        subtitleOverlay.frame = viewportBounds
        subtitleOverlay.syncViewportHeight(viewportBounds.height)
        let compactVideo = SubtitleOverlay.isCompact(videoHeight: viewportBounds.height)
        subtitleOverlay.bottomInset = classic ? (chromeHidden ? 30 : 148)
            : (systemControls ? 116 : (hideDock ? (compactVideo ? 14 : 30) : toolbarContainer.frame.height + 14))
        if isLiveMode {
            edgeToggle.isHidden = false
            edgeToggle.alphaValue = (chromeHidden && !drawerOpen) ? 0.55 : 1.0
            edgeToggle.image = NSImage(systemSymbolName: drawerOpen ? "chevron.right" : "chevron.left", accessibilityDescription: drawerOpen ? "收起实时弹幕" : "展开实时弹幕")
            edgeToggle.toolTip = drawerOpen ? "收起实时弹幕" : "向左展开实时弹幕"
        } else {
            edgeToggle.isHidden = chromeHidden || descriptor?.bridgeUrl == nil
            edgeToggle.alphaValue = 1.0
            edgeToggle.image = NSImage(systemSymbolName: drawerOpen ? "chevron.right" : "chevron.left", accessibilityDescription: drawerOpen ? "收起侧栏" : "展开侧栏")
            edgeToggle.toolTip = drawerOpen ? "收起右侧栏" : "展开简介 / 评论 / 选集"
        }
    }
    func windowDidResize(_ notification: Notification) { layoutPlayer() }
    func windowDidEnterFullScreen(_ notification: Notification) {
        fullScreenButton.image = NSImage(systemSymbolName: "arrow.down.right.and.arrow.up.left", accessibilityDescription: "退出全屏")
        showChromeAndScheduleHide(); layoutPlayer()
    }
    func windowDidExitFullScreen(_ notification: Notification) {
        fullScreenButton.image = NSImage(systemSymbolName: "arrow.up.left.and.arrow.down.right", accessibilityDescription: "全屏")
        showChromeAndScheduleHide(); layoutPlayer()
    }
    func updateButtons() {
        let isLiveMode = descriptor?.liveDanmakuUrl != nil
        let enabled = descriptor?.bridgeUrl != nil && !navigationBusy
        selectButton.isEnabled = enabled; nextButton.isEnabled = enabled; detailsButton.isEnabled = enabled; commentsButton.isEnabled = enabled
        liveRefreshButton.isEnabled = isLiveMode && !isLiveRefreshing
        edgeToggle.isEnabled = isLiveMode || picker != nil || enabled
        edgeToggle.isHidden = isLiveMode ? false : (chromeHidden || descriptor?.bridgeUrl == nil)
    }

    func bridgeRequest(path: String, body: [String: Any]? = nil) async throws -> (Data, Int) {
        guard let raw = descriptor?.bridgeUrl, let base = URL(string: raw),
              base.scheme == "http", base.host == "127.0.0.1", let token = descriptor?.bridgeToken else {
            throw PlayerError(message: "此播放窗口没有连接到主程序，请重新打开视频")
        }
        var request = URLRequest(url: URL(string: path, relativeTo: base) ?? base.appendingPathComponent(path))
        request.timeoutInterval = 90
        request.setValue(token, forHTTPHeaderField: "X-BiliDesk-Token")
        if let body {
            request.httpMethod = "POST"
            request.setValue("application/json", forHTTPHeaderField: "Content-Type")
            request.httpBody = try JSONSerialization.data(withJSONObject: body)
        }
        let data: Data; let response: URLResponse
        do { (data, response) = try await URLSession.shared.data(for: request) }
        catch is CancellationError { throw CancellationError() }
        catch { throw PlayerError(message: "连接主程序失败，请保持 BiliDesk 主窗口开启后重试") }
        let code = (response as? HTTPURLResponse)?.statusCode ?? 0
        guard (200...299).contains(code) else {
            let error = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any]
            throw PlayerError(message: error?["error"] as? String ?? "读取选集失败，请重试")
        }
        return (data, code)
    }

    func uploadCommentImage(fileUrl: URL) async throws -> UploadedCommentPicture {
        guard let raw = descriptor?.bridgeUrl, let base = URL(string: raw),
              base.scheme == "http", base.host == "127.0.0.1", let token = descriptor?.bridgeToken else {
            throw PlayerError(message: "此播放窗口没有连接到主程序，请重新打开视频")
        }
        var fileName = fileUrl.lastPathComponent
        let ext = fileUrl.pathExtension.lowercased()
        let rawData = try Data(contentsOf: fileUrl)
        let uploadData: Data
        let mime: String

        if ["heic", "heif", "tif", "tiff", "bmp"].contains(ext) {
            guard let img = NSImage(data: rawData),
                  let tiff = img.tiffRepresentation,
                  let rep = NSBitmapImageRep(data: tiff),
                  let jpeg = rep.representation(using: .jpeg, properties: [.compressionFactor: 0.88]) else {
                throw PlayerError(message: "无法转换图片格式：\(fileName)")
            }
            uploadData = jpeg
            mime = "image/jpeg"
            fileName = (fileUrl.deletingPathExtension().lastPathComponent) + ".jpg"
        } else {
            uploadData = rawData
            switch ext {
            case "png": mime = "image/png"
            case "gif": mime = "image/gif"
            case "webp": mime = "image/webp"
            default: mime = "image/jpeg"
            }
        }
        guard !uploadData.isEmpty else { throw PlayerError(message: "图片内容为空") }
        guard uploadData.count <= 20 * 1024 * 1024 else { throw PlayerError(message: "单张图片不能超过 20 MB") }

        var request = URLRequest(url: URL(string: "upload-comment-image", relativeTo: base) ?? base.appendingPathComponent("upload-comment-image"))
        request.httpMethod = "POST"
        request.timeoutInterval = 35
        request.setValue(token, forHTTPHeaderField: "X-BiliDesk-Token")
        request.setValue(mime, forHTTPHeaderField: "Content-Type")
        if let encodedName = fileName.addingPercentEncoding(withAllowedCharacters: .urlQueryAllowed) {
            request.setValue(encodedName, forHTTPHeaderField: "X-File-Name")
        }
        request.httpBody = uploadData

        let data: Data; let response: URLResponse
        do { (data, response) = try await URLSession.shared.data(for: request) }
        catch is CancellationError { throw CancellationError() }
        catch { throw PlayerError(message: "上传图片失败，请保持 BiliDesk 主窗口开启后重试") }
        let code = (response as? HTTPURLResponse)?.statusCode ?? 0
        guard (200...299).contains(code) else {
            let error = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any]
            throw PlayerError(message: error?["error"] as? String ?? "上传图片失败 (\(code))")
        }
        return try JSONDecoder().decode(UploadedCommentPicture.self, from: data)
    }

    func releaseNavigation() {
        navigationBusy = false; updateButtons()
        let pending = pendingEndGeneration; pendingEndGeneration = nil
        if pending == generation && playbackMode == 2 { navigate(path: "next", body: [:]) }
    }
    @objc func edgeToggleClicked() {
        if descriptor?.liveDanmakuUrl != nil {
            toggleLiveDanmakuDrawer()
            return
        }
        showPicker()
    }

    @objc func toggleLiveDanmakuDrawer() {
        guard descriptor?.liveDanmakuUrl != nil else { return }
        if picker != nil {
            closePickerAnimated()
            return
        }
        picker = sidebar
        buildSidebar()
        applyDrawerTabVisibility()
        layoutPlayer(animated: true)
        updateButtons()
    }

    @objc func openDetails() { toggleDrawer(tab: 0) }
    @objc func openComments() { toggleDrawer(tab: 1) }

    func toggleDrawer(tab: Int) {
        guard descriptor?.bridgeUrl != nil else { return }
        if picker != nil && activeDrawerTab == tab {
            closePicker()
            return
        }
        openDrawer(tab: tab)
    }

    func openDrawer(tab: Int) {
        picker = sidebar
        buildSidebar()
        activeDrawerTab = tab
        drawerTabs.selectedSegment = tab
        applyDrawerTabVisibility()
        layoutPlayer(animated: true)
        updateButtons()
        if tab == 0 { loadDetailTabIfNeeded(force: false) }
        else if tab == 1 { loadCommentsTabIfNeeded(force: false) }
        else if tab == 2 { reloadPicker(runTest: false) }
    }

    @objc func drawerTabChanged() {
        activeDrawerTab = drawerTabs.selectedSegment
        applyDrawerTabVisibility()
        if activeDrawerTab == 0 { loadDetailTabIfNeeded(force: false) }
        else if activeDrawerTab == 1 { loadCommentsTabIfNeeded(force: false) }
        else if activeDrawerTab == 2 && pickerGroups.isEmpty { reloadPicker(runTest: false) }
    }

    func applyDrawerTabVisibility() {
        let isLiveMode = descriptor?.liveDanmakuUrl != nil
        drawerTabs.isHidden = isLiveMode
        sidebarClose.isHidden = isLiveMode
        liveDanmakuPanel.isHidden = !isLiveMode
        detailPanel.setVisible(!isLiveMode && activeDrawerTab == 0)
        commentsPanel.setVisible(!isLiveMode && activeDrawerTab == 1)
        episodesContainer.isHidden = isLiveMode || activeDrawerTab != 2
    }

    func showBriefToast(_ message: String) {
        setStatus(message)
        skipToastUntil = Date().addingTimeInterval(2.4)
    }

    func seekToTimestamp(_ seconds: Double, label: String) {
        let duration = player.currentItem?.duration.seconds ?? .infinity
        let target = max(0, min(seconds, duration.isFinite ? duration : seconds))
        cancelPendingSeek()
        danmakuOverlay.resetHoverForSeek()
        player.seek(to: CMTime(seconds: target, preferredTimescale: 600), toleranceBefore: .zero, toleranceAfter: .zero)
        showBriefToast("已空降到 \(label)")
    }

    func loadDetailTabIfNeeded(force: Bool) {
        guard let bvid = descriptor?.bvid, !bvid.isEmpty else { return }
        if !force && detailLoadedBvid == bvid { return }
        detailLoadTask?.cancel()
        detailPanel.showLoading("正在加载视频简介…")
        let version = generation
        detailLoadTask = Task { [weak self] in
            guard let self else { return }
            do {
                let (data, _) = try await self.bridgeRequest(path: "detail")
                try Task.checkCancellation()
                guard version == self.generation else { return }
                let payload = try JSONDecoder().decode(VideoDetailPayload.self, from: data)
                self.detailLoadedBvid = bvid
                self.detailPanel.maxDurationSeconds = self.player.currentItem?.duration.seconds ?? Double(self.descriptor?.durationSeconds ?? 0)
                if let count = payload.replyCount, self.commentsLoadedBvid != bvid {
                    self.commentsPanel.onTotalChanged?(count)
                }
                self.detailPanel.render(payload)
            } catch is CancellationError { }
              catch {
                guard version == self.generation else { return }
                self.detailPanel.showLoading("加载简介失败：\(error.localizedDescription)")
              }
        }
    }

    func loadCommentsTabIfNeeded(force: Bool) {
        guard let bvid = descriptor?.bvid, !bvid.isEmpty else { return }
        if !force && commentsLoadedBvid == bvid { return }
        if commentsLoadedBvid != bvid { commentsPanel.clearDraft() }
        commentsLoadedBvid = bvid
        commentsPanel.maxDurationSeconds = player.currentItem?.duration.seconds ?? Double(descriptor?.durationSeconds ?? 0)
        commentsPanel.resetAndLoad()
    }
    @objc func sendDanmaku() {
        let text = danmakuInput.stringValue.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !text.isEmpty else { window?.makeFirstResponder(nil); return }
        sendDanmakuText(text, fromLivePanel: false)
    }

    func sendDanmakuText(_ text: String, fromLivePanel: Bool, dmType: Int = 0) {
        guard !danmakuSending else { return }
        let trimmed = text.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return }
        let isLive = descriptor?.liveDanmakuUrl != nil
        let isSticker = isLive && dmType == 1
        let maxLen = isLive ? 20 : 100
        if !isSticker && trimmed.count > maxLen {
            showBriefToast(isLive ? "直播弹幕最多 20 字" : "视频弹幕最多 100 字")
            return
        }
        danmakuSending = true
        danmakuSendButton.isEnabled = false
        let currentSec = player.currentTime().seconds
        let progressMs = currentSec.isFinite && currentSec > 0 ? Int64(currentSec * 1000) : 0
        Task { [weak self] in
            guard let self else { return }
            defer {
                self.danmakuSending = false
                self.danmakuSendButton.isEnabled = true
            }
            do {
                if let rawUrl = self.descriptor?.liveDanmakuUrl, let base = URL(string: rawUrl),
                   base.scheme == "http", base.host == "127.0.0.1", let token = self.descriptor?.liveDanmakuToken {
                    guard let url = URL(string: "live-danmaku/send", relativeTo: base) else { throw PlayerError(message: "无效的本地弹幕接口") }
                    var req = URLRequest(url: url)
                    req.httpMethod = "POST"
                    req.timeoutInterval = 15
                    req.setValue("Bearer \(token)", forHTTPHeaderField: "Authorization")
                    req.setValue("application/json", forHTTPHeaderField: "Content-Type")
                    var body: [String: Any] = ["text": trimmed, "mode": 1, "color": 0xFFFFFF]
                    if isSticker { body["dmType"] = 1 }
                    req.httpBody = try JSONSerialization.data(withJSONObject: body)
                    let (data, response) = try await URLSession.shared.data(for: req)
                    let code = (response as? HTTPURLResponse)?.statusCode ?? 0
                    if code < 200 || code >= 300 {
                        let msg = (try? JSONSerialization.jsonObject(with: data) as? [String: Any])?["error"] as? String ?? "发送失败 (\(code))"
                        throw PlayerError(message: msg)
                    }
                    if fromLivePanel && !isSticker { self.liveDanmakuPanel.clearInputAfterSend() }
                    else if !fromLivePanel {
                        self.danmakuInput.stringValue = ""
                        self.window?.makeFirstResponder(nil)
                    }
                    self.showBriefToast(isSticker ? "表情包已发送" : "直播弹幕已发送")
                } else if self.descriptor?.bridgeUrl != nil {
                    _ = try await self.bridgeRequest(path: "danmaku/send", body: ["text": trimmed, "progressMs": progressMs, "mode": 1, "color": 0xFFFFFF])
                    self.danmakuInput.stringValue = ""
                    self.window?.makeFirstResponder(nil)
                    if self.danmakuOverlay.enabled {
                        self.danmakuOverlay.addLocalVodDanmaku(text: trimmed, time: currentSec.isFinite ? currentSec : 0)
                    }
                    self.showBriefToast("弹幕已发送")
                } else {
                    throw PlayerError(message: "当前播放窗口不支持发送弹幕")
                }
            } catch {
                self.showBriefToast("发送弹幕失败：\(error.localizedDescription)")
            }
        }
    }

    func fetchLiveEmoticons() async -> LiveEmoticonsResponse {
        guard let rawUrl = descriptor?.liveDanmakuUrl, let base = URL(string: rawUrl),
              base.scheme == "http", base.host == "127.0.0.1", let token = descriptor?.liveDanmakuToken,
              let url = URL(string: "live-danmaku/emoticons", relativeTo: base) else {
            return LiveEmoticonsResponse(ok: false, error: "当前房间暂不支持直播表情", packages: [])
        }
        do {
            var req = URLRequest(url: url)
            req.httpMethod = "GET"
            req.timeoutInterval = 15
            req.setValue("Bearer \(token)", forHTTPHeaderField: "Authorization")
            let (data, response) = try await URLSession.shared.data(for: req)
            let code = (response as? HTTPURLResponse)?.statusCode ?? 0
            guard (200...299).contains(code) else {
                return LiveEmoticonsResponse(ok: false, error: "加载表情失败 (\(code))", packages: [])
            }
            return try JSONDecoder().decode(LiveEmoticonsResponse.self, from: data)
        } catch {
            return LiveEmoticonsResponse(ok: false, error: error.localizedDescription, packages: [])
        }
    }
    @objc func toggleDanmaku() {
        danmakuOverlay.enabled = !danmakuOverlay.enabled
        updateDanmakuButtonStyle()
        if descriptor?.liveDanmakuUrl != nil {
            // Keep live WebSocket/HTTP polling running so the right-side real-time chat drawer continues updating
            // even when floating screen danmaku is toggled off.
            if !danmakuLoaded { reloadDanmaku() }
        } else if danmakuOverlay.enabled && !danmakuLoaded {
            reloadDanmaku()
        }
    }
    func reloadDanmaku() {
        if let local = descriptor?.localDanmaku {
            danmakuOverlay.load(local)
            danmakuLoaded = true
            return
        }
        danmakuTask?.cancel()
        danmakuGeneration += 1
        let dmVersion = danmakuGeneration
        if let rawUrl = descriptor?.liveDanmakuUrl, let base = URL(string: rawUrl),
           base.scheme == "http", base.host == "127.0.0.1", let token = descriptor?.liveDanmakuToken {
            danmakuOverlay.configureLive()
            danmakuLoaded = true
            danmakuButton.toolTip = "正在连接直播弹幕…"
            danmakuTask = Task { [weak self] in
                guard let self else { return }
                var seq: Int64 = 0
                let config = URLSessionConfiguration.ephemeral
                config.timeoutIntervalForRequest = 20
                let session = URLSession(configuration: config)
                defer { session.invalidateAndCancel() }
                while !Task.isCancelled && dmVersion == self.danmakuGeneration {
                    do {
                        guard let url = URL(string: "live-danmaku?after=\(seq)", relativeTo: base) else { break }
                        let reqOptionsVersion = self.danmakuOptionsVersion
                        var request = URLRequest(url: url)
                        request.setValue("Bearer \(token)", forHTTPHeaderField: "Authorization")
                        let (data, response) = try await session.data(for: request)
                        try Task.checkCancellation()
                        guard dmVersion == self.danmakuGeneration else { break }
                        guard let http = response as? HTTPURLResponse, http.statusCode == 200 else {
                            try await Task.sleep(nanoseconds: 1_500_000_000)
                            continue
                        }
                        let batch = try JSONDecoder().decode(LiveDanmakuBatch.self, from: data)
                        seq = batch.nextSeq
                        let acceptServerOptions = (reqOptionsVersion == self.danmakuOptionsVersion)
                        if acceptServerOptions {
                            self.danmakuOverlay.syncLiveOptions(batch.options)
                        }
                        self.danmakuButton.toolTip = "\(batch.status)；显示范围、字号、透明度与屏蔽规则可在主程序设置中调整"
                        self.liveDanmakuPanel.updateStatus(connected: batch.connected, status: batch.status)
                        if let room = batch.room {
                            self.liveDanmakuPanel.updateRoom(room)
                        }
                        if let superChats = batch.superChats {
                            self.liveDanmakuPanel.updateSuperChats(superChats)
                        }
                        if !batch.items.isEmpty {
                            self.liveDanmakuPanel.append(batch.items)
                            if self.danmakuOverlay.enabled {
                                self.danmakuOverlay.pushLive(batch.items, options: acceptServerOptions ? batch.options : nil)
                            }
                        }
                    } catch is CancellationError {
                        break
                    } catch {
                        if Task.isCancelled || dmVersion != self.danmakuGeneration { break }
                        self.danmakuButton.toolTip = "直播弹幕重连中…"
                        self.liveDanmakuPanel.updateStatus(connected: false, status: "重连中…")
                        try? await Task.sleep(nanoseconds: 2_000_000_000)
                    }
                }
            }
            return
        }
        danmakuButton.toolTip = "正在读取弹幕…"
        danmakuTask = Task { [weak self] in
            guard let self else { return }
            do {
                let (data, _) = try await self.bridgeRequest(path: "danmaku")
                try Task.checkCancellation()
                guard dmVersion == self.danmakuGeneration else { return }
                let payload = try JSONDecoder().decode(DanmakuPayload.self, from: data)
                self.danmakuOverlay.load(payload); self.danmakuLoaded = true
                self.danmakuButton.toolTip = "已加载 \(payload.items.count) 条弹幕；显示范围、字号、透明度与屏蔽规则可在主程序设置中调整"
                // VOD has no live batch stream. Fetch settings only, never reload the timeline.
                while !Task.isCancelled && dmVersion == self.danmakuGeneration {
                    try await Task.sleep(nanoseconds: 500_000_000)
                    let version = self.danmakuOptionsVersion
                    guard self.danmakuOverlay.enabled, self.danmakuPopover?.isShown != true,
                          let (bytes, _) = try? await self.bridgeRequest(path: "danmaku-settings"),
                          !Task.isCancelled, dmVersion == self.danmakuGeneration,
                          version == self.danmakuOptionsVersion,
                          let options = try? JSONDecoder().decode(DanmakuOptions.self, from: bytes),
                          options != self.danmakuOverlay.currentOptions else { continue }
                    self.danmakuOverlay.updateOptions(options)
                }
            } catch is CancellationError { }
              catch {
                guard dmVersion == self.danmakuGeneration else { return }
                self.danmakuOverlay.enabled = false
                self.updateDanmakuButtonStyle()
                self.danmakuButton.toolTip = "读取失败：\(error.localizedDescription)。点击重新加载；视频继续播放。"
            }
        }
    }
    @objc func nextClicked() { navigate(path: "next", body: [:]) }
    func navigate(path: String, body: [String: Any]) {
        iconHoverPill.isHidden = true
        guard !navigationBusy else { return }
        flushProgress(wait: true)
        navigationBusy = true; updateButtons()
        navigationTask = Task { [self] in
            defer { releaseNavigation() }
            do {
                let (data, code) = try await bridgeRequest(path: path, body: body)
                try Task.checkCancellation()
                if code == 204 {
                    setStatus("已播完，没有下一集。可点击选集重新选择。"); skipToastUntil = Date().addingTimeInterval(3)
                    if queueSelfTest { fail("Queue ended before second item decoded") }
                    return
                }
                let next = try JSONDecoder().decode(Descriptor.self, from: data)
                let keepSidebar = picker != nil
                pickerLoadTask?.cancel()
                load(next)
                if keepSidebar { DispatchQueue.main.async { [weak self] in if let self, self.picker != nil { self.reloadPicker(runTest: false) } } }
            } catch is CancellationError { }
              catch {
                // Navigation errors do not destroy the current playable item; manual retry remains possible.
                setStatus("切换失败：\(error.localizedDescription)"); skipToastUntil = Date().addingTimeInterval(3)
                if queueSelfTest { fail(error.localizedDescription) }
              }
        }
    }

    func buildSidebar() {
        guard !sidebarBuilt else { return }; sidebarBuilt = true

        drawerTabs.segmentStyle = .rounded
        drawerTabs.controlSize = .large
        drawerTabs.segmentDistribution = .fill
        drawerTabs.font = .systemFont(ofSize: 14, weight: .semibold)
        drawerTabs.heightAnchor.constraint(equalToConstant: 40).isActive = true
        commentsPanel.onTotalChanged = { [weak self] count in
            self?.drawerTabs.setLabel("评论 \(formatCompactCount(count))", forSegment: 1)
        }
        detailPanel.onShowEpisodes = { [weak self] in self?.openDrawer(tab: 2) }
        drawerTabs.selectedSegment = activeDrawerTab
        drawerTabs.target = self
        drawerTabs.action = #selector(drawerTabChanged)
        drawerTabs.translatesAutoresizingMaskIntoConstraints = false

        sidebarClose.target = self; sidebarClose.action = #selector(closePicker); sidebarClose.isBordered = false
        sidebarClose.image = NSImage(systemSymbolName: "xmark.circle.fill", accessibilityDescription: "收起侧栏")
        sidebarClose.imagePosition = .imageOnly
        sidebarClose.contentTintColor = .secondaryLabelColor
        sidebarClose.toolTip = "收起侧栏"
        sidebarClose.translatesAutoresizingMaskIntoConstraints = false

        // Configure DetailPanel & CommentsPanel callbacks
        detailPanel.loadImage = { [weak self] raw in await self?.loadCover(raw) }
        detailPanel.onSeek = { [weak self] secs, label in self?.seekToTimestamp(secs, label: label) }
        detailPanel.onToast = { [weak self] msg in self?.showBriefToast(msg) }
        detailPanel.onPlayBvid = { [weak self] bvid in self?.navigate(path: "play-bvid", body: ["bvid": bvid]) }
        detailPanel.onOpenSpace = { [weak self] mid in
            guard let self, mid > 0 else { return }
            self.showBriefToast("正在主窗口打开 UP 主主页…")
            Task { [weak self] in
                guard let self else { return }
                do { _ = try await self.bridgeRequest(path: "open-space", body: ["mid": mid]) }
                catch { self.showBriefToast("打开主页失败：\(error.localizedDescription)") }
            }
        }
        detailPanel.onInteract = { [weak self] action, extra in
            guard let self else { return }
            var body = extra; body["action"] = action
            _ = try await self.bridgeRequest(path: "interact", body: body)
        }
        detailPanel.onFetchFavFolders = { [weak self] in
            guard let self else { return [] }
            let (data, _) = try await self.bridgeRequest(path: "fav-folders")
            return try JSONDecoder().decode([FavFolderItem].self, from: data)
        }

        commentsPanel.loadImage = { [weak self] raw in await self?.loadCover(raw) }
        commentsPanel.loadFullImage = { [weak self] raw in await self?.loadFullImage(raw) }
        commentsPanel.onSeek = { [weak self] secs, label in self?.seekToTimestamp(secs, label: label) }
        commentsPanel.onToast = { [weak self] msg in self?.showBriefToast(msg) }
        commentsPanel.onOpenSpace = { [weak self] mid in
            guard let self else { return }
            Task {
                do { _ = try await self.bridgeRequest(path: "open-space", body: ["mid": mid]) }
                catch { self.showBriefToast("打开用户空间失败：\(error.localizedDescription)") }
            }
        }
        commentsPanel.onInteract = { [weak self] action, extra in
            guard let self else { return }
            var body = extra; body["action"] = action
            _ = try await self.bridgeRequest(path: "interact", body: body)
        }
        commentsPanel.onUploadImage = { [weak self] url in
            guard let self else { throw PlayerError(message: "播放器已关闭") }
            return try await self.uploadCommentImage(fileUrl: url)
        }
        commentsPanel.onFetchComments = { [weak self] mode, page in
            guard let self else { throw PlayerError(message: "播放器已关闭") }
            let (data, _) = try await self.bridgeRequest(path: "comments?mode=\(mode)&page=\(page)")
            return try JSONDecoder().decode(CommentsPagePayload.self, from: data)
        }
        commentsPanel.onFetchReplies = { [weak self] root, page in
            guard let self else { throw PlayerError(message: "播放器已关闭") }
            let (data, _) = try await self.bridgeRequest(path: "replies?root=\(root)&page=\(page)")
            return try JSONDecoder().decode(RepliesPagePayload.self, from: data)
        }
        commentsPanel.onLoadEmotes = { [weak self] in
            guard let self else { return ReplyEmotesResponse(ok: false, error: "播放器已关闭", packages: []) }
            do {
                let (data, _) = try await self.bridgeRequest(path: "emotes")
                return try JSONDecoder().decode(ReplyEmotesResponse.self, from: data)
            } catch {
                return ReplyEmotesResponse(ok: false, error: error.localizedDescription, packages: [])
            }
        }

        // Episodes tab container
        episodesContainer.translatesAutoresizingMaskIntoConstraints = false
        sidebarHeader.font = .systemFont(ofSize: 13.5, weight: .semibold); sidebarHeader.textColor = .white
        sidebarHeader.lineBreakMode = .byTruncatingTail
        collectionButton.target = self
        collectionButton.action = #selector(toggleCollection)
        collectionButton.isHidden = true
        groupSelector.target = self; groupSelector.action = #selector(pickerGroupChanged)
        pickerSearch.placeholderString = "搜索标题 / UP 主"; pickerSearch.delegate = self
        let scroll = NSScrollView(); scroll.hasVerticalScroller = true; scroll.borderType = .noBorder
        scroll.drawsBackground = false
        let column = NSTableColumn(identifier: NSUserInterfaceItemIdentifier("title")); column.resizingMask = .autoresizingMask
        pickerTable.addTableColumn(column); pickerTable.headerView = nil
        pickerTable.rowHeight = 94; pickerTable.intercellSpacing = NSSize(width: 0, height: 4)
        pickerTable.usesAlternatingRowBackgroundColors = false
        pickerTable.backgroundColor = .clear
        pickerTable.columnAutoresizingStyle = .lastColumnOnlyAutoresizingStyle
        pickerTable.dataSource = self; pickerTable.delegate = self
        pickerTable.target = self; pickerTable.action = #selector(pickerTableSelected)
        pickerTable.allowsMultipleSelection = false; scroll.documentView = pickerTable
        pickerProgress.font = .systemFont(ofSize: 10); pickerProgress.lineBreakMode = .byTruncatingTail
        pickerRetry.font = .systemFont(ofSize: 11); pickerRetry.target = self; pickerRetry.action = #selector(retryPickerLoading)
        for child in [sidebarHeader, collectionButton, groupSelector, pickerSearch, scroll, pickerProgress, pickerRetry] {
            child.translatesAutoresizingMaskIntoConstraints = false; episodesContainer.addSubview(child)
        }
        NSLayoutConstraint.activate([
            sidebarHeader.leadingAnchor.constraint(equalTo: episodesContainer.leadingAnchor, constant: 12), sidebarHeader.topAnchor.constraint(equalTo: episodesContainer.topAnchor, constant: 6), sidebarHeader.trailingAnchor.constraint(equalTo: collectionButton.leadingAnchor, constant: -4),
            collectionButton.trailingAnchor.constraint(equalTo: episodesContainer.trailingAnchor, constant: -12),
            collectionButton.centerYAnchor.constraint(equalTo: sidebarHeader.centerYAnchor),
            collectionButton.widthAnchor.constraint(equalToConstant: 94), sidebarHeader.heightAnchor.constraint(equalToConstant: 20),
            groupSelector.topAnchor.constraint(equalTo: sidebarHeader.bottomAnchor, constant: 8), groupSelector.leadingAnchor.constraint(equalTo: episodesContainer.leadingAnchor, constant: 12), groupSelector.trailingAnchor.constraint(equalTo: episodesContainer.trailingAnchor, constant: -12),
            pickerSearch.topAnchor.constraint(equalTo: groupSelector.bottomAnchor, constant: 8), pickerSearch.leadingAnchor.constraint(equalTo: groupSelector.leadingAnchor), pickerSearch.trailingAnchor.constraint(equalTo: groupSelector.trailingAnchor),
            scroll.topAnchor.constraint(equalTo: pickerSearch.bottomAnchor, constant: 10), scroll.leadingAnchor.constraint(equalTo: episodesContainer.leadingAnchor, constant: 6), scroll.trailingAnchor.constraint(equalTo: episodesContainer.trailingAnchor, constant: -6), scroll.bottomAnchor.constraint(equalTo: pickerProgress.topAnchor, constant: -8),
            pickerProgress.leadingAnchor.constraint(equalTo: episodesContainer.leadingAnchor, constant: 12), pickerProgress.bottomAnchor.constraint(equalTo: episodesContainer.bottomAnchor, constant: -10), pickerProgress.trailingAnchor.constraint(lessThanOrEqualTo: pickerRetry.leadingAnchor, constant: -6),
            pickerRetry.trailingAnchor.constraint(equalTo: episodesContainer.trailingAnchor, constant: -10), pickerRetry.centerYAnchor.constraint(equalTo: pickerProgress.centerYAnchor)
        ])

        liveDanmakuPanel.imageLoader = { [weak self] raw in await self?.loadCover(raw) }
        liveDanmakuPanel.onClose = { [weak self] in self?.closePickerAnimated() }
        liveDanmakuPanel.onSend = { [weak self] text in self?.sendDanmakuText(text, fromLivePanel: true) }
        liveDanmakuPanel.onSendSticker = { [weak self] unique in self?.sendDanmakuText(unique, fromLivePanel: true, dmType: 1) }
        liveDanmakuPanel.onLoadEmoticons = { [weak self] in
            guard let self else { return LiveEmoticonsResponse(ok: false, error: nil, packages: []) }
            return await self.fetchLiveEmoticons()
        }
        liveDanmakuPanel.onToast = { [weak self] msg in self?.showBriefToast(msg) }

        sidebar.addSubview(drawerTabs)
        sidebar.addSubview(sidebarClose)
        sidebar.addSubview(detailPanel)
        sidebar.addSubview(commentsPanel)
        sidebar.addSubview(episodesContainer)
        sidebar.addSubview(liveDanmakuPanel)

        NSLayoutConstraint.activate([
            drawerTabs.leadingAnchor.constraint(equalTo: sidebar.leadingAnchor, constant: 12),
            drawerTabs.topAnchor.constraint(equalTo: sidebar.topAnchor, constant: 12),
            drawerTabs.trailingAnchor.constraint(equalTo: sidebarClose.leadingAnchor, constant: -8),
            sidebarClose.trailingAnchor.constraint(equalTo: sidebar.trailingAnchor, constant: -12),
            sidebarClose.centerYAnchor.constraint(equalTo: drawerTabs.centerYAnchor),
            sidebarClose.widthAnchor.constraint(equalToConstant: 22),
            sidebarClose.heightAnchor.constraint(equalToConstant: 22),
            liveDanmakuPanel.topAnchor.constraint(equalTo: sidebar.topAnchor),
            liveDanmakuPanel.leadingAnchor.constraint(equalTo: sidebar.leadingAnchor),
            liveDanmakuPanel.trailingAnchor.constraint(equalTo: sidebar.trailingAnchor),
            liveDanmakuPanel.bottomAnchor.constraint(equalTo: sidebar.bottomAnchor)
        ])
        for panel in [detailPanel, commentsPanel, episodesContainer] {
            NSLayoutConstraint.activate([
                panel.topAnchor.constraint(equalTo: drawerTabs.bottomAnchor, constant: 8),
                panel.leadingAnchor.constraint(equalTo: sidebar.leadingAnchor),
                panel.trailingAnchor.constraint(equalTo: sidebar.trailingAnchor),
                panel.bottomAnchor.constraint(equalTo: sidebar.bottomAnchor)
            ])
        }
        applyDrawerTabVisibility()
    }

    @objc func showPicker() {
        if picker != nil && activeDrawerTab == 2 { closePicker(); return }
        reloadPicker()
    }
    func reloadPicker(runTest: Bool = true) {
        if selectionSelfTest { FileHandle.standardError.write(Data("request picker busy=\(navigationBusy)\n".utf8)) }
        guard !navigationBusy else { return }
        navigationBusy = true; updateButtons()
        picker = sidebar; buildSidebar(); activeDrawerTab = 2; drawerTabs.selectedSegment = 2; applyDrawerTabVisibility(); layoutPlayer()
        pickerProgress.stringValue = "正在加载选集…"; pickerRetry.isHidden = true
        navigationTask = Task { [self] in
            defer { releaseNavigation() }
            do {
                let (data, _) = try await bridgeRequest(path: "state")
                try Task.checkCancellation()
                let state = try JSONDecoder().decode(NavigationState.self, from: data)
                let selectedKind = pickerGroups.indices.contains(groupSelector.indexOfSelectedItem) ? pickerGroups[groupSelector.indexOfSelectedItem].kind : nil
                pickerGroups = state.groups; pickerLoadError = nil
                if state.groups.contains(where: { $0.kind == "season" }) { refreshCollection() }
                groupSelector.removeAllItems(); groupSelector.addItems(withTitles: state.groups.map { "\($0.title)（\($0.items.count)\($0.hasMore ? "+" : "")）" })
                let preferred = selectedKind ?? (state.groups.contains(where: { $0.kind == "queue" }) ? "queue" : state.groups.first(where: { $0.kind == "parts" && $0.items.count > 1 })?.kind ?? state.groups.last?.kind ?? "parts")
                if let i = state.groups.firstIndex(where: { $0.kind == preferred }) { groupSelector.selectItem(at: i) }
                pickerGroupChanged()
                if !selfTest, let currentRow = pickerItems.firstIndex(where: { $0.current }) { pickerTable.scrollRowToVisible(currentRow) }
                if selectionSelfTest { FileHandle.standardError.write(Data("sidebar refreshed step: \(selectionTestSteps)\n".utf8)) }
                if selectionSelfTest && runTest && selectionTestSteps == loadedItems {
                    let kind = selectionTestSteps == 1 ? "parts" : "season"
                    guard let groupIndex = pickerGroups.firstIndex(where: { $0.kind == kind }), pickerGroups[groupIndex].items.count > 1 else {
                        fail("Selection fixture lacks expected group"); return
                    }
                    groupSelector.selectItem(at: groupIndex); pickerGroupChanged()
                    guard pickerItems.count > 1 else { fail("Selection row missing"); return }
                    DispatchQueue.main.asyncAfter(deadline: .now() + 0.5) { [weak self] in
                        guard let self else { return }
                        if let directory = ProcessInfo.processInfo.environment["BILIDESK_TEST_SNAPSHOT"], let content = self.window.contentView {
                            content.layoutSubtreeIfNeeded(); content.displayIfNeeded()
                            if let rep = content.bitmapImageRepForCachingDisplay(in: content.bounds) {
                                content.cacheDisplay(in: content.bounds, to: rep)
                                try? rep.representation(using: .png, properties: [:])?.write(to: URL(fileURLWithPath: directory).appendingPathComponent("picker-\(self.selectionTestSteps).png"))
                            }
                        }
                        self.pickerTable.selectRowIndexes(IndexSet(integer: 1), byExtendingSelection: false)
                        self.pickerTable.sendAction(self.pickerTable.action, to: self.pickerTable.target)
                    }
                }
                startPickerLoading()
            } catch is CancellationError { }
              catch {
                status.stringValue = error.localizedDescription; status.isHidden = false
                pickerLoadError = error.localizedDescription; pickerProgress.stringValue = "加载失败，请重试"; pickerProgress.toolTip = error.localizedDescription; pickerRetry.isHidden = false
                if selectionSelfTest || fullListSelfTest { fail(error.localizedDescription) }
              }
        }
    }
    @objc func pickerGroupChanged() { refreshPickerRows(preservePosition: false) }
    func refreshPickerRows(preservePosition: Bool) {
        let index = groupSelector.indexOfSelectedItem
        guard pickerGroups.indices.contains(index) else { return }
        let group = pickerGroups[index]
        let offset = pickerTable.enclosingScrollView?.contentView.bounds.origin ?? .zero
        let selectedIndex = pickerItems.indices.contains(pickerTable.selectedRow) ? pickerItems[pickerTable.selectedRow].index : nil
        let query = pickerSearch.stringValue.trimmingCharacters(in: .whitespacesAndNewlines)
        pickerItems = group.items.filter { query.isEmpty || $0.title.localizedCaseInsensitiveContains(query) || ($0.author ?? "").localizedCaseInsensitiveContains(query) }
        let currentPosition = group.items.first(where: { $0.current }).map { String($0.index + 1) } ?? "–"
        let shortTitle = group.title.replacingOccurrences(of: "收藏夹队列 · ", with: "").replacingOccurrences(of: "UP 主合集 · ", with: "")
        sidebarHeader.stringValue = "\(shortTitle)  \(currentPosition)/\(group.items.count)\(group.hasMore ? "+" : "")"
        pickerTable.reloadData()
        if preservePosition, let selectedIndex, let row = pickerItems.firstIndex(where: { $0.index == selectedIndex }) {
            pickerTable.selectRowIndexes(IndexSet(integer: row), byExtendingSelection: false)
        } else { pickerTable.deselectAll(nil) }
        if preservePosition { pickerTable.enclosingScrollView?.contentView.scroll(to: offset) }
        else { pickerTable.scroll(.zero) }
        let queue = pickerGroups.first(where: { $0.kind == "queue" })
        let loading = queue?.hasMore == true
        let count = group.items.count
        if let error = pickerLoadError {
            pickerProgress.stringValue = "已显示 \(count) 项 · \(error)"; pickerProgress.toolTip = error
        } else if loading {
            pickerProgress.stringValue = "已显示 \(count) 项 · 正在加载全部收藏（\(queue!.items.count) 项）…"; pickerProgress.toolTip = nil
        } else {
            pickerProgress.stringValue = query.isEmpty ? "全部 \(count) 项" : "找到 \(pickerItems.count) / \(count) 项"; pickerProgress.toolTip = nil
        }
        pickerRetry.isHidden = pickerLoadError == nil
    }
    func controlTextDidChange(_ notification: Notification) {
        if notification.object as AnyObject? === pickerSearch { refreshPickerRows(preservePosition: false) }
    }
    func numberOfRows(in tableView: NSTableView) -> Int { pickerItems.count }
    func tableView(_ tableView: NSTableView, viewFor tableColumn: NSTableColumn?, row: Int) -> NSView? {
        guard pickerItems.indices.contains(row) else { return nil }
        let identifier = NSUserInterfaceItemIdentifier("coverEpisodeCell")
        let cell = tableView.makeView(withIdentifier: identifier, owner: self) as? CoverRowCell ?? CoverRowCell(frame: .zero)
        cell.identifier = identifier
        let item = pickerItems[row]
        cell.titleLabel.stringValue = (item.current ? "▶ " : "") + item.title
        cell.titleLabel.textColor = item.current ? NSColor.systemPink : NSColor.white
        cell.layer?.backgroundColor = item.current ? NSColor.systemPink.withAlphaComponent(0.09).cgColor : NSColor.clear.cgColor
        cell.authorLabel.stringValue = (item.author ?? "").isEmpty ? "" : "UP · " + (item.author ?? "")
        cell.durationLabel.stringValue = " " + (item.duration ?? "") + " "; cell.durationLabel.isHidden = (item.duration ?? "").isEmpty
        cell.toolTip = item.title
        cell.thumbnailTask?.cancel()
        let raw = item.cover ?? ""; cell.coverKey = raw
        cell.coverView.image = NSImage(systemSymbolName: "play.rectangle", accessibilityDescription: "暂无封面")
        if !raw.isEmpty {
            if let image = coverCache.object(forKey: raw as NSString) { cell.coverView.image = image }
            else {
                cell.thumbnailTask = Task { [weak self, weak cell] in
                    guard let self else { return }
                    let image = await self.loadCover(raw)
                    guard !Task.isCancelled, let cell, cell.coverKey == raw, let image else { return }
                    cell.coverView.image = image
                }
            }
        }
        return cell
    }
    private let fullImageCache: NSCache<NSString, NSImage> = {
        let c = NSCache<NSString, NSImage>()
        c.countLimit = 24
        c.totalCostLimit = 80 * 1024 * 1024
        return c
    }()

    func loadFullImage(_ raw: String) async -> NSImage? {
        if let cached = fullImageCache.object(forKey: raw as NSString) { return cached }
        do {
            let normalized = raw.hasPrefix("//") ? "https:" + raw : raw
            guard let url = URL(string: normalized), url.scheme == "https" || url.scheme == "http" else { return nil }
            var request = URLRequest(url: url); request.timeoutInterval = 20
            request.setValue("https://www.bilibili.com/", forHTTPHeaderField: "Referer")
            if let ua = self.descriptor?.userAgent { request.setValue(ua, forHTTPHeaderField: "User-Agent") }
            let (file, response) = try await URLSession.shared.download(for: request)
            defer { try? FileManager.default.removeItem(at: file) }
            guard let http = response as? HTTPURLResponse, (200...299).contains(http.statusCode),
                  (try file.resourceValues(forKeys: [.fileSizeKey]).fileSize ?? 0) <= 25 * 1024 * 1024 else { return nil }
            let data = try Data(contentsOf: file)
            try Task.checkCancellation()
            guard let source = CGImageSourceCreateWithData(data as CFData, nil),
                  let cg = CGImageSourceCreateImageAtIndex(source, 0, nil) else {
                if let fallback = NSImage(data: data) {
                    fullImageCache.setObject(fallback, forKey: raw as NSString, cost: data.count)
                    return fallback
                }
                return nil
            }
            let image = NSImage(cgImage: cg, size: NSSize(width: cg.width, height: cg.height))
            fullImageCache.setObject(image, forKey: raw as NSString, cost: cg.width * cg.height * 4)
            return image
        } catch {
            return nil
        }
    }

    func loadCover(_ raw: String, highResolution: Bool = false) async -> NSImage? {
        let key = highResolution ? "hd:" + raw : raw
        if let cached = coverCache.object(forKey: key as NSString) { return cached }
        if let pending = coverTasks[key] { await pending.value; return coverCache.object(forKey: key as NSString) }
        let pending = Task<Void, Never> { [weak self] in
            guard let self else { return }
            do {
                let normalized: String
                if raw.hasPrefix("//") { normalized = "https:" + raw }
                else if raw.lowercased().hasPrefix("http://") { normalized = "https://" + raw.dropFirst(7) }
                else { normalized = raw }
                guard let url = URL(string: normalized) else { return }
                let data: Data
                if url.isFileURL && self.selfTest {
                    guard (try url.resourceValues(forKeys: [.fileSizeKey]).fileSize ?? 0) <= 4_194_304 else { return }
                    data = try Data(contentsOf: url)
                } else {
                    guard url.scheme == "https" || url.scheme == "http" else { return }
                    var request = URLRequest(url: url); request.timeoutInterval = 15
                    request.setValue("https://www.bilibili.com/", forHTTPHeaderField: "Referer")
                    if let ua = self.descriptor?.userAgent { request.setValue(ua, forHTTPHeaderField: "User-Agent") }
                    let (file, response) = try await URLSession.shared.download(for: request)
                    defer { try? FileManager.default.removeItem(at: file) }
                    guard let http = response as? HTTPURLResponse, (200...299).contains(http.statusCode),
                          (try file.resourceValues(forKeys: [.fileSizeKey]).fileSize ?? 0) <= 4_194_304 else { return }
                    data = try Data(contentsOf: file)
                }
                try Task.checkCancellation()
                guard let source = CGImageSourceCreateWithData(data as CFData, nil) else { return }
                let frameCount = CGImageSourceGetCount(source)
                if frameCount > 1, data.count <= 1_500_000, let anim = NSImage(data: data), anim.isValid, anim.size.width > 0 {
                    self.coverCache.setObject(anim, forKey: key as NSString, cost: data.count)
                    self.coverDecodeCount += 1
                    return
                }
                guard let cg = CGImageSourceCreateThumbnailAtIndex(source, 0, [kCGImageSourceCreateThumbnailFromImageAlways: true, kCGImageSourceThumbnailMaxPixelSize: highResolution ? 1600 : 320, kCGImageSourceCreateThumbnailWithTransform: true] as CFDictionary) else { return }
                let image = NSImage(cgImage: cg, size: NSSize(width: cg.width, height: cg.height))
                self.coverCache.setObject(image, forKey: key as NSString, cost: cg.width * cg.height * 4)
                self.coverDecodeCount += 1
            } catch { }
        }
        coverTasks[key] = pending
        await pending.value
        coverTasks.removeValue(forKey: key)
        return coverCache.object(forKey: key as NSString)
    }

    @objc func pickerTableSelected() {
        let groupIndex = groupSelector.indexOfSelectedItem; let row = pickerTable.selectedRow
        guard pickerGroups.indices.contains(groupIndex), pickerItems.indices.contains(row) else { return }
        navigate(path: "select", body: ["kind": pickerGroups[groupIndex].kind, "index": pickerItems[row].index])
    }
    func startPickerLoading() {
        pickerLoadTask?.cancel()
        guard let sheet = picker, pickerGroups.contains(where: { $0.kind == "queue" && $0.hasMore }) else {
            checkFullListTest(); return
        }
        let version = generation
        pickerLoadTask = Task { [weak self, weak sheet] in
            guard let self, let sheet else { return }
            do {
                while !Task.isCancelled && self.picker === sheet && self.generation == version && self.pickerGroups.contains(where: { $0.kind == "queue" && $0.hasMore }) {
                    try await Task.sleep(nanoseconds: 600_000_000)
                    let (data, _) = try await self.bridgeRequest(path: "state/expand")
                    try Task.checkCancellation()
                    guard self.picker === sheet, self.generation == version else { return }
                    let state = try JSONDecoder().decode(NavigationState.self, from: data)
                    let selectedKind = self.pickerGroups.indices.contains(self.groupSelector.indexOfSelectedItem) ? self.pickerGroups[self.groupSelector.indexOfSelectedItem].kind : "parts"
                    self.pickerGroups = state.groups; self.pickerLoadError = nil
                    self.groupSelector.removeAllItems()
                    self.groupSelector.addItems(withTitles: state.groups.map { "\($0.title)（\($0.items.count)\($0.hasMore ? "+" : "")）" })
                    if let i = state.groups.firstIndex(where: { $0.kind == selectedKind }) { self.groupSelector.selectItem(at: i) }
                    self.refreshPickerRows(preservePosition: true)
                }
                if !Task.isCancelled { self.checkFullListTest() }
            } catch is CancellationError { }
              catch {
                guard self.picker === sheet, self.generation == version else { return }
                self.pickerLoadError = "加载中断，可重试：\(error.localizedDescription)"
                self.refreshPickerRows(preservePosition: true)
                if self.fullListSelfTest { self.fail(error.localizedDescription) }
              }
        }
    }
    @objc func retryPickerLoading() {
        pickerLoadError = nil
        if pickerGroups.contains(where: { $0.kind == "queue" && $0.hasMore }) { refreshPickerRows(preservePosition: true); startPickerLoading() }
        else { reloadPicker() }
    }
    func checkFullListTest() {
        guard fullListSelfTest, !fullListSelectionSent, let groupIndex = pickerGroups.firstIndex(where: { $0.kind == "queue" }), !pickerGroups[groupIndex].hasMore else { return }
        let count = pickerGroups[groupIndex].items.count
        if !sidebarToggleTestPassed {
            let original = player.currentItem
            edgeToggle.performClick(nil)
            guard picker == nil, abs(view.frame.width - window.contentView!.bounds.width) < 1 else { fail("Sidebar did not collapse"); return }
            edgeToggle.performClick(nil)
            guard picker != nil, sidebar.frame.width >= 320, player.currentItem === original else { fail("Sidebar toggle changed playback or layout"); return }
            sidebarToggleTestPassed = true
            return
        }
        guard count == 105 else { fail("Expected all 105 queue entries, got \(count)"); return }
        for kind in ["parts", "season"] {
            guard let i = pickerGroups.firstIndex(where: { $0.kind == kind }), pickerGroups[i].items.count == 1205 else { fail("Expected all 1205 \(kind) entries"); return }
            groupSelector.selectItem(at: i); pickerSearch.stringValue = ""; pickerGroupChanged()
            guard pickerTable.numberOfRows == 1205 else { fail("Table row count truncated"); return }
            pickerSearch.stringValue = kind == "parts" ? "分P1205" : "合集1205"; refreshPickerRows(preservePosition: false)
            guard pickerItems.count == 1 && pickerItems[0].index == 1204 else { fail("Last \(kind) entry missing"); return }
        }
        groupSelector.selectItem(at: groupIndex); pickerSearch.stringValue = ""; pickerGroupChanged()
        pickerSearch.stringValue = "收藏105"; refreshPickerRows(preservePosition: false)
        guard pickerItems.count == 1 && pickerItems[0].index == 104 else { fail("Search lost global queue index"); return }
        verifiedListCounts = ["queue": 105, "parts": 1205, "season": 1205]; fullListSelectionSent = true
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.2) { [weak self] in
            guard let self else { return }
            self.pickerTable.selectRowIndexes(IndexSet(integer: 0), byExtendingSelection: false)
            self.pickerTable.sendAction(self.pickerTable.action, to: self.pickerTable.target)
        }
    }
    @objc func closePicker() {
        pickerLoadTask?.cancel(); pickerLoadTask = nil
        picker = nil; sidebar.isHidden = true; layoutPlayer(); updateButtons()
    }
    func closePickerAnimated() {
        pickerLoadTask?.cancel(); pickerLoadTask = nil
        picker = nil; layoutPlayer(animated: true); updateButtons()
    }

    private var pendingSeek: Task<Void, Never>?
    private var seekOffset: Double = 0

    private func cancelPendingSeek() {
        pendingSeek?.cancel()
        pendingSeek = nil
        seekOffset = 0
    }

    func seek(by seconds: Double) {
        guard descriptor?.liveDanmakuUrl == nil, let item = player.currentItem else { return }
        // Keep the window bounded even while macOS sends key repeats.
        seekOffset += seconds
        guard pendingSeek == nil else { return }
        pendingSeek = Task { @MainActor [weak self, weak item] in
            do { try await Task.sleep(nanoseconds: 200_000_000) } catch { return }
            guard let self, !Task.isCancelled else { return }
            let offset = self.seekOffset
            self.pendingSeek = nil
            self.seekOffset = 0
            guard offset != 0, let item, item === self.player.currentItem else { return }
            let now = self.player.currentTime().seconds
            guard now.isFinite else { return }
            let duration = item.duration.seconds
            let target = max(0, min(now + offset, duration.isFinite ? duration : .infinity))
            self.danmakuOverlay.resetHoverForSeek()
            _ = await self.player.seek(to: CMTime(seconds: target, preferredTimescale: 600), toleranceBefore: .zero, toleranceAfter: .zero)
        }
    }

    func url(_ value: String, relativeTo base: URL) throws -> URL {
        if let result = URL(string: value), let scheme = result.scheme {
            guard ["http", "https", "file"].contains(scheme.lowercased()) else { throw PlayerError(message: "Unsupported URL scheme") }
            return result
        }
        return URL(fileURLWithPath: value, relativeTo: base).standardizedFileURL
    }

    func headers(_ descriptor: Descriptor) -> [String: String] {
        var result: [String: String] = [:]
        if let value = descriptor.referer { result["Referer"] = value }
        if let value = descriptor.userAgent { result["User-Agent"] = value }
        return result
    }

    // Stage DASH streams before composition: remote MP4 composition support varies by OS/CDN.
    // A single local composition provides one clock for controls, seeking, buffering and rate.
    func stage(_ source: URL, name: String, headers: [String: String], directory: URL, backups: [URL] = []) async throws -> URL {
        if source.isFileURL { return source }
        let candidates = ([source] + backups).reduce(into: [URL]()) { acc, u in
            if !acc.contains(u) { acc.append(u) }
        }
        let delegate = DownloadProgress { [weak self] received, expected in
            Task { @MainActor in
                guard let self, !self.finished else { return }
                let label = name == "video.mp4" ? "视频" : "音频"
                self.downloadProgress[name] = expected > 0 ? "\(label) \(Int(Double(received) / Double(expected) * 100))%" : "\(label) \(received / 1_048_576) MB"
                self.status.stringValue = "正在预载（每流上限 2 GB / 10 分钟）：" + self.downloadProgress.values.sorted().joined(separator: " · ")
            }
        }
        let config = URLSessionConfiguration.ephemeral
        config.timeoutIntervalForRequest = candidates.count > 1 ? 20 : 180
        config.timeoutIntervalForResource = 1200
        let session = URLSession(configuration: config, delegate: delegate, delegateQueue: nil)
        defer { session.invalidateAndCancel() }
        var lastError: Error = PlayerError(message: "媒体下载失败 HTTP 0")
        for candidate in candidates {
            var request = URLRequest(url: candidate)
            request.timeoutInterval = 300
            for (key, value) in headers { request.setValue(value, forHTTPHeaderField: key) }
            // Bilibili / Akamai / cosov edge nodes reject full-file requests without a Range header (HTTP 403 / 567).
            if request.value(forHTTPHeaderField: "Range") == nil {
                request.setValue("bytes=0-", forHTTPHeaderField: "Range")
            }
            do {
                let (download, response) = try await session.download(for: request)
                if let http = response as? HTTPURLResponse, (200...299).contains(http.statusCode) {
                    let destination = directory.appendingPathComponent(name)
                    try? FileManager.default.removeItem(at: destination)
                    try FileManager.default.moveItem(at: download, to: destination)
                    return destination
                }
                let code = (response as? HTTPURLResponse)?.statusCode ?? 0
                try? FileManager.default.removeItem(at: download)
                lastError = PlayerError(message: "媒体下载失败 HTTP \(code)")
            } catch {
                lastError = error
            }
        }
        throw lastError
    }

    func prepare(_ descriptor: Descriptor, relativeTo base: URL) async throws -> AVAsset {
        if let cached = VideoCache.existing(descriptor) { return AVURLAsset(url:cached) }
        if let raw = descriptor.progressiveUrl, let stream = URL(string:raw), stream.host == "127.0.0.1", stream.scheme == "http" {
            let asset = AVURLAsset(url:stream); streamingAssets = [asset]; return asset
        }
        let video = AVURLAsset(url:try url(descriptor.videoUrl,relativeTo:base),options:["AVURLAssetHTTPHeaderFieldsKey":headers(descriptor)])
        streamingAssets = [video]
        guard let audio = descriptor.audioUrl, !audio.isEmpty else { return video }
        let sound = AVURLAsset(url:try url(audio,relativeTo:base),options:["AVURLAssetHTTPHeaderFieldsKey":headers(descriptor)])
        streamingAssets.append(sound)
        return try await compose(video,sound)
    }

    func compose(_ videoAsset: AVAsset,_ audioAsset: AVAsset) async throws -> AVAsset {
        async let videoTracks = videoAsset.loadTracks(withMediaType:.video)
        async let audioTracks = audioAsset.loadTracks(withMediaType:.audio)
        let (videos,audios) = try await (videoTracks,audioTracks)
        guard let videoTrack = videos.first, let audioTrack = audios.first else { throw PlayerError(message:"DASH 流缺少视频或音频轨道") }
        let composition = AVMutableComposition()
        guard let vt = composition.addMutableTrack(withMediaType:.video,preferredTrackID:kCMPersistentTrackID_Invalid),
              let at = composition.addMutableTrack(withMediaType:.audio,preferredTrackID:kCMPersistentTrackID_Invalid) else { throw PlayerError(message:"创建音视频时间轴失败") }
        let vr = try await videoTrack.load(.timeRange), ar = try await audioTrack.load(.timeRange)
        try vt.insertTimeRange(vr,of:videoTrack,at:vr.start)
        try at.insertTimeRange(ar,of:audioTrack,at:ar.start)
        vt.preferredTransform = try await videoTrack.load(.preferredTransform)
        return composition
    }

    func preparePreloaded(_ descriptor: Descriptor, relativeTo base: URL) async throws -> AVAsset {
        if let cached = VideoCache.existing(descriptor) { return AVURLAsset(url:cached) }
        let videoURL = try url(descriptor.videoUrl, relativeTo: base)
        let requestHeaders = headers(descriptor)
        let videoBackups = (descriptor.backupUrls ?? []).compactMap { try? url($0, relativeTo: base) }
        let audioBackups = (descriptor.audioBackupUrls ?? []).compactMap { try? url($0, relativeTo: base) }
        guard let audio = descriptor.audioUrl, !audio.isEmpty else {
            if VideoCache.location(descriptor) != nil {
                let directory = FileManager.default.temporaryDirectory.appendingPathComponent("BiliDeskPlayer-\(UUID().uuidString)",isDirectory:true); try FileManager.default.createDirectory(at:directory,withIntermediateDirectories:true); tempDirectory = directory
                let staged = try await stage(videoURL,name:"video.mp4",headers:requestHeaders,directory:directory,backups:videoBackups); let asset = AVURLAsset(url:staged)
                if let cached = await VideoCache.store(asset,descriptor:descriptor) { return AVURLAsset(url:cached) }; return asset
            }
            return AVURLAsset(url: videoURL, options: ["AVURLAssetHTTPHeaderFieldsKey": requestHeaders])
        }
        let audioURL = try url(audio, relativeTo: base)
        let directory = FileManager.default.temporaryDirectory.appendingPathComponent("BiliDeskPlayer-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
        tempDirectory = directory
        status.stringValue = "正在准备独立音视频流（首次播放需下载完成）…"
        async let videoFile = stage(videoURL, name: "video.mp4", headers: requestHeaders, directory: directory, backups: videoBackups)
        async let audioFile = stage(audioURL, name: "audio.m4a", headers: requestHeaders, directory: directory, backups: audioBackups)
        let (v, a) = try await (videoFile, audioFile)
        let videoAsset = AVURLAsset(url: v)
        let audioAsset = AVURLAsset(url: a)
        guard let videoTrack = try await videoAsset.loadTracks(withMediaType: .video).first,
              let audioTrack = try await audioAsset.loadTracks(withMediaType: .audio).first else {
            throw PlayerError(message: "DASH 流缺少视频或音频轨道；请选择 H.264 (codec 7) + AAC")
        }
        let composition = AVMutableComposition()
        guard let vt = composition.addMutableTrack(withMediaType: .video, preferredTrackID: kCMPersistentTrackID_Invalid),
              let at = composition.addMutableTrack(withMediaType: .audio, preferredTrackID: kCMPersistentTrackID_Invalid) else {
            throw PlayerError(message: "创建音视频时间轴失败")
        }
        // Preserve each track's presentation offset, including AAC priming/edit-list offsets.
        let vr = try await videoTrack.load(.timeRange)
        let ar = try await audioTrack.load(.timeRange)
        try vt.insertTimeRange(vr, of: videoTrack, at: vr.start)
        try at.insertTimeRange(ar, of: audioTrack, at: ar.start)
        vt.preferredTransform = try await videoTrack.load(.preferredTransform)
        if let cached = await VideoCache.store(composition,descriptor:descriptor) { return AVURLAsset(url:cached) }
        return composition
    }

    func flushProgress(wait: Bool = false) {
        guard !selfTest, hasFrame, let d = descriptor, let base = d.bridgeUrl, let token = d.bridgeToken,
              let bvid = d.bvid, !bvid.isEmpty, let cid = d.cid, cid > 0,
              let url = URL(string: "progress", relativeTo: URL(string: base)),
              player.currentTime().seconds.isFinite, player.currentTime().seconds >= 0 else { return }
        if let resume = d.resumeSeconds, resume >= 3, !resumed { return }
        var request = URLRequest(url: url); request.httpMethod = "POST"; request.timeoutInterval = 5
        request.setValue(token, forHTTPHeaderField: "X-BiliDesk-Token"); request.setValue("application/json", forHTTPHeaderField: "Content-Type")
        request.httpBody = try? JSONSerialization.data(withJSONObject: ["bvid": bvid, "cid": cid, "position": Int64(player.currentTime().seconds)])
        let done = DispatchSemaphore(value: 0); URLSession.shared.dataTask(with: request) { _, _, _ in done.signal() }.resume()
        if wait { _ = done.wait(timeout: .now() + 0.5) }
        lastProgressSent = Date()
    }

    func tickSmoothProgress() {
        guard !finished, !playbackFailed, !selfTest,
              descriptor?.liveDanmakuUrl == nil,
              player.rate > 0,
              !progressBar.isScrubbing,
              (!chromeHidden || !miniProgressBar.isHidden),
              let item = player.currentItem else { return }
        let dur = item.duration.seconds
        let cur = player.currentTime().seconds
        guard dur.isFinite, dur > 0, cur.isFinite else { return }
        let frac = max(0, min(1, cur / dur))
        if !chromeHidden && !progressBar.isHidden { progressBar.progress = frac }
        if !miniProgressBar.isHidden { miniProgressBar.progress = frac }
    }

    private func updateLiveBufferingWatchdog() {
        guard descriptor?.liveDanmakuUrl != nil else {
            liveBufferingPolicy.reset()
            liveBufferingHintVisible = false
            liveHealthySince = nil
            return
        }
        let now = ProcessInfo.processInfo.systemUptime
        let item = player.currentItem
        let buffering = item != nil && player.timeControlStatus != .paused
            && (player.timeControlStatus == .waitingToPlayAtSpecifiedRate || item?.isPlaybackBufferEmpty == true)
        let eligible = hasFrame && !isLiveRefreshing && !finished && !playbackFailed && !selfTest
        if !buffering && eligible && player.timeControlStatus == .playing && player.rate > 0 {
            if let since = liveHealthySince {
                if now - since >= 20.0 && liveTriedLineIndices.count > 1 {
                    liveTriedLineIndices = [currentLiveLineIndex]
                }
            } else {
                liveHealthySince = now
            }
        } else {
            liveHealthySince = nil
        }
        let action = liveBufferingPolicy.tick(now: now, buffering: buffering, eligible: eligible)
        switch action {
        case .showBuffering:
            liveBufferingHintVisible = true
            setStatus("正在缓冲直播画面…")
            skipToastUntil = Date().addingTimeInterval(30)
        case .reconnect:
            liveBufferingHintVisible = false
            skipToastUntil = nil
            autoReconnectLiveStream()
        case .none:
            if !buffering && liveBufferingHintVisible {
                liveBufferingHintVisible = false
                skipToastUntil = nil
                if !playbackFailed { hideStatus() }
            }
        }
    }

    func tick() {
        guard !finished && !playbackFailed else { return }
        if let error = player.currentItem?.error { fail(error.localizedDescription); return }
        if selfTest && Date().timeIntervalSince(startedAt) > 60 { fail("Self-test timed out after 60 seconds"); return }
        let time = player.currentTime()
        let nowPlaying = player.timeControlStatus == .playing && player.rate > 0
        updatePlaybackControls()
        updateLiveBufferingWatchdog()
        if (nowPlaying && Date().timeIntervalSince(lastProgressSent) >= 15) || (wasPlaying && !nowPlaying) { flushProgress() }
        wasPlaying = nowPlaying
        if let until = skipToastUntil, Date() > until { skipToastUntil = nil; if !playbackFailed { hideStatus() } }
        if let spUntil = sponsorPillHideUntil, Date() > spUntil { hideSponsorPill() }
        if nowPlaying { checkSponsorBlock(seconds: time.seconds) }
        subtitleOverlay.update(time: time.seconds)
        updateCurrentChapterLabel(seconds: time.seconds)
        // If user turns on a subtitle track via AVPlayerView's native CC button, avoid double-rendering with our custom overlay.
        if let item = player.currentItem, let group = nativeGroup {
            let nativeSelected = item.currentMediaSelection.selectedMediaOption(in: group) != nil
            if nativeSelected && !usingNativeCC {
                cancelSubtitleCueTasks()
                usingNativeCC = true
                if subtitleOverlay.enabled {
                    subtitleOverlay.clear()
                    subtitleOverlay.enabled = false
                    activePrimarySubtitleLan = nil
                    activeSecondarySubtitleLan = nil
                }
                updateSubtitleButtonStyle()
            } else if !nativeSelected && usingNativeCC {
                usingNativeCC = false
                updateSubtitleButtonStyle()
            }
        }
        if danmakuSelfTest && danmakuLoaded && !danmakuScreenshotSaved && time.seconds >= 1.6 && danmakuOverlay.drawnCount > 0,
           let path = ProcessInfo.processInfo.environment["BILIDESK_DANMAKU_SCREENSHOT"],
           let png = danmakuOverlay.snapshotPNG() { try? png.write(to: URL(fileURLWithPath: path)); danmakuScreenshotSaved = true }
        if isAudioOnlyMode {
            if let item = player.currentItem, item.status == .readyToPlay {
                hasFrame = true
                if firstFrameSeconds == nil { firstFrameSeconds = Date().timeIntervalSince(startedAt) }
            }
        } else if let output = videoOutput {
            if output.hasNewPixelBuffer(forItemTime: time),
               output.copyPixelBuffer(forItemTime: time, itemTimeForDisplay: nil) != nil { hasFrame = true; if firstFrameSeconds == nil { firstFrameSeconds = Date().timeIntervalSince(startedAt) } }
        } else if let item = player.currentItem, item.status == .readyToPlay, item.presentationSize.width > 0 {
            hasFrame = true; if firstFrameSeconds == nil { firstFrameSeconds = Date().timeIntervalSince(startedAt) }
        }
        if !hasFrame && !preloading && !streamingAssets.isEmpty && Date().timeIntervalSince(startedAt) > 35 { fail("流式首帧等待超时"); return }
        if hasFrame, let item = player.currentItem {
            let buffered = max(0, bufferedEnd(item, at: time) - time.seconds)
            if selfTest || buffered >= 30 || item.duration.seconds - time.seconds <= 1 { startBackgroundCache() }
        }
        if player.timeControlStatus == .playing {
            if playingSince == nil { playingSince = Date() }
            if !hasFrame && Date().timeIntervalSince(playingSince!) > 10 {
                fail("已开始播放但未解码出画面，请关闭此窗口并重新打开视频（优先选择 H.264）。")
                return
            }
            if initialTime == nil { initialTime = time.seconds }
            let progress = time.seconds - (initialTime ?? time.seconds)
            if fullListSelfTest && progress >= 0.75 && hasFrame && !fullListTestStarted && !navigationBusy {
                fullListTestStarted = true; showPicker(); return
            }
            if selectionSelfTest && progress >= 0.75 && hasFrame && selectionTestSteps < 2 && loadedItems == selectionTestSteps + 1 && !navigationBusy {
                selectionTestSteps += 1
                reloadPicker()
                return
            }
            if selfTest && progress >= testProgress && hasFrame && (!cacheStarted || cacheDone) && (!queueSelfTest || (loadedItems >= 2 && endEvents >= 1)) && (!selectionSelfTest || loadedItems >= 3) && (!fullListSelfTest || (loadedItems >= 2 && coverDecodeCount > 0)) && (!danmakuSelfTest || (progress >= 2 && danmakuLoaded && danmakuOverlay.drawnCount > 0)) {
                finish(code: 0, result: ["ok": true, "videoTracks": trackCounts.video,
                    "audioTracks": trackCounts.audio, "progressSeconds": progress, "positionSeconds": time.seconds, "decodedVideoFrame": !isAudioOnlyMode,
                    "backend": "AVFoundation", "audioOutputVerified": false,
                    "loadedItems": loadedItems, "endEvents": endEvents, "selectionButton": selectButton.isEnabled,
                    "selectionTestSteps": selectionTestSteps,
                    "queueRows": verifiedListCounts["queue"] ?? pickerGroups.first(where: { $0.kind == "queue" })?.items.count ?? 0,
                    "partRows": verifiedListCounts["parts"] ?? pickerGroups.first(where: { $0.kind == "parts" })?.items.count ?? 0,
                    "seasonRows": verifiedListCounts["season"] ?? pickerGroups.first(where: { $0.kind == "season" })?.items.count ?? 0,
                    "sidebarVisible": picker != nil, "sidebarTogglePassed": sidebarToggleTestPassed,
                    "coverDecodedCount": coverDecodeCount, "danmakuLoaded": danmakuLoaded, "danmakuDrawnCount": danmakuOverlay.drawnCount, "danmakuRenderFrames": danmakuOverlay.renderedFrameCount, "danmakuCollisions": danmakuOverlay.collisionCount(), "cacheHit": VideoCache.hit, "preloadFallback": preloading, "prepareSeconds": prepareSeconds, "firstFrameSeconds": firstFrameSeconds ?? -1])
            }
        }
    }

    func startBackgroundCache() {
        guard !cacheStarted, !preloading, !VideoCache.hit, let d = descriptor, VideoCache.location(d) != nil, let asset = preparedAsset else { return }
        cacheStarted = true
        let version = generation
        cacheTask = Task { [weak self] in
            _ = await VideoCache.store(asset,descriptor:d)
            guard let self, version == self.generation, !Task.isCancelled else { return }
            self.cacheDone = true
        }
    }

    func fail(_ message: String) {
        let muxedHDR = descriptor?.progressiveUrl.flatMap { URL(string: $0) }?.lastPathComponent == "muxed.m3u8"
        if !muxedHDR, !preloading, !VideoCache.hit, var retry = descriptor, retry.liveDanmakuUrl == nil, let source = URL(string:retry.videoUrl), ["http","https"].contains(source.scheme ?? ""), source.pathExtension.lowercased() != "m3u8" {
            let position = player.currentTime().seconds; if position.isFinite && position >= 3 { retry.resumeSeconds = Int64(position) }
            FileHandle.standardError.write(Data("流式播放失败，回退完整预载：\(message)\n".utf8))
            load(retry,preload:true); return
        }
        if !selfTest, VideoCache.hit, var fresh = descriptor { VideoCache.invalidate(fresh); fresh.cacheDirectory = nil; load(fresh); return }
        if !selfTest, let cur = descriptor, cur.liveDanmakuUrl != nil {
            recordLiveReconnect(for: cur.videoUrl)
            liveTriedLineIndices.insert(currentLiveLineIndex)
            if let nextIdx = nextUntriedLiveLineIndex() {
                switchLiveLine(to: nextIdx, resetTried: false, toast: "当前线路不可用，已切换至备用线路 \(nextIdx + 1)/\(liveAllLines.count)")
                return
            }
        }
        if !muxedHDR, !selfTest, var next = descriptor, next.liveDanmakuUrl == nil, (next.backupUrls?.isEmpty == false || next.audioBackupUrls?.isEmpty == false) {
            if let replacement = next.backupUrls?.first {
                next.backupUrls = Array((next.backupUrls ?? []).dropFirst().prefix(3))
                next.videoUrl = replacement
            }
            if let audioReplacement = next.audioBackupUrls?.first {
                next.audioBackupUrls = Array((next.audioBackupUrls ?? []).dropFirst().prefix(3))
                next.audioUrl = audioReplacement
            }
            next.progressiveUrl = nil
            let position = player.currentTime().seconds; if position.isFinite && position >= 3 { next.resumeSeconds = Int64(position) }
            load(next, preserveLiveDanmaku: next.liveDanmakuUrl != nil); return
        }
        playbackFailed = true
        if selfTest || window == nil {
            finish(code: 1, result: ["ok": false, "error": message, "videoTracks": trackCounts.video, "audioTracks": trackCounts.audio, "hasFrame": hasFrame, "loadedItems": loadedItems, "selectionTestSteps": selectionTestSteps, "navigationBusy": navigationBusy])
        } else {
            player.pause()
            setStatus(muxedHDR ? "HDR 播放失败，请从画质菜单切换至 1080P。" : "播放失败：\(message)")
            FileHandle.standardError.write(Data((message + "\n").utf8))
        }
    }
    func finish(code: Int32, result: [String: Any]) {
        guard !finished else { return }
        finished = true
        if let data = try? JSONSerialization.data(withJSONObject: result, options: [.sortedKeys]) {
            FileHandle.standardOutput.write(data)
            FileHandle.standardOutput.write(Data("\n".utf8))
        }
        cleanup()
        exit(code)
    }
    func cleanup() {
        cancelInteractions()
        nativeGroup = nil
        cancelPendingSeek()
        generation += 1
        danmakuGeneration += 1
        navigationTask?.cancel()
        danmakuTask?.cancel()
        subtitleListTask?.cancel()
        cancelSubtitleCueTasks()
        onlineViewersTask?.cancel()
        detailLoadTask?.cancel()
        pickerLoadTask?.cancel()
        for pending in coverTasks.values { pending.cancel() }; coverTasks.removeAll()
        if let endObserver { NotificationCenter.default.removeObserver(endObserver); self.endObserver = nil }
        if let stallObserver { NotificationCenter.default.removeObserver(stallObserver); self.stallObserver = nil }
        task?.cancel(); cacheTask?.cancel()
        for asset in streamingAssets { asset.cancelLoading() }; streamingAssets = []
        timer?.invalidate()
        progressTimer?.invalidate(); progressTimer = nil
        chromeTimer?.invalidate()
        listenAnimTimer?.invalidate(); listenAnimTimer = nil
        sleepTimer?.invalidate(); sleepTimer = nil
        if let activityMonitor { NSEvent.removeMonitor(activityMonitor); self.activityMonitor = nil }
        rotatedVideo.videoLayer.player = nil
        player.pause()
        player.replaceCurrentItem(with: nil)
        VideoCache.release()
        if let monitor { NSEvent.removeMonitor(monitor) }
        if let keyUpMonitor { NSEvent.removeMonitor(keyUpMonitor); self.keyUpMonitor = nil }
        holdTimer?.invalidate(); holdTimer = nil
        if let tempDirectory { try? FileManager.default.removeItem(at: tempDirectory) }
    }
    func playerViewWillStartPicture(inPicture playerView: AVPlayerView) {
        pictureInPictureActive = true
    }
    func playerViewDidStartPicture(inPicture playerView: AVPlayerView) {
        pictureInPictureActive = true
    }
    func playerView(_ playerView: AVPlayerView, failedToStartPictureInPictureWithError error: Error) {
        pictureInPictureActive = false
        window?.deminiaturize(nil)
        window?.makeKeyAndOrderFront(nil)
    }
    func playerViewShouldAutomaticallyDismissAtPicture(inPictureStart playerView: AVPlayerView) -> Bool {
        true
    }
    func playerView(_ playerView: AVPlayerView, restoreUserInterfaceForPictureInPictureStopWithCompletionHandler completionHandler: @escaping (Bool) -> Void) {
        window?.deminiaturize(nil)
        window?.makeKeyAndOrderFront(nil)
        NSApp.activate(ignoringOtherApps: true)
        completionHandler(true)
    }
    func playerViewDidStopPicture(inPicture playerView: AVPlayerView) {
        pictureInPictureActive = false
        if window?.isVisible != true && window?.isMiniaturized != true {
            flushProgress(wait: true)
            NSApp.terminate(nil)
        }
    }
    func windowWillClose(_ notification: Notification) {
        if pictureInPictureActive { return }
        flushProgress(wait: true)
        NSApp.terminate(nil)
    }
    func applicationWillTerminate(_ notification: Notification) { flushProgress(wait: true); cleanup() }
    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool { !pictureInPictureActive }
    func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows flag: Bool) -> Bool {
        if !flag { window?.deminiaturize(nil); window?.makeKeyAndOrderFront(nil) }
        return true
    }
}

MainActor.assumeIsolated {
    if CommandLine.arguments.contains("--self-test-web-login") {
        let good = HTTPCookie(properties:[.domain:".bilibili.com",.path:"/",.name:"SESSDATA",.value:"fixture"])!
        let bad = HTTPCookie(properties:[.domain:"evilbilibili.com",.path:"/",.name:"SESSDATA",.value:"fixture"])!
        let ignored = HTTPCookie(properties:[.domain:".bilibili.com",.path:"/",.name:"not_exported",.value:"fixture"])!
        let ok = WebLoginApp.trusted(good) && !WebLoginApp.trusted(bad) && !WebLoginApp.trusted(ignored) && WebLoginApp.trustedHost("passport.bilibili.com") && !WebLoginApp.trustedHost("bilibili.com.evil.invalid")
        print("{\"cookieBoundaryPassed\":\(ok)}"); exit(ok ? 0 : 1)
    }
    let application = NSApplication.shared
    func makeMacDockIcon(_ source: NSImage) -> NSImage {
        let canvasSize = NSSize(width: 512, height: 512)
        let image = NSImage(size: canvasSize)
        image.lockFocus()
        NSGraphicsContext.current?.imageInterpolation = .high
        let iconRect = NSRect(x: 50, y: 50, width: 412, height: 412)
        let radius: CGFloat = 92
        let path = NSBezierPath(roundedRect: iconRect, xRadius: radius, yRadius: radius)
        NSGraphicsContext.saveGraphicsState()
        let shadow = NSShadow()
        shadow.shadowColor = NSColor.black.withAlphaComponent(0.28)
        shadow.shadowOffset = NSSize(width: 0, height: -8)
        shadow.shadowBlurRadius = 16
        shadow.set()
        NSColor.black.setFill()
        path.fill()
        NSGraphicsContext.restoreGraphicsState()
        path.addClip()
        source.draw(in: iconRect, from: .zero, operation: .sourceOver, fraction: 1.0)
        image.unlockFocus()
        return image
    }
    func applyAppIcon() {
        let exeDir = Bundle.main.executableURL?.deletingLastPathComponent()
        let candidates: [URL?] = [
            exeDir?.deletingLastPathComponent().appendingPathComponent("AppIcon.icns"),
            exeDir?.appendingPathComponent("AppIcon.icns"),
            URL(fileURLWithPath: FileManager.default.currentDirectoryPath).appendingPathComponent("assets/app.png")
        ]
        for url in candidates.compactMap({ $0 }) {
            if FileManager.default.fileExists(atPath: url.path), let icon = NSImage(contentsOf: url) {
                application.applicationIconImage = makeMacDockIcon(icon)
                return
            }
        }
    }
    signal(SIGTERM, SIG_IGN)
    let termSource = DispatchSource.makeSignalSource(signal: SIGTERM, queue: .main)
    termSource.setEventHandler {
        MainActor.assumeIsolated { application.terminate(nil) }
    }
    termSource.resume()
    if CommandLine.arguments.contains("--web-login") {
        let login = WebLoginApp(); application.setActivationPolicy(.regular); applyAppIcon(); application.delegate = login
        withExtendedLifetime((login, termSource)) { application.run() }; exit(0)
    }
    let delegate = PlayerApp()
    if CommandLine.arguments.contains("--self-test-player-ui") {
        application.setActivationPolicy(.prohibited)
        delegate.selfTest = true
        delegate.setupWindow()
        var checks: [String: Bool] = [:]
        checks["boostPresets"] = PlayerApp.boostRate(configured: 1.5, current: 1) == 1.5
            && PlayerApp.boostRate(configured: nil, current: 1) == 2
            && PlayerApp.boostRate(configured: 3, current: 1) == 3
            && PlayerApp.boostRate(configured: 1.5, current: 1.5) == 2
            && PlayerApp.boostRate(configured: 1.5, current: 2) == 3
            && PlayerApp.boostRate(configured: 2, current: 2) == 3
            && [Float(1.5), 2, 3].map(PlayerApp.boostLabel) == ["1.5×", "2×", "3×"]
        delegate.setStatus("3x")
        delegate.holdSource = .arrow
        delegate.boostActive = true
        delegate.finishHold(commitShortSeek: true)
        checks["boostReleaseHidesPill"] = delegate.statusPill.isHidden && delegate.status.isHidden
        delegate.setStatus("2x")
        delegate.setStatus(" \n ")
        checks["blankStatusHidesPill"] = delegate.statusPill.isHidden && delegate.status.isHidden
        let languageArgs = ["-AppleLanguages", "(zh-Hans)"]
        checks["appleLanguagesArguments"] = playerArguments(["video.json"] + languageArgs) == ["video.json"]
            && playerArguments(languageArgs + ["--self-test", "video.json"]) == ["--self-test", "video.json"]
        checks["avkitPresentationDisabled"] = !delegate.view.showsFullScreenToggleButton
        checks["systemFullscreenAction"] = delegate.fullScreenButton.action == #selector(PlayerApp.toggleFullScreen)
        checks["pipAllowed"] = delegate.view.allowsPictureInPicturePlayback
        checks["pipDelegateWired"] = delegate.view.pictureInPictureDelegate === delegate
        checks["windowNotReleasedWhenClosed"] = !delegate.window.isReleasedWhenClosed
        delegate.playerViewWillStartPicture(inPicture: delegate.view)
        checks["pipBlocksLastWindowTerminate"] = !delegate.applicationShouldTerminateAfterLastWindowClosed(application)
        delegate.pictureInPictureActive = false
        checks["nonPipAllowsLastWindowTerminate"] = delegate.applicationShouldTerminateAfterLastWindowClosed(application)
        delegate.danmakuOverlay.frame = NSRect(x: 0, y: 0, width: 1200, height: 730)
        delegate.danmakuOverlay.enabled = true
        let dm = delegate.danmakuOverlay
        let options = DanmakuOptions(areaPercent: 50, opacityPercent: 80, fontScalePercent: 100, speedLevel: 2, colorful: true)
        let raw = Data(#"{"time":0,"text":"01:23 测试","mode":1,"color":16777215,"dmid":"9223372036854775806"}"#.utf8)
        let entry = try! JSONDecoder().decode(DanmakuEntry.self, from: raw)
        var renders = Set<Data>()
        for style in ["heavy_ink", "outline", "shadow", "none"] {
            for pill in [true, false] {
                var styled = options
                styled.textEffect = style
                styled.pillBackground = pill
                let sample = DanmakuEntry(time: 0, text: "01:23 彩色", mode: 5, color: 0xFF8080, isOwn: true)
                dm.load(DanmakuPayload(cid: 12, items: [sample], options: styled))
                dm.update(time: 1)
                if let png = dm.snapshotPNG() { renders.insert(png) }
            }
        }
        checks["distinctDanmakuEffects"] = renders.count == 8
        checks["vodDmidExact"] = entry.dmid == "9223372036854775806"
        dm.load(DanmakuPayload(cid: 12, items: [entry, DanmakuEntry(time: 0, text: "继续滚动", mode: 1, color: 0xFFFFFF)], options: options))
        dm.update(time: 3.5)
        let point = NSPoint(x: 610, y: 25)
        dm.trackHover(point)
        checks["vodHover"] = dm.hoverFrame != nil && dm.drawnCount == 2
        dm.update(time: 12)
        if let frame = dm.hoverFrame {
            let center = NSPoint(x: frame.midX, y: frame.midY)
            dm.trackHover(center)
            checks["vodOnlyHoveredSurvives"] = dm.drawnCount == 1 && dm.hoverFrame == frame
            checks["vodCapsuleHit"] = dm.hitTest(dm.convert(center, to: dm.superview)) is NSButton
            checks["vodTimestampHit"] = dm.hitTest(dm.convert(point, to: dm.superview)) === dm
        }
        dm.endHover()
        dm.update(time: 13)
        checks["vodResumes"] = dm.hoverFrame == nil && dm.drawnCount == 1
        dm.resetHoverForSeek()
        dm.update(time: 3.5)
        dm.trackHover(point)
        dm.enabled = false
        checks["vodHiddenClears"] = dm.hoverFrame == nil && dm.drawnCount == 0
        dm.enabled = true
        let segmentData = Data(#"{"text":"测试","type":2,"bizId":5000000000}"#.utf8)
        let segment = try? JSONDecoder().decode(DescSegmentItem.self, from: segmentData)
        checks["descSegmentDecoding"] = segment?.text == "测试" && segment?.type == 2 && segment?.bizId == 5000000000
        let rich = TimestampTextView(text: "🎬@测试 01:23 av123", onSeek: nil)
        rich.highlightMentions([(NSRange(location: 2, length: 3), 5000000000)])
        let links = rich.textStorage
        checks["descSegmentMixedLinks"] =
            (links?.attribute(.link, at: 2, effectiveRange: nil) as? String) == "bilidesk-inline:https://space.bilibili.com/5000000000"
            && (links?.attribute(.link, at: 6, effectiveRange: nil) as? URL)?.scheme == "bilidesk-seek"
            && (links?.attribute(.link, at: 12, effectiveRange: nil) as? String) == "bilidesk-inline:av123"
        checks["commentsThreshold"] = CommentsPanelView.shouldLoadMore(distance: 160, busy: false, hasMore: true, count: 1)
            && !CommentsPanelView.shouldLoadMore(distance: 161, busy: false, hasMore: true, count: 1)
            && !CommentsPanelView.shouldLoadMore(distance: 0, busy: true, hasMore: true, count: 1)
            && !CommentsPanelView.shouldLoadMore(distance: 0, busy: false, hasMore: false, count: 1)
            && !CommentsPanelView.shouldLoadMore(distance: 0, busy: false, hasMore: true, count: 0)
        delegate.danmakuOverlay.configureLive()
        dm.trackHover(point)
        checks["liveNoHover"] = dm.hoverFrame == nil
        delegate.danmakuOverlay.pushLive([LiveDanmakuItem(id: 1, text: "直播弹幕测试", mode: 1, color: 0xFFFFFF)], options: DanmakuOptions(areaPercent: 50, opacityPercent: 80, fontScalePercent: 100, speedLevel: 2, colorful: true))
        checks["liveDanmakuDrawn"] = delegate.danmakuOverlay.drawnCount == 1
        delegate.danmakuOverlay.clear()
        let systemItem = NSMenuItem()
        delegate.toggleSystemControls(systemItem)
        checks["pipControlsAvailable"] = delegate.subtitleOverlay.bottomInset >= 116 && delegate.view.controlsStyle == .floating && delegate.toolbarContainer.isHidden
        delegate.toggleSystemControls(systemItem)
        checks["customControlsRestored"] = delegate.view.controlsStyle == .none && !delegate.toolbarContainer.isHidden
        delegate.descriptor = Descriptor(videoUrl: "", bridgeUrl: "local", danmakuAvailable: true,
                                         qualityOptions: [QualityOption(qn: 120, label: "4K 超高清")])
        delegate.chapters = [ChapterEntry(content: "测试章节", fromMs: 0, toMs: 1000, timeText: "00:00", imageUrl: nil)]
        delegate.setBarTitle(delegate.chapterButton, "测试较长的章节标题")
        delegate.qualityButton.title = "4K 超高清"
        delegate.window.setContentSize(NSSize(width: 420, height: 260))
        delegate.layoutPlayer()
        checks["windowCanShrinkTo420"] = delegate.window.contentView!.bounds.width <= 421
            && delegate.toolbarContainer.frame.width <= 400
        @MainActor func checkDock(_ suffix: String) {
            delegate.window.contentView?.layoutSubtreeIfNeeded()
            let bounds = delegate.toolbarContainer.bounds
            let left = delegate.primaryLeftStack.frame
            let right = delegate.primaryRightStack.frame
            let bar = delegate.progressBar.frame
            checks["singleRow" + suffix] = left.width > 0 && right.width > 0 && left.maxX <= right.minX
                && left.midY == right.midY && bounds.contains(left) && bounds.contains(right)
                && delegate.view.frame.contains(delegate.toolbarContainer.frame)
            let live = delegate.descriptor?.liveDanmakuUrl != nil
            checks["progressBar" + suffix] = live
                ? delegate.progressBar.isHidden && bar.height == 0
                : !delegate.progressBar.isHidden && bar.height > 0 && bar.width > 0 && bounds.contains(bar)
                    && max(left.maxY, right.maxY) <= bar.minY
            var stacks = [("Left", delegate.primaryLeftStack!), ("Right", delegate.primaryRightStack!)]
            if !delegate.toolbarScroll.isHidden {
                let middle = delegate.toolbarScroll.frame
                checks["middle" + suffix] = bounds.contains(middle) && middle.midY == left.midY
                    && left.maxX <= middle.minX && middle.maxX <= right.minX && (live || middle.maxY <= bar.minY)
                stacks.append(("Center", delegate.toolbar!))
            }
            for (name, stack) in stacks {
                let frames = stack.arrangedSubviews.filter { !$0.isHidden }.map { $0.convert($0.bounds, to: stack) }
                checks["controls" + name + suffix] = !frames.isEmpty
                    && frames.allSatisfy { !$0.isEmpty && stack.bounds.contains($0) }
                    && zip(frames, frames.dropFirst()).allSatisfy { $0.maxX <= $1.minX }
            }
            checks["coreControls" + suffix] = [delegate.playPauseButton, delegate.volumeButton, delegate.floatButton,
                delegate.fullScreenButton, delegate.timeLabel].allSatisfy { !$0.isHidden && $0.superview != nil }
        }
        checkDock("420")
        delegate.picker = delegate.sidebar
        delegate.timeLabel.stringValue = "10:12:34 / 11:23:45"
        delegate.layoutPlayer()
        checkDock("420Sidebar")
        checks["compactDegradation"] = delegate.volumeSlider.isHidden && delegate.chapterButton.isHidden
            && delegate.subtitleButton.isHidden && delegate.rateButton.isHidden && delegate.qualityButton.isHidden
        delegate.descriptor = nil
        delegate.chapters = []
        delegate.closePicker()
        let slider = delegate.volumeSlider
        slider.onChange?(0, true)
        delegate.volumeButton.performClick(nil)
        checks["unmuteFallback"] = !delegate.player.isMuted && delegate.player.volume == 0.1
        slider.onChange?(0.03, true)
        delegate.volumeButton.performClick(nil)
        let muted = delegate.player.isMuted && slider.isMuted && slider.value == 0
        delegate.volumeButton.performClick(nil)
        checks["lowVolumeRestore"] = muted && !delegate.player.isMuted && delegate.player.volume == 0.03
        slider.onChange?(0, true)
        let zeroMuted = delegate.player.isMuted && delegate.player.volume == 0
        delegate.volumeButton.performClick(nil)
        checks["sliderZeroRestore"] = zeroMuted && delegate.player.volume == 0.03
        delegate.adjustVolume(by: -0.05)
        let wheelMuted = delegate.player.isMuted && slider.isMuted
        delegate.adjustVolume(by: 0.05)
        checks["wheelMute"] = wheelMuted && !delegate.player.isMuted && slider.value == 0.05

        let progress = BiliProgressBarView(frame: .zero)
        progress.progress = 0.5
        var begins = 0, seeks: [Double] = []
        progress.onBeginScrub = { begins += 1 }
        progress.onSeek = { if $1 { seeks.append($0) } }
        @MainActor func sliderSemantics(_ control: NSView, _ label: String, _ value: NSNumber) -> Bool {
            control.isAccessibilityElement() && control.accessibilityRole() == .slider
                && control.accessibilityLabel() == label
                && control.accessibilityMinValue() as? NSNumber == 0
                && control.accessibilityMaxValue() as? NSNumber == 1
                && control.accessibilityValue() as? NSNumber == value
        }
        checks["progressAX"] = sliderSemantics(progress, "播放进度", 0.5)
            && progress.accessibilityPerformIncrement() && progress.accessibilityPerformDecrement()
            && begins == 2 && seeks == [0.51, 0.5]
        checks["volumeAX"] = sliderSemantics(slider, "音量", NSNumber(value: Float(0.05)))
            && slider.accessibilityPerformIncrement() && delegate.player.volume == 0.1
            && slider.accessibilityPerformDecrement() && delegate.player.volume == 0.05

        let qualities = [QualityOption(qn: 120, label: "4K 超高清"), QualityOption(qn: 80, label: "1080P 高清")]
        delegate.window.setContentSize(NSSize(width: 1280, height: 720))
        delegate.descriptor = Descriptor(videoUrl: "", bridgeUrl: "local", danmakuAvailable: true,
                                         qualityQn: 120, qualityOptions: qualities)
        let title = "第一章：从准备工作到完整演示的详细步骤与注意事项"
        delegate.chapters = [ChapterEntry(content: title, fromMs: 0, toMs: 60000, timeText: "00:00", imageUrl: nil)]
        delegate.setBarTitle(delegate.chapterButton, title)
        delegate.subtitleTracks = [SubtitleTrackSummary(lan: "zh", label: "中文", isAi: false)]
        delegate.updateSubtitleButtonStyle()
        delegate.updateQualityMenu()
        checkDock("VOD")
        checks["vodCombination"] = [delegate.qualityButton, delegate.chapterButton, delegate.subtitleButton,
            delegate.danmakuInput, delegate.danmakuSendButton].allSatisfy { !$0.isHidden && $0.superview != nil }

        let subtitles = delegate.subtitleOverlay
        let layers = subtitles.superview?.subviews ?? []
        checks["subtitleAboveDanmaku"] = layers.contains(delegate.danmakuOverlay)
            && (layers.firstIndex(of: subtitles) ?? -1) > (layers.firstIndex(of: delegate.danmakuOverlay) ?? -1)
        delegate.applySubtitleTrack(SubtitleCuePayload(lan: "zh", label: "中文", cues: []), isSecondary: false)
        checks["emptySubtitleOff"] = !subtitles.enabled && delegate.activePrimarySubtitleLan == nil
            && delegate.subtitleButton.title == "字幕(1)"
        let longCue = SubtitleCue(from: 0, to: 25, content: "长字幕测试")
        let shortCue = SubtitleCue(from: 3, to: 5, content: "短字幕")
        delegate.applySubtitleTrack(SubtitleCuePayload(lan: "zh", label: "中文", cues: [longCue, shortCue]), isSecondary: false)
        checkDock("SubtitleOn")
        @MainActor func pillVisible(at time: Double) -> Bool {
            subtitles.update(time: time)
            subtitles.layoutSubtreeIfNeeded()
            guard let frame = subtitles.visiblePillFrame else { return false }
            return frame.width > 0 && frame.height > 0 && subtitles.bounds.contains(frame)
        }
        checks["subtitleFrame"] = !subtitles.frame.isEmpty && subtitles.frame == subtitles.superview?.bounds
        checks["subtitlePill"] = delegate.subtitleButton.title == "字幕开" && pillVisible(at: 1)
        checks["subtitleLong"] = pillVisible(at: 20)
        subtitles.update(time: .nan)
        checks["subtitleInvalidTime"] = subtitles.visiblePillFrame == nil
        checks["subtitleResume"] = pillVisible(at: 20)
        delegate.applySubtitleTrack(SubtitleCuePayload(lan: "en", label: "English", cues: [longCue]), isSecondary: true)
        checks["subtitleDual"] = delegate.subtitleButton.title == "双语" && pillVisible(at: 20)
        checkDock("SubtitleDual")
        delegate.disableSubtitles()
        checkDock("SubtitleOff")

        let original = delegate.descriptor
        @MainActor func hover(_ button: NSButton) {
            delegate.window.contentView?.layoutSubtreeIfNeeded()
            let frame = button.convert(button.bounds, to: delegate.window.contentView)
            delegate.updateIconHover(at: NSPoint(x: frame.midX, y: frame.midY))
        }
        let toggle = delegate.danmakuButton
        checks["centerLabelsDefault"] = toggle.title == "弹幕"
        delegate.descriptor?.playerBarCenterItems = ["danmaku_toggle", "danmaku_settings", "listen",
            "sleep_timer", "subtitle", "chapter", "pin", "fullscreen", "quality"]
        delegate.descriptor?.playerBarRightItems = ["volume"]
        delegate.descriptor?.playerBarShowCenterLabels = true
        delegate.layoutPlayer()
        hover(toggle)
        checks["centerLabelsOn"] = toggle.title == "弹幕" && toggle.imagePosition == .imageLeading
            && toggle.frame.width >= 48 && delegate.danmakuSettingsButton.title == "弹幕设置"
            && delegate.floatButton.title == "置顶" && delegate.fullScreenButton.title == "全屏"
            && delegate.iconHoverPill.isHidden
        delegate.descriptor?.playerBarShowCenterLabels = false
        delegate.layoutPlayer()
        let webSize = delegate.window.contentView!.bounds.size
        let webCenter = delegate.toolbar.arrangedSubviews
        let webRight = delegate.primaryRightStack.arrangedSubviews
        delegate.descriptor?.playerUiStyle = "classic"
        delegate.window.setContentSize(NSSize(width: 420, height: 260))
        delegate.layoutPlayer()
        delegate.window.contentView?.layoutSubtreeIfNeeded()
        let capsule = delegate.toolbarContainer.frame
        checks["classicControls"] = delegate.view.controlsStyle == .floating
            && delegate.progressBar.isHidden && delegate.primaryLeftStack.isHidden
            && delegate.primaryRightStack.isHidden && delegate.bottomGradientBackdrop.isHidden
            && delegate.subtitleOverlay.bottomInset == 148
        checks["classicCapsule"] = !delegate.toolbarContainer.isHidden && !delegate.toolbarScroll.isHidden
            && capsule.height == 40 && capsule.minY == 14 && capsule.width <= 400
            && capsule.midX == delegate.view.frame.midX && delegate.toolbarContainer.layer?.cornerRadius == 15
            && delegate.toolbar.frame.width > delegate.toolbarScroll.frame.width
        hover(delegate.nextButton)
        checks["classicLabels"] = delegate.selectButton.title == "选集" && toggle.title == "弹幕"
            && delegate.listenButton.title == "听视频" && delegate.detailsButton.title == "简介"
            && delegate.commentsButton.title == "评论" && delegate.iconHoverPill.isHidden
            && delegate.nextButton.title == "下一集" && delegate.danmakuSettingsButton.title == "弹幕设置"
            && delegate.floatButton.title == "置顶" && delegate.fullScreenButton.title == "全屏"
        delegate.descriptor?.classicBarItems = ["pin", "danmaku_toggle", "pin", "volume", "next"]
        delegate.descriptor?.classicBarShowLabels = false
        delegate.layoutPlayer()
        hover(toggle)
        let compact = [delegate.floatButton, toggle, delegate.nextButton]
        checks["classicOrder"] = delegate.toolbar.arrangedSubviews == compact && delegate.selectButton.isHidden
        checks["classicCompact"] = compact.allSatisfy {
            !$0.isHidden && $0.title.isEmpty && $0.imagePosition == .imageOnly && (28...34).contains($0.frame.width)
        }
        checks["classicHover"] = !delegate.iconHoverPill.isHidden && delegate.iconHoverLabel.stringValue == "弹幕"
        delegate.descriptor?.classicBarShowLabels = true
        delegate.layoutPlayer()
        hover(toggle)
        checks["classicLabelsRestored"] = toggle.title == "弹幕" && toggle.imagePosition == .imageLeading
            && delegate.iconHoverPill.isHidden
        delegate.descriptor?.classicBarItems = []
        delegate.layoutPlayer()
        checks["classicEmpty"] = delegate.toolbar.arrangedSubviews.isEmpty && delegate.toolbarContainer.isHidden
        delegate.descriptor?.classicBarItems = nil
        delegate.layoutPlayer()
        delegate.toggleSystemControls(systemItem)
        delegate.chromeHidden = true
        delegate.layoutPlayer()
        checks["classicHidden"] = delegate.view.controlsStyle == .floating
            && delegate.toolbarContainer.isHidden && delegate.subtitleOverlay.bottomInset == 30
        delegate.chromeHidden = false
        delegate.descriptor?.playerUiStyle = "web"
        delegate.window.setContentSize(webSize)
        delegate.layoutPlayer()
        checkDock("WebRestored")
        checks["webRestored"] = delegate.view.controlsStyle == .none && !delegate.bottomGradientBackdrop.isHidden
            && !delegate.primaryLeftStack.isHidden && !delegate.primaryRightStack.isHidden
            && delegate.toolbarContainer.layer?.borderWidth == 0 && delegate.toolbarContainer.layer?.cornerRadius == 0
            && delegate.toolbar.arrangedSubviews == webCenter && delegate.primaryRightStack.arrangedSubviews == webRight
            && !delegate.toolbarScroll.isHidden && toggle.title.isEmpty && delegate.selectButton.isHidden
        delegate.updateSubtitleButtonStyle()
        delegate.updateListenOverlay()
        delegate.updateCurrentChapterLabel(seconds: 1)
        delegate.setSleepTimer(minutes: 15)
        hover(toggle)
        let icons = [toggle, delegate.danmakuSettingsButton, delegate.listenButton, delegate.sleepTimerButton,
                     delegate.subtitleButton, delegate.chapterButton, delegate.floatButton, delegate.fullScreenButton]
        checks["centerIconsCompact"] = icons.allSatisfy {
            !$0.isHidden && $0.title.isEmpty && $0.imagePosition == .imageOnly && (28...34).contains($0.frame.width)
        }
        checks["iconHover"] = !delegate.iconHoverPill.isHidden && delegate.iconHoverLabel.stringValue == "弹幕"
            && delegate.view.frame.contains(delegate.iconHoverPill.frame)
            && delegate.iconHoverPill.frame.minY > toggle.convert(toggle.bounds, to: delegate.window.contentView).maxY
        hover(delegate.qualityButton)
        checks["textNoHover"] = !delegate.qualityButton.title.isEmpty && delegate.iconHoverPill.isHidden
        hover(delegate.playPauseButton)
        checks["leftIconHover"] = !delegate.iconHoverPill.isHidden && delegate.iconHoverLabel.stringValue == "播放/暂停"
            && delegate.view.frame.contains(delegate.iconHoverPill.frame)
        delegate.updateIconHover(at: .zero)
        checks["iconHoverExit"] = delegate.iconHoverPill.isHidden
        delegate.descriptor?.playerBarShowCenterLabels = true
        delegate.layoutPlayer()
        hover(delegate.volumeButton)
        checks["rightIconHover"] = !delegate.iconHoverPill.isHidden && delegate.iconHoverLabel.stringValue == "音量"
            && delegate.view.frame.contains(delegate.iconHoverPill.frame)
        hover(toggle)
        checks["centerLabelsRestored"] = toggle.frame.width >= 48 && toggle.title == "弹幕"
            && !delegate.sleepTimerButton.title.isEmpty && delegate.chapterButton.title.hasPrefix("第一章")
            && delegate.iconHoverPill.isHidden
        delegate.cancelSleepTimer(showToast: false)
        delegate.descriptor = original
        delegate.descriptor?.playerBarCenterItems = ["quality", "volume"]
        delegate.descriptor?.playerBarRightItems = ["fullscreen", "danmaku_input", "pin"]
        delegate.layoutPlayer()
        checkDock("Custom")
        checks["customGroups"] = delegate.toolbar.arrangedSubviews == [delegate.qualityButton, delegate.volumeButton, delegate.volumeSlider]
            && delegate.primaryRightStack.arrangedSubviews == [delegate.fullScreenButton, delegate.danmakuInput,
                                                              delegate.danmakuSendButton, delegate.floatButton]
            && delegate.rateButton.isHidden && delegate.commentsButton.isHidden
        let wasMuted = delegate.player.isMuted
        delegate.volumeButton.performClick(nil)
        checks["movedVolumeClick"] = delegate.player.isMuted != wasMuted && slider.isMuted == delegate.player.isMuted
        delegate.volumeButton.performClick(nil)
        let midpoint = (delegate.primaryLeftStack.frame.maxX + delegate.primaryRightStack.frame.minX) / 2
        checks["centered"] = abs(delegate.toolbarScroll.frame.midX - midpoint) < 1 && delegate.toolbarScroll.layer?.mask == nil
        delegate.descriptor?.playerBarCenterItems = ["danmaku_input", "quality", "volume", "chapter", "rate",
            "subtitle", "episodes", "listen", "details", "comments", "rotate", "sleep_timer", "danmaku_toggle"]
        delegate.descriptor?.playerBarRightItems = ["pin", "fullscreen"]
        delegate.window.setContentSize(NSSize(width: 800, height: 480))
        delegate.layoutPlayer()
        checkDock("Overflow")
        let scroll = delegate.toolbarScroll
        scroll.contentView.scroll(to: NSPoint(x: 80, y: 0))
        scroll.reflectScrolledClipView(scroll.contentView)
        checks["overflow"] = !scroll.isHidden && delegate.toolbar.frame.width > scroll.frame.width
            && scroll.contentView.bounds.minX > 0 && scroll.layer?.mask is CAGradientLayer
        delegate.window.makeFirstResponder(delegate.danmakuInput)
        let focused = delegate.danmakuInput.currentEditor() != nil
        delegate.window.setContentSize(NSSize(width: 420, height: 260))
        delegate.layoutPlayer()
        checks["narrowCenter"] = scroll.isHidden && focused && delegate.danmakuInput.currentEditor() == nil
        delegate.descriptor?.playerBarCenterItems = []
        delegate.descriptor?.playerBarRightItems = []
        delegate.window.setContentSize(NSSize(width: 1280, height: 720))
        delegate.layoutPlayer()
        checks["emptyGroups"] = scroll.isHidden && delegate.primaryRightStack.isHidden && delegate.volumeButton.isHidden
        delegate.descriptor = original
        delegate.layoutPlayer()

        delegate.videoShot = VideoShotPayload(imageUrls: [""], indexSeconds: [0], xLen: 1, yLen: 1, xSize: 176, ySize: 99)
        delegate.updateHoverPreview(fraction: 0.5, windowPoint: NSPoint(x: 1250, y: 80), duration: 60)
        let before = delegate.hoverPreviewPill.frame
        let minimum = delegate.window.minSize
        delegate.window.minSize = .zero
        delegate.window.setContentSize(NSSize(width: 600, height: 200))
        delegate.layoutPlayer()
        let after = delegate.hoverPreviewPill.frame
        checks["thumbnailResize"] = !delegate.hoverPreviewPill.isHidden && after.maxX < before.maxX
            && delegate.view.frame.insetBy(dx: 12, dy: 8).contains(after)
            && after.maxY == delegate.view.frame.maxY - 8
        delegate.window.minSize = minimum
        delegate.videoShot = nil
        delegate.updateHoverPreview(fraction: 0.5, windowPoint: .zero, duration: 60)
        checks["textPreview"] = !delegate.hoverPreviewPill.isHidden
            && delegate.view.frame.insetBy(dx: 12, dy: 8).contains(delegate.hoverPreviewPill.frame)

        delegate.window.setContentSize(NSSize(width: 1180, height: 720))
        delegate.chapters = []
        delegate.subtitleTracks = []
        delegate.updateSubtitleButtonStyle()
        delegate.descriptor = Descriptor(videoUrl: "", danmakuAvailable: true, qualityQn: 80,
                                         qualityOptions: qualities, liveDanmakuUrl: "local")
        delegate.updateQualityMenu()
        delegate.descriptor?.playerUiStyle = "classic"
        delegate.descriptor?.classicBarItems = []
        delegate.descriptor?.classicBarShowLabels = false
        delegate.layoutPlayer()
        checks["classicLive"] = delegate.toolbar.arrangedSubviews == [delegate.liveRefreshButton, delegate.liveChatButton]
            && !delegate.liveRefreshButton.isHidden && !delegate.liveChatButton.isHidden
        delegate.descriptor?.playerUiStyle = "web"
        delegate.layoutPlayer()
        checkDock("Live")
        checks["liveChatLabel"] = delegate.liveChatButton.title == "实时弹幕"
        checks["liveChatLast"] = delegate.toolbar.arrangedSubviews.last === delegate.liveChatButton
        checks["liveCombination"] = !delegate.liveRefreshButton.isHidden && !delegate.liveChatButton.isHidden
            && !delegate.danmakuInput.isHidden && delegate.hoverPreviewPill.isHidden
        delegate.descriptor?.playerBarCenterItems = []
        delegate.descriptor?.playerBarShowCenterLabels = false
        delegate.layoutPlayer()
        hover(delegate.liveChatButton)
        checks["liveChatIcon"] = delegate.liveChatButton.title.isEmpty && !delegate.iconHoverPill.isHidden
            && delegate.iconHoverLabel.stringValue == "实时弹幕"
        delegate.toggleSystemControls(systemItem)
        checks["hideDockClearsIconHover"] = delegate.toolbarContainer.isHidden && delegate.iconHoverPill.isHidden
        delegate.toggleSystemControls(systemItem)
        checks["liveChatOnly"] = !delegate.toolbarScroll.isHidden && delegate.toolbar.arrangedSubviews == [delegate.liveChatButton]
        delegate.descriptor = Descriptor(videoUrl: "", bridgeUrl: "local", qualityOptions: qualities, audioOnly: true)
        delegate.isAudioOnlyMode = true
        delegate.updateListenOverlay()
        delegate.updateQualityMenu()
        checkDock("Audio")
        checks["audioCombination"] = !delegate.listenOverlay.isHidden && delegate.qualityButton.isHidden
            && !delegate.listenButton.isHidden && delegate.listenButton.title == "看视频"
            && !delegate.listenBackToVideoButton.isHidden
        let listenMin = delegate.window.minSize
        let listenSize = delegate.window.contentView!.bounds.size
        delegate.window.minSize = .zero
        for (w,h) in [(320,180), (420,260), (560,360), (420,640), (760,320), (960,540)] {
            delegate.window.setContentSize(NSSize(width: w, height: h))
            delegate.layoutPlayer()
            delegate.window.contentView?.layoutSubtreeIfNeeded()
            let overlay = delegate.listenOverlay
            delegate.updateListenProgress(now: 30, duration: 120)
            let slider = delegate.listenProgress
            let play = delegate.listenPlay
            func reachable(_ c: NSControl) -> Bool {
                let r = c.convert(c.bounds, to: overlay)
                let point = overlay.convert(NSPoint(x: r.midX, y: r.midY), to: overlay.superview)
                // AppKit may hit a private hosted child of NSSlider instead of the slider itself.
                guard let hit = overlay.hitTest(point) else { return false }
                return c.isEnabled && !c.isHiddenOrHasHiddenAncestor && c.target === delegate && c.action != nil
                    && overlay.bounds.contains(r) && r.minY > delegate.toolbarContainer.frame.maxY
                    && (hit === c || hit.isDescendant(of: c))
            }
            checks["listenOverlay\(w)x\(h)"] = reachable(slider) && reachable(play)
                && slider.frame.width >= 200 && slider.doubleValue == 0.25 && !slider.frame.intersects(play.frame)
                && delegate.listenCoverView.isHidden == (w <= 560 || h <= 360)
        }
        delegate.window.setContentSize(listenSize)
        delegate.window.minSize = listenMin
        delegate.layoutPlayer()
        delegate.descriptor = Descriptor(videoUrl: "", bridgeUrl: nil, audioOnly: true)
        delegate.updateListenOverlay()
        checks["offlineAudioHidesExit"] = !delegate.listenOverlay.isHidden && delegate.listenBackToVideoButton.isHidden
        delegate.descriptor = nil
        delegate.isAudioOnlyMode = false
        delegate.updateListenOverlay()

        var livePolicy = LiveBufferingPolicy()
        let lp1 = livePolicy.tick(now: 100.0, buffering: true, eligible: true) == .none
            && livePolicy.tick(now: 101.1, buffering: true, eligible: true) == .none
            && livePolicy.tick(now: 101.25, buffering: true, eligible: true) == .showBuffering
            && livePolicy.tick(now: 103.0, buffering: true, eligible: true) == .none
            && livePolicy.tick(now: 110.1, buffering: true, eligible: true) == .reconnect
            && !livePolicy.isBuffering
        let lp2 = livePolicy.tick(now: 200.0, buffering: true, eligible: true) == .none
            && livePolicy.tick(now: 201.5, buffering: false, eligible: true) == .none
            && !livePolicy.isBuffering
        checks["liveBufferingPolicy"] = lp1 && lp2

        let prevMinSize = delegate.window.minSize
        delegate.window.minSize = .zero
        delegate.descriptor = Descriptor(videoUrl: "", bridgeUrl: "local", danmakuAvailable: true, qualityOptions: qualities)
        delegate.window.setContentSize(NSSize(width: 320, height: 180))
        delegate.chromeHidden = true
        delegate.layoutPlayer()
        delegate.window.contentView?.layoutSubtreeIfNeeded()
        let compactHiddenInset = delegate.subtitleOverlay.bottomInset
        let compactFont = delegate.subtitleOverlay.currentPrimaryFontSize
        delegate.chromeHidden = false
        delegate.layoutPlayer()
        let compactShownInset = delegate.subtitleOverlay.bottomInset
        delegate.window.setContentSize(NSSize(width: 1180, height: 720))
        delegate.chromeHidden = true
        delegate.layoutPlayer()
        delegate.window.contentView?.layoutSubtreeIfNeeded()
        let normalHiddenInset = delegate.subtitleOverlay.bottomInset
        let normalFont = delegate.subtitleOverlay.currentPrimaryFontSize
        delegate.chromeHidden = false
        delegate.layoutPlayer()
        delegate.window.minSize = prevMinSize
        checks["compactSubtitleLayout"] = compactHiddenInset == 14 && compactShownInset >= 68
            && compactFont == 11 && normalHiddenInset == 30 && normalFont >= 16

        delegate.window.setContentSize(NSSize(width: 1920, height: 1080))
        delegate.layoutPlayer()
        checks["wideCenteredDock"] = delegate.toolbarContainer.frame.width <= 1180
            && abs(delegate.toolbarContainer.frame.midX - delegate.view.frame.midX) <= 1
        delegate.window.setContentSize(NSSize(width: 1180, height: 720))
        delegate.descriptor = nil
        delegate.layoutPlayer()
        delegate.setSleepTimer(minutes: 15)
        let sleepActive = delegate.sleepDeadline != nil && !delegate.sleepTimerButton.title.isEmpty
        delegate.cancelSleepTimer(showToast: false)
        checks["sleepTimerWorks"] = sleepActive && delegate.sleepDeadline == nil && delegate.sleepTimerButton.title == "定时"
        let filteredTicks = BiliProgressBarView.computeChapterTickPositions(marks: [0.0, 0.25, 0.251, 0.6, 1.0], width: 1000, minGap: 6.0)
        checks["chapterTickFiltering"] = filteredTicks.count == 2 && abs(filteredTicks[0] - 250) < 1 && abs(filteredTicks[1] - 600) < 1
        let wasLight = delegate.currentChromeIsLight
        delegate.togglePlayerTheme()
        let toggledLight = delegate.currentChromeIsLight
        delegate.togglePlayerTheme()
        checks["playerThemeToggleWorks"] = (toggledLight != wasLight) && (delegate.currentChromeIsLight == wasLight) && (delegate.playerThemeButton.image != nil)
        let tsView = TimestampTextView(text: "空降 01:23 和 1:02:35", maxSeconds: 7200, onSeek: nil)
        checks["timestampTextSafe"] = tsView.string.contains("01:23")
        for turn in 1...4 {
            delegate.rotatePicture()
            checks["rotation\(turn * 90)"] = delegate.rotatedVideo.quarterTurns == turn % 4
                && delegate.rotatedVideo.isHidden == (turn == 4)
        }
        for fullscreen in [false, true] {
            // Check window-sized and screen-sized layouts; real Space transitions remain a manual check.
            delegate.window.setContentSize(fullscreen ? NSSize(width: 1920, height: 1080) : NSSize(width: 1180, height: 720))
            delegate.picker = delegate.sidebar
            delegate.showChromeAndScheduleHide(); delegate.layoutPlayer()
            checkDock("Sidebar\(fullscreen)")
            checks["sidebarVisible\(fullscreen)"] = !delegate.sidebar.isHidden
            RunLoop.main.run(until: Date().addingTimeInterval(delegate.chromeHideDelay + 0.25))
            checks["idleHidden\(fullscreen)"] = delegate.chromeHidden && delegate.toolbar.isHidden
                && delegate.toolbarContainer.isHidden && !delegate.sidebar.isHidden && delegate.view.frame.minY == 0
                && !delegate.miniProgressBar.isHidden && delegate.miniProgressBar.frame.minY == 0
            delegate.showChromeAndScheduleHide()
            checks["activityRestores\(fullscreen)"] = !delegate.chromeHidden && !delegate.toolbar.isHidden
                && !delegate.toolbarContainer.isHidden && !delegate.sidebar.isHidden && delegate.view.frame.minY == 0
                && delegate.miniProgressBar.isHidden
            delegate.closePicker()
            checks["drawerClosed\(fullscreen)"] = delegate.sidebar.isHidden
                && abs(delegate.view.frame.width - delegate.window.contentView!.bounds.width) < 1
        }
        delegate.cleanup()
        let passed = checks.values.allSatisfy { $0 }
        let data = try! JSONSerialization.data(withJSONObject: ["passed": passed, "checks": checks], options: [.sortedKeys])
        print(String(decoding: data, as: UTF8.self))
        exit(passed ? 0 : 1)
    }
    let isHeadlessSelfTest = CommandLine.arguments.contains(where: { $0.hasPrefix("--self-test") && $0 != "--self-test-select" && $0 != "--self-test-full-list" })
    application.setActivationPolicy(isHeadlessSelfTest ? .prohibited : .regular)
    if !isHeadlessSelfTest { applyAppIcon() }
    application.delegate = delegate
    withExtendedLifetime((delegate, termSource)) { application.run() }
}
