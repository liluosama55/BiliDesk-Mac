import AppKit
import AVFoundation

struct SubtitleCue: Decodable {
    var from: Double
    var to: Double
    var content: String
}

struct SubtitleTrackSummary: Decodable {
    var lan: String
    var label: String
    var isAi: Bool
}

struct SubtitleListPayload: Decodable {
    var bvid: String
    var cid: Int64
    var hasLogin: Bool
    var tracks: [SubtitleTrackSummary]
}

struct SubtitleCuePayload: Decodable {
    var lan: String
    var label: String
    var cues: [SubtitleCue]
}

/// High-DPI native dual-subtitle overlay (primary + optional secondary bilingual track).
/// Works across HLS, preloaded DASH, single-stream MP4, and cached/offline playback.
@MainActor
final class SubtitleOverlay: NSView {
    static let compactHeightThreshold: CGFloat = 320
    static let normalMinBasePx: CGFloat = 16
    static let compactMinBasePx: CGFloat = 11
    static let maxBasePx: CGFloat = 40

    static func isCompact(videoHeight: CGFloat) -> Bool {
        videoHeight > 0 && videoHeight < compactHeightThreshold
    }

    static func computeBasePrimaryPx(videoHeight: CGFloat) -> CGFloat {
        guard videoHeight.isFinite, videoHeight > 0 else { return 21 }
        let minPx = isCompact(videoHeight: videoHeight) ? compactMinBasePx : normalMinBasePx
        return min(maxBasePx, max(minPx, round(videoHeight * 0.032)))
    }

    private let pill = NSView()
    private let stack = NSStackView()
    private let primaryLabel = NSTextField(wrappingLabelWithString: "")
    private let secondaryLabel = NSTextField(wrappingLabelWithString: "")
    private var bottomConstraint: NSLayoutConstraint!
    private var stackLeadingConstraint: NSLayoutConstraint!
    private var stackTrailingConstraint: NSLayoutConstraint!
    private var stackTopConstraint: NSLayoutConstraint!
    private var stackBottomConstraint: NSLayoutConstraint!
    private var lastAppliedHeight: CGFloat = -1
    var currentPrimaryFontSize: CGFloat { primaryLabel.font?.pointSize ?? 0 }

    // A prefix maximum lets the backward scan stop only when all earlier cues have ended.
    private struct Timeline {
        let cues: [SubtitleCue]
        let latestEnd: [Double]

        init(_ input: [SubtitleCue] = []) {
            let sorted = input.sorted { $0.from < $1.from }
            cues = sorted
            var end = -Double.infinity
            latestEnd = sorted.map { cue in
                end = max(end, cue.to)
                return end
            }
        }
    }

    private var primaryCues = Timeline()
    private var secondaryCues = Timeline()
    var visiblePillFrame: NSRect? { isHidden || pill.isHidden ? nil : pill.frame }
    private var lastPrimaryText = ""
    private var lastSecondaryText = ""

    var currentPrimaryCues: [SubtitleCue] { primaryCues.cues }

    var enabled = false {
        didSet {
            if !enabled {
                pill.isHidden = true
                lastPrimaryText = ""
                lastSecondaryText = ""
            }
            isHidden = !enabled
        }
    }

    var fontScale: CGFloat = 1.0 {
        didSet { applyTypography() }
    }

    var backgroundAlpha: CGFloat = 0.62 {
        didSet { applyPillStyle() }
    }

    var bottomInset: CGFloat = 32 {
        didSet {
            guard abs(oldValue - bottomInset) > 0.5 else { return }
            NSAnimationContext.runAnimationGroup { ctx in
                ctx.duration = 0.18
                ctx.allowsImplicitAnimation = true
                bottomConstraint.constant = -bottomInset
                layoutSubtreeIfNeeded()
            }
        }
    }

    override var isOpaque: Bool { false }
    override func hitTest(_ point: NSPoint) -> NSView? { nil }

    override init(frame frameRect: NSRect) {
        super.init(frame: frameRect)
        wantsLayer = true
        layer?.backgroundColor = NSColor.clear.cgColor
        autoresizingMask = [.width, .height]
        isHidden = true

        pill.wantsLayer = true
        pill.layer?.cornerRadius = 10
        pill.layer?.masksToBounds = true
        pill.translatesAutoresizingMaskIntoConstraints = false
        pill.isHidden = true

        stack.orientation = .vertical
        stack.alignment = .centerX
        stack.spacing = 4
        stack.translatesAutoresizingMaskIntoConstraints = false

        for label in [primaryLabel, secondaryLabel] {
            label.alignment = .center
            label.maximumNumberOfLines = 3
            label.lineBreakMode = .byWordWrapping
            label.isBezeled = false
            label.drawsBackground = false
            label.isEditable = false
            label.isSelectable = false
            label.setContentCompressionResistancePriority(.defaultHigh, for: .horizontal)
            label.setContentCompressionResistancePriority(.required, for: .vertical)
            stack.addArrangedSubview(label)
        }
        secondaryLabel.isHidden = true

        pill.addSubview(stack)
        addSubview(pill)

        bottomConstraint = pill.bottomAnchor.constraint(equalTo: bottomAnchor, constant: -bottomInset)
        stackLeadingConstraint = stack.leadingAnchor.constraint(equalTo: pill.leadingAnchor, constant: 16)
        stackTrailingConstraint = stack.trailingAnchor.constraint(equalTo: pill.trailingAnchor, constant: -16)
        stackTopConstraint = stack.topAnchor.constraint(equalTo: pill.topAnchor, constant: 8)
        stackBottomConstraint = stack.bottomAnchor.constraint(equalTo: pill.bottomAnchor, constant: -8)
        NSLayoutConstraint.activate([
            pill.centerXAnchor.constraint(equalTo: centerXAnchor),
            bottomConstraint,
            pill.widthAnchor.constraint(lessThanOrEqualTo: widthAnchor, multiplier: 0.84),
            stackLeadingConstraint,
            stackTrailingConstraint,
            stackTopConstraint,
            stackBottomConstraint
        ])

        applyTypography()
        applyPillStyle()
    }

    required init?(coder: NSCoder) { fatalError("init(coder:) is not supported") }

    func syncViewportHeight(_ height: CGFloat) {
        guard height.isFinite, height > 0, abs(height - lastAppliedHeight) > 0.5 else { return }
        lastAppliedHeight = height
        let compact = Self.isCompact(videoHeight: height)
        let hPad: CGFloat = compact ? 10 : 16
        let vPad: CGFloat = compact ? 4 : 8
        stackLeadingConstraint.constant = hPad
        stackTrailingConstraint.constant = -hPad
        stackTopConstraint.constant = vPad
        stackBottomConstraint.constant = -vPad
        stack.spacing = compact ? 2 : 4
        pill.layer?.cornerRadius = compact ? 8 : 10
        applyTypography(forHeight: height)
    }

    override func setFrameSize(_ newSize: NSSize) {
        super.setFrameSize(newSize)
        syncViewportHeight(newSize.height)
    }

    override func layout() {
        syncViewportHeight(bounds.height)
        let hPadTotal: CGFloat = Self.isCompact(videoHeight: bounds.height) ? 20 : 32
        let width = max(100, bounds.width * 0.84 - hPadTotal)
        for label in [primaryLabel, secondaryLabel] where label.preferredMaxLayoutWidth != width {
            label.preferredMaxLayoutWidth = width
            label.invalidateIntrinsicContentSize()
        }
        super.layout()
    }

    private func applyTypography(forHeight explicitHeight: CGFloat? = nil) {
        let h = explicitHeight ?? (lastAppliedHeight > 0 ? lastAppliedHeight : bounds.height)
        let compact = Self.isCompact(videoHeight: h)
        let baseUnscaled = Self.computeBasePrimaryPx(videoHeight: h)
        let minPrimary: CGFloat = compact ? 10 : 14
        let minSecondary: CGFloat = compact ? 9 : 12
        let basePrimary = max(minPrimary, round(baseUnscaled * fontScale))
        let baseSecondary = max(minSecondary, round(basePrimary * 0.785))
        let primaryFont = NSFont(name: "PingFangSC-Medium", size: basePrimary)
            ?? NSFont.systemFont(ofSize: basePrimary, weight: .medium)
        let secondaryFont = NSFont(name: "PingFangSC-Regular", size: baseSecondary)
            ?? NSFont.systemFont(ofSize: baseSecondary, weight: .regular)
        primaryLabel.font = primaryFont
        secondaryLabel.font = secondaryFont
        refreshAttributedLabels(primary: lastPrimaryText, secondary: lastSecondaryText)
    }

    private func applyPillStyle() {
        if backgroundAlpha <= 0.02 {
            pill.layer?.backgroundColor = NSColor.clear.cgColor
            pill.layer?.borderWidth = 0
        } else {
            pill.layer?.backgroundColor = NSColor(calibratedRed: 0.05, green: 0.06, blue: 0.09, alpha: backgroundAlpha).cgColor
            pill.layer?.borderWidth = 0.75
            pill.layer?.borderColor = NSColor.white.withAlphaComponent(0.14).cgColor
        }
        refreshAttributedLabels(primary: lastPrimaryText, secondary: lastSecondaryText)
    }

    func setPrimary(cues: [SubtitleCue]) {
        primaryCues = Timeline(cues)
        lastPrimaryText = "\u{0}" // force refresh
    }

    func setSecondary(cues: [SubtitleCue]) {
        secondaryCues = Timeline(cues)
        lastSecondaryText = "\u{0}"
    }

    func clear() {
        primaryCues = Timeline()
        secondaryCues = Timeline()
        lastPrimaryText = ""
        lastSecondaryText = ""
        pill.isHidden = true
    }

    func update(time: Double) {
        guard enabled, time.isFinite, time >= 0 else {
            lastPrimaryText = ""
            lastSecondaryText = ""
            if !pill.isHidden { pill.isHidden = true }
            return
        }
        let primary = activeText(in: primaryCues, at: time)
        let secondary = activeText(in: secondaryCues, at: time)
        guard primary != lastPrimaryText || secondary != lastSecondaryText else { return }
        lastPrimaryText = primary
        lastSecondaryText = secondary
        refreshAttributedLabels(primary: primary, secondary: secondary)
    }

    private func refreshAttributedLabels(primary: String, secondary: String) {
        let hasPrimary = !primary.isEmpty
        let hasSecondary = !secondary.isEmpty
        pill.isHidden = !enabled || (!hasPrimary && !hasSecondary)
        primaryLabel.isHidden = !hasPrimary
        secondaryLabel.isHidden = !hasSecondary
        if hasPrimary {
            primaryLabel.attributedStringValue = styled(
                primary,
                font: primaryLabel.font ?? .systemFont(ofSize: 21, weight: .medium),
                color: .white
            )
        }
        if hasSecondary {
            secondaryLabel.attributedStringValue = styled(
                secondary,
                font: secondaryLabel.font ?? .systemFont(ofSize: 16.5, weight: .regular),
                color: NSColor(calibratedRed: 0.96, green: 0.89, blue: 0.72, alpha: 0.96)
            )
        }
        primaryLabel.invalidateIntrinsicContentSize()
        secondaryLabel.invalidateIntrinsicContentSize()
        needsLayout = true
    }

    private func styled(_ text: String, font: NSFont, color: NSColor) -> NSAttributedString {
        let shadow = NSShadow()
        shadow.shadowOffset = NSSize(width: 0, height: -1)
        shadow.shadowBlurRadius = backgroundAlpha <= 0.02 ? 4.0 : 2.2
        shadow.shadowColor = NSColor.black.withAlphaComponent(backgroundAlpha <= 0.02 ? 0.95 : 0.75)

        let paragraph = NSMutableParagraphStyle()
        paragraph.alignment = .center
        paragraph.lineSpacing = 2

        var attrs: [NSAttributedString.Key: Any] = [
            .font: font,
            .foregroundColor: color,
            .shadow: shadow,
            .paragraphStyle: paragraph
        ]
        if backgroundAlpha <= 0.02 {
            attrs[.strokeColor] = NSColor.black.withAlphaComponent(0.88)
            attrs[.strokeWidth] = -2.5
        }
        return NSAttributedString(string: text, attributes: attrs)
    }

    private func activeText(in timeline: Timeline, at time: Double) -> String {
        let cues = timeline.cues
        guard !cues.isEmpty else { return "" }
        // Binary search for the last cue whose `from <= time`.
        var lo = 0
        var hi = cues.count - 1
        var idx = -1
        while lo <= hi {
            let mid = (lo + hi) >> 1
            if cues[mid].from <= time {
                idx = mid
                lo = mid + 1
            } else {
                hi = mid - 1
            }
        }
        guard idx >= 0 else { return "" }
        // Collect overlapping active cues around idx (usually 1).
        var lines: [String] = []
        var scan = idx
        while scan >= 0 && time < timeline.latestEnd[scan] {
            if cues[scan].from <= time && time < cues[scan].to {
                lines.append(cues[scan].content)
            }
            scan -= 1
        }
        if lines.isEmpty { return "" }
        return lines.reversed().joined(separator: "\n")
    }

    static func formatSrt(_ cues: [SubtitleCue]) -> String {
        let sorted = cues.sorted { $0.from < $1.from }
        var lines: [String] = []
        lines.reserveCapacity(sorted.count * 4)
        for (idx, cue) in sorted.enumerated() {
            let text = cue.content.trimmingCharacters(in: .whitespacesAndNewlines)
            if text.isEmpty { continue }
            lines.append("\(idx + 1)")
            lines.append("\(formatSrtTimestamp(cue.from)) --> \(formatSrtTimestamp(max(cue.from, cue.to)))")
            lines.append(text)
            lines.append("")
        }
        return lines.joined(separator: "\n")
    }

    static func formatTxt(_ cues: [SubtitleCue]) -> String {
        let sorted = cues.sorted { $0.from < $1.from }
        return sorted
            .map { $0.content.trimmingCharacters(in: .whitespacesAndNewlines) }
            .filter { !$0.isEmpty }
            .joined(separator: "\n")
    }

    private static func formatSrtTimestamp(_ seconds: Double) -> String {
        let totalMs = max(0, Int((seconds * 1000.0).rounded()))
        let ms = totalMs % 1000
        let totalSec = totalMs / 1000
        let s = totalSec % 60
        let m = (totalSec / 60) % 60
        let h = totalSec / 3600
        return String(format: "%02d:%02d:%02d,%03d", h, m, s, ms)
    }
}
