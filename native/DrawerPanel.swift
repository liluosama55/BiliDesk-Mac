import AppKit
import Foundation
import UniformTypeIdentifiers

private func adaptiveDrawerColor(light: NSColor, dark: NSColor) -> NSColor {
    NSColor(name: nil) { appearance in
        appearance.bestMatch(from: [.aqua, .darkAqua]) == .aqua ? light : dark
    }
}

private extension NSView {
    var isLightDrawerAppearance: Bool {
        effectiveAppearance.bestMatch(from: [.aqua, .darkAqua]) == .aqua
    }
}

private final class AdaptiveSurfaceView: NSView {
    var dynamicBackgroundColor: NSColor? { didSet { needsDisplay = true } }
    var dynamicBorderColor: NSColor? { didSet { needsDisplay = true } }

    override var wantsUpdateLayer: Bool { true }

    override func updateLayer() {
        effectiveAppearance.performAsCurrentDrawingAppearance {
            if let bg = dynamicBackgroundColor {
                layer?.backgroundColor = bg.cgColor
            }
            if let border = dynamicBorderColor {
                layer?.borderColor = border.cgColor
            }
        }
    }

    override func viewDidChangeEffectiveAppearance() {
        super.viewDidChangeEffectiveAppearance()
        needsDisplay = true
    }
}

/// Borderless pill button cell that geometrically centers its title horizontally and vertically
/// without Aqua push-button bezel/baseline offsets.
final class CenteredPillButtonCell: NSButtonCell {
    var horizontalPadding: CGFloat = 10
    var pillTextColor: NSColor = .white

    private func resolvedColor(in controlView: NSView?, alpha: CGFloat) -> NSColor {
        guard alpha < 0.999 else { return pillTextColor }
        var resolved = pillTextColor
        let appearance = controlView?.effectiveAppearance ?? NSApp?.effectiveAppearance
        let resolve = {
            if let srgb = self.pillTextColor.usingColorSpace(.sRGB) {
                resolved = srgb.withAlphaComponent(srgb.alphaComponent * alpha)
            }
        }
        if let appearance {
            appearance.performAsCurrentDrawingAppearance(resolve)
        } else {
            resolve()
        }
        return resolved
    }

    private func resolvedAttributedTitle(in controlView: NSView? = nil) -> NSAttributedString {
        let f = font ?? NSFont.systemFont(ofSize: 12, weight: .medium)
        let alpha: CGFloat = !isEnabled ? 0.45 : (isHighlighted ? 0.72 : 1.0)
        return NSAttributedString(string: title, attributes: [
            .font: f,
            .foregroundColor: resolvedColor(in: controlView, alpha: alpha)
        ])
    }

    override var cellSize: NSSize {
        let sz = resolvedAttributedTitle().size()
        return NSSize(width: ceil(sz.width) + horizontalPadding * 2, height: ceil(sz.height) + 6)
    }

    override func drawBezel(withFrame frame: NSRect, in controlView: NSView) {}

    override func drawInterior(withFrame cellFrame: NSRect, in controlView: NSView) {
        let attr = resolvedAttributedTitle(in: controlView)
        let sz = attr.size()
        let x = cellFrame.minX + round((cellFrame.width - sz.width) / 2.0)
        let y = cellFrame.minY + round((cellFrame.height - sz.height) / 2.0)
        attr.draw(at: NSPoint(x: x, y: y))
    }
}

@MainActor
@discardableResult
func configureCenteredPillButton(
    _ button: NSButton,
    title: String? = nil,
    font: NSFont,
    textColor: NSColor = .white,
    horizontalPadding: CGFloat = 10
) -> CenteredPillButtonCell {
    let cell = CenteredPillButtonCell(textCell: title ?? button.title)
    cell.font = font
    cell.pillTextColor = textColor
    cell.horizontalPadding = horizontalPadding
    cell.isBordered = false
    cell.setButtonType(.momentaryChange)
    cell.target = button.target
    cell.action = button.action
    cell.tag = button.tag
    cell.isEnabled = button.isEnabled
    button.cell = cell
    button.isBordered = false
    button.wantsLayer = true
    return cell
}

extension NSButton {
    func setPillTextColor(_ color: NSColor) {
        if let c = cell as? CenteredPillButtonCell {
            c.pillTextColor = color
            needsDisplay = true
        } else {
            contentTintColor = color
        }
    }
}

struct ReplyEmoteItem: Decodable {
    let text: String
    let url: String
    let size: Int
}

struct ReplyEmotePackage: Decodable {
    let id: Int
    let name: String
    let coverUrl: String
    let items: [ReplyEmoteItem]
}

struct ReplyEmotesResponse: Decodable {
    let ok: Bool
    let error: String?
    let packages: [ReplyEmotePackage]?
}

struct UploadedCommentPicture: Decodable {
    var img_src: String
    var img_width: Int
    var img_height: Int
    var img_size: Double
}

struct RelatedVideoItem: Decodable {
    var bvid: String
    var title: String
    var author: String
    var cover: String?
    var duration: String?
    var viewCountText: String?
}

struct DescSegmentItem: Decodable {
    let text: String
    let type: Int
    let bizId: Int64
}

struct VideoDetailPayload: Decodable {
    var bvid: String
    var aid: Int64
    var title: String
    var desc: String
    var descSegments: [DescSegmentItem]?
    var tags: [String]?
    var replyCount: Int64?
    var cover: String?
    var owner: String
    var ownerMid: Int64
    var ownerFace: String?
    var ownerFollower: Int64?
    var ownerLikes: Int64?
    var viewCount: Int64
    var likeCount: Int64
    var coinCount: Int64
    var favoriteCount: Int64
    var danmakuCount: Int64
    var pubdate: Int64
    var hasLogin: Bool
    var liked: Bool
    var isCoined: Bool?
    var userCoins: Int?
    var inWatchLater: Bool
    var followed: Bool
    var favorited: Bool
    var related: [RelatedVideoItem]
}

struct FavFolderItem: Decodable {
    var id: Int64
    var title: String
    var count: Int
    var hasVideo: Bool
}

struct CommentEmoteEntry: Decodable {
    var url: String
    var size: Int?
}

struct CommentEntry: Decodable {
    var rpid: Int64
    var mid: Int64?
    var parentRpid: Int64?
    var userName: String
    var userFace: String?
    var levelText: String
    var isUp: Bool
    var isPinned: Bool
    var canDelete: Bool?
    var rcTime: String
    var location: String
    var content: String
    var likeCount: Int
    var isLiked: Bool
    var isDisliked: Bool?
    var replyCount: Int
    var emotes: [String: CommentEmoteEntry]?
    var pictures: [String]?
    var atNameToMid: [String: Int64]?
    var replies: [CommentEntry]?
}

struct CommentsPagePayload: Decodable {
    var hasMore: Bool? = nil
    var aid: Int64
    var total: Int64
    var hasLogin: Bool
    var items: [CommentEntry]
}

struct RepliesPagePayload: Decodable {
    var items: [CommentEntry]
}

final class FlippedView: NSView {
    override var isFlipped: Bool { true }
}

/// Non-editable text view that highlights MM:SS / H:MM:SS timestamps as clickable seek links
/// and forwards scroll wheel events to the enclosing scroll view.
@MainActor
final class TimestampTextView: NSTextView, NSTextViewDelegate {
    var onSeek: ((Double, String) -> Void)?
    var onOpenSpace: ((Int64) -> Void)?
    private static let timeRegex = try? NSRegularExpression(pattern: "(?<![0-9:])(\\d{1,2})[：:](\\d{2})(?:[：:](\\d{2}))?(?![0-9:])")

    init(text: String, fontSize: CGFloat = 12.5, textColor: NSColor = .labelColor, maxSeconds: Double = .infinity, atNameToMid: [String: Int64]? = nil, onOpenSpace: ((Int64) -> Void)? = nil, onSeek: ((Double, String) -> Void)?) {
        self.onSeek = onSeek
        self.onOpenSpace = onOpenSpace
        super.init(frame: .zero, textContainer: nil)
        let container = NSTextContainer(size: NSSize(width: 280, height: CGFloat.greatestFiniteMagnitude))
        container.widthTracksTextView = true
        container.lineFragmentPadding = 0
        let layout = NSLayoutManager()
        let storage = NSTextStorage()
        storage.addLayoutManager(layout)
        layout.addTextContainer(container)
        self.replaceTextContainer(container)

        isEditable = false
        isSelectable = true
        drawsBackground = false
        isVerticallyResizable = true
        isHorizontallyResizable = false
        textContainerInset = .zero
        delegate = self
        linkTextAttributes = [
            .foregroundColor: adaptiveDrawerColor(
                light: NSColor(calibratedRed: 0.0, green: 0.45, blue: 0.85, alpha: 1.0),
                dark: NSColor(calibratedRed: 0.42, green: 0.78, blue: 1.0, alpha: 1.0)
            ),
            .cursor: NSCursor.pointingHand
        ]
        setRichText(text, fontSize: fontSize, textColor: textColor, maxSeconds: maxSeconds, atNameToMid: atNameToMid)
    }

    required init?(coder: NSCoder) { fatalError("init(coder:) is not supported") }

    func setRichText(_ text: String, fontSize: CGFloat, textColor: NSColor, maxSeconds: Double, atNameToMid: [String: Int64]? = nil) {
        let paragraph = NSMutableParagraphStyle()
        paragraph.lineSpacing = 3
        let font = NSFont.systemFont(ofSize: fontSize, weight: .regular)
        let attr = NSMutableAttributedString(string: text, attributes: [
            .font: font,
            .foregroundColor: textColor,
            .paragraphStyle: paragraph
        ])
        let ns = text as NSString
        let matches = Self.timeRegex?.matches(in: text, range: NSRange(location: 0, length: ns.length)) ?? []
        for m in matches {
            let p1 = Int(ns.substring(with: m.range(at: 1))) ?? -1
            let p2 = Int(ns.substring(with: m.range(at: 2))) ?? -1
            let hasThird = m.range(at: 3).location != NSNotFound
            let seconds: Double
            if hasThird {
                let p3 = Int(ns.substring(with: m.range(at: 3))) ?? -1
                guard p1 >= 0, p2 >= 0, p2 < 60, p3 >= 0, p3 < 60 else { continue }
                seconds = Double(p1 * 3600 + p2 * 60 + p3)
            } else {
                guard p1 >= 0, p2 >= 0, p2 < 60 else { continue }
                seconds = Double(p1 * 60 + p2)
            }
            if maxSeconds.isFinite && maxSeconds > 0 && seconds > maxSeconds { continue }
            let rawLabel = ns.substring(with: m.range).replacingOccurrences(of: "：", with: ":")
            if let encoded = rawLabel.addingPercentEncoding(withAllowedCharacters: .urlQueryAllowed),
               let url = URL(string: "bilidesk-seek://\(Int(seconds))?label=\(encoded)") {
                attr.addAttributes([
                    .link: url,
                    .font: NSFont.monospacedDigitSystemFont(ofSize: fontSize, weight: .medium)
                ], range: m.range)
            }
        }
        if let atMap = atNameToMid, !atMap.isEmpty {
            let sortedNames = atMap.keys.filter { !$0.isEmpty }.sorted { $0.count > $1.count }
            for uname in sortedNames {
                guard let mid = atMap[uname], mid > 0, let url = URL(string: "bilidesk-space://\(mid)") else { continue }
                let token = "@\(uname)"
                var searchLoc = 0
                while searchLoc < ns.length {
                    let r = ns.range(of: token, options: [], range: NSRange(location: searchLoc, length: ns.length - searchLoc))
                    if r.location == NSNotFound { break }
                    if attr.attribute(.link, at: r.location, effectiveRange: nil) == nil {
                        attr.addAttributes([
                            .link: url,
                            .font: NSFont.systemFont(ofSize: fontSize, weight: .medium)
                        ], range: r)
                    }
                    searchLoc = r.location + r.length
                }
            }
        }
        if let regex = try? NSRegularExpression(pattern: #"(?i)(?:(?:https?:)?//|(?:[\w-]+\.)*bilibili\.com/|(?:b23\.tv|bili2233\.cn)/)[a-z0-9._~:/?#@!$&'()*+=%\-]+|(?<![a-z0-9])(?:BV[a-z0-9]{10}|(?:av|cv|ep|ss)\d+)(?:\?p=\d+)?(?![a-z0-9])"#) {
            for match in regex.matches(in: text, range: NSRange(location: 0, length: ns.length)) {
                let value = ns.substring(with: match.range)
                attr.addAttribute(.link, value: "bilidesk-inline:" + value, range: match.range)
            }
        }
        textStorage?.setAttributedString(attr)
        invalidateIntrinsicContentSize()
    }

    // Parse the full string once, then give explicit desc_v2 links precedence.
    func highlightMentions(_ mentions: [(NSRange, Int64)]) {
        guard !mentions.isEmpty, let storage = textStorage else { return }
        let blue = linkTextAttributes?[.foregroundColor] as? NSColor ?? .linkColor
        linkTextAttributes = [.cursor: NSCursor.pointingHand]
        storage.enumerateAttribute(.link, in: NSRange(location: 0, length: storage.length)) { link, range, _ in
            if link != nil { storage.addAttribute(.foregroundColor, value: blue, range: range) }
        }
        let pink = NSColor(srgbRed: 251/255, green: 114/255, blue: 153/255, alpha: 1)
        for (range, mid) in mentions {
            storage.addAttributes([
                .link: "bilidesk-inline:https://space.bilibili.com/\(mid)",
                .foregroundColor: pink
            ], range: range)
        }
    }

    func applyEmotes(_ emotes: [String: CommentEmoteEntry], fontSize: CGFloat, loadImage: @escaping (String) async -> NSImage?) {
        guard !emotes.isEmpty, let storage = textStorage else { return }
        let full = storage.string as NSString
        guard full.length > 0 else { return }

        struct Hit { let range: NSRange; let url: String; let dim: CGFloat }
        var hits: [Hit] = []
        let keys = emotes.keys.sorted { $0.count > $1.count }
        for key in keys {
            guard !key.isEmpty, let entry = emotes[key], !entry.url.isEmpty else { continue }
            let dim: CGFloat = (entry.size ?? 1) >= 2 ? 32 : max(18, ceil(fontSize * 1.45))
            var searchLoc = 0
            while searchLoc < full.length {
                let r = full.range(of: key, options: [], range: NSRange(location: searchLoc, length: full.length - searchLoc))
                if r.location == NSNotFound { break }
                let overlaps = hits.contains { NSIntersectionRange($0.range, r).length > 0 }
                if !overlaps { hits.append(Hit(range: r, url: entry.url, dim: dim)) }
                searchLoc = r.location + r.length
            }
        }
        guard !hits.isEmpty else { return }

        let font = NSFont.systemFont(ofSize: fontSize, weight: .regular)
        var pendingByUrl: [String: [NSTextAttachment]] = [:]
        storage.beginEditing()
        for hit in hits.sorted(by: { $0.range.location > $1.range.location }) {
            let att = NSTextAttachment()
            let placeholder = NSImage(size: NSSize(width: hit.dim, height: hit.dim))
            att.image = placeholder
            let yOffset = round((font.capHeight - hit.dim) / 2)
            att.bounds = CGRect(x: 0, y: yOffset, width: hit.dim, height: hit.dim)
            let rep = NSMutableAttributedString(attachment: att)
            if let ps = storage.attribute(.paragraphStyle, at: hit.range.location, effectiveRange: nil) {
                rep.addAttribute(.paragraphStyle, value: ps, range: NSRange(location: 0, length: rep.length))
            }
            storage.replaceCharacters(in: hit.range, with: rep)
            pendingByUrl[hit.url, default: []].append(att)
        }
        storage.endEditing()
        invalidateIntrinsicContentSize()

        for (url, attachments) in pendingByUrl {
            Task { [weak self] in
                guard let img = await loadImage(url), let self, let storage = self.textStorage else { return }
                for att in attachments { att.image = img }
                self.layoutManager?.invalidateDisplay(forCharacterRange: NSRange(location: 0, length: storage.length))
                self.needsDisplay = true
                self.invalidateIntrinsicContentSize()
            }
        }
    }

    override var intrinsicContentSize: NSSize {
        guard let container = textContainer, let layout = layoutManager else { return super.intrinsicContentSize }
        layout.ensureLayout(for: container)
        let rect = layout.usedRect(for: container)
        return NSSize(width: NSView.noIntrinsicMetric, height: ceil(rect.height) + 2)
    }

    override func setFrameSize(_ newSize: NSSize) {
        let oldWidth = frame.width
        super.setFrameSize(newSize)
        if abs(oldWidth - newSize.width) > 0.5 {
            invalidateIntrinsicContentSize()
        }
    }

    override func scrollWheel(with event: NSEvent) {
        nextResponder?.scrollWheel(with: event)
    }

    func textView(_ textView: NSTextView, clickedOnLink link: Any, at charIndex: Int) -> Bool {
        let raw = (link as? URL)?.absoluteString ?? (link as? String ?? "")
        if raw.hasPrefix("bilidesk-inline:") {
            (NSApp.delegate as? PlayerApp)?.openInlineLink(String(raw.dropFirst("bilidesk-inline:".count)))
            return true
        }
        if let url = link as? URL, url.scheme == "bilidesk-seek", let host = url.host, let secs = Double(host) {
            let comps = URLComponents(url: url, resolvingAgainstBaseURL: false)
            let label = comps?.queryItems?.first(where: { $0.name == "label" })?.value ?? "\(Int(secs))s"
            onSeek?(secs, label)
            return true
        }
        if let url = link as? URL, url.scheme == "bilidesk-space", let host = url.host, let mid = Int64(host), mid > 0 {
            onOpenSpace?(mid)
            return true
        }
        return false
    }
}

func formatCompactCount(_ n: Int64) -> String {
    if n >= 100_000_000 { return String(format: "%.1f亿", Double(n) / 100_000_000.0) }
    if n >= 10_000 { return String(format: "%.1f万", Double(n) / 10_000.0) }
    return "\(max(0, n))"
}

func formatPubdate(_ ts: Int64) -> String {
    guard ts > 0 else { return "" }
    let f = DateFormatter()
    f.dateFormat = "yyyy-MM-dd"
    return f.string(from: Date(timeIntervalSince1970: TimeInterval(ts)))
}

@MainActor
final class RelatedRowButton: NSView {
    private let coverView = NSImageView()
    private let onClick: () -> Void
    private var loadTask: Task<Void, Never>?

    init(item: RelatedVideoItem, loader: @escaping (String) async -> NSImage?, onClick: @escaping () -> Void) {
        self.onClick = onClick
        super.init(frame: .zero)
        wantsLayer = true
        layer?.cornerRadius = 9
        layer?.backgroundColor = (isLightDrawerAppearance ? NSColor.black.withAlphaComponent(0.05) : NSColor.white.withAlphaComponent(0.05)).cgColor
        translatesAutoresizingMaskIntoConstraints = false

        coverView.wantsLayer = true
        coverView.layer?.cornerRadius = 6
        coverView.layer?.masksToBounds = true
        coverView.layer?.backgroundColor = NSColor(calibratedWhite: 0.2, alpha: 1).cgColor
        coverView.imageScaling = .scaleProportionallyUpOrDown
        coverView.translatesAutoresizingMaskIntoConstraints = false

        let duration = NSTextField(labelWithString: " " + (item.duration ?? "") + " ")
        duration.font = .monospacedDigitSystemFont(ofSize: 9.5, weight: .medium)
        duration.textColor = .white
        duration.drawsBackground = true
        duration.backgroundColor = NSColor.black.withAlphaComponent(0.72)
        duration.isHidden = (item.duration ?? "").isEmpty
        duration.translatesAutoresizingMaskIntoConstraints = false

        let title = NSTextField(wrappingLabelWithString: item.title)
        title.font = .systemFont(ofSize: 13, weight: .medium)
        title.textColor = .labelColor
        title.maximumNumberOfLines = 2
        title.lineBreakMode = .byTruncatingTail
        title.translatesAutoresizingMaskIntoConstraints = false

        let metaText = [item.author, (item.viewCountText ?? "").isEmpty ? nil : "\(item.viewCountText!) 播放"].compactMap { $0 }.joined(separator: " · ")
        let meta = NSTextField(labelWithString: metaText)
        meta.font = .systemFont(ofSize: 11)
        meta.textColor = .secondaryLabelColor
        meta.lineBreakMode = .byTruncatingTail
        meta.translatesAutoresizingMaskIntoConstraints = false

        addSubview(coverView); addSubview(duration); addSubview(title); addSubview(meta)
        NSLayoutConstraint.activate([
            heightAnchor.constraint(equalToConstant: 86),
            coverView.leadingAnchor.constraint(equalTo: leadingAnchor, constant: 8),
            coverView.centerYAnchor.constraint(equalTo: centerYAnchor),
            coverView.widthAnchor.constraint(equalToConstant: 128),
            coverView.heightAnchor.constraint(equalToConstant: 72),
            duration.trailingAnchor.constraint(equalTo: coverView.trailingAnchor, constant: -3),
            duration.bottomAnchor.constraint(equalTo: coverView.bottomAnchor, constant: -3),
            title.leadingAnchor.constraint(equalTo: coverView.trailingAnchor, constant: 10),
            title.trailingAnchor.constraint(equalTo: trailingAnchor, constant: -8),
            title.topAnchor.constraint(equalTo: coverView.topAnchor, constant: 1),
            title.heightAnchor.constraint(lessThanOrEqualToConstant: 38),
            meta.leadingAnchor.constraint(equalTo: title.leadingAnchor),
            meta.trailingAnchor.constraint(equalTo: title.trailingAnchor),
            meta.bottomAnchor.constraint(equalTo: coverView.bottomAnchor, constant: -1)
        ])

        if let raw = item.cover, !raw.isEmpty {
            loadTask = Task { [weak self] in
                let img = await loader(raw)
                guard !Task.isCancelled, let self, let img else { return }
                self.coverView.image = img
            }
        }
    }

    required init?(coder: NSCoder) { fatalError("init(coder:) is not supported") }
    deinit { loadTask?.cancel() }

    override func viewDidChangeEffectiveAppearance() {
        super.viewDidChangeEffectiveAppearance()
        layer?.backgroundColor = (isLightDrawerAppearance ? NSColor.black.withAlphaComponent(0.05) : NSColor.white.withAlphaComponent(0.05)).cgColor
    }

    override func mouseDown(with event: NSEvent) {
        onClick()
    }
}

@MainActor
private final class DrawerScrollView: NSScrollView {
    private var savedOrigin = NSPoint.zero

    func setPanelVisible(_ visible: Bool) {
        if visible {
            documentView?.layoutSubtreeIfNeeded()
            contentView.scroll(to: savedOrigin)
            reflectScrolledClipView(contentView)
        } else {
            savedOrigin = contentView.bounds.origin
        }
    }

    func resetPosition() {
        savedOrigin = .zero
        setPanelVisible(true)
    }
}

final class DetailPanelView: NSView {
    private let scroll = DrawerScrollView()

    func setVisible(_ visible: Bool) {
        guard isHidden == visible else { return }
        isHidden = !visible
        scroll.setPanelVisible(visible)
    }

    private let content = FlippedView()
    private let stack = NSStackView()
    private let loadingLabel = NSTextField(labelWithString: "正在加载视频简介…")
    private var detail: VideoDetailPayload?
    private var onlineViewersText: String?
    private weak var statsLabelRef: NSTextField?
    var onShowEpisodes: (() -> Void)?
    private var descExpanded = false
    private var avatarTask: Task<Void, Never>?

    var loadImage: ((String) async -> NSImage?)!
    var loadFullImage: ((String) async -> NSImage?)?
    var onInteract: ((String, [String: Any]) async throws -> Void)!
    var onFetchFavFolders: (() async throws -> [FavFolderItem])!
    var onPlayBvid: ((String) -> Void)!
    var onOpenSpace: ((Int64) -> Void)?
    var onSeek: ((Double, String) -> Void)!
    var onToast: ((String) -> Void)!
    var maxDurationSeconds: Double = .infinity

    func setOnlineViewers(_ text: String?) {
        let trimmed = text?.trimmingCharacters(in: .whitespacesAndNewlines)
        onlineViewersText = (trimmed?.isEmpty == false) ? trimmed : nil
        if let d = detail {
            statsLabelRef?.stringValue = buildStatsString(d)
        }
    }

    private func buildStatsString(_ d: VideoDetailPayload) -> String {
        var parts: [String] = [
            "\(formatCompactCount(d.viewCount)) 播放",
            "\(formatCompactCount(d.danmakuCount)) 弹幕",
            formatPubdate(d.pubdate)
        ]
        if let online = onlineViewersText, !online.isEmpty {
            parts.append("\(online) 人正在看")
        }
        parts.append(d.bvid)
        return parts.filter { !$0.isEmpty }.joined(separator: "  ·  ")
    }

    override init(frame frameRect: NSRect) {
        super.init(frame: frameRect)
        translatesAutoresizingMaskIntoConstraints = false

        scroll.hasVerticalScroller = true
        scroll.drawsBackground = false
        scroll.borderType = .noBorder
        scroll.translatesAutoresizingMaskIntoConstraints = false

        content.translatesAutoresizingMaskIntoConstraints = false
        stack.orientation = .vertical
        stack.alignment = .leading
        stack.spacing = 12
        stack.translatesAutoresizingMaskIntoConstraints = false

        content.addSubview(stack)
        scroll.documentView = content
        addSubview(scroll)

        loadingLabel.font = .systemFont(ofSize: 12.5)
        loadingLabel.textColor = .secondaryLabelColor
        stack.addArrangedSubview(loadingLabel)

        NSLayoutConstraint.activate([
            scroll.topAnchor.constraint(equalTo: topAnchor),
            scroll.leadingAnchor.constraint(equalTo: leadingAnchor),
            scroll.trailingAnchor.constraint(equalTo: trailingAnchor),
            scroll.bottomAnchor.constraint(equalTo: bottomAnchor),
            content.topAnchor.constraint(equalTo: scroll.contentView.topAnchor),
            content.leadingAnchor.constraint(equalTo: scroll.contentView.leadingAnchor),
            content.trailingAnchor.constraint(equalTo: scroll.contentView.trailingAnchor),
            content.widthAnchor.constraint(equalTo: scroll.widthAnchor),
            stack.topAnchor.constraint(equalTo: content.topAnchor, constant: 8),
            stack.leadingAnchor.constraint(equalTo: content.leadingAnchor, constant: 12),
            stack.trailingAnchor.constraint(equalTo: content.trailingAnchor, constant: -12),
            stack.bottomAnchor.constraint(equalTo: content.bottomAnchor, constant: -18)
        ])
    }

    required init?(coder: NSCoder) { fatalError("init(coder:) is not supported") }
    deinit { avatarTask?.cancel() }

    override func viewDidChangeEffectiveAppearance() {
        super.viewDidChangeEffectiveAppearance()
        if detail != nil { rebuild() }
    }

    func showLoading(_ text: String = "正在加载视频简介…") {
        detail = nil
        avatarTask?.cancel()
        for v in stack.arrangedSubviews { stack.removeArrangedSubview(v); v.removeFromSuperview() }
        loadingLabel.stringValue = text
        stack.addArrangedSubview(loadingLabel)
    }

    func render(_ payload: VideoDetailPayload) {
        detail = payload
        descExpanded = false
        relatedExpanded = false
        rebuild()
        scroll.resetPosition()
    }

    private func rebuild() {
        guard let d = detail else { return }
        avatarTask?.cancel()
        for v in stack.arrangedSubviews { stack.removeArrangedSubview(v); v.removeFromSuperview() }

        let pink = NSColor(calibratedRed: 0.984, green: 0.447, blue: 0.600, alpha: 1)

        let isLight = isLightDrawerAppearance
        let surfaceBg = (isLight ? NSColor.black.withAlphaComponent(0.06) : NSColor.white.withAlphaComponent(0.08)).cgColor
        let subtleBg = (isLight ? NSColor.black.withAlphaComponent(0.08) : NSColor.white.withAlphaComponent(0.14)).cgColor

        // 1. UP 主信息行
        let upRow = NSView()
        upRow.translatesAutoresizingMaskIntoConstraints = false
        let avatar = NSImageView()
        avatar.wantsLayer = true
        avatar.layer?.cornerRadius = 18
        avatar.layer?.masksToBounds = true
        avatar.layer?.backgroundColor = (isLight ? NSColor.black.withAlphaComponent(0.08) : NSColor.white.withAlphaComponent(0.12)).cgColor
        avatar.imageScaling = .scaleProportionallyUpOrDown
        avatar.translatesAutoresizingMaskIntoConstraints = false
        if let face = d.ownerFace, !face.isEmpty {
            avatarTask = Task { [weak avatar, weak self] in
                guard let self, let img = await self.loadImage(face) else { return }
                avatar?.image = img
            }
        }
        let upName = NSTextField(labelWithString: d.owner)
        upName.font = .systemFont(ofSize: 13.5, weight: .semibold)
        upName.textColor = .labelColor
        upName.lineBreakMode = .byTruncatingTail
        upName.translatesAutoresizingMaskIntoConstraints = false
        if d.ownerMid > 0 {
            let tip = "点击查看 \(d.owner) 的主页"
            avatar.toolTip = tip
            upName.toolTip = tip
            let mid = d.ownerMid
            let avatarTap = NSClickGestureRecognizer(target: ClosureTarget.attach(to: avatar) { [weak self] in self?.onOpenSpace?(mid) }, action: #selector(ClosureTarget.invoke))
            avatar.addGestureRecognizer(avatarTap)
            let nameTap = NSClickGestureRecognizer(target: ClosureTarget.attach(to: upName) { [weak self] in self?.onOpenSpace?(mid) }, action: #selector(ClosureTarget.invoke))
            upName.addGestureRecognizer(nameTap)
        }

        let followBtn = NSButton(title: d.followed ? "已关注" : "+ 关注", target: self, action: #selector(toggleFollow))
        configureCenteredPillButton(
            followBtn,
            font: .systemFont(ofSize: 11.5, weight: .semibold),
            textColor: d.followed ? .labelColor : .white,
            horizontalPadding: 12)
        followBtn.layer?.cornerRadius = 12
        followBtn.layer?.backgroundColor = d.followed ? subtleBg : pink.cgColor
        followBtn.translatesAutoresizingMaskIntoConstraints = false

        var upStatsParts: [String] = []
        if let f = d.ownerFollower, f > 0 { upStatsParts.append("\(formatCompactCount(f)) 粉丝") }
        if let l = d.ownerLikes, l > 0 { upStatsParts.append("\(formatCompactCount(l)) 获赞") }
        let upSub = NSTextField(labelWithString: upStatsParts.joined(separator: " · "))
        upSub.font = .systemFont(ofSize: 10.5)
        upSub.textColor = .secondaryLabelColor
        upSub.lineBreakMode = .byTruncatingTail
        upSub.isHidden = upStatsParts.isEmpty
        upSub.translatesAutoresizingMaskIntoConstraints = false

        let upTextStack = NSStackView(views: upStatsParts.isEmpty ? [upName] : [upName, upSub])
        upTextStack.orientation = .vertical
        upTextStack.alignment = .leading
        upTextStack.spacing = 1.5
        upTextStack.translatesAutoresizingMaskIntoConstraints = false

        upRow.addSubview(avatar); upRow.addSubview(upTextStack); upRow.addSubview(followBtn)
        NSLayoutConstraint.activate([
            upRow.heightAnchor.constraint(equalToConstant: 42),
            avatar.leadingAnchor.constraint(equalTo: upRow.leadingAnchor),
            avatar.centerYAnchor.constraint(equalTo: upRow.centerYAnchor),
            avatar.widthAnchor.constraint(equalToConstant: 36),
            avatar.heightAnchor.constraint(equalToConstant: 36),
            upTextStack.leadingAnchor.constraint(equalTo: avatar.trailingAnchor, constant: 10),
            upTextStack.trailingAnchor.constraint(lessThanOrEqualTo: followBtn.leadingAnchor, constant: -8),
            upTextStack.centerYAnchor.constraint(equalTo: upRow.centerYAnchor),
            followBtn.trailingAnchor.constraint(equalTo: upRow.trailingAnchor),
            followBtn.centerYAnchor.constraint(equalTo: upRow.centerYAnchor),
            followBtn.widthAnchor.constraint(greaterThanOrEqualToConstant: 64),
            followBtn.heightAnchor.constraint(equalToConstant: 26)
        ])
        stack.addArrangedSubview(upRow)
        upRow.widthAnchor.constraint(equalTo: stack.widthAnchor).isActive = true

        // 2. 标题与统计
        let titleLabel = NSTextField(wrappingLabelWithString: d.title)
        titleLabel.font = .systemFont(ofSize: 15, weight: .semibold)
        titleLabel.textColor = .labelColor
        titleLabel.translatesAutoresizingMaskIntoConstraints = false
        stack.addArrangedSubview(titleLabel)
        titleLabel.widthAnchor.constraint(equalTo: stack.widthAnchor).isActive = true

        let statsLabel = NSTextField(labelWithString: buildStatsString(d))
        statsLabel.font = .systemFont(ofSize: 11)
        statsLabel.textColor = .secondaryLabelColor
        statsLabel.lineBreakMode = .byTruncatingTail
        statsLabelRef = statsLabel
        stack.addArrangedSubview(statsLabel)

        // 3. 官方 App 风格 4 格互动栏
        let actionBar = NSStackView()
        actionBar.orientation = .horizontal
        actionBar.distribution = .fillEqually
        actionBar.spacing = 6
        actionBar.translatesAutoresizingMaskIntoConstraints = false

        final class PassThroughStackView: NSStackView {
            override func hitTest(_ point: NSPoint) -> NSView? { nil }
        }

        func makeActionBtn(symbol: String, title: String, active: Bool, action: Selector) -> NSButton {
            let b = NSButton(title: "", target: self, action: action)
            b.isBordered = false
            b.wantsLayer = true
            b.layer?.cornerRadius = 10
            b.layer?.backgroundColor = active ? pink.withAlphaComponent(0.22).cgColor : surfaceBg
            b.translatesAutoresizingMaskIntoConstraints = false
            b.heightAnchor.constraint(equalToConstant: 48).isActive = true
            b.setAccessibilityLabel(title)

            let tint = active ? pink : NSColor.labelColor
            let contentStack = PassThroughStackView()
            contentStack.orientation = .vertical
            contentStack.alignment = .centerX
            contentStack.spacing = 3
            contentStack.translatesAutoresizingMaskIntoConstraints = false

            if let img = NSImage(systemSymbolName: symbol, accessibilityDescription: title)?
                .withSymbolConfiguration(.init(pointSize: 13.5, weight: .medium)) {
                let iv = NSImageView(image: img)
                iv.contentTintColor = tint
                contentStack.addArrangedSubview(iv)
            }
            let lbl = NSTextField(labelWithString: title)
            lbl.font = .systemFont(ofSize: 11.5, weight: .medium)
            lbl.textColor = tint
            lbl.alignment = .center
            lbl.lineBreakMode = .byTruncatingTail
            contentStack.addArrangedSubview(lbl)

            b.addSubview(contentStack)
            NSLayoutConstraint.activate([
                contentStack.centerXAnchor.constraint(equalTo: b.centerXAnchor),
                contentStack.centerYAnchor.constraint(equalTo: b.centerYAnchor),
                contentStack.leadingAnchor.constraint(greaterThanOrEqualTo: b.leadingAnchor, constant: 4),
                contentStack.trailingAnchor.constraint(lessThanOrEqualTo: b.trailingAnchor, constant: -4)
            ])
            return b
        }

        let likeBtn = makeActionBtn(symbol: d.liked ? "hand.thumbsup.fill" : "hand.thumbsup", title: formatCompactCount(d.likeCount), active: d.liked, action: #selector(toggleLike))
        likeBtn.toolTip = "点赞（长按一键三连 · 快捷键 L）"
        let longPress = NSPressGestureRecognizer(target: self, action: #selector(handleLikeLongPress(_:)))
        longPress.minimumPressDuration = 0.55
        likeBtn.addGestureRecognizer(longPress)
        actionBar.addArrangedSubview(likeBtn)
        let coined = d.isCoined == true
        actionBar.addArrangedSubview(makeActionBtn(symbol: coined ? "yensign.circle.fill" : "yensign.circle", title: formatCompactCount(d.coinCount), active: coined, action: #selector(showCoinMenu(_:))))
        actionBar.addArrangedSubview(makeActionBtn(symbol: d.favorited ? "star.fill" : "star", title: formatCompactCount(d.favoriteCount), active: d.favorited, action: #selector(showFavMenu(_:))))
        actionBar.addArrangedSubview(makeActionBtn(symbol: d.inWatchLater ? "clock.badge.checkmark" : "clock.badge.plus", title: d.inWatchLater ? "已加入" : "稍后再看", active: d.inWatchLater, action: #selector(toggleWatchLater)))
        let dlBtn = makeActionBtn(symbol: "arrow.down.circle", title: "下载", active: false, action: #selector(triggerDownload))
        dlBtn.toolTip = "打开下载管理并导出标准 MP4"
        actionBar.addArrangedSubview(dlBtn)
        let shareBtn = makeActionBtn(symbol: "square.and.arrow.up", title: "分享", active: false, action: #selector(shareVideoLink))
        shareBtn.toolTip = "复制视频链接"
        actionBar.addArrangedSubview(shareBtn)

        stack.addArrangedSubview(actionBar)
        actionBar.widthAnchor.constraint(equalTo: stack.widthAnchor).isActive = true

        var body = ""
        var mentions: [(NSRange, Int64)] = []
        for segment in d.descSegments ?? [] {
            if segment.type == 2 && !segment.text.isEmpty {
                let name = segment.text.hasPrefix("@") ? segment.text : "@" + segment.text
                if segment.bizId > 0 {
                    mentions.append((NSRange(location: body.utf16.count, length: name.utf16.count), segment.bizId))
                }
                body += name
            } else {
                body += segment.text
            }
        }
        if body.isEmpty { body = d.desc.trimmingCharacters(in: .whitespacesAndNewlines) }
        if body == "-" { body = "" }
        let tags = (d.tags ?? []).filter { !$0.isEmpty }.map { "#" + $0 }.joined(separator: "  ")
        if !tags.isEmpty { body += (body.isEmpty ? "" : "\n\n") + tags }

        if !body.isEmpty {
            let label = tags.isEmpty ? "简介" : "简介与标签"
            let toggle = NSButton(title: (descExpanded ? "收起" : "展开") + label,
                                  target: self, action: #selector(toggleDescExpand))
            toggle.isBordered = false
            toggle.font = .systemFont(ofSize: 13, weight: .medium)
            toggle.contentTintColor = pink
            stack.addArrangedSubview(toggle)
            toggle.heightAnchor.constraint(equalToConstant: 32).isActive = true
            if descExpanded {
                let text = TimestampTextView(text: body, fontSize: 13, maxSeconds: maxDurationSeconds, onSeek: onSeek)
                text.highlightMentions(mentions)
                text.translatesAutoresizingMaskIntoConstraints = false
                stack.addArrangedSubview(text)
                text.widthAnchor.constraint(equalTo: stack.widthAnchor).isActive = true
            }
        }

        let entry = NSButton(title: "", target: self, action: #selector(showEpisodes))
        entry.isBordered = false
        entry.wantsLayer = true
        entry.layer?.cornerRadius = 10
        entry.layer?.backgroundColor = surfaceBg
        let caption = NSTextField(wrappingLabelWithString: "合集 / 选集 / 播放顺序  ›")
        caption.font = .systemFont(ofSize: 15, weight: .semibold)
        caption.textColor = .labelColor
        caption.translatesAutoresizingMaskIntoConstraints = false
        entry.setAccessibilityLabel(caption.stringValue)
        let passthrough = PassThroughStackView()
        passthrough.translatesAutoresizingMaskIntoConstraints = false
        passthrough.addArrangedSubview(caption)
        entry.addSubview(passthrough)
        stack.addArrangedSubview(entry)
        NSLayoutConstraint.activate([
            entry.widthAnchor.constraint(equalTo: stack.widthAnchor),
            passthrough.leadingAnchor.constraint(equalTo: entry.leadingAnchor, constant: 14),
            passthrough.trailingAnchor.constraint(equalTo: entry.trailingAnchor, constant: -14),
            passthrough.topAnchor.constraint(equalTo: entry.topAnchor, constant: 14),
            passthrough.bottomAnchor.constraint(equalTo: entry.bottomAnchor, constant: -14)
        ])

        // 5. 相关推荐（最多 40 条，默认展开前 5 条 + 一键展开剩余）
        if !d.related.isEmpty {
            let relHeader = NSTextField(labelWithString: "相关推荐（\(d.related.count)）")
            relHeader.font = .systemFont(ofSize: 13.5, weight: .semibold)
            relHeader.textColor = .labelColor
            stack.addArrangedSubview(relHeader)

            let initialCount = relatedExpanded ? d.related.count : min(5, d.related.count)
            for item in d.related.prefix(initialCount) {
                let row = RelatedRowButton(item: item, loader: loadImage) { [weak self] in
                    self?.onPlayBvid(item.bvid)
                }
                stack.addArrangedSubview(row)
                row.widthAnchor.constraint(equalTo: stack.widthAnchor).isActive = true
            }
            if !relatedExpanded && d.related.count > 5 {
                let moreRel = NSButton(title: "展开全部 \(d.related.count) 条相关推荐 ▾", target: self, action: #selector(expandRelated))
                moreRel.isBordered = false
                moreRel.font = .systemFont(ofSize: 12, weight: .medium)
                moreRel.contentTintColor = pink
                stack.addArrangedSubview(moreRel)
            }
        }
    }

    private var relatedExpanded = false

    @objc private func showEpisodes() { onShowEpisodes?() }

    @objc private func expandRelated() {
        relatedExpanded = true
        rebuild()
    }

    func triggerQuickLike() {
        toggleLike()
    }

    @objc private func triggerDownload() {
        Task {
            do {
                try await onInteract("download", [:])
                onToast("已在主程序打开下载管理")
            } catch { onToast(error.localizedDescription) }
        }
    }

    @objc private func toggleDescExpand() {
        descExpanded.toggle()
        rebuild()
    }

    @objc private func toggleFollow() {
        guard let d = detail else { return }
        let target = !d.followed
        Task {
            do {
                try await onInteract("follow", ["value": target])
                detail?.followed = target
                rebuild()
                onToast(target ? "已关注 \(d.owner)" : "已取消关注")
            } catch { onToast(error.localizedDescription) }
        }
    }

    @objc private func toggleLike() {
        guard let d = detail else { return }
        let target = !d.liked
        Task {
            do {
                try await onInteract("like", ["value": target])
                detail?.liked = target
                detail?.likeCount += target ? 1 : -1
                rebuild()
                onToast(target ? "已点赞" : "已取消点赞")
            } catch { onToast(error.localizedDescription) }
        }
    }

    @objc private func toggleWatchLater() {
        guard let d = detail else { return }
        let target = !d.inWatchLater
        Task {
            do {
                try await onInteract("watchlater", ["value": target])
                detail?.inWatchLater = target
                rebuild()
                onToast(target ? "已加入稍后再看" : "已移出稍后再看")
            } catch { onToast(error.localizedDescription) }
        }
    }

    @objc private func handleLikeLongPress(_ gr: NSPressGestureRecognizer) {
        guard gr.state == .began else { return }
        triggerTriple()
    }

    private func triggerTriple() {
        guard detail != nil else { return }
        onToast("正在一键三连…")
        Task {
            do {
                try await onInteract("triple", [:])
                if detail?.liked == false { detail?.liked = true; detail?.likeCount += 1 }
                detail?.coinCount += 2
                if detail?.favorited == false { detail?.favorited = true; detail?.favoriteCount += 1 }
                rebuild()
                onToast("一键三连成功！点赞 + 投币 + 收藏")
            } catch { onToast("一键三连失败：\(error.localizedDescription)") }
        }
    }

    @objc private func shareVideoLink() {
        guard let bvid = detail?.bvid, !bvid.isEmpty else { return }
        let url = "https://www.bilibili.com/video/\(bvid)"
        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString(url, forType: .string)
        onToast("已复制视频链接：\(url)")
    }

    @objc private func showCoinMenu(_ sender: NSButton) {
        let menu = NSMenu()
        for (title, tag) in [("投 1 枚硬币", 1), ("投 2 枚硬币", 2), ("投 1 枚硬币（同时点赞）", 11), ("投 2 枚硬币（同时点赞）", 12)] {
            let item = NSMenuItem(title: title, action: #selector(sendCoin(_:)), keyEquivalent: "")
            item.target = self; item.tag = tag
            menu.addItem(item)
        }
        menu.popUp(positioning: nil, at: NSPoint(x: 0, y: sender.bounds.height + 4), in: sender)
    }

    @objc private func sendCoin(_ sender: NSMenuItem) {
        let alsoLike = sender.tag >= 10
        let count = alsoLike ? sender.tag - 10 : sender.tag
        Task {
            do {
                try await onInteract("coin", ["count": count, "alsoLike": alsoLike])
                detail?.coinCount += Int64(count)
                detail?.isCoined = true
                if alsoLike && detail?.liked == false { detail?.liked = true; detail?.likeCount += 1 }
                rebuild()
                onToast(alsoLike ? "已投 \(count) 枚硬币并点赞" : "已投 \(count) 枚硬币")
            } catch { onToast(error.localizedDescription) }
        }
    }

    @objc private func showFavMenu(_ sender: NSButton) {
        Task {
            do {
                let folders = try await onFetchFavFolders()
                let menu = NSMenu()
                for folder in folders {
                    let item = NSMenuItem(title: "\(folder.title)（\(folder.count)）", action: #selector(toggleFavFolder(_:)), keyEquivalent: "")
                    item.target = self
                    item.state = folder.hasVideo ? .on : .off
                    item.representedObject = folder
                    menu.addItem(item)
                }
                if menu.items.isEmpty {
                    let empty = NSMenuItem(title: "暂无收藏夹", action: nil, keyEquivalent: "")
                    empty.isEnabled = false
                    menu.addItem(empty)
                }
                menu.popUp(positioning: nil, at: NSPoint(x: 0, y: sender.bounds.height + 4), in: sender)
            } catch { onToast(error.localizedDescription) }
        }
    }

    @objc private func toggleFavFolder(_ sender: NSMenuItem) {
        guard let folder = sender.representedObject as? FavFolderItem else { return }
        let target = !folder.hasVideo
        Task {
            do {
                try await onInteract("favorite", ["folderId": folder.id, "value": target])
                let updated = (try? await onFetchFavFolders()) ?? []
                let anyFav = updated.isEmpty ? target : updated.contains(where: { $0.hasVideo })
                let wasFav = detail?.favorited ?? false
                detail?.favorited = anyFav
                if anyFav && !wasFav { detail?.favoriteCount += 1 }
                else if !anyFav && wasFav {
                    let nextCount = max(0, (detail?.favoriteCount ?? 1) - 1)
                    detail?.favoriteCount = nextCount
                }
                rebuild()
                onToast(target ? "已收藏到「\(folder.title)」" : "已从「\(folder.title)」移出")
            } catch { onToast(error.localizedDescription) }
        }
    }
}

@MainActor
// Track the stationary envelope, never the sliding buttons. Only the
// exposed strip accepts clicks while closed.
private final class CommentHandle: NSView {
    let write = NSButton(title: "写评论", target: nil, action: nil)
    let top = NSButton(title: "回到顶部", target: nil, action: nil)
    private let tray = NSView(frame: NSRect(x: 86, y: 2, width: 90, height: 72))
    private var expanded = false

    override init(frame: NSRect) {
        super.init(frame: frame)
        wantsLayer = true
        layer?.masksToBounds = true
        tray.wantsLayer = true
        tray.layer?.cornerRadius = 12
        tray.layer?.backgroundColor = NSColor(white: 0.22, alpha: 0.97).cgColor
        addSubview(tray)
        for (index, button) in [write, top].enumerated() {
            button.isBordered = false
            button.font = .systemFont(ofSize: 13, weight: .medium)
            button.contentTintColor = .white
            button.frame = NSRect(x: 4, y: index == 0 ? 36 : 2, width: 82, height: 34)
            tray.addSubview(button)
        }
        addTrackingArea(NSTrackingArea(rect: .zero, options: [.inVisibleRect, .activeInKeyWindow,
            .mouseEnteredAndExited, .mouseMoved], owner: self, userInfo: nil))
    }

    required init?(coder: NSCoder) { fatalError() }

    override func hitTest(_ point: NSPoint) -> NSView? {
        if !expanded && convert(point, from: superview).x < 86 { return nil }
        return super.hitTest(point)
    }

    override func mouseEntered(with event: NSEvent) { mouseMoved(with: event) }
    override func mouseMoved(with event: NSEvent) {
        if convert(event.locationInWindow, from: nil).x >= 78 { slide(true) }
    }
    override func mouseExited(with event: NSEvent) { slide(false) }

    private func slide(_ open: Bool) {
        guard expanded != open else { return }
        expanded = open
        NSAnimationContext.runAnimationGroup { context in
            context.duration = 0.16
            tray.animator().setFrameOrigin(NSPoint(x: open ? 4 : 86, y: 2))
        }
    }
}

final class CommentsPanelView: NSView, NSTextFieldDelegate {
    var onTotalChanged: ((Int64) -> Void)?
    private let countLabel = NSTextField(labelWithString: "评论排序")
    private let hotBtn = NSButton(title: "最热", target: nil, action: nil)
    private let newBtn = NSButton(title: "最新", target: nil, action: nil)
    private let refreshBtn = NSButton(title: "", target: nil, action: nil)
    private let scroll = DrawerScrollView()

    func setVisible(_ visible: Bool) {
        guard isHidden == visible else { return }
        isHidden = !visible
        scroll.setPanelVisible(visible)
    }

    private let content = FlippedView()
    private let stack = NSStackView()
    private let loadMoreBtn = NSButton(title: "加载更多评论", target: nil, action: nil)

    private let composerBar = NSView()
    private let composerDivider = NSView()
    private let replyBanner = NSStackView()
    private let replyLabel = NSTextField(labelWithString: "")
    private let cancelReplyBtn = NSButton(title: "×", target: nil, action: nil)
    private let attachedScroll = NSScrollView()
    private let attachedStack = NSStackView()
    private let inputField = NSTextField()
    private let pickEmoteBtn = NSButton(title: "", target: nil, action: nil)
    private let pickImageBtn = NSButton(title: "", target: nil, action: nil)
    private let sendBtn = NSButton(title: "发送", target: nil, action: nil)
    private var emotePackagesCache: [LiveEmoticonPackage]?
    private var emotePopover: NSPopover?
    private var emotePickerVC: LiveEmoticonPickerController?
    private var emoteImgCache: [String: NSImage] = [:]

    private struct PendingCommentImage {
        let id: UUID
        let url: URL
        let preview: NSImage
        var uploaded: UploadedCommentPicture?
    }

    private var mode = 3 // 3 hot, 2 latest
    private var page = 1
    private var total: Int64 = 0
    private var items: [CommentEntry] = []
    private var seenIds = Set<Int64>()
    private var replyRoot: Int64 = 0
    private var replyParent: Int64 = 0
    private var pendingImages: [PendingCommentImage] = []
    private var busy = false
    private var hasMore = false
    private var requestGeneration = 0
    private var lastScrollY: CGFloat = 0
    private var avatarTasks: [Task<Void, Never>] = []

    var loadImage: ((String) async -> NSImage?)!
    var loadFullImage: ((String) async -> NSImage?)?
    var onFetchComments: ((Int, Int) async throws -> CommentsPagePayload)!
    var onFetchReplies: ((Int64, Int) async throws -> RepliesPagePayload)!
    var onInteract: ((String, [String: Any]) async throws -> Void)!
    var onUploadImage: ((URL) async throws -> UploadedCommentPicture)?
    var onLoadEmotes: (() async -> ReplyEmotesResponse)?
    var onSeek: ((Double, String) -> Void)!
    var onToast: ((String) -> Void)!
    var onOpenSpace: ((Int64) -> Void)?
    var maxDurationSeconds: Double = .infinity

    override init(frame frameRect: NSRect) {
        super.init(frame: frameRect)
        translatesAutoresizingMaskIntoConstraints = false

        let pink = NSColor(calibratedRed: 0.984, green: 0.447, blue: 0.600, alpha: 1)

        // Header bar
        let header = NSView()
        header.translatesAutoresizingMaskIntoConstraints = false
        countLabel.font = .systemFont(ofSize: 12.5, weight: .semibold)
        countLabel.textColor = .labelColor
        countLabel.translatesAutoresizingMaskIntoConstraints = false

        for btn in [hotBtn, newBtn] {
            configureCenteredPillButton(
                btn,
                font: .systemFont(ofSize: 11.5, weight: .medium),
                textColor: .secondaryLabelColor,
                horizontalPadding: 9)
            btn.layer?.cornerRadius = 7
            btn.target = self; btn.translatesAutoresizingMaskIntoConstraints = false
        }
        hotBtn.action = #selector(selectHot)
        newBtn.action = #selector(selectNew)

        refreshBtn.isBordered = false; refreshBtn.target = self; refreshBtn.action = #selector(reloadComments)
        refreshBtn.image = NSImage(systemSymbolName: "arrow.clockwise", accessibilityDescription: "刷新评论")
        refreshBtn.contentTintColor = .secondaryLabelColor
        refreshBtn.translatesAutoresizingMaskIntoConstraints = false

        header.addSubview(countLabel); header.addSubview(hotBtn); header.addSubview(newBtn); header.addSubview(refreshBtn)
        NSLayoutConstraint.activate([
            header.heightAnchor.constraint(equalToConstant: 32),
            countLabel.leadingAnchor.constraint(equalTo: header.leadingAnchor, constant: 12),
            countLabel.centerYAnchor.constraint(equalTo: header.centerYAnchor),
            refreshBtn.trailingAnchor.constraint(equalTo: header.trailingAnchor, constant: -10),
            refreshBtn.centerYAnchor.constraint(equalTo: header.centerYAnchor),
            newBtn.trailingAnchor.constraint(equalTo: refreshBtn.leadingAnchor, constant: -6),
            newBtn.centerYAnchor.constraint(equalTo: header.centerYAnchor),
            newBtn.widthAnchor.constraint(equalToConstant: 44), newBtn.heightAnchor.constraint(equalToConstant: 24),
            hotBtn.trailingAnchor.constraint(equalTo: newBtn.leadingAnchor, constant: -4),
            hotBtn.centerYAnchor.constraint(equalTo: header.centerYAnchor),
            hotBtn.widthAnchor.constraint(equalToConstant: 44), hotBtn.heightAnchor.constraint(equalToConstant: 24)
        ])

        // Scroll list
        scroll.hasVerticalScroller = true
        scroll.drawsBackground = false
        scroll.borderType = .noBorder
        scroll.translatesAutoresizingMaskIntoConstraints = false

        content.translatesAutoresizingMaskIntoConstraints = false
        stack.orientation = .vertical
        stack.alignment = .leading
        stack.spacing = 10
        stack.translatesAutoresizingMaskIntoConstraints = false
        content.addSubview(stack)
        scroll.documentView = content
        let clipView = scroll.contentView
        clipView.postsBoundsChangedNotifications = true
        NotificationCenter.default.addObserver(self, selector: #selector(commentsScrolled),
            name: NSView.boundsDidChangeNotification, object: clipView)

        loadMoreBtn.target = self; loadMoreBtn.action = #selector(loadMore)
        configureCenteredPillButton(
            loadMoreBtn,
            title: "加载更多评论",
            font: .systemFont(ofSize: 12, weight: .medium),
            textColor: .labelColor,
            horizontalPadding: 14)
        loadMoreBtn.layer?.cornerRadius = 8
        loadMoreBtn.translatesAutoresizingMaskIntoConstraints = false
        loadMoreBtn.heightAnchor.constraint(equalToConstant: 32).isActive = true

        // Composer bar
        composerBar.wantsLayer = true
        composerBar.translatesAutoresizingMaskIntoConstraints = false

        let divider = composerDivider
        divider.wantsLayer = true
        divider.translatesAutoresizingMaskIntoConstraints = false

        replyLabel.font = .systemFont(ofSize: 11); replyLabel.textColor = pink
        cancelReplyBtn.isBordered = false; cancelReplyBtn.font = .systemFont(ofSize: 13, weight: .bold)
        cancelReplyBtn.contentTintColor = .secondaryLabelColor
        cancelReplyBtn.target = self; cancelReplyBtn.action = #selector(clearReplyTarget)
        replyBanner.orientation = .horizontal; replyBanner.spacing = 6; replyBanner.isHidden = true
        replyBanner.addArrangedSubview(replyLabel); replyBanner.addArrangedSubview(cancelReplyBtn)
        replyBanner.translatesAutoresizingMaskIntoConstraints = false

        // Attached images thumbnail preview strip (hidden until user picks images)
        attachedScroll.drawsBackground = false
        attachedScroll.borderType = .noBorder
        attachedScroll.hasHorizontalScroller = false
        attachedScroll.hasVerticalScroller = false
        attachedScroll.isHidden = true
        attachedScroll.translatesAutoresizingMaskIntoConstraints = false
        let attachedDoc = FlippedView()
        attachedDoc.translatesAutoresizingMaskIntoConstraints = false
        attachedStack.orientation = .horizontal
        attachedStack.alignment = .centerY
        attachedStack.spacing = 8
        attachedStack.edgeInsets = NSEdgeInsets(top: 2, left: 2, bottom: 2, right: 2)
        attachedStack.translatesAutoresizingMaskIntoConstraints = false
        attachedDoc.addSubview(attachedStack)
        attachedScroll.documentView = attachedDoc
        NSLayoutConstraint.activate([
            attachedScroll.heightAnchor.constraint(equalToConstant: 62),
            attachedDoc.topAnchor.constraint(equalTo: attachedScroll.contentView.topAnchor),
            attachedDoc.bottomAnchor.constraint(equalTo: attachedScroll.contentView.bottomAnchor),
            attachedDoc.leadingAnchor.constraint(equalTo: attachedScroll.contentView.leadingAnchor),
            attachedDoc.heightAnchor.constraint(equalTo: attachedScroll.contentView.heightAnchor),
            attachedStack.topAnchor.constraint(equalTo: attachedDoc.topAnchor),
            attachedStack.bottomAnchor.constraint(equalTo: attachedDoc.bottomAnchor),
            attachedStack.leadingAnchor.constraint(equalTo: attachedDoc.leadingAnchor),
            attachedStack.trailingAnchor.constraint(equalTo: attachedDoc.trailingAnchor)
        ])

        let inputCell = VerticallyCenteredTextFieldCell(textCell: "")
        inputCell.horizontalInset = 10
        inputCell.isEditable = true
        inputCell.isSelectable = true
        inputCell.usesSingleLineMode = true
        inputCell.isScrollable = true
        inputCell.wraps = false
        inputCell.lineBreakMode = .byTruncatingTail
        inputCell.drawsBackground = false
        inputCell.isBordered = false
        inputCell.isBezeled = false
        inputCell.font = .systemFont(ofSize: 12.5, weight: .regular)
        inputCell.textColor = .labelColor
        inputCell.placeholderAttributedString = NSAttributedString(
            string: "发一条友善的评论（支持回车/发图）",
            attributes: [
                .font: NSFont.systemFont(ofSize: 12.5, weight: .regular),
                .foregroundColor: NSColor.placeholderTextColor
            ])
        inputField.cell = inputCell
        inputField.allowsEditingTextAttributes = true
        inputField.importsGraphics = false
        inputField.focusRingType = .none
        inputField.wantsLayer = true
        inputField.layer?.cornerRadius = 8
        inputField.layer?.borderWidth = 0.75
        inputField.delegate = self
        inputField.translatesAutoresizingMaskIntoConstraints = false

        let iconTint = adaptiveDrawerColor(
            light: NSColor.black.withAlphaComponent(0.72),
            dark: NSColor.white.withAlphaComponent(0.84)
        )

        pickEmoteBtn.image = NSImage(systemSymbolName: "face.smiling", accessibilityDescription: "插入表情")
        pickEmoteBtn.isBordered = false
        pickEmoteBtn.wantsLayer = true
        pickEmoteBtn.layer?.cornerRadius = 8
        pickEmoteBtn.layer?.borderWidth = 0.75
        pickEmoteBtn.contentTintColor = iconTint
        pickEmoteBtn.toolTip = "插入 B 站表情"
        pickEmoteBtn.target = self
        pickEmoteBtn.action = #selector(toggleCommentEmotePicker)
        pickEmoteBtn.translatesAutoresizingMaskIntoConstraints = false

        pickImageBtn.image = NSImage(systemSymbolName: "photo.badge.plus", accessibilityDescription: "添加评论图片")
        pickImageBtn.isBordered = false
        pickImageBtn.wantsLayer = true
        pickImageBtn.layer?.cornerRadius = 8
        pickImageBtn.layer?.borderWidth = 0.75
        pickImageBtn.contentTintColor = iconTint
        pickImageBtn.toolTip = "添加图片（最多 9 张，支持 PNG/JPG/GIF/WebP/HEIC）"
        pickImageBtn.target = self
        pickImageBtn.action = #selector(pickCommentImages)
        pickImageBtn.translatesAutoresizingMaskIntoConstraints = false

        configureCenteredPillButton(
            sendBtn,
            title: "发送",
            font: .systemFont(ofSize: 12, weight: .semibold),
            textColor: .white,
            horizontalPadding: 10)
        sendBtn.layer?.cornerRadius = 8
        sendBtn.layer?.backgroundColor = pink.cgColor
        sendBtn.target = self; sendBtn.action = #selector(sendComment)
        sendBtn.translatesAutoresizingMaskIntoConstraints = false

        let inputRow = NSStackView(views: [inputField, pickEmoteBtn, pickImageBtn, sendBtn])
        inputRow.orientation = .horizontal; inputRow.alignment = .centerY; inputRow.spacing = 6
        inputRow.translatesAutoresizingMaskIntoConstraints = false
        inputField.heightAnchor.constraint(equalToConstant: 30).isActive = true
        pickEmoteBtn.widthAnchor.constraint(equalToConstant: 30).isActive = true
        pickEmoteBtn.heightAnchor.constraint(equalToConstant: 30).isActive = true
        pickImageBtn.widthAnchor.constraint(equalToConstant: 30).isActive = true
        pickImageBtn.heightAnchor.constraint(equalToConstant: 30).isActive = true
        sendBtn.widthAnchor.constraint(equalToConstant: 52).isActive = true
        sendBtn.heightAnchor.constraint(equalToConstant: 30).isActive = true

        let composerStack = NSStackView(views: [replyBanner, attachedScroll, inputRow])
        composerStack.orientation = .vertical; composerStack.alignment = .leading; composerStack.spacing = 6
        composerStack.translatesAutoresizingMaskIntoConstraints = false
        attachedScroll.widthAnchor.constraint(equalTo: composerStack.widthAnchor).isActive = true
        inputRow.widthAnchor.constraint(equalTo: composerStack.widthAnchor).isActive = true

        composerBar.addSubview(divider); composerBar.addSubview(composerStack)
        addSubview(header); addSubview(scroll); addSubview(composerBar)

        NSLayoutConstraint.activate([
            header.topAnchor.constraint(equalTo: topAnchor),
            header.leadingAnchor.constraint(equalTo: leadingAnchor),
            header.trailingAnchor.constraint(equalTo: trailingAnchor),

            scroll.topAnchor.constraint(equalTo: header.bottomAnchor, constant: 4),
            scroll.leadingAnchor.constraint(equalTo: leadingAnchor),
            scroll.trailingAnchor.constraint(equalTo: trailingAnchor),
            scroll.bottomAnchor.constraint(equalTo: composerBar.topAnchor),

            content.topAnchor.constraint(equalTo: scroll.contentView.topAnchor),
            content.leadingAnchor.constraint(equalTo: scroll.contentView.leadingAnchor),
            content.trailingAnchor.constraint(equalTo: scroll.contentView.trailingAnchor),
            content.widthAnchor.constraint(equalTo: scroll.widthAnchor),

            stack.topAnchor.constraint(equalTo: content.topAnchor, constant: 4),
            stack.leadingAnchor.constraint(equalTo: content.leadingAnchor, constant: 10),
            stack.trailingAnchor.constraint(equalTo: content.trailingAnchor, constant: -10),
            stack.bottomAnchor.constraint(equalTo: content.bottomAnchor, constant: -14),

            composerBar.leadingAnchor.constraint(equalTo: leadingAnchor),
            composerBar.trailingAnchor.constraint(equalTo: trailingAnchor),
            composerBar.bottomAnchor.constraint(equalTo: bottomAnchor),
            divider.topAnchor.constraint(equalTo: composerBar.topAnchor),
            divider.leadingAnchor.constraint(equalTo: composerBar.leadingAnchor),
            divider.trailingAnchor.constraint(equalTo: composerBar.trailingAnchor),
            divider.heightAnchor.constraint(equalToConstant: 1),
            composerStack.topAnchor.constraint(equalTo: composerBar.topAnchor, constant: 8),
            composerStack.leadingAnchor.constraint(equalTo: composerBar.leadingAnchor, constant: 10),
            composerStack.trailingAnchor.constraint(equalTo: composerBar.trailingAnchor, constant: -10),
            composerStack.bottomAnchor.constraint(equalTo: composerBar.bottomAnchor, constant: -10)
        ])

        updateSortStyle()
        applyAppearanceColors()
        let handle = CommentHandle(frame: .zero)
        handle.translatesAutoresizingMaskIntoConstraints = false
        handle.write.target = self
        handle.write.action = #selector(focusComposer)
        handle.top.target = self
        handle.top.action = #selector(scrollToTop)
        addSubview(handle)
        NSLayoutConstraint.activate([
            handle.trailingAnchor.constraint(equalTo: trailingAnchor),
            handle.centerYAnchor.constraint(equalTo: scroll.centerYAnchor),
            handle.widthAnchor.constraint(equalToConstant: 94),
            handle.heightAnchor.constraint(equalToConstant: 76)
        ])
    }

    @objc private func focusComposer() {
        window?.makeFirstResponder(inputField)
    }

    @objc private func scrollToTop() { scroll.resetPosition() }

    func invalidateVideo() {
        requestGeneration += 1
        hasMore = false
        scroll.resetPosition()
    }

    required init?(coder: NSCoder) { fatalError("init(coder:) is not supported") }
    deinit { for t in avatarTasks { t.cancel() } }

    override func viewDidChangeEffectiveAppearance() {
        super.viewDidChangeEffectiveAppearance()
        applyAppearanceColors()
    }

    private func applyAppearanceColors() {
        let isLight = isLightDrawerAppearance
        let pink = NSColor(calibratedRed: 0.984, green: 0.447, blue: 0.600, alpha: 1)
        let fieldBg = (isLight ? NSColor.black.withAlphaComponent(0.06) : NSColor.white.withAlphaComponent(0.09)).cgColor
        let fieldBorder = (isLight ? NSColor.black.withAlphaComponent(0.14) : NSColor.white.withAlphaComponent(0.14)).cgColor
        loadMoreBtn.layer?.backgroundColor = (isLight ? NSColor.black.withAlphaComponent(0.06) : NSColor.white.withAlphaComponent(0.08)).cgColor
        composerBar.layer?.backgroundColor = (isLight ? NSColor.black.withAlphaComponent(0.04) : NSColor.black.withAlphaComponent(0.28)).cgColor
        composerDivider.layer?.backgroundColor = (isLight ? NSColor.black.withAlphaComponent(0.10) : NSColor.white.withAlphaComponent(0.10)).cgColor
        inputField.layer?.backgroundColor = fieldBg
        inputField.layer?.borderColor = fieldBorder
        pickEmoteBtn.layer?.backgroundColor = fieldBg
        pickEmoteBtn.layer?.borderColor = fieldBorder
        pickImageBtn.layer?.backgroundColor = fieldBg
        pickImageBtn.layer?.borderColor = pendingImages.isEmpty ? fieldBorder : pink.withAlphaComponent(0.6).cgColor
        hotBtn.needsDisplay = true
        newBtn.needsDisplay = true
        loadMoreBtn.needsDisplay = true
    }

    func clearDraft() {
        inputField.stringValue = ""
        pendingImages.removeAll()
        refreshAttachedStrip()
        clearReplyTarget()
    }

    func resetAndLoad() {
        scroll.resetPosition()
        clearReplyTarget()
        requestGeneration += 1
        busy = false
        hasMore = false
        page = 1
        items = []
        seenIds.removeAll()
        clearList("正在加载评论…")
        fetchPage(reset: true)
    }

    private func updateSortStyle() {
        let pink = NSColor(calibratedRed: 0.984, green: 0.447, blue: 0.600, alpha: 1)
        hotBtn.setPillTextColor(mode == 3 ? pink : .secondaryLabelColor)
        hotBtn.layer?.backgroundColor = mode == 3 ? pink.withAlphaComponent(0.18).cgColor : NSColor.clear.cgColor
        newBtn.setPillTextColor(mode == 2 ? pink : .secondaryLabelColor)
        newBtn.layer?.backgroundColor = mode == 2 ? pink.withAlphaComponent(0.18).cgColor : NSColor.clear.cgColor
    }

    @objc private func selectHot() { if mode != 3 { mode = 3; updateSortStyle(); resetAndLoad() } }
    @objc private func selectNew() { if mode != 2 { mode = 2; updateSortStyle(); resetAndLoad() } }
    @objc private func reloadComments() { resetAndLoad() }
    static func shouldLoadMore(distance: CGFloat, busy: Bool, hasMore: Bool, count: Int) -> Bool {
        !busy && hasMore && count > 0 && distance <= 160
    }

    @objc private func commentsScrolled() {
        let visible = scroll.contentView.documentVisibleRect
        defer { lastScrollY = visible.minY }
        guard visible.minY > lastScrollY, visible.height > 0,
              Self.shouldLoadMore(distance: content.bounds.maxY - visible.maxY,
                                  busy: busy, hasMore: hasMore, count: items.count) else { return }
        loadMore()
    }

    @objc private func loadMore() {
        guard !busy, hasMore, !items.isEmpty else { return }
        fetchPage(reset: false)
    }

    private func clearList(_ placeholder: String? = nil) {
        for t in avatarTasks { t.cancel() }; avatarTasks.removeAll()
        for v in stack.arrangedSubviews { stack.removeArrangedSubview(v); v.removeFromSuperview() }
        if let placeholder {
            let lbl = NSTextField(labelWithString: placeholder)
            lbl.font = .systemFont(ofSize: 12.5); lbl.textColor = .secondaryLabelColor
            stack.addArrangedSubview(lbl)
        }
    }

    private func fetchPage(reset: Bool) {
        guard !busy else { return }
        busy = true
        let reqMode = mode, reqPage = reset ? 1 : page + 1
        let generation = requestGeneration
        loadMoreBtn.isEnabled = false
        loadMoreBtn.title = "正在加载…"
        Task {
            defer {
                if generation == requestGeneration {
                    busy = false
                    loadMoreBtn.title = "加载更多评论"
                    loadMoreBtn.isEnabled = hasMore
                }
            }
            do {
                let payload = try await onFetchComments(reqMode, reqPage)
                guard generation == requestGeneration else { return }
                page = reqPage
                total = payload.total
                onTotalChanged?(total)
                if reset {
                    clearList()
                    items = []
                    seenIds.removeAll()
                } else {
                    stack.removeArrangedSubview(loadMoreBtn)
                    loadMoreBtn.removeFromSuperview()
                }
                var added = 0
                for item in payload.items where seenIds.insert(item.rpid).inserted {
                    items.append(item)
                    let card = makeCommentCard(item, rootRpid: item.rpid, isSub: false)
                    stack.addArrangedSubview(card)
                    card.widthAnchor.constraint(equalTo: stack.widthAnchor).isActive = true
                    added += 1
                }
                hasMore = added > 0 && (payload.hasMore ?? (total > 0 ? Int64(items.count) < total : payload.items.count >= 20))
                if items.isEmpty {
                    clearList("暂无评论，来抢个沙发吧")
                } else if hasMore {
                    stack.addArrangedSubview(loadMoreBtn)
                    loadMoreBtn.widthAnchor.constraint(equalTo: stack.widthAnchor).isActive = true
                }
            } catch {
                guard generation == requestGeneration else { return }
                if reset { clearList("评论加载失败：\(error.localizedDescription)") }
                else { onToast("加载更多失败：\(error.localizedDescription)") }
            }
        }
    }

    private func makeCommentCard(_ item: CommentEntry, rootRpid: Int64, isSub: Bool) -> NSView {
        let pink = NSColor(calibratedRed: 0.984, green: 0.447, blue: 0.600, alpha: 1)
        let card = AdaptiveSurfaceView()
        card.wantsLayer = true
        card.layer?.cornerRadius = isSub ? 7 : 10
        card.dynamicBackgroundColor = adaptiveDrawerColor(
            light: NSColor.black.withAlphaComponent(isSub ? 0.04 : 0.055),
            dark: NSColor.white.withAlphaComponent(isSub ? 0.04 : 0.06)
        )
        card.translatesAutoresizingMaskIntoConstraints = false

        let avatarSize: CGFloat = isSub ? 22 : 28
        let avatar = NSImageView()
        avatar.wantsLayer = true
        avatar.layer?.cornerRadius = avatarSize / 2
        avatar.layer?.masksToBounds = true
        avatar.layer?.backgroundColor = (isLightDrawerAppearance ? NSColor.black.withAlphaComponent(0.08) : NSColor.white.withAlphaComponent(0.12)).cgColor
        avatar.imageScaling = .scaleProportionallyUpOrDown
        avatar.translatesAutoresizingMaskIntoConstraints = false
        if let face = item.userFace, !face.isEmpty {
            let t = Task { [weak avatar, weak self] in
                guard let self, let img = await self.loadImage(face) else { return }
                avatar?.image = img
            }
            avatarTasks.append(t)
        }

        if let mid = item.mid, mid > 0 {
            let avClick = NSClickGestureRecognizer(target: ClosureTarget.attach(to: avatar) { [weak self] in self?.onOpenSpace?(mid) }, action: #selector(ClosureTarget.invoke))
            avatar.addGestureRecognizer(avClick)
            avatar.toolTip = "查看 \(item.userName) 的个人空间"
        }

        var nameParts = item.userName
        if !item.levelText.isEmpty { nameParts += " \(item.levelText)" }
        if item.isUp { nameParts += " [UP]" }
        if item.isPinned { nameParts = "[置顶] " + nameParts }
        let nameLabel = NSTextField(labelWithString: nameParts)
        nameLabel.font = .systemFont(ofSize: isSub ? 11.5 : 12, weight: .semibold)
        nameLabel.textColor = (item.isUp || item.isPinned) ? pink : .labelColor
        nameLabel.lineBreakMode = .byTruncatingTail
        nameLabel.translatesAutoresizingMaskIntoConstraints = false
        if let mid = item.mid, mid > 0 {
            let nmClick = NSClickGestureRecognizer(target: ClosureTarget.attach(to: nameLabel) { [weak self] in self?.onOpenSpace?(mid) }, action: #selector(ClosureTarget.invoke))
            nameLabel.addGestureRecognizer(nmClick)
        }

        let metaStr = [item.rcTime, item.location].filter { !$0.isEmpty }.joined(separator: " · ")
        let metaLabel = NSTextField(labelWithString: metaStr)
        metaLabel.font = .systemFont(ofSize: 10.5)
        metaLabel.textColor = .secondaryLabelColor
        metaLabel.translatesAutoresizingMaskIntoConstraints = false

        let bodyView = TimestampTextView(text: item.content, fontSize: isSub ? 12 : 12.5, maxSeconds: maxDurationSeconds, atNameToMid: item.atNameToMid, onOpenSpace: onOpenSpace, onSeek: onSeek)
        bodyView.translatesAutoresizingMaskIntoConstraints = false
        if let emotes = item.emotes, !emotes.isEmpty {
            bodyView.applyEmotes(emotes, fontSize: isSub ? 12 : 12.5, loadImage: loadImage)
        }

        let actions = NSStackView()
        actions.orientation = .horizontal
        actions.spacing = 12
        actions.translatesAutoresizingMaskIntoConstraints = false

        var liked = item.isLiked
        var disliked = item.isDisliked == true
        var likes = item.likeCount
        let likeBtn = NSButton(title: likes > 0 ? "\(likes)" : "", target: nil, action: nil)
        likeBtn.isBordered = false
        likeBtn.imagePosition = .imageLeading
        likeBtn.imageHugsTitle = true
        likeBtn.font = .monospacedDigitSystemFont(ofSize: 11, weight: .regular)
        let dislikeBtn = NSButton(title: "", target: nil, action: nil)
        dislikeBtn.isBordered = false
        dislikeBtn.toolTip = "踩"
        func refreshVoteBtns() {
            likeBtn.contentTintColor = liked ? pink : .secondaryLabelColor
            likeBtn.image = NSImage(systemSymbolName: liked ? "hand.thumbsup.fill" : "hand.thumbsup", accessibilityDescription: "赞")
            likeBtn.title = likes > 0 ? " \(likes)" : ""
            dislikeBtn.contentTintColor = disliked ? NSColor.systemOrange : .secondaryLabelColor
            dislikeBtn.image = NSImage(systemSymbolName: disliked ? "hand.thumbsdown.fill" : "hand.thumbsdown", accessibilityDescription: "踩")
        }
        refreshVoteBtns()
        likeBtn.target = ClosureTarget.attach(to: likeBtn) { [weak self, weak likeBtn] in
            guard let self, likeBtn != nil else { return }
            let next = !liked
            Task {
                do {
                    try await self.onInteract("comment_like", ["rpid": item.rpid, "value": next])
                    liked = next; likes = max(0, likes + (next ? 1 : -1))
                    if next { disliked = false }
                    refreshVoteBtns()
                } catch { self.onToast(error.localizedDescription) }
            }
        }
        likeBtn.action = #selector(ClosureTarget.invoke)
        actions.addArrangedSubview(likeBtn)

        dislikeBtn.target = ClosureTarget.attach(to: dislikeBtn) { [weak self, weak dislikeBtn] in
            guard let self, dislikeBtn != nil else { return }
            let next = !disliked
            Task {
                do {
                    try await self.onInteract("comment_dislike", ["rpid": item.rpid, "value": next])
                    disliked = next
                    if next && liked { liked = false; likes = max(0, likes - 1) }
                    refreshVoteBtns()
                } catch { self.onToast(error.localizedDescription) }
            }
        }
        dislikeBtn.action = #selector(ClosureTarget.invoke)
        actions.addArrangedSubview(dislikeBtn)

        let replyBtn = NSButton(title: "回复", target: nil, action: nil)
        replyBtn.isBordered = false; replyBtn.font = .systemFont(ofSize: 11); replyBtn.contentTintColor = .secondaryLabelColor
        replyBtn.target = ClosureTarget.attach(to: replyBtn) { [weak self] in
            self?.setReplyTarget(root: rootRpid, parent: item.rpid, userName: item.userName)
        }
        replyBtn.action = #selector(ClosureTarget.invoke)
        actions.addArrangedSubview(replyBtn)

        if item.canDelete == true {
            let delBtn = NSButton(title: "删除", target: nil, action: nil)
            delBtn.isBordered = false; delBtn.font = .systemFont(ofSize: 11); delBtn.contentTintColor = NSColor.systemRed.withAlphaComponent(0.85)
            delBtn.target = ClosureTarget.attach(to: delBtn) { [weak self, weak card] in
                guard let self else { return }
                let alert = NSAlert()
                alert.messageText = "删除评论"
                alert.informativeText = "确定要删除这条评论吗？"
                alert.addButton(withTitle: "删除")
                alert.addButton(withTitle: "取消")
                guard alert.runModal() == .alertFirstButtonReturn else { return }
                Task {
                    do {
                        try await self.onInteract("comment_delete", ["rpid": item.rpid])
                        card?.isHidden = true
                        self.onToast("评论已删除")
                    } catch { self.onToast(error.localizedDescription) }
                }
            }
            delBtn.action = #selector(ClosureTarget.invoke)
            actions.addArrangedSubview(delBtn)
        }

        let subStack = NSStackView()
        subStack.orientation = .vertical
        subStack.alignment = .leading
        subStack.spacing = 6
        subStack.translatesAutoresizingMaskIntoConstraints = false

        let vStack = NSStackView(views: [nameLabel, metaLabel, bodyView])
        if let pics = item.pictures, !pics.isEmpty {
            let picRows = NSStackView()
            picRows.orientation = .vertical
            picRows.alignment = .leading
            picRows.spacing = 6
            picRows.translatesAutoresizingMaskIntoConstraints = false
            let isSingle = pics.count == 1
            let perRow = 3
            var idx = 0
            while idx < pics.count {
                let row = NSStackView()
                row.orientation = .horizontal
                row.spacing = 6
                row.translatesAutoresizingMaskIntoConstraints = false
                for src in pics[idx..<min(idx + perRow, pics.count)] {
                    let thumb = CommentThumbnailView(singleMode: isSingle)
                    thumb.toolTip = "点击查看大图（支持缩放与长图滚动）"
                    var loadedImage: NSImage?
                    let t = Task { [weak thumb, weak self] in
                        guard let self, let img = await self.loadImage(src) else { return }
                        loadedImage = img
                        thumb?.setImage(img)
                    }
                    avatarTasks.append(t)
                    thumb.onTap = { [weak self] in
                        guard let self else { return }
                        Task {
                            self.onToast("正在加载原图…")
                            let full: NSImage?
                            if let loader = self.loadFullImage { full = await loader(src) }
                            else { full = await self.loadImage(src) }
                            let img = full ?? loadedImage
                            guard let img else { self.onToast("原图加载失败"); return }
                            self.showImagePreview(img)
                        }
                    }
                    row.addArrangedSubview(thumb)
                }
                picRows.addArrangedSubview(row)
                idx += perRow
            }
            vStack.addArrangedSubview(picRows)
        }
        vStack.addArrangedSubview(actions)
        vStack.orientation = .vertical
        vStack.alignment = .leading
        vStack.spacing = 4
        vStack.translatesAutoresizingMaskIntoConstraints = false
        bodyView.widthAnchor.constraint(equalTo: vStack.widthAnchor).isActive = true

        if !isSub && (item.replyCount > 0 || !(item.replies ?? []).isEmpty) {
            var subPage = 1
            var subSeen = Set<Int64>()
            for inline in item.replies ?? [] where subSeen.insert(inline.rpid).inserted {
                let subCard = makeCommentCard(inline, rootRpid: rootRpid, isSub: true)
                subStack.addArrangedSubview(subCard)
                subCard.widthAnchor.constraint(equalTo: subStack.widthAnchor).isActive = true
            }
            if item.replyCount > subSeen.count {
                let expandBtn = NSButton(title: "展开全部 \(item.replyCount) 条回复 ▾", target: nil, action: nil)
                expandBtn.isBordered = false; expandBtn.font = .systemFont(ofSize: 11, weight: .medium); expandBtn.contentTintColor = pink
                expandBtn.target = ClosureTarget.attach(to: expandBtn) { [weak self, weak expandBtn, weak subStack] in
                    guard let self, let expandBtn, let subStack else { return }
                    expandBtn.isEnabled = false
                    Task {
                        defer { expandBtn.isEnabled = true }
                        do {
                            let res = try await self.onFetchReplies(rootRpid, subPage)
                            subPage += 1
                            var added = 0
                            for r in res.items where subSeen.insert(r.rpid).inserted {
                                let sc = self.makeCommentCard(r, rootRpid: rootRpid, isSub: true)
                                subStack.addArrangedSubview(sc)
                                sc.widthAnchor.constraint(equalTo: subStack.widthAnchor).isActive = true
                                added += 1
                            }
                            if added == 0 || subSeen.count >= item.replyCount {
                                expandBtn.isHidden = true
                            } else {
                                expandBtn.title = "查看更多回复（已展开 \(subSeen.count)/\(item.replyCount)）▾"
                            }
                        } catch { self.onToast(error.localizedDescription) }
                    }
                }
                expandBtn.action = #selector(ClosureTarget.invoke)
                vStack.addArrangedSubview(expandBtn)
            }
            vStack.addArrangedSubview(subStack)
            subStack.widthAnchor.constraint(equalTo: vStack.widthAnchor).isActive = true
        }

        card.addSubview(avatar); card.addSubview(vStack)
        NSLayoutConstraint.activate([
            avatar.leadingAnchor.constraint(equalTo: card.leadingAnchor, constant: isSub ? 8 : 10),
            avatar.topAnchor.constraint(equalTo: card.topAnchor, constant: isSub ? 8 : 10),
            avatar.widthAnchor.constraint(equalToConstant: avatarSize),
            avatar.heightAnchor.constraint(equalToConstant: avatarSize),
            vStack.leadingAnchor.constraint(equalTo: avatar.trailingAnchor, constant: 8),
            vStack.trailingAnchor.constraint(equalTo: card.trailingAnchor, constant: -10),
            vStack.topAnchor.constraint(equalTo: card.topAnchor, constant: isSub ? 7 : 9),
            vStack.bottomAnchor.constraint(equalTo: card.bottomAnchor, constant: isSub ? -7 : -9)
        ])
        return card
    }

    private func setReplyTarget(root: Int64, parent: Int64, userName: String) {
        replyRoot = root; replyParent = parent
        replyLabel.stringValue = "正在回复 @\(userName)"
        replyBanner.isHidden = false
        window?.makeFirstResponder(inputField)
    }

    @objc private func clearReplyTarget() {
        replyRoot = 0; replyParent = 0
        replyBanner.isHidden = true
    }

    private static let emoteCodeAttr = NSAttributedString.Key("BiliEmoteCode")

    private func insertEmoteIntoInput(emoji: String, url: String) {
        let baseAttrs: [NSAttributedString.Key: Any] = [
            .font: NSFont.systemFont(ofSize: 12.5, weight: .regular),
            .foregroundColor: NSColor.labelColor
        ]
        func insertAttr(_ attr: NSAttributedString) {
            if let editor = inputField.currentEditor() as? NSTextView, let storage = editor.textStorage {
                let range = editor.selectedRange()
                storage.replaceCharacters(in: range, with: attr)
                let nextPos = range.location + attr.length
                editor.setSelectedRange(NSRange(location: nextPos, length: 0))
                editor.typingAttributes = baseAttrs
            } else {
                let cur = NSMutableAttributedString(attributedString: inputField.attributedStringValue)
                if cur.length > 0 {
                    cur.addAttributes(baseAttrs, range: NSRange(location: 0, length: cur.length))
                }
                cur.append(attr)
                inputField.attributedStringValue = cur
                window?.makeFirstResponder(inputField)
                if let editor = inputField.currentEditor() as? NSTextView {
                    editor.setSelectedRange(NSRange(location: cur.length, length: 0))
                    editor.typingAttributes = baseAttrs
                }
            }
        }

        if url.isEmpty {
            insertAttr(NSAttributedString(string: emoji, attributes: baseAttrs))
            return
        }
        Task { [weak self] in
            guard let self else { return }
            if let img = await self.loadCachedCommentEmote(url) {
                let att = NSTextAttachment()
                att.image = img
                att.bounds = NSRect(x: 0, y: -4, width: 18, height: 18)
                let piece = NSMutableAttributedString(attachment: att)
                var attrs = baseAttrs
                attrs[Self.emoteCodeAttr] = emoji
                piece.addAttributes(attrs, range: NSRange(location: 0, length: piece.length))
                insertAttr(piece)
            } else {
                insertAttr(NSAttributedString(string: emoji, attributes: baseAttrs))
            }
        }
    }

    private func serializedInputText() -> String {
        let attr: NSAttributedString
        if let editor = inputField.currentEditor() as? NSTextView, let storage = editor.textStorage {
            attr = storage
        } else {
            attr = inputField.attributedStringValue
        }
        guard attr.length > 0 else { return "" }
        let full = attr.string as NSString
        var out = ""
        attr.enumerateAttributes(in: NSRange(location: 0, length: attr.length), options: []) { attrs, range, _ in
            if let code = attrs[Self.emoteCodeAttr] as? String {
                for _ in 0..<range.length { out += code }
            } else {
                let sub = full.substring(with: range).replacingOccurrences(of: "\u{FFFC}", with: "")
                out += sub
            }
        }
        return out
    }

    private func loadCachedCommentEmote(_ url: String) async -> NSImage? {
        if let hit = emoteImgCache[url] { return hit }
        if let img = await loadImage(url) {
            emoteImgCache[url] = img
            return img
        }
        return nil
    }

    @objc private func toggleCommentEmotePicker() {
        if let pop = emotePopover, pop.isShown {
            pop.performClose(nil)
            return
        }
        let vc = LiveEmoticonPickerController()
        vc.recentStorageKey = "BiliDesk.RecentReplyEmotes"
        vc.imageLoader = { [weak self] url in await self?.loadCachedCommentEmote(url) }
        vc.onPickInline = { [weak self] emoji in
            guard let self else { return }
            let url = self.emotePackagesCache?
                .flatMap(\.items)
                .first(where: { $0.emoji == emoji })?.url ?? ""
            self.insertEmoteIntoInput(emoji: emoji, url: url)
        }
        vc.onPickSticker = { [weak self] item in
            guard let self else { return }
            self.insertEmoteIntoInput(emoji: item.emoji, url: item.url)
        }
        emotePickerVC = vc

        let pop = NSPopover()
        pop.behavior = .transient
        pop.contentSize = NSSize(width: 316, height: 292)
        pop.appearance = NSAppearance(named: .darkAqua)
        pop.contentViewController = vc
        emotePopover = pop
        pop.show(relativeTo: pickEmoteBtn.bounds, of: pickEmoteBtn, preferredEdge: .maxY)

        if let cached = emotePackagesCache, !cached.isEmpty {
            vc.setPackages(cached)
        } else {
            vc.showMessage("正在加载表情包…")
            Task { [weak self, weak vc] in
                guard let self, let vc, let loader = self.onLoadEmotes else { return }
                let resp = await loader()
                if resp.ok, let rawPkgs = resp.packages, !rawPkgs.isEmpty {
                    let mapped = rawPkgs.map { pkg in
                        LiveEmoticonPackage(
                            id: pkg.id,
                            name: pkg.name,
                            type: 1,
                            coverUrl: pkg.coverUrl,
                            items: pkg.items.map { em in
                                let dim = em.size >= 2 ? 42 : 24
                                return LiveEmoticonItem(
                                    emoji: em.text,
                                    unique: em.text,
                                    url: em.url,
                                    width: dim,
                                    height: dim,
                                    isSticker: em.size >= 2 && !em.url.isEmpty,
                                    unlocked: true,
                                    unlockHint: nil
                                )
                            }
                        )
                    }
                    self.emotePackagesCache = mapped
                    vc.setPackages(mapped)
                } else {
                    vc.showMessage(resp.error ?? "暂无可用表情包")
                }
            }
        }
    }

    @objc private func pickCommentImages() {
        let remaining = 9 - pendingImages.count
        if remaining <= 0 {
            onToast("评论最多添加 9 张图片")
            return
        }
        let panel = NSOpenPanel()
        panel.title = "选择要添加到评论的图片"
        panel.prompt = "添加"
        panel.canChooseFiles = true
        panel.canChooseDirectories = false
        panel.allowsMultipleSelection = true
        var types: [UTType] = [.png, .jpeg, .gif, .tiff, .heic]
        if let webp = UTType(filenameExtension: "webp") { types.append(webp) }
        panel.allowedContentTypes = types

        let handleSelection: ([URL]) -> Void = { [weak self] urls in
            guard let self, !urls.isEmpty else { return }
            var skippedLarge = 0
            var truncated = false
            for url in urls {
                if self.pendingImages.count >= 9 { truncated = true; break }
                if let fileSize = (try? url.resourceValues(forKeys: [.fileSizeKey]).fileSize), fileSize > 20 * 1024 * 1024 {
                    skippedLarge += 1
                    continue
                }
                guard let img = NSImage(contentsOf: url), img.isValid else { continue }
                self.pendingImages.append(PendingCommentImage(id: UUID(), url: url, preview: img, uploaded: nil))
            }
            self.refreshAttachedStrip()
            if skippedLarge > 0 {
                self.onToast("已跳过 \(skippedLarge) 张超过 20 MB 的图片")
            } else if truncated {
                self.onToast("评论最多添加 9 张图片，超出部分已忽略")
            }
        }

        if let win = window {
            panel.beginSheetModal(for: win) { response in
                if response == .OK { handleSelection(panel.urls) }
            }
        } else if panel.runModal() == .OK {
            handleSelection(panel.urls)
        }
    }

    private func refreshAttachedStrip() {
        for v in attachedStack.arrangedSubviews {
            attachedStack.removeArrangedSubview(v)
            v.removeFromSuperview()
        }
        let hasImages = !pendingImages.isEmpty
        attachedScroll.isHidden = !hasImages
        let pink = NSColor(calibratedRed: 0.984, green: 0.447, blue: 0.600, alpha: 1)
        let isLight = isLightDrawerAppearance
        let iconTint = adaptiveDrawerColor(
            light: NSColor.black.withAlphaComponent(0.72),
            dark: NSColor.white.withAlphaComponent(0.84)
        )
        pickImageBtn.contentTintColor = hasImages ? pink : iconTint
        pickImageBtn.layer?.borderColor = hasImages
            ? pink.withAlphaComponent(0.6).cgColor
            : (isLight ? NSColor.black.withAlphaComponent(0.14) : NSColor.white.withAlphaComponent(0.14)).cgColor

        guard hasImages else { return }

        for item in pendingImages {
            let wrap = NSView()
            wrap.translatesAutoresizingMaskIntoConstraints = false
            NSLayoutConstraint.activate([
                wrap.widthAnchor.constraint(equalToConstant: 56),
                wrap.heightAnchor.constraint(equalToConstant: 56)
            ])

            let thumb = NSImageView(image: item.preview)
            thumb.imageScaling = .scaleProportionallyUpOrDown
            thumb.wantsLayer = true
            thumb.layer?.cornerRadius = 7
            thumb.layer?.masksToBounds = true
            thumb.layer?.backgroundColor = NSColor.white.withAlphaComponent(0.08).cgColor
            thumb.layer?.borderWidth = 0.75
            thumb.layer?.borderColor = NSColor.white.withAlphaComponent(0.14).cgColor
            thumb.translatesAutoresizingMaskIntoConstraints = false
            let previewImg = item.preview
            let tap = NSClickGestureRecognizer(target: ClosureTarget.attach(to: thumb) { [weak self] in
                self?.showImagePreview(previewImg)
            }, action: #selector(ClosureTarget.invoke))
            thumb.addGestureRecognizer(tap)

            let removeId = item.id
            let removeBtn = NSButton(title: "×", target: nil, action: nil)
            removeBtn.target = ClosureTarget.attach(to: removeBtn) { [weak self] in
                self?.pendingImages.removeAll { $0.id == removeId }
                self?.refreshAttachedStrip()
            }
            removeBtn.action = #selector(ClosureTarget.invoke)
            configureCenteredPillButton(
                removeBtn,
                title: "×",
                font: .systemFont(ofSize: 11, weight: .bold),
                textColor: .white,
                horizontalPadding: 0)
            removeBtn.layer?.cornerRadius = 8
            removeBtn.layer?.backgroundColor = NSColor.black.withAlphaComponent(0.78).cgColor
            removeBtn.toolTip = "移除图片"
            removeBtn.translatesAutoresizingMaskIntoConstraints = false

            wrap.addSubview(thumb)
            wrap.addSubview(removeBtn)
            NSLayoutConstraint.activate([
                thumb.leadingAnchor.constraint(equalTo: wrap.leadingAnchor),
                thumb.bottomAnchor.constraint(equalTo: wrap.bottomAnchor),
                thumb.widthAnchor.constraint(equalToConstant: 50),
                thumb.heightAnchor.constraint(equalToConstant: 50),
                removeBtn.trailingAnchor.constraint(equalTo: wrap.trailingAnchor),
                removeBtn.topAnchor.constraint(equalTo: wrap.topAnchor),
                removeBtn.widthAnchor.constraint(equalToConstant: 16),
                removeBtn.heightAnchor.constraint(equalToConstant: 16)
            ])
            attachedStack.addArrangedSubview(wrap)
        }
    }

    func control(_ control: NSControl, textView: NSTextView, doCommandBy commandSelector: Selector) -> Bool {
        if commandSelector == #selector(NSResponder.insertNewline(_:)) {
            sendComment()
            return true
        }
        return false
    }

    @objc private func sendComment() {
        let text = serializedInputText().trimmingCharacters(in: .whitespacesAndNewlines)
        guard !text.isEmpty || !pendingImages.isEmpty else { return }
        sendBtn.isEnabled = false
        pickImageBtn.isEnabled = false
        let root = replyRoot; let parent = replyParent
        Task {
            defer {
                sendBtn.isEnabled = true
                pickImageBtn.isEnabled = true
            }
            do {
                var uploadedPayload: [[String: Any]] = []
                if !pendingImages.isEmpty {
                    guard let uploader = onUploadImage else {
                        throw NSError(domain: "BiliDesk", code: -1, userInfo: [NSLocalizedDescriptionKey: "当前窗口不支持上传评论图片"])
                    }
                    let totalPics = pendingImages.count
                    for idx in pendingImages.indices {
                        if let existing = pendingImages[idx].uploaded {
                            uploadedPayload.append([
                                "img_src": existing.img_src,
                                "img_width": existing.img_width,
                                "img_height": existing.img_height,
                                "img_size": existing.img_size
                            ])
                            continue
                        }
                        onToast("正在上传图片 (\(idx + 1)/\(totalPics))…")
                        let uploaded = try await uploader(pendingImages[idx].url)
                        pendingImages[idx].uploaded = uploaded
                        uploadedPayload.append([
                            "img_src": uploaded.img_src,
                            "img_width": uploaded.img_width,
                            "img_height": uploaded.img_height,
                            "img_size": uploaded.img_size
                        ])
                    }
                }
                var body: [String: Any] = ["content": text, "root": root, "parent": parent]
                if !uploadedPayload.isEmpty { body["pictures"] = uploadedPayload }
                try await onInteract("post_comment", body)
                inputField.stringValue = ""
                pendingImages.removeAll()
                refreshAttachedStrip()
                clearReplyTarget()
                onToast(uploadedPayload.isEmpty ? "评论已发送" : "带图评论已发送")
                resetAndLoad()
            } catch {
                onToast(error.localizedDescription)
            }
        }
    }
    private var previewWindow: ImagePreviewPanel?

    private func showImagePreview(_ image: NSImage) {
        previewWindow?.close()
        let panel = ImagePreviewPanel(image: image, parentLevel: window?.level ?? .normal)
        panel.center()
        panel.makeKeyAndOrderFront(nil)
        previewWindow = panel
    }
}

/// Edge-to-edge aspect-fill comment thumbnail with zero letterboxing, adaptive single-image sizing,
/// top-crop for tall screenshots, and a subtle "长图" badge.
private final class CommentThumbnailView: NSView {
    var onTap: (() -> Void)?
    private let singleMode: Bool
    private var image: NSImage?
    private var widthConstraint: NSLayoutConstraint!
    private var heightConstraint: NSLayoutConstraint!
    private let badge = NSTextField(labelWithString: "长图")
    private var badgePill: NSView?

    init(singleMode: Bool) {
        self.singleMode = singleMode
        super.init(frame: .zero)
        wantsLayer = true
        layer?.cornerRadius = 8
        layer?.masksToBounds = true
        layer?.backgroundColor = (isLightDrawerAppearance ? NSColor.black.withAlphaComponent(0.06) : NSColor.white.withAlphaComponent(0.08)).cgColor
        translatesAutoresizingMaskIntoConstraints = false
        let initial: CGFloat = singleMode ? 112 : 82
        widthConstraint = widthAnchor.constraint(equalToConstant: initial)
        heightConstraint = heightAnchor.constraint(equalToConstant: initial)
        NSLayoutConstraint.activate([widthConstraint, heightConstraint])

        let badgePill = NSView()
        badgePill.wantsLayer = true
        badgePill.layer?.backgroundColor = NSColor.black.withAlphaComponent(0.65).cgColor
        badgePill.layer?.cornerRadius = 4
        badgePill.layer?.masksToBounds = true
        badgePill.isHidden = true
        badgePill.translatesAutoresizingMaskIntoConstraints = false
        badge.font = .systemFont(ofSize: 9.5, weight: .semibold)
        badge.textColor = .white
        badge.alignment = .center
        badge.translatesAutoresizingMaskIntoConstraints = false
        badgePill.addSubview(badge)
        addSubview(badgePill)
        self.badgePill = badgePill
        NSLayoutConstraint.activate([
            badgePill.trailingAnchor.constraint(equalTo: trailingAnchor, constant: -5),
            badgePill.bottomAnchor.constraint(equalTo: bottomAnchor, constant: -5),
            badgePill.widthAnchor.constraint(equalToConstant: 28),
            badgePill.heightAnchor.constraint(equalToConstant: 16),
            badge.centerXAnchor.constraint(equalTo: badgePill.centerXAnchor),
            badge.centerYAnchor.constraint(equalTo: badgePill.centerYAnchor)
        ])
    }

    required init?(coder: NSCoder) { fatalError() }

    func setImage(_ img: NSImage) {
        self.image = img
        let sz = img.size
        let isLong = sz.width > 0 && (sz.height / sz.width) > 2.1
        badgePill?.isHidden = !isLong
        if singleMode, sz.width > 0, sz.height > 0 {
            let ratio = sz.width / sz.height
            let targetW: CGFloat
            let targetH: CGFloat
            if ratio >= 1.35 {
                targetW = 168
                targetH = max(84, min(124, round(168 / ratio)))
            } else if ratio <= 0.72 {
                targetW = 104
                targetH = 140
            } else {
                targetW = 122
                targetH = round(122 / ratio)
            }
            widthConstraint.constant = targetW
            heightConstraint.constant = targetH
        }
        needsDisplay = true
    }

    override func draw(_ dirtyRect: NSRect) {
        super.draw(dirtyRect)
        guard let img = image, img.size.width > 0, img.size.height > 0 else { return }
        let iw = img.size.width
        let ih = img.size.height
        let bw = bounds.width
        let bh = bounds.height
        guard bw > 0, bh > 0 else { return }

        // Aspect-fill source rect (top-aligned for tall screenshots so the start of content is visible)
        let viewAspect = bw / bh
        let imgAspect = iw / ih
        let srcRect: NSRect
        if imgAspect > viewAspect {
            // Image is wider than tile: crop left/right symmetrically
            let cropW = ih * viewAspect
            srcRect = NSRect(x: (iw - cropW) * 0.5, y: 0, width: cropW, height: ih)
        } else {
            // Image is taller than tile: top-crop for tall screenshots, slight upper-center for portraits
            let cropH = iw / viewAspect
            let yOrigin = (ih / iw) > 1.8 ? (ih - cropH) : (ih - cropH) * 0.65
            srcRect = NSRect(x: 0, y: max(0, yOrigin), width: iw, height: min(ih, cropH))
        }
        NSGraphicsContext.current?.imageInterpolation = .high
        img.draw(in: bounds, from: srcRect, operation: .sourceOver, fraction: 1.0)
    }

    override func resetCursorRects() {
        addCursorRect(bounds, cursor: .pointingHand)
    }

    override func mouseUp(with event: NSEvent) {
        let pt = convert(event.locationInWindow, from: nil)
        if bounds.contains(pt) {
            onTap?()
        }
    }
}

/// Interactive zoomable & scrollable image preview panel (supports pinch-to-zoom, +/- buttons,
/// double-click zoom toggle, 1:1 original size, fit-to-window, and long-screenshot scrolling).
private final class ImagePreviewPanel: NSPanel {
    private let image: NSImage
    private let scrollView = NSScrollView()
    private let imageView: NSImageView
    private let zoomLabel = NSTextField(labelWithString: "100%")
    private var currentZoom: CGFloat = 1.0
    private var fitZoom: CGFloat = 1.0

    init(image: NSImage, parentLevel: NSWindow.Level) {
        self.image = image
        self.imageView = NSImageView(image: image)

        let raw = image.size.width > 0 && image.size.height > 0 ? image.size : NSSize(width: 480, height: 360)
        // Use Retina-aware logical size (1pt = 2px on Retina) so 100% is razor-sharp native pixels
        let screenScale = max(1.0, NSScreen.main?.backingScaleFactor ?? 2.0)
        let logicalW = raw.width / screenScale
        let logicalH = raw.height / screenScale
        let screenFrame = NSScreen.main?.visibleFrame ?? NSRect(x: 0, y: 0, width: 1440, height: 900)
        let maxWinW = min(1040, screenFrame.width * 0.82)
        let maxWinH = min(800, screenFrame.height * 0.84)
        let toolbarH: CGFloat = 44
        let isLong = (logicalH / max(logicalW, 1)) > 2.0

        let winW: CGFloat
        let winH: CGFloat
        if isLong {
            // Long screenshot: open at a comfortable readable width and scroll vertically from the top
            winW = min(maxWinW, max(480, min(logicalW + 40, 720)))
            winH = maxWinH
        } else {
            let s = min(1.0, min((maxWinW - 32) / max(logicalW, 1), (maxWinH - toolbarH - 32) / max(logicalH, 1)))
            winW = max(420, ceil(logicalW * s) + 32)
            winH = max(320, ceil(logicalH * s) + toolbarH + 32)
        }

        super.init(
            contentRect: NSRect(origin: .zero, size: NSSize(width: winW, height: winH)),
            styleMask: [.titled, .closable, .resizable, .utilityWindow],
            backing: .buffered,
            defer: false
        )
        title = "评论图片预览（双指捏合 / 滚轮 / 双击缩放）"
        appearance = NSAppearance(named: .darkAqua)
        backgroundColor = NSColor(calibratedWhite: 0.08, alpha: 1)
        isReleasedWhenClosed = false
        level = parentLevel
        minSize = NSSize(width: 340, height: 260)

        let host = contentView!
        let bar = NSVisualEffectView()
        bar.material = .hudWindow
        bar.blendingMode = .withinWindow
        bar.state = .active
        bar.translatesAutoresizingMaskIntoConstraints = false

        func makeBtn(_ label: String, action: Selector) -> NSButton {
            let b = NSButton(title: label, target: self, action: action)
            b.bezelStyle = .rounded
            b.controlSize = .small
            b.font = .systemFont(ofSize: 12, weight: .medium)
            return b
        }

        let zoomOutBtn = makeBtn("−", action: #selector(zoomOut))
        let zoomInBtn = makeBtn("+", action: #selector(zoomIn))
        let fitBtn = makeBtn("适应窗口", action: #selector(zoomToFit))
        let actualBtn = makeBtn("原始大小", action: #selector(zoomToActual))
        zoomLabel.font = .monospacedDigitSystemFont(ofSize: 12, weight: .medium)
        zoomLabel.textColor = .secondaryLabelColor
        zoomLabel.alignment = .center
        zoomLabel.widthAnchor.constraint(greaterThanOrEqualToConstant: 46).isActive = true

        let copyBtn = NSButton(title: "复制图片", target: self, action: #selector(copyImageToClipboard))
        configureCenteredPillButton(copyBtn, font: .systemFont(ofSize: 11.5, weight: .medium), textColor: .white, horizontalPadding: 10)
        copyBtn.layer?.cornerRadius = 7
        copyBtn.layer?.backgroundColor = NSColor.white.withAlphaComponent(0.12).cgColor
        copyBtn.translatesAutoresizingMaskIntoConstraints = false
        copyBtn.heightAnchor.constraint(equalToConstant: 26).isActive = true

        let barStack = NSStackView(views: [zoomOutBtn, zoomLabel, zoomInBtn, fitBtn, actualBtn, copyBtn])
        barStack.orientation = .horizontal
        barStack.alignment = .centerY
        barStack.spacing = 8
        barStack.translatesAutoresizingMaskIntoConstraints = false
        bar.addSubview(barStack)
        NSLayoutConstraint.activate([
            barStack.centerXAnchor.constraint(equalTo: bar.centerXAnchor),
            barStack.centerYAnchor.constraint(equalTo: bar.centerYAnchor)
        ])

        imageView.imageScaling = .scaleAxesIndependently
        imageView.frame = NSRect(origin: .zero, size: raw)

        let docContainer = FlippedPreviewDocumentView(imageView: imageView)
        scrollView.documentView = docContainer
        scrollView.hasVerticalScroller = true
        scrollView.hasHorizontalScroller = true
        scrollView.autohidesScrollers = true
        scrollView.drawsBackground = true
        scrollView.backgroundColor = NSColor(calibratedWhite: 0.08, alpha: 1)
        scrollView.allowsMagnification = true
        scrollView.minMagnification = 0.2
        scrollView.maxMagnification = 6.0
        scrollView.translatesAutoresizingMaskIntoConstraints = false

        let dblClick = NSClickGestureRecognizer(target: self, action: #selector(toggleDoubleClickZoom))
        dblClick.numberOfClicksRequired = 2
        scrollView.addGestureRecognizer(dblClick)

        host.addSubview(scrollView)
        host.addSubview(bar)
        NSLayoutConstraint.activate([
            bar.leadingAnchor.constraint(equalTo: host.leadingAnchor),
            bar.trailingAnchor.constraint(equalTo: host.trailingAnchor),
            bar.bottomAnchor.constraint(equalTo: host.bottomAnchor),
            bar.heightAnchor.constraint(equalToConstant: toolbarH),
            scrollView.leadingAnchor.constraint(equalTo: host.leadingAnchor),
            scrollView.trailingAnchor.constraint(equalTo: host.trailingAnchor),
            scrollView.topAnchor.constraint(equalTo: host.topAnchor),
            scrollView.bottomAnchor.constraint(equalTo: bar.topAnchor)
        ])

        let contentW = max(1, winW - 24)
        let contentH = max(1, winH - toolbarH - 24)
        if isLong {
            fitZoom = min(1.0, contentW / max(logicalW, 1))
        } else {
            fitZoom = min(1.0, min(contentW / max(logicalW, 1), contentH / max(logicalH, 1)))
        }
        // Layout once immediately with known content size and re-center after window layout completes
        host.layoutSubtreeIfNeeded()
        applyZoom(fitZoom, scrollToTop: isLong)
        DispatchQueue.main.async { [weak self] in
            guard let self else { return }
            self.applyZoom(self.currentZoom, scrollToTop: isLong)
        }
    }

    private var logicalImageSize: NSSize {
        let raw = image.size.width > 0 && image.size.height > 0 ? image.size : NSSize(width: 480, height: 360)
        let screenScale = max(1.0, backingScaleFactor > 0 ? backingScaleFactor : (NSScreen.main?.backingScaleFactor ?? 2.0))
        return NSSize(width: raw.width / screenScale, height: raw.height / screenScale)
    }

    private func applyZoom(_ zoom: CGFloat, scrollToTop: Bool = false) {
        let clamped = min(6.0, max(0.2, zoom))
        currentZoom = clamped
        let base = logicalImageSize
        let scaledSize = NSSize(width: max(1, round(base.width * clamped)), height: max(1, round(base.height * clamped)))
        let clipSize = scrollView.contentView.bounds.size
        let viewW = clipSize.width > 1 ? clipSize.width : (contentView?.bounds.width ?? scaledSize.width)
        let viewH = clipSize.height > 1 ? clipSize.height : max(1, (contentView?.bounds.height ?? (scaledSize.height + 44)) - 44)
        let docW = max(viewW, scaledSize.width + 24)
        let docH = max(viewH, scaledSize.height + 24)
        if let doc = scrollView.documentView as? FlippedPreviewDocumentView {
            doc.frame = NSRect(origin: .zero, size: NSSize(width: docW, height: docH))
            let x = round((docW - scaledSize.width) * 0.5)
            let y = scaledSize.height + 24 > viewH ? 12 : round((docH - scaledSize.height) * 0.5)
            imageView.frame = NSRect(origin: NSPoint(x: x, y: y), size: scaledSize)
        }
        scrollView.magnification = 1.0
        if scrollToTop {
            scrollView.contentView.scroll(to: .zero)
            scrollView.reflectScrolledClipView(scrollView.contentView)
        }
        zoomLabel.stringValue = "\(Int(round(clamped * 100)))%"
    }

    override func setFrame(_ frameRect: NSRect, display flag: Bool) {
        super.setFrame(frameRect, display: flag)
        if scrollView.documentView != nil {
            applyZoom(currentZoom, scrollToTop: false)
        }
    }

    @objc private func zoomIn() { applyZoom(currentZoom * 1.3) }
    @objc private func zoomOut() { applyZoom(currentZoom / 1.3) }
    @objc private func zoomToActual() { applyZoom(1.0) }
    @objc private func copyImageToClipboard() {
        let pb = NSPasteboard.general
        pb.clearContents()
        pb.writeObjects([image])
        zoomLabel.stringValue = "已复制"
        DispatchQueue.main.asyncAfter(deadline: .now() + 1.2) { [weak self] in
            guard let self else { return }
            self.zoomLabel.stringValue = "\(Int(round(self.currentZoom * 100)))%"
        }
    }
    @objc private func zoomToFit() {
        let base = logicalImageSize
        let clip = scrollView.contentView.bounds.size
        let isLong = (base.height / max(base.width, 1)) > 2.0
        let z = isLong
            ? min(1.0, max(0.2, (clip.width - 24) / max(base.width, 1)))
            : min(1.0, max(0.2, min((clip.width - 24) / max(base.width, 1), (clip.height - 24) / max(base.height, 1))))
        fitZoom = z
        applyZoom(z, scrollToTop: isLong)
    }

    @objc private func toggleDoubleClickZoom() {
        if abs(currentZoom - fitZoom) < 0.08 {
            applyZoom(max(1.0, fitZoom * 2.0))
        } else {
            zoomToFit()
        }
    }

    override func cancelOperation(_ sender: Any?) {
        close()
    }
}

private final class FlippedPreviewDocumentView: NSView {
    override var isFlipped: Bool { true }
    init(imageView: NSImageView) {
        super.init(frame: .zero)
        addSubview(imageView)
    }
    required init?(coder: NSCoder) { fatalError() }
}

private var closureTargetKey: UInt8 = 0
final class ClosureTarget: NSObject {
    private let block: () -> Void
    private init(_ block: @escaping () -> Void) { self.block = block }
    @objc func invoke() { block() }
    static func attach(to owner: AnyObject, _ block: @escaping () -> Void) -> ClosureTarget {
        let t = ClosureTarget(block)
        objc_setAssociatedObject(owner, &closureTargetKey, t, .OBJC_ASSOCIATION_RETAIN_NONATOMIC)
        return t
    }
}

/// Real-time live danmaku right-side drawer modeled on upstream BiliDesk preview-live.png:
/// Anchor avatar/name/area/uptime header + "直播弹幕 实时" status bar + rounded chat cards with
/// inline fan-medal pills, colored danmaku text, SuperChat highlight, smart auto-scroll, and quick send box.
@MainActor
final class LiveDanmakuPanelView: NSView, NSTextFieldDelegate {
    var imageLoader: ((String) async -> NSImage?)?
    var onClose: (() -> Void)?
    var onSend: ((String) -> Void)?
    var onSendSticker: ((String) -> Void)?
    var onLoadEmoticons: (() async -> LiveEmoticonsResponse)?
    var onToast: ((String) -> Void)?

    private let avatarView = NSImageView()
    private let anchorNameLabel = NSTextField(labelWithString: "直播间")
    private let areaBadge = NSTextField(labelWithString: "")
    private let areaPill = NSView()
    private let metaLabel = NSTextField(labelWithString: "正在获取直播间信息…")
    private let closeBtn = NSButton(title: "", target: nil, action: nil)

    private let sectionTitle = NSTextField(labelWithString: "直播弹幕")
    private let liveDot = NSView()
    private let statusLabel = NSTextField(labelWithString: "连接中…")
    private let clearBtn = NSButton(title: "清空", target: nil, action: nil)

    // ---- Pinned Super Chat (SC / 醒目留言) Bar & Expandable Detail Card ----
    private let scSectionStack = NSStackView()
    private let scScrollView = NSScrollView()
    private let scPillStack = NSStackView()
    private let scDetailCard = NSView()
    private var scSectionZeroHeight: NSLayoutConstraint?
    private var activeSuperChats: [LiveSuperChatItem] = []
    private var selectedSuperChatId: Int64?
    private var scPillTimeLabels: [Int64: NSTextField] = [:]
    private weak var scDetailTimeLabel: NSTextField?
    private var scCountdownTimer: Timer?

    private let scrollView = NSScrollView()
    private let docView = FlippedView()
    private let stack = NSStackView()
    private let emptyHint = NSTextField(labelWithString: "等待实时弹幕…")
    private let jumpBottomBtn = NSButton(title: "↓ 有新弹幕", target: nil, action: nil)

    private let inputField = NSTextField()
    private let emoteBtn = NSButton(title: "", target: nil, action: nil)
    private let sendBtn = NSButton(title: "发送", target: nil, action: nil)

    private var roomMeta: LiveRoomSnapshot?
    private var loadedAvatarUrl: String = ""
    private var avatarTask: Task<Void, Never>?
    private var uptimeTimer: Timer?
    private var rowCount = 0
    private let maxRows = 240
    private var autoScrollEnabled = true
    private var pendingNewCount = 0
    private var medalBadgeCache: [String: NSImage] = [:]
    private var emoteImageCache: [String: NSImage] = [:]
    private var emoticonPackages: [LiveEmoticonPackage]?
    private var emoticonPopover: NSPopover?
    private var emoticonPickerVC: LiveEmoticonPickerController?

    override init(frame frameRect: NSRect) {
        super.init(frame: frameRect)
        wantsLayer = true
        translatesAutoresizingMaskIntoConstraints = false
        setupUI()
        startUptimeTimer()
    }

    required init?(coder: NSCoder) { fatalError("init(coder:) is not supported") }

    deinit {
        avatarTask?.cancel()
        uptimeTimer?.invalidate()
        scCountdownTimer?.invalidate()
    }

    private func setupUI() {
        // ---- Top Anchor Info Header ----
        let headerBox = NSView()
        headerBox.translatesAutoresizingMaskIntoConstraints = false

        avatarView.wantsLayer = true
        avatarView.layer?.cornerRadius = 19
        avatarView.layer?.masksToBounds = true
        avatarView.layer?.backgroundColor = NSColor.white.withAlphaComponent(0.12).cgColor
        avatarView.imageScaling = .scaleProportionallyUpOrDown
        avatarView.translatesAutoresizingMaskIntoConstraints = false

        anchorNameLabel.font = .systemFont(ofSize: 14, weight: .semibold)
        anchorNameLabel.textColor = .white
        anchorNameLabel.lineBreakMode = .byTruncatingTail
        anchorNameLabel.setContentCompressionResistancePriority(.defaultLow, for: .horizontal)
        anchorNameLabel.translatesAutoresizingMaskIntoConstraints = false

        areaPill.wantsLayer = true
        areaPill.layer?.cornerRadius = 5
        areaPill.layer?.backgroundColor = NSColor.white.withAlphaComponent(0.12).cgColor
        areaPill.isHidden = true
        areaPill.translatesAutoresizingMaskIntoConstraints = false

        areaBadge.font = .systemFont(ofSize: 10.5, weight: .medium)
        areaBadge.textColor = NSColor.white.withAlphaComponent(0.82)
        areaBadge.translatesAutoresizingMaskIntoConstraints = false
        areaPill.addSubview(areaBadge)

        metaLabel.font = .systemFont(ofSize: 11.5)
        metaLabel.textColor = NSColor.white.withAlphaComponent(0.62)
        metaLabel.lineBreakMode = .byTruncatingTail
        metaLabel.translatesAutoresizingMaskIntoConstraints = false

        closeBtn.image = NSImage(systemSymbolName: "xmark", accessibilityDescription: "收起实时弹幕")
        closeBtn.isBordered = false
        closeBtn.contentTintColor = NSColor.white.withAlphaComponent(0.72)
        closeBtn.target = self
        closeBtn.action = #selector(closeClicked)
        closeBtn.toolTip = "收起实时弹幕"
        closeBtn.translatesAutoresizingMaskIntoConstraints = false

        let nameRow = NSStackView(views: [anchorNameLabel, areaPill])
        nameRow.orientation = .horizontal
        nameRow.alignment = .centerY
        nameRow.spacing = 6
        nameRow.translatesAutoresizingMaskIntoConstraints = false

        headerBox.addSubview(avatarView)
        headerBox.addSubview(nameRow)
        headerBox.addSubview(metaLabel)
        headerBox.addSubview(closeBtn)

        let headerDivider = NSView()
        headerDivider.wantsLayer = true
        headerDivider.layer?.backgroundColor = NSColor.white.withAlphaComponent(0.08).cgColor
        headerDivider.translatesAutoresizingMaskIntoConstraints = false

        // ---- Section Header ("直播弹幕  实时") ----
        let sectionBar = NSView()
        sectionBar.translatesAutoresizingMaskIntoConstraints = false

        sectionTitle.font = .systemFont(ofSize: 13, weight: .semibold)
        sectionTitle.textColor = NSColor.white.withAlphaComponent(0.95)
        sectionTitle.translatesAutoresizingMaskIntoConstraints = false

        liveDot.wantsLayer = true
        liveDot.layer?.cornerRadius = 3
        liveDot.layer?.backgroundColor = NSColor.systemOrange.cgColor
        liveDot.translatesAutoresizingMaskIntoConstraints = false

        statusLabel.font = .systemFont(ofSize: 11.5)
        statusLabel.textColor = NSColor.white.withAlphaComponent(0.58)
        statusLabel.translatesAutoresizingMaskIntoConstraints = false

        clearBtn.isBordered = false
        clearBtn.font = .systemFont(ofSize: 11.5)
        clearBtn.contentTintColor = NSColor.white.withAlphaComponent(0.58)
        clearBtn.target = self
        clearBtn.action = #selector(clearClicked)
        clearBtn.translatesAutoresizingMaskIntoConstraints = false

        sectionBar.addSubview(sectionTitle)
        sectionBar.addSubview(liveDot)
        sectionBar.addSubview(statusLabel)
        sectionBar.addSubview(clearBtn)

        // ---- Pinned Super Chat (SC) Bar ----
        scSectionStack.orientation = .vertical
        scSectionStack.alignment = .leading
        scSectionStack.spacing = 6
        scSectionStack.isHidden = true
        scSectionStack.translatesAutoresizingMaskIntoConstraints = false

        scScrollView.drawsBackground = false
        scScrollView.hasHorizontalScroller = false
        scScrollView.hasVerticalScroller = false
        scScrollView.borderType = .noBorder
        scScrollView.translatesAutoresizingMaskIntoConstraints = false

        scPillStack.orientation = .horizontal
        scPillStack.alignment = .centerY
        scPillStack.spacing = 6
        scPillStack.edgeInsets = NSEdgeInsets(top: 2, left: 10, bottom: 2, right: 10)
        scPillStack.translatesAutoresizingMaskIntoConstraints = false
        scScrollView.documentView = scPillStack

        scDetailCard.wantsLayer = true
        scDetailCard.layer?.cornerRadius = 10
        scDetailCard.layer?.masksToBounds = true
        scDetailCard.isHidden = true
        scDetailCard.translatesAutoresizingMaskIntoConstraints = false

        scSectionStack.addArrangedSubview(scScrollView)
        scSectionStack.addArrangedSubview(scDetailCard)

        // ---- Real-Time Chat Scroll List ----
        scrollView.drawsBackground = false
        scrollView.hasVerticalScroller = true
        scrollView.autohidesScrollers = true
        scrollView.borderType = .noBorder
        scrollView.contentView.postsBoundsChangedNotifications = true
        scrollView.translatesAutoresizingMaskIntoConstraints = false

        docView.translatesAutoresizingMaskIntoConstraints = false
        stack.orientation = .vertical
        stack.alignment = .leading
        stack.spacing = 6
        stack.edgeInsets = NSEdgeInsets(top: 6, left: 10, bottom: 12, right: 10)
        stack.translatesAutoresizingMaskIntoConstraints = false
        docView.addSubview(stack)
        scrollView.documentView = docView

        NotificationCenter.default.addObserver(
            self,
            selector: #selector(scrollBoundsChanged),
            name: NSView.boundsDidChangeNotification,
            object: scrollView.contentView)

        emptyHint.font = .systemFont(ofSize: 12)
        emptyHint.textColor = NSColor.white.withAlphaComponent(0.45)
        emptyHint.alignment = .center
        emptyHint.translatesAutoresizingMaskIntoConstraints = false

        configureCenteredPillButton(
            jumpBottomBtn,
            title: "↓ 有新弹幕",
            font: .systemFont(ofSize: 11.5, weight: .semibold),
            textColor: .white,
            horizontalPadding: 12)
        jumpBottomBtn.layer?.cornerRadius = 13
        jumpBottomBtn.layer?.backgroundColor = NSColor(calibratedRed: 0.98, green: 0.45, blue: 0.60, alpha: 0.94).cgColor
        jumpBottomBtn.isHidden = true
        jumpBottomBtn.target = self
        jumpBottomBtn.action = #selector(jumpToBottomClicked)
        jumpBottomBtn.translatesAutoresizingMaskIntoConstraints = false

        // ---- Bottom Quick Send Bar ----
        let bottomDivider = NSView()
        bottomDivider.wantsLayer = true
        bottomDivider.layer?.backgroundColor = NSColor.white.withAlphaComponent(0.08).cgColor
        bottomDivider.translatesAutoresizingMaskIntoConstraints = false

        let sendBar = NSView()
        sendBar.translatesAutoresizingMaskIntoConstraints = false

        let inputCell = VerticallyCenteredTextFieldCell(textCell: "")
        inputCell.horizontalInset = 10
        inputCell.isEditable = true
        inputCell.isSelectable = true
        inputCell.usesSingleLineMode = true
        inputCell.isScrollable = true
        inputCell.wraps = false
        inputCell.lineBreakMode = .byTruncatingTail
        inputCell.drawsBackground = false
        inputCell.isBordered = false
        inputCell.isBezeled = false
        inputCell.font = .systemFont(ofSize: 12.5, weight: .regular)
        inputCell.textColor = .white
        inputCell.placeholderAttributedString = NSAttributedString(
            string: "发一条实时弹幕（最多 20 字）",
            attributes: [
                .font: NSFont.systemFont(ofSize: 12.5, weight: .regular),
                .foregroundColor: NSColor.white.withAlphaComponent(0.45)
            ])
        inputField.cell = inputCell
        inputField.allowsEditingTextAttributes = true
        inputField.importsGraphics = false
        inputField.focusRingType = .none
        inputField.appearance = NSAppearance(named: .darkAqua)
        inputField.wantsLayer = true
        inputField.layer?.backgroundColor = NSColor.white.withAlphaComponent(0.09).cgColor
        inputField.layer?.cornerRadius = 8
        inputField.layer?.borderWidth = 0.75
        inputField.layer?.borderColor = NSColor.white.withAlphaComponent(0.14).cgColor
        inputField.delegate = self
        inputField.translatesAutoresizingMaskIntoConstraints = false

        emoteBtn.image = NSImage(systemSymbolName: "face.smiling", accessibilityDescription: "表情与表情包")
        emoteBtn.isBordered = false
        emoteBtn.wantsLayer = true
        emoteBtn.layer?.cornerRadius = 8
        emoteBtn.layer?.backgroundColor = NSColor.white.withAlphaComponent(0.09).cgColor
        emoteBtn.layer?.borderWidth = 0.75
        emoteBtn.layer?.borderColor = NSColor.white.withAlphaComponent(0.14).cgColor
        emoteBtn.contentTintColor = NSColor.white.withAlphaComponent(0.84)
        emoteBtn.toolTip = "选择直播表情与表情包"
        emoteBtn.target = self
        emoteBtn.action = #selector(emoteButtonClicked)
        emoteBtn.translatesAutoresizingMaskIntoConstraints = false

        configureCenteredPillButton(
            sendBtn,
            title: "发送",
            font: .systemFont(ofSize: 12, weight: .semibold),
            textColor: .white,
            horizontalPadding: 10)
        sendBtn.layer?.cornerRadius = 8
        sendBtn.layer?.backgroundColor = NSColor(calibratedRed: 0.98, green: 0.45, blue: 0.60, alpha: 0.92).cgColor
        sendBtn.target = self
        sendBtn.action = #selector(sendClicked)
        sendBtn.translatesAutoresizingMaskIntoConstraints = false

        sendBar.addSubview(inputField)
        sendBar.addSubview(emoteBtn)
        sendBar.addSubview(sendBtn)

        addSubview(headerBox)
        addSubview(headerDivider)
        addSubview(sectionBar)
        addSubview(scSectionStack)
        addSubview(scrollView)
        addSubview(emptyHint)
        addSubview(jumpBottomBtn)
        addSubview(bottomDivider)
        addSubview(sendBar)

        NSLayoutConstraint.activate([
            headerBox.topAnchor.constraint(equalTo: topAnchor, constant: 10),
            headerBox.leadingAnchor.constraint(equalTo: leadingAnchor, constant: 12),
            headerBox.trailingAnchor.constraint(equalTo: trailingAnchor, constant: -10),
            headerBox.heightAnchor.constraint(equalToConstant: 44),

            avatarView.leadingAnchor.constraint(equalTo: headerBox.leadingAnchor),
            avatarView.centerYAnchor.constraint(equalTo: headerBox.centerYAnchor),
            avatarView.widthAnchor.constraint(equalToConstant: 38),
            avatarView.heightAnchor.constraint(equalToConstant: 38),

            closeBtn.trailingAnchor.constraint(equalTo: headerBox.trailingAnchor),
            closeBtn.topAnchor.constraint(equalTo: headerBox.topAnchor, constant: 2),
            closeBtn.widthAnchor.constraint(equalToConstant: 24),
            closeBtn.heightAnchor.constraint(equalToConstant: 24),

            nameRow.leadingAnchor.constraint(equalTo: avatarView.trailingAnchor, constant: 10),
            nameRow.trailingAnchor.constraint(lessThanOrEqualTo: closeBtn.leadingAnchor, constant: -6),
            nameRow.topAnchor.constraint(equalTo: avatarView.topAnchor, constant: 1),

            areaPill.heightAnchor.constraint(equalToConstant: 18),
            areaBadge.centerYAnchor.constraint(equalTo: areaPill.centerYAnchor),
            areaBadge.leadingAnchor.constraint(equalTo: areaPill.leadingAnchor, constant: 6),
            areaBadge.trailingAnchor.constraint(equalTo: areaPill.trailingAnchor, constant: -6),

            metaLabel.leadingAnchor.constraint(equalTo: avatarView.trailingAnchor, constant: 10),
            metaLabel.trailingAnchor.constraint(equalTo: headerBox.trailingAnchor, constant: -4),
            metaLabel.bottomAnchor.constraint(equalTo: avatarView.bottomAnchor, constant: -1),

            headerDivider.topAnchor.constraint(equalTo: headerBox.bottomAnchor, constant: 10),
            headerDivider.leadingAnchor.constraint(equalTo: leadingAnchor, constant: 12),
            headerDivider.trailingAnchor.constraint(equalTo: trailingAnchor, constant: -12),
            headerDivider.heightAnchor.constraint(equalToConstant: 1),

            sectionBar.topAnchor.constraint(equalTo: headerDivider.bottomAnchor, constant: 8),
            sectionBar.leadingAnchor.constraint(equalTo: leadingAnchor, constant: 12),
            sectionBar.trailingAnchor.constraint(equalTo: trailingAnchor, constant: -12),
            sectionBar.heightAnchor.constraint(equalToConstant: 22),

            sectionTitle.leadingAnchor.constraint(equalTo: sectionBar.leadingAnchor),
            sectionTitle.centerYAnchor.constraint(equalTo: sectionBar.centerYAnchor),

            liveDot.leadingAnchor.constraint(equalTo: sectionTitle.trailingAnchor, constant: 8),
            liveDot.centerYAnchor.constraint(equalTo: sectionBar.centerYAnchor),
            liveDot.widthAnchor.constraint(equalToConstant: 6),
            liveDot.heightAnchor.constraint(equalToConstant: 6),

            statusLabel.leadingAnchor.constraint(equalTo: liveDot.trailingAnchor, constant: 5),
            statusLabel.centerYAnchor.constraint(equalTo: sectionBar.centerYAnchor),

            clearBtn.trailingAnchor.constraint(equalTo: sectionBar.trailingAnchor),
            clearBtn.centerYAnchor.constraint(equalTo: sectionBar.centerYAnchor),

            scSectionStack.topAnchor.constraint(equalTo: sectionBar.bottomAnchor, constant: 4),
            scSectionStack.leadingAnchor.constraint(equalTo: leadingAnchor),
            scSectionStack.trailingAnchor.constraint(equalTo: trailingAnchor),

            scScrollView.widthAnchor.constraint(equalTo: scSectionStack.widthAnchor),
            scScrollView.heightAnchor.constraint(equalToConstant: 34),
            scPillStack.topAnchor.constraint(equalTo: scScrollView.contentView.topAnchor),
            scPillStack.bottomAnchor.constraint(equalTo: scScrollView.contentView.bottomAnchor),
            scPillStack.leadingAnchor.constraint(equalTo: scScrollView.contentView.leadingAnchor),
            scPillStack.heightAnchor.constraint(equalTo: scScrollView.contentView.heightAnchor),

            scDetailCard.leadingAnchor.constraint(equalTo: scSectionStack.leadingAnchor, constant: 10),
            scDetailCard.trailingAnchor.constraint(equalTo: scSectionStack.trailingAnchor, constant: -10),

            scrollView.topAnchor.constraint(equalTo: scSectionStack.bottomAnchor, constant: 2),
            scrollView.leadingAnchor.constraint(equalTo: leadingAnchor),
            scrollView.trailingAnchor.constraint(equalTo: trailingAnchor),
            scrollView.bottomAnchor.constraint(equalTo: bottomDivider.topAnchor),

            docView.topAnchor.constraint(equalTo: scrollView.contentView.topAnchor),
            docView.leadingAnchor.constraint(equalTo: scrollView.contentView.leadingAnchor),
            docView.trailingAnchor.constraint(equalTo: scrollView.contentView.trailingAnchor),
            docView.widthAnchor.constraint(equalTo: scrollView.contentView.widthAnchor),

            stack.topAnchor.constraint(equalTo: docView.topAnchor),
            stack.leadingAnchor.constraint(equalTo: docView.leadingAnchor),
            stack.trailingAnchor.constraint(equalTo: docView.trailingAnchor),
            stack.bottomAnchor.constraint(equalTo: docView.bottomAnchor),

            emptyHint.centerXAnchor.constraint(equalTo: scrollView.centerXAnchor),
            emptyHint.centerYAnchor.constraint(equalTo: scrollView.centerYAnchor),

            jumpBottomBtn.centerXAnchor.constraint(equalTo: scrollView.centerXAnchor),
            jumpBottomBtn.bottomAnchor.constraint(equalTo: scrollView.bottomAnchor, constant: -10),
            jumpBottomBtn.heightAnchor.constraint(equalToConstant: 26),
            jumpBottomBtn.widthAnchor.constraint(greaterThanOrEqualToConstant: 96),

            bottomDivider.leadingAnchor.constraint(equalTo: leadingAnchor),
            bottomDivider.trailingAnchor.constraint(equalTo: trailingAnchor),
            bottomDivider.bottomAnchor.constraint(equalTo: sendBar.topAnchor),
            bottomDivider.heightAnchor.constraint(equalToConstant: 1),

            sendBar.leadingAnchor.constraint(equalTo: leadingAnchor, constant: 10),
            sendBar.trailingAnchor.constraint(equalTo: trailingAnchor, constant: -10),
            sendBar.bottomAnchor.constraint(equalTo: bottomAnchor, constant: -10),
            sendBar.heightAnchor.constraint(equalToConstant: 36),

            inputField.leadingAnchor.constraint(equalTo: sendBar.leadingAnchor),
            inputField.trailingAnchor.constraint(equalTo: emoteBtn.leadingAnchor, constant: -6),
            inputField.centerYAnchor.constraint(equalTo: sendBar.centerYAnchor),
            inputField.heightAnchor.constraint(equalToConstant: 30),

            emoteBtn.trailingAnchor.constraint(equalTo: sendBtn.leadingAnchor, constant: -6),
            emoteBtn.centerYAnchor.constraint(equalTo: sendBar.centerYAnchor),
            emoteBtn.widthAnchor.constraint(equalToConstant: 30),
            emoteBtn.heightAnchor.constraint(equalToConstant: 30),

            sendBtn.trailingAnchor.constraint(equalTo: sendBar.trailingAnchor),
            sendBtn.centerYAnchor.constraint(equalTo: sendBar.centerYAnchor),
            sendBtn.widthAnchor.constraint(equalToConstant: 52),
            sendBtn.heightAnchor.constraint(equalToConstant: 30)
        ])
        let zeroH = scSectionStack.heightAnchor.constraint(equalToConstant: 0)
        zeroH.isActive = true
        scSectionZeroHeight = zeroH
    }

    func reset(fallbackTitle: String) {
        roomMeta = nil
        loadedAvatarUrl = ""
        avatarTask?.cancel()
        avatarView.image = nil
        emoticonPackages = nil
        emoticonPopover?.performClose(nil)
        activeSuperChats = []
        selectedSuperChatId = nil
        scCountdownTimer?.invalidate()
        scCountdownTimer = nil
        rebuildSuperChatUI()
        anchorNameLabel.stringValue = fallbackTitle.isEmpty ? "直播间" : fallbackTitle
        areaPill.isHidden = true
        metaLabel.stringValue = "正在获取直播间信息…"
        clearMessages()
        updateStatus(connected: false, status: "连接中…")
    }

    func updateRoom(_ room: LiveRoomSnapshot) {
        roomMeta = room
        if !room.anchorName.isEmpty { anchorNameLabel.stringValue = room.anchorName }
        if !room.areaName.isEmpty {
            areaBadge.stringValue = room.areaName
            areaPill.isHidden = false
        } else {
            areaPill.isHidden = true
        }
        refreshMetaLine()
        if !room.anchorFace.isEmpty && room.anchorFace != loadedAvatarUrl {
            loadedAvatarUrl = room.anchorFace
            avatarTask?.cancel()
            let face = room.anchorFace
            avatarTask = Task { [weak self] in
                guard let self, let loader = self.imageLoader else { return }
                if let img = await loader(face), !Task.isCancelled {
                    self.avatarView.image = img
                }
            }
        }
    }

    func updateStatus(connected: Bool, status: String) {
        liveDot.layer?.backgroundColor = (connected ? NSColor.systemGreen : NSColor.systemOrange).cgColor
        statusLabel.stringValue = connected ? "实时" : status
    }

    // MARK: - Super Chat (SC / 醒目留言)

    func updateSuperChats(_ items: [LiveSuperChatItem]) {
        let now = Int64(Date().timeIntervalSince1970)
        let valid = items.filter { $0.endTime > now }
        if valid == activeSuperChats { return }
        activeSuperChats = valid
        if let sel = selectedSuperChatId, !valid.contains(where: { $0.id == sel }) {
            selectedSuperChatId = nil
        }
        rebuildSuperChatUI()
        updateSuperChatTimerState()
    }

    private func updateSuperChatTimerState() {
        if activeSuperChats.isEmpty {
            scCountdownTimer?.invalidate()
            scCountdownTimer = nil
        } else if scCountdownTimer == nil {
            scCountdownTimer = Timer.scheduledTimer(withTimeInterval: 1.0, repeats: true) { [weak self] _ in
                MainActor.assumeIsolated { self?.tickSuperChatCountdowns() }
            }
        }
    }

    private func tickSuperChatCountdowns() {
        let now = Int64(Date().timeIntervalSince1970)
        let beforeCount = activeSuperChats.count
        activeSuperChats.removeAll { $0.endTime <= now }
        if activeSuperChats.count != beforeCount {
            if let sel = selectedSuperChatId, !activeSuperChats.contains(where: { $0.id == sel }) {
                selectedSuperChatId = nil
            }
            rebuildSuperChatUI()
            updateSuperChatTimerState()
            return
        }
        for sc in activeSuperChats {
            let rem = max(0, Int(sc.endTime - now))
            let formatted = formatScCountdown(rem)
            scPillTimeLabels[sc.id]?.stringValue = formatted
            if sc.id == selectedSuperChatId {
                scDetailTimeLabel?.stringValue = "剩余 \(formatted)"
            }
        }
    }

    private func formatScCountdown(_ seconds: Int) -> String {
        let s = max(0, seconds)
        if s >= 3600 {
            return String(format: "%d:%02d:%02d", s / 3600, (s % 3600) / 60, s % 60)
        }
        return String(format: "%02d:%02d", s / 60, s % 60)
    }

    private func parseHexColor(_ hex: String) -> NSColor? {
        let clean = hex.trimmingCharacters(in: .whitespacesAndNewlines).replacingOccurrences(of: "#", with: "")
        guard clean.count == 6, let val = UInt32(clean, radix: 16) else { return nil }
        return NSColor(
            calibratedRed: CGFloat((val >> 16) & 255) / 255.0,
            green: CGFloat((val >> 8) & 255) / 255.0,
            blue: CGFloat(val & 255) / 255.0,
            alpha: 1.0)
    }

    private func scTierAccentColor(price: Int, bgBottomHex: String?) -> NSColor {
        if let hex = bgBottomHex, !hex.isEmpty, let parsed = parseHexColor(hex) {
            return parsed
        }
        switch price {
        case ..<50:   return NSColor(calibratedRed: 0.165, green: 0.376, blue: 0.698, alpha: 1) // #2A60B2
        case ..<100:  return NSColor(calibratedRed: 0.259, green: 0.490, blue: 0.620, alpha: 1) // #427D9E
        case ..<500:  return NSColor(calibratedRed: 0.886, green: 0.710, blue: 0.169, alpha: 1) // #E2B52B
        case ..<1000: return NSColor(calibratedRed: 0.878, green: 0.580, blue: 0.263, alpha: 1) // #E09443
        case ..<2000: return NSColor(calibratedRed: 0.898, green: 0.302, blue: 0.302, alpha: 1) // #E54D4D
        default:      return NSColor(calibratedRed: 0.671, green: 0.102, blue: 0.196, alpha: 1) // #AB1A32
        }
    }

    private func rebuildSuperChatUI() {
        for v in scPillStack.arrangedSubviews {
            scPillStack.removeArrangedSubview(v)
            v.removeFromSuperview()
        }
        scPillTimeLabels.removeAll()

        guard !activeSuperChats.isEmpty else {
            scDetailCard.isHidden = true
            scSectionStack.isHidden = true
            scSectionZeroHeight?.isActive = true
            return
        }

        scSectionZeroHeight?.isActive = false
        scSectionStack.isHidden = false
        let now = Int64(Date().timeIntervalSince1970)

        for sc in activeSuperChats {
            let accent = scTierAccentColor(price: sc.price, bgBottomHex: sc.bgBottomColor)
            let isSelected = (sc.id == selectedSuperChatId)

            let pill = NSButton(title: "", target: self, action: #selector(scPillClicked(_:)))
            pill.isBordered = false
            pill.tag = Int(truncatingIfNeeded: sc.id)
            pill.identifier = NSUserInterfaceItemIdentifier("sc-\(sc.id)")
            pill.wantsLayer = true
            pill.layer?.cornerRadius = 14
            pill.layer?.backgroundColor = accent.withAlphaComponent(isSelected ? 0.96 : 0.82).cgColor
            pill.layer?.borderWidth = isSelected ? 1.5 : 0.75
            pill.layer?.borderColor = (isSelected ? NSColor.white : NSColor.white.withAlphaComponent(0.28)).cgColor
            pill.toolTip = "\(sc.userName) ¥\(sc.price)：\(sc.message)"
            pill.translatesAutoresizingMaskIntoConstraints = false

            let avatar = NSImageView()
            avatar.wantsLayer = true
            avatar.layer?.cornerRadius = 9
            avatar.layer?.masksToBounds = true
            avatar.layer?.backgroundColor = NSColor.white.withAlphaComponent(0.22).cgColor
            avatar.imageScaling = .scaleProportionallyUpOrDown
            avatar.translatesAutoresizingMaskIntoConstraints = false
            if !sc.userFace.isEmpty {
                if let cached = emoteImageCache[sc.userFace] {
                    avatar.image = cached
                } else {
                    let faceUrl = sc.userFace
                    Task { [weak self, weak avatar] in
                        guard let self, let avatar else { return }
                        if let img = await self.loadCachedEmote(faceUrl) { avatar.image = img }
                    }
                }
            }

            let priceLabel = NSTextField(labelWithString: "¥\(sc.price)")
            priceLabel.font = .systemFont(ofSize: 11.5, weight: .bold)
            priceLabel.textColor = .white
            priceLabel.translatesAutoresizingMaskIntoConstraints = false

            let rem = max(0, Int(sc.endTime - now))
            let timeLabel = NSTextField(labelWithString: formatScCountdown(rem))
            timeLabel.font = .monospacedDigitSystemFont(ofSize: 10.5, weight: .medium)
            timeLabel.textColor = NSColor.white.withAlphaComponent(0.88)
            timeLabel.translatesAutoresizingMaskIntoConstraints = false
            scPillTimeLabels[sc.id] = timeLabel

            let inner = NSStackView(views: [avatar, priceLabel, timeLabel])
            inner.orientation = .horizontal
            inner.alignment = .centerY
            inner.spacing = 4
            inner.translatesAutoresizingMaskIntoConstraints = false
            pill.addSubview(inner)

            NSLayoutConstraint.activate([
                pill.heightAnchor.constraint(equalToConstant: 28),
                avatar.widthAnchor.constraint(equalToConstant: 18),
                avatar.heightAnchor.constraint(equalToConstant: 18),
                inner.leadingAnchor.constraint(equalTo: pill.leadingAnchor, constant: 5),
                inner.trailingAnchor.constraint(equalTo: pill.trailingAnchor, constant: -8),
                inner.centerYAnchor.constraint(equalTo: pill.centerYAnchor)
            ])
            scPillStack.addArrangedSubview(pill)
        }

        rebuildSuperChatDetailCard()
    }

    private func rebuildSuperChatDetailCard() {
        for sub in scDetailCard.subviews { sub.removeFromSuperview() }
        scDetailTimeLabel = nil

        guard let selId = selectedSuperChatId,
              let sc = activeSuperChats.first(where: { $0.id == selId }) else {
            scDetailCard.isHidden = true
            return
        }

        let accent = scTierAccentColor(price: sc.price, bgBottomHex: sc.bgBottomColor)
        let headerTint = accent.blended(withFraction: 0.35, of: .black) ?? accent
        scDetailCard.isHidden = false
        scDetailCard.layer?.backgroundColor = accent.withAlphaComponent(0.94).cgColor
        scDetailCard.layer?.borderWidth = 1
        scDetailCard.layer?.borderColor = NSColor.white.withAlphaComponent(0.24).cgColor

        let topBar = NSView()
        topBar.wantsLayer = true
        topBar.layer?.backgroundColor = headerTint.withAlphaComponent(0.88).cgColor
        topBar.translatesAutoresizingMaskIntoConstraints = false

        let avatar = NSImageView()
        avatar.wantsLayer = true
        avatar.layer?.cornerRadius = 13
        avatar.layer?.masksToBounds = true
        avatar.layer?.backgroundColor = NSColor.white.withAlphaComponent(0.2).cgColor
        avatar.imageScaling = .scaleProportionallyUpOrDown
        avatar.translatesAutoresizingMaskIntoConstraints = false
        if !sc.userFace.isEmpty {
            if let cached = emoteImageCache[sc.userFace] {
                avatar.image = cached
            } else {
                let faceUrl = sc.userFace
                Task { [weak self, weak avatar] in
                    guard let self, let avatar else { return }
                    if let img = await self.loadCachedEmote(faceUrl) { avatar.image = img }
                }
            }
        }

        let nameLabel = NSTextField(labelWithString: sc.userName.isEmpty ? "观众" : sc.userName)
        nameLabel.font = .systemFont(ofSize: 12, weight: .semibold)
        nameLabel.textColor = .white
        nameLabel.lineBreakMode = .byTruncatingTail
        nameLabel.setContentCompressionResistancePriority(.defaultLow, for: .horizontal)
        nameLabel.translatesAutoresizingMaskIntoConstraints = false

        let now = Int64(Date().timeIntervalSince1970)
        let rem = max(0, Int(sc.endTime - now))
        let subLabel = NSTextField(labelWithString: "¥\(sc.price)  ·  ")
        subLabel.font = .systemFont(ofSize: 11, weight: .bold)
        subLabel.textColor = NSColor(calibratedRed: 1.0, green: 0.93, blue: 0.65, alpha: 1)
        subLabel.translatesAutoresizingMaskIntoConstraints = false

        let timeLabel = NSTextField(labelWithString: "剩余 \(formatScCountdown(rem))")
        timeLabel.font = .monospacedDigitSystemFont(ofSize: 10.5, weight: .medium)
        timeLabel.textColor = NSColor.white.withAlphaComponent(0.84)
        timeLabel.translatesAutoresizingMaskIntoConstraints = false
        scDetailTimeLabel = timeLabel

        let closeBtn = NSButton(title: "", target: self, action: #selector(closeSuperChatDetail))
        closeBtn.image = NSImage(systemSymbolName: "xmark", accessibilityDescription: "收起醒目留言")
        closeBtn.isBordered = false
        closeBtn.contentTintColor = NSColor.white.withAlphaComponent(0.85)
        closeBtn.translatesAutoresizingMaskIntoConstraints = false

        let metaRow = NSStackView(views: [subLabel, timeLabel])
        metaRow.orientation = .horizontal
        metaRow.alignment = .centerY
        metaRow.spacing = 0
        metaRow.translatesAutoresizingMaskIntoConstraints = false

        topBar.addSubview(avatar)
        topBar.addSubview(nameLabel)
        topBar.addSubview(metaRow)
        topBar.addSubview(closeBtn)

        let bodyLabel = NSTextField(wrappingLabelWithString: sc.message)
        bodyLabel.font = .systemFont(ofSize: 12.5, weight: .medium)
        bodyLabel.textColor = .white
        bodyLabel.isSelectable = true
        bodyLabel.translatesAutoresizingMaskIntoConstraints = false

        scDetailCard.addSubview(topBar)
        scDetailCard.addSubview(bodyLabel)

        NSLayoutConstraint.activate([
            topBar.topAnchor.constraint(equalTo: scDetailCard.topAnchor),
            topBar.leadingAnchor.constraint(equalTo: scDetailCard.leadingAnchor),
            topBar.trailingAnchor.constraint(equalTo: scDetailCard.trailingAnchor),
            topBar.heightAnchor.constraint(equalToConstant: 40),

            avatar.leadingAnchor.constraint(equalTo: topBar.leadingAnchor, constant: 8),
            avatar.centerYAnchor.constraint(equalTo: topBar.centerYAnchor),
            avatar.widthAnchor.constraint(equalToConstant: 26),
            avatar.heightAnchor.constraint(equalToConstant: 26),

            closeBtn.trailingAnchor.constraint(equalTo: topBar.trailingAnchor, constant: -6),
            closeBtn.centerYAnchor.constraint(equalTo: topBar.centerYAnchor),
            closeBtn.widthAnchor.constraint(equalToConstant: 20),
            closeBtn.heightAnchor.constraint(equalToConstant: 20),

            nameLabel.leadingAnchor.constraint(equalTo: avatar.trailingAnchor, constant: 8),
            nameLabel.trailingAnchor.constraint(lessThanOrEqualTo: closeBtn.leadingAnchor, constant: -4),
            nameLabel.topAnchor.constraint(equalTo: topBar.topAnchor, constant: 5),

            metaRow.leadingAnchor.constraint(equalTo: avatar.trailingAnchor, constant: 8),
            metaRow.trailingAnchor.constraint(lessThanOrEqualTo: closeBtn.leadingAnchor, constant: -4),
            metaRow.bottomAnchor.constraint(equalTo: topBar.bottomAnchor, constant: -5),

            bodyLabel.topAnchor.constraint(equalTo: topBar.bottomAnchor, constant: 7),
            bodyLabel.leadingAnchor.constraint(equalTo: scDetailCard.leadingAnchor, constant: 10),
            bodyLabel.trailingAnchor.constraint(equalTo: scDetailCard.trailingAnchor, constant: -10),
            bodyLabel.bottomAnchor.constraint(equalTo: scDetailCard.bottomAnchor, constant: -8)
        ])
    }

    @objc private func scPillClicked(_ sender: NSButton) {
        if let rawId = sender.identifier?.rawValue, rawId.hasPrefix("sc-"),
           let scId = Int64(rawId.dropFirst(3)) {
            selectedSuperChatId = (selectedSuperChatId == scId) ? nil : scId
            rebuildSuperChatUI()
        }
    }

    @objc private func closeSuperChatDetail() {
        selectedSuperChatId = nil
        rebuildSuperChatUI()
    }

    func append(_ items: [LiveDanmakuItem]) {
        guard !items.isEmpty else { return }
        emptyHint.isHidden = true
        let shouldStick = autoScrollEnabled || isNearBottom()
        for item in items {
            let row = buildMessageRow(item)
            stack.addArrangedSubview(row)
            row.widthAnchor.constraint(equalTo: stack.widthAnchor, constant: -20).isActive = true
            rowCount += 1
        }
        while rowCount > maxRows, let first = stack.arrangedSubviews.first {
            stack.removeArrangedSubview(first)
            first.removeFromSuperview()
            rowCount -= 1
        }
        if shouldStick {
            pendingNewCount = 0
            jumpBottomBtn.isHidden = true
            DispatchQueue.main.async { [weak self] in self?.scrollToBottom() }
        } else {
            pendingNewCount += items.count
            jumpBottomBtn.title = "↓ \(min(99, pendingNewCount))\(pendingNewCount > 99 ? "+" : "") 条新弹幕"
            jumpBottomBtn.isHidden = false
        }
    }

    func clearMessages() {
        for v in stack.arrangedSubviews {
            stack.removeArrangedSubview(v)
            v.removeFromSuperview()
        }
        rowCount = 0
        pendingNewCount = 0
        autoScrollEnabled = true
        jumpBottomBtn.isHidden = true
        emptyHint.isHidden = false
    }

    private func buildPrefixAttributedString(for item: LiveDanmakuItem, isSC: Bool, para: NSMutableParagraphStyle) -> NSMutableAttributedString {
        let text = NSMutableAttributedString()
        if isSC {
            let price = item.superChatPrice ?? 0
            let scText = price > 0 ? "SC ¥\(price)" : "SC"
            if let badge = renderPillBadge(text: scText, bg: NSColor(calibratedRed: 0.94, green: 0.65, blue: 0.10, alpha: 1)) {
                let att = NSTextAttachment()
                att.image = badge
                att.bounds = CGRect(x: 0, y: -3.5, width: badge.size.width, height: badge.size.height)
                text.append(NSAttributedString(attachment: att))
                text.append(NSAttributedString(string: " "))
            }
        }

        if let mName = item.medalName, !mName.isEmpty, let mLvl = item.medalLevel, mLvl > 0 {
            let badgeImg = medalBadge(name: mName, level: mLvl, rawColor: item.medalColor ?? 0)
            let att = NSTextAttachment()
            att.image = badgeImg
            att.bounds = CGRect(x: 0, y: -3.5, width: badgeImg.size.width, height: badgeImg.size.height)
            text.append(NSAttributedString(attachment: att))
            text.append(NSAttributedString(string: " "))
        }

        if let user = item.userName, !user.isEmpty {
            text.append(NSAttributedString(string: "\(user)：", attributes: [
                .font: NSFont.systemFont(ofSize: 12.5, weight: .medium),
                .foregroundColor: isSC
                    ? NSColor(calibratedRed: 1.0, green: 0.88, blue: 0.55, alpha: 0.96)
                    : NSColor.white.withAlphaComponent(0.64),
                .paragraphStyle: para
            ]))
        }
        return text
    }

    private func loadCachedEmote(_ url: String) async -> NSImage? {
        if let cached = emoteImageCache[url] { return cached }
        guard let loader = imageLoader, let img = await loader(url) else { return nil }
        if emoteImageCache.count > 300 { emoteImageCache.removeAll() }
        emoteImageCache[url] = img
        return img
    }

    private func buildSuperChatMessageRow(_ item: LiveDanmakuItem) -> NSView {
        let price = item.superChatPrice ?? 0
        let accent = scTierAccentColor(price: price, bgBottomHex: item.scBgBottomColor)
        let headerTint = accent.blended(withFraction: 0.32, of: .black) ?? accent

        let card = NSView()
        card.wantsLayer = true
        card.layer?.cornerRadius = 9
        card.layer?.masksToBounds = true
        card.layer?.backgroundColor = accent.withAlphaComponent(0.90).cgColor
        card.layer?.borderWidth = 0.8
        card.layer?.borderColor = NSColor.white.withAlphaComponent(0.22).cgColor
        card.translatesAutoresizingMaskIntoConstraints = false

        let topBar = NSView()
        topBar.wantsLayer = true
        topBar.layer?.backgroundColor = headerTint.withAlphaComponent(0.88).cgColor
        topBar.translatesAutoresizingMaskIntoConstraints = false

        let headerRow = NSStackView()
        headerRow.orientation = .horizontal
        headerRow.alignment = .centerY
        headerRow.spacing = 6
        headerRow.translatesAutoresizingMaskIntoConstraints = false

        if let face = item.userFace, !face.isEmpty {
            let avatar = NSImageView()
            avatar.wantsLayer = true
            avatar.layer?.cornerRadius = 10
            avatar.layer?.masksToBounds = true
            avatar.layer?.backgroundColor = NSColor.white.withAlphaComponent(0.2).cgColor
            avatar.imageScaling = .scaleProportionallyUpOrDown
            avatar.translatesAutoresizingMaskIntoConstraints = false
            NSLayoutConstraint.activate([
                avatar.widthAnchor.constraint(equalToConstant: 20),
                avatar.heightAnchor.constraint(equalToConstant: 20)
            ])
            if let cached = emoteImageCache[face] {
                avatar.image = cached
            } else {
                Task { [weak self, weak avatar] in
                    guard let self, let avatar else { return }
                    if let img = await self.loadCachedEmote(face) { avatar.image = img }
                }
            }
            headerRow.addArrangedSubview(avatar)
        }

        let nameLabel = NSTextField(labelWithString: (item.userName?.isEmpty == false) ? item.userName! : "观众")
        nameLabel.font = .systemFont(ofSize: 12, weight: .semibold)
        nameLabel.textColor = .white
        nameLabel.lineBreakMode = .byTruncatingTail
        nameLabel.setContentCompressionResistancePriority(.defaultLow, for: .horizontal)
        headerRow.addArrangedSubview(nameLabel)

        let spacer = NSView()
        spacer.setContentHuggingPriority(.defaultLow, for: .horizontal)
        headerRow.addArrangedSubview(spacer)

        let priceBadge = NSTextField(labelWithString: price > 0 ? "SC ¥\(price)" : "SC")
        priceBadge.font = .systemFont(ofSize: 11, weight: .bold)
        priceBadge.textColor = NSColor(calibratedRed: 1.0, green: 0.94, blue: 0.68, alpha: 1)
        priceBadge.setContentHuggingPriority(.required, for: .horizontal)
        headerRow.addArrangedSubview(priceBadge)

        topBar.addSubview(headerRow)

        let bodyLabel = NSTextField(wrappingLabelWithString: item.text)
        bodyLabel.font = .systemFont(ofSize: 12.5, weight: .medium)
        bodyLabel.textColor = .white
        bodyLabel.isSelectable = true
        bodyLabel.translatesAutoresizingMaskIntoConstraints = false

        card.addSubview(topBar)
        card.addSubview(bodyLabel)

        NSLayoutConstraint.activate([
            topBar.topAnchor.constraint(equalTo: card.topAnchor),
            topBar.leadingAnchor.constraint(equalTo: card.leadingAnchor),
            topBar.trailingAnchor.constraint(equalTo: card.trailingAnchor),
            topBar.heightAnchor.constraint(equalToConstant: 30),

            headerRow.leadingAnchor.constraint(equalTo: topBar.leadingAnchor, constant: 8),
            headerRow.trailingAnchor.constraint(equalTo: topBar.trailingAnchor, constant: -8),
            headerRow.centerYAnchor.constraint(equalTo: topBar.centerYAnchor),

            bodyLabel.topAnchor.constraint(equalTo: topBar.bottomAnchor, constant: 6),
            bodyLabel.leadingAnchor.constraint(equalTo: card.leadingAnchor, constant: 9),
            bodyLabel.trailingAnchor.constraint(equalTo: card.trailingAnchor, constant: -9),
            bodyLabel.bottomAnchor.constraint(equalTo: card.bottomAnchor, constant: -7)
        ])
        return card
    }

    private func buildMessageRow(_ item: LiveDanmakuItem) -> NSView {
        let isSC = item.isSuperChat == true
        if isSC {
            return buildSuperChatMessageRow(item)
        }
        let bubble = NSView()
        bubble.wantsLayer = true
        bubble.layer?.cornerRadius = 8
        bubble.layer?.borderWidth = 0.75
        bubble.layer?.backgroundColor = NSColor.white.withAlphaComponent(0.065).cgColor
        bubble.layer?.borderColor = NSColor.white.withAlphaComponent(0.075).cgColor
        bubble.translatesAutoresizingMaskIntoConstraints = false

        let para = NSMutableParagraphStyle()
        para.lineSpacing = 2.5
        let prefix = buildPrefixAttributedString(for: item, isSC: isSC, para: para)

        // Case 1: Big Live Sticker (表情包)
        if let stickerUrl = item.stickerUrl, !stickerUrl.isEmpty {
            let contentStack = NSStackView()
            contentStack.orientation = .vertical
            contentStack.alignment = .leading
            contentStack.spacing = 5
            contentStack.translatesAutoresizingMaskIntoConstraints = false

            if prefix.length > 0 {
                let headerLabel = NSTextField(wrappingLabelWithString: "")
                headerLabel.attributedStringValue = prefix
                headerLabel.isSelectable = true
                headerLabel.allowsEditingTextAttributes = false
                headerLabel.translatesAutoresizingMaskIntoConstraints = false
                contentStack.addArrangedSubview(headerLabel)
            }

            let rawW = CGFloat(item.stickerWidth ?? 0)
            let rawH = CGFloat(item.stickerHeight ?? 0)
            let displaySize: NSSize
            if rawW > 0 && rawH > 0 {
                let ratio = rawW / rawH
                let targetH: CGFloat = ratio > 2.2 ? 44 : 56
                let w = min(156, max(42, round(targetH * ratio)))
                let h = min(66, max(38, round(w / max(0.4, ratio))))
                displaySize = NSSize(width: w, height: h)
            } else {
                displaySize = NSSize(width: 56, height: 56)
            }

            let stickerView = NSImageView()
            stickerView.animates = true
            stickerView.imageScaling = .scaleProportionallyUpOrDown
            stickerView.wantsLayer = true
            stickerView.layer?.cornerRadius = 6
            stickerView.layer?.masksToBounds = true
            stickerView.toolTip = item.text
            stickerView.translatesAutoresizingMaskIntoConstraints = false
            NSLayoutConstraint.activate([
                stickerView.widthAnchor.constraint(equalToConstant: displaySize.width),
                stickerView.heightAnchor.constraint(equalToConstant: displaySize.height)
            ])

            if let cached = emoteImageCache[stickerUrl] {
                stickerView.image = cached
                stickerView.layer?.backgroundColor = NSColor.clear.cgColor
            } else {
                stickerView.layer?.backgroundColor = NSColor.white.withAlphaComponent(0.06).cgColor
                let fallbackText = item.text
                Task { [weak self, weak stickerView, weak contentStack] in
                    guard let self, let stickerView else { return }
                    if let img = await self.loadCachedEmote(stickerUrl) {
                        stickerView.image = img
                        stickerView.layer?.backgroundColor = NSColor.clear.cgColor
                    } else if let contentStack, !fallbackText.isEmpty {
                        stickerView.isHidden = true
                        let fallbackLabel = NSTextField(wrappingLabelWithString: fallbackText)
                        fallbackLabel.font = .systemFont(ofSize: 12.5)
                        fallbackLabel.textColor = NSColor.white.withAlphaComponent(0.75)
                        contentStack.addArrangedSubview(fallbackLabel)
                    }
                }
            }

            contentStack.addArrangedSubview(stickerView)
            bubble.addSubview(contentStack)
            NSLayoutConstraint.activate([
                contentStack.topAnchor.constraint(equalTo: bubble.topAnchor, constant: 6),
                contentStack.bottomAnchor.constraint(equalTo: bubble.bottomAnchor, constant: -6),
                contentStack.leadingAnchor.constraint(equalTo: bubble.leadingAnchor, constant: 9),
                contentStack.trailingAnchor.constraint(equalTo: bubble.trailingAnchor, constant: -9)
            ])
            return bubble
        }

        // Case 2 & 3: Text message (with optional inline emotes 小表情)
        let bodyFont = NSFont.systemFont(ofSize: 13, weight: isSC ? .medium : .regular)
        let bodyColor: NSColor = isSC
            ? NSColor(calibratedRed: 1.0, green: 0.95, blue: 0.80, alpha: 1.0)
            : readableChatColor(item.color)
        let bodyAttrs: [NSAttributedString.Key: Any] = [
            .font: bodyFont,
            .foregroundColor: bodyColor,
            .paragraphStyle: para
        ]

        let label = NSTextField(wrappingLabelWithString: "")
        label.isSelectable = true
        label.allowsEditingTextAttributes = false
        label.translatesAutoresizingMaskIntoConstraints = false

        if let emotes = item.emotes, !emotes.isEmpty {
            let nsBody = item.text as NSString
            struct Hit { let range: NSRange; let info: LiveEmoteInfo }
            var hits: [Hit] = []
            for key in emotes.keys.sorted(by: { $0.count > $1.count }) {
                guard !key.isEmpty, let info = emotes[key], !info.url.isEmpty else { continue }
                var loc = 0
                while loc < nsBody.length {
                    let r = nsBody.range(of: key, options: [], range: NSRange(location: loc, length: nsBody.length - loc))
                    if r.location == NSNotFound { break }
                    if !hits.contains(where: { NSIntersectionRange($0.range, r).length > 0 }) {
                        hits.append(Hit(range: r, info: info))
                    }
                    loc = r.location + r.length
                }
            }
            hits.sort { $0.range.location < $1.range.location }

            if hits.isEmpty {
                prefix.append(NSAttributedString(string: item.text, attributes: bodyAttrs))
                label.attributedStringValue = prefix
            } else {
                var cursor = 0
                var pendingByUrl: [String: [NSTextAttachment]] = [:]
                for hit in hits {
                    if hit.range.location > cursor {
                        let slice = nsBody.substring(with: NSRange(location: cursor, length: hit.range.location - cursor))
                        prefix.append(NSAttributedString(string: slice, attributes: bodyAttrs))
                    }
                    let isBig = (hit.info.isSticker == true)
                    let targetH: CGFloat = isBig ? 28 : 20
                    let rawW = CGFloat(hit.info.width ?? 0)
                    let rawH = CGFloat(hit.info.height ?? 0)
                    let ratio: CGFloat = (rawW > 0 && rawH > 0) ? (rawW / rawH) : 1.0
                    let drawW = min(48, max(16, round(targetH * ratio)))
                    let drawH = targetH
                    let yOffset = round((bodyFont.capHeight - drawH) / 2.0)

                    let att = NSTextAttachment()
                    att.bounds = CGRect(x: 0, y: yOffset, width: drawW, height: drawH)
                    if let cached = emoteImageCache[hit.info.url] {
                        att.image = cached
                    } else {
                        att.image = NSImage(size: NSSize(width: drawW, height: drawH))
                        pendingByUrl[hit.info.url, default: []].append(att)
                    }
                    let attStr = NSMutableAttributedString(attachment: att)
                    attStr.addAttribute(.paragraphStyle, value: para, range: NSRange(location: 0, length: attStr.length))
                    prefix.append(attStr)
                    cursor = hit.range.location + hit.range.length
                }
                if cursor < nsBody.length {
                    let tail = nsBody.substring(from: cursor)
                    prefix.append(NSAttributedString(string: tail, attributes: bodyAttrs))
                }
                label.attributedStringValue = prefix

                for (url, attachments) in pendingByUrl {
                    Task { [weak self, weak label] in
                        guard let self, let label, let img = await self.loadCachedEmote(url) else { return }
                        for att in attachments { att.image = img }
                        label.attributedStringValue = NSAttributedString(attributedString: prefix)
                    }
                }
            }
        } else {
            prefix.append(NSAttributedString(string: item.text, attributes: bodyAttrs))
            label.attributedStringValue = prefix
        }

        bubble.addSubview(label)
        NSLayoutConstraint.activate([
            label.topAnchor.constraint(equalTo: bubble.topAnchor, constant: 6),
            label.bottomAnchor.constraint(equalTo: bubble.bottomAnchor, constant: -6),
            label.leadingAnchor.constraint(equalTo: bubble.leadingAnchor, constant: 9),
            label.trailingAnchor.constraint(equalTo: bubble.trailingAnchor, constant: -9)
        ])
        return bubble
    }

    private func readableChatColor(_ rgb: UInt32) -> NSColor {
        let masked = rgb & 0xFFFFFF
        if masked == 0 || masked == 0xFFFFFF { return NSColor.white.withAlphaComponent(0.95) }
        var r = CGFloat((masked >> 16) & 0xFF) / 255.0
        var g = CGFloat((masked >> 8) & 0xFF) / 255.0
        var b = CGFloat(masked & 0xFF) / 255.0
        let lum = 0.2126 * r + 0.7152 * g + 0.0722 * b
        if lum < 0.36 {
            let boost = (0.48 - lum)
            r = min(1.0, r + boost)
            g = min(1.0, g + boost)
            b = min(1.0, b + boost)
        }
        return NSColor(calibratedRed: r, green: g, blue: b, alpha: 0.98)
    }

    private func medalBadge(name: String, level: Int, rawColor: UInt32) -> NSImage {
        let key = "\(name)#\(level)#\(rawColor)"
        if let cached = medalBadgeCache[key] { return cached }
        let bg: NSColor
        let masked = rawColor & 0xFFFFFF
        if masked > 0 {
            bg = NSColor(
                calibratedRed: CGFloat((masked >> 16) & 0xFF) / 255.0,
                green: CGFloat((masked >> 8) & 0xFF) / 255.0,
                blue: CGFloat(masked & 0xFF) / 255.0,
                alpha: 0.92)
        } else {
            switch level {
            case 1...4: bg = NSColor(calibratedRed: 0.35, green: 0.65, blue: 0.60, alpha: 0.95)
            case 5...8: bg = NSColor(calibratedRed: 0.36, green: 0.48, blue: 0.72, alpha: 0.95)
            case 9...12: bg = NSColor(calibratedRed: 0.52, green: 0.43, blue: 0.74, alpha: 0.95)
            case 13...16: bg = NSColor(calibratedRed: 0.76, green: 0.35, blue: 0.56, alpha: 0.95)
            case 17...20: bg = NSColor(calibratedRed: 0.85, green: 0.56, blue: 0.22, alpha: 0.95)
            case 21...24: bg = NSColor(calibratedRed: 0.16, green: 0.44, blue: 0.36, alpha: 0.95)
            default: bg = NSColor(calibratedRed: 0.18, green: 0.27, blue: 0.58, alpha: 0.95)
            }
        }
        let img = renderPillBadge(text: "\(name)\(level)", bg: bg) ?? NSImage(size: NSSize(width: 1, height: 1))
        if medalBadgeCache.count > 160 { medalBadgeCache.removeAll() }
        medalBadgeCache[key] = img
        return img
    }

    private func renderPillBadge(text: String, bg: NSColor) -> NSImage? {
        let attrs: [NSAttributedString.Key: Any] = [
            .font: NSFont.systemFont(ofSize: 10, weight: .semibold),
            .foregroundColor: NSColor.white
        ]
        let str = NSAttributedString(string: text, attributes: attrs)
        let textSize = str.size()
        let size = NSSize(width: ceil(textSize.width) + 12, height: 17)
        let image = NSImage(size: size)
        image.lockFocus()
        let rect = NSRect(origin: .zero, size: size)
        let path = NSBezierPath(roundedRect: rect, xRadius: 8.5, yRadius: 8.5)
        bg.setFill()
        path.fill()
        let drawPt = NSPoint(x: 6, y: (size.height - textSize.height) * 0.5)
        str.draw(at: drawPt)
        image.unlockFocus()
        return image
    }

    private func startUptimeTimer() {
        uptimeTimer?.invalidate()
        uptimeTimer = Timer.scheduledTimer(withTimeInterval: 30, repeats: true) { [weak self] _ in
            Task { @MainActor in self?.refreshMetaLine() }
        }
    }

    private func refreshMetaLine() {
        guard let room = roomMeta else { return }
        var parts: [String] = []
        if room.liveStartTime > 0 {
            let elapsed = max(0, Int(Date().timeIntervalSince1970) - Int(room.liveStartTime))
            let hrs = elapsed / 3600
            let mins = (elapsed % 3600) / 60
            if hrs > 0 { parts.append("已开播 \(hrs) 小时 \(mins) 分钟") }
            else { parts.append("已开播 \(max(1, mins)) 分钟") }
        }
        if !room.watchedText.isEmpty { parts.append(room.watchedText) }
        metaLabel.stringValue = parts.isEmpty ? "直播中" : parts.joined(separator: " · ")
    }

    private func isNearBottom() -> Bool {
        let docH = docView.bounds.height
        let visRect = scrollView.documentVisibleRect
        return docH <= visRect.height + 24 || (docH - visRect.maxY) <= 44
    }

    private func scrollToBottom() {
        docView.layoutSubtreeIfNeeded()
        let maxY = max(0, docView.bounds.height - scrollView.contentView.bounds.height)
        scrollView.contentView.scroll(to: NSPoint(x: 0, y: maxY))
        scrollView.reflectScrolledClipView(scrollView.contentView)
    }

    @objc private func scrollBoundsChanged() {
        let near = isNearBottom()
        autoScrollEnabled = near
        if near {
            pendingNewCount = 0
            jumpBottomBtn.isHidden = true
        }
    }

    @objc private func jumpToBottomClicked() {
        autoScrollEnabled = true
        pendingNewCount = 0
        jumpBottomBtn.isHidden = true
        scrollToBottom()
    }

    @objc private func closeClicked() {
        emoticonPopover?.performClose(nil)
        onClose?()
    }
    @objc private func clearClicked() { clearMessages() }

    @objc private func emoteButtonClicked() {
        if let pop = emoticonPopover, pop.isShown {
            pop.performClose(nil)
            return
        }
        let vc = LiveEmoticonPickerController()
        vc.recentStorageKey = "BiliDesk.RecentLiveEmotes"
        vc.imageLoader = { [weak self] url in await self?.loadCachedEmote(url) }
        vc.onPickInline = { [weak self] emoji in
            guard let self else { return }
            let next = self.inputField.stringValue + emoji
            if next.count <= 20 {
                self.inputField.stringValue = next
            } else {
                self.onToast?("直播弹幕最多 20 字")
            }
            self.window?.makeFirstResponder(self.inputField)
        }
        vc.onPickSticker = { [weak self] item in
            guard let self else { return }
            if !item.unlocked {
                let hint = (item.unlockHint ?? "").isEmpty ? "该表情包尚未解锁" : item.unlockHint!
                self.onToast?(hint)
                return
            }
            self.emoticonPopover?.performClose(nil)
            self.onSendSticker?(item.unique)
        }
        emoticonPickerVC = vc

        let pop = NSPopover()
        pop.behavior = .transient
        pop.contentSize = NSSize(width: 316, height: 292)
        pop.appearance = NSAppearance(named: .darkAqua)
        pop.contentViewController = vc
        emoticonPopover = pop
        pop.show(relativeTo: emoteBtn.bounds, of: emoteBtn, preferredEdge: .maxY)

        if let cached = emoticonPackages, !cached.isEmpty {
            vc.setPackages(cached)
        } else {
            vc.showMessage("正在加载表情包…")
            Task { [weak self, weak vc] in
                guard let self, let vc, let loader = self.onLoadEmoticons else { return }
                let resp = await loader()
                if resp.ok, let pkgs = resp.packages, !pkgs.isEmpty {
                    self.emoticonPackages = pkgs
                    vc.setPackages(pkgs)
                } else {
                    vc.showMessage(resp.error ?? "暂无可用直播表情")
                }
            }
        }
    }

    @objc private func sendClicked() {
        let text = inputField.stringValue.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !text.isEmpty else { return }
        onSend?(text)
    }

    func clearInputAfterSend() {
        inputField.stringValue = ""
    }

    func control(_ control: NSControl, textView: NSTextView, doCommandBy commandSelector: Selector) -> Bool {
        if commandSelector == #selector(NSResponder.insertNewline(_:)) {
            sendClicked()
            return true
        }
        return false
    }
}

private final class ClickThroughImageView: NSImageView {
    override func hitTest(_ point: NSPoint) -> NSView? { nil }
}

/// Dark popover picker for Bilibili live inline emotes (小表情) and room/official sticker packs (表情包).
@MainActor
private final class LiveEmoticonPickerController: NSViewController {
    var imageLoader: ((String) async -> NSImage?)?
    var onPickInline: ((String) -> Void)?
    var onPickSticker: ((LiveEmoticonItem) -> Void)?
    var recentStorageKey: String?

    private let tabScroll = NSScrollView()
    private let tabStack = NSStackView()
    private let gridScroll = NSScrollView()
    private let gridDoc = FlippedView()
    private let gridStack = NSStackView()
    private let statusLabel = NSTextField(wrappingLabelWithString: "正在加载表情包…")

    private var packages: [LiveEmoticonPackage] = []
    private var selectedIndex = 0
    private var tabButtons: [NSButton] = []
    private var itemActions: [Int: LiveEmoticonItem] = [:]

    override func loadView() {
        let root = NSView(frame: NSRect(x: 0, y: 0, width: 316, height: 292))
        root.wantsLayer = true
        root.appearance = NSAppearance(named: .darkAqua)

        tabScroll.drawsBackground = false
        tabScroll.borderType = .noBorder
        tabScroll.hasHorizontalScroller = false
        tabScroll.hasVerticalScroller = false
        tabScroll.translatesAutoresizingMaskIntoConstraints = false

        let tabDoc = FlippedView()
        tabDoc.translatesAutoresizingMaskIntoConstraints = false
        tabStack.orientation = .horizontal
        tabStack.alignment = .centerY
        tabStack.spacing = 6
        tabStack.edgeInsets = NSEdgeInsets(top: 0, left: 10, bottom: 0, right: 10)
        tabStack.translatesAutoresizingMaskIntoConstraints = false
        tabDoc.addSubview(tabStack)
        tabScroll.documentView = tabDoc

        let divider = NSView()
        divider.wantsLayer = true
        divider.layer?.backgroundColor = NSColor.white.withAlphaComponent(0.10).cgColor
        divider.translatesAutoresizingMaskIntoConstraints = false

        gridScroll.drawsBackground = false
        gridScroll.borderType = .noBorder
        gridScroll.hasVerticalScroller = true
        gridScroll.autohidesScrollers = true
        gridScroll.translatesAutoresizingMaskIntoConstraints = false

        gridDoc.translatesAutoresizingMaskIntoConstraints = false
        gridStack.orientation = .vertical
        gridStack.alignment = .leading
        gridStack.spacing = 6
        gridStack.edgeInsets = NSEdgeInsets(top: 10, left: 10, bottom: 10, right: 10)
        gridStack.translatesAutoresizingMaskIntoConstraints = false
        gridDoc.addSubview(gridStack)
        gridScroll.documentView = gridDoc

        statusLabel.font = .systemFont(ofSize: 12)
        statusLabel.textColor = NSColor.white.withAlphaComponent(0.62)
        statusLabel.alignment = .center
        statusLabel.translatesAutoresizingMaskIntoConstraints = false

        root.addSubview(tabScroll)
        root.addSubview(divider)
        root.addSubview(gridScroll)
        root.addSubview(statusLabel)

        NSLayoutConstraint.activate([
            tabScroll.topAnchor.constraint(equalTo: root.topAnchor, constant: 6),
            tabScroll.leadingAnchor.constraint(equalTo: root.leadingAnchor),
            tabScroll.trailingAnchor.constraint(equalTo: root.trailingAnchor),
            tabScroll.heightAnchor.constraint(equalToConstant: 32),

            tabDoc.topAnchor.constraint(equalTo: tabScroll.contentView.topAnchor),
            tabDoc.bottomAnchor.constraint(equalTo: tabScroll.contentView.bottomAnchor),
            tabDoc.leadingAnchor.constraint(equalTo: tabScroll.contentView.leadingAnchor),
            tabDoc.heightAnchor.constraint(equalTo: tabScroll.contentView.heightAnchor),

            tabStack.topAnchor.constraint(equalTo: tabDoc.topAnchor),
            tabStack.bottomAnchor.constraint(equalTo: tabDoc.bottomAnchor),
            tabStack.leadingAnchor.constraint(equalTo: tabDoc.leadingAnchor),
            tabStack.trailingAnchor.constraint(equalTo: tabDoc.trailingAnchor),

            divider.topAnchor.constraint(equalTo: tabScroll.bottomAnchor, constant: 4),
            divider.leadingAnchor.constraint(equalTo: root.leadingAnchor),
            divider.trailingAnchor.constraint(equalTo: root.trailingAnchor),
            divider.heightAnchor.constraint(equalToConstant: 1),

            gridScroll.topAnchor.constraint(equalTo: divider.bottomAnchor),
            gridScroll.leadingAnchor.constraint(equalTo: root.leadingAnchor),
            gridScroll.trailingAnchor.constraint(equalTo: root.trailingAnchor),
            gridScroll.bottomAnchor.constraint(equalTo: root.bottomAnchor),

            gridDoc.topAnchor.constraint(equalTo: gridScroll.contentView.topAnchor),
            gridDoc.leadingAnchor.constraint(equalTo: gridScroll.contentView.leadingAnchor),
            gridDoc.trailingAnchor.constraint(equalTo: gridScroll.contentView.trailingAnchor),
            gridDoc.widthAnchor.constraint(equalTo: gridScroll.contentView.widthAnchor),

            gridStack.topAnchor.constraint(equalTo: gridDoc.topAnchor),
            gridStack.leadingAnchor.constraint(equalTo: gridDoc.leadingAnchor),
            gridStack.trailingAnchor.constraint(equalTo: gridDoc.trailingAnchor),
            gridStack.bottomAnchor.constraint(equalTo: gridDoc.bottomAnchor),

            statusLabel.centerXAnchor.constraint(equalTo: gridScroll.centerXAnchor),
            statusLabel.centerYAnchor.constraint(equalTo: gridScroll.centerYAnchor),
            statusLabel.widthAnchor.constraint(lessThanOrEqualToConstant: 260)
        ])
        self.view = root
    }

    func showMessage(_ text: String) {
        statusLabel.stringValue = text
        statusLabel.isHidden = false
    }

    func setPackages(_ pkgs: [LiveEmoticonPackage]) {
        packages = pkgs
        selectedIndex = 0
        rebuildTabs()
        renderSelectedPackage()
    }

    private func rebuildTabs() {
        for v in tabStack.arrangedSubviews {
            tabStack.removeArrangedSubview(v)
            v.removeFromSuperview()
        }
        tabButtons.removeAll()
        for (idx, pkg) in packages.enumerated() {
            let btn = NSButton(title: pkg.name, target: self, action: #selector(tabClicked(_:)))
            btn.tag = idx
            configureCenteredPillButton(
                btn,
                title: pkg.name,
                font: .systemFont(ofSize: 11.5, weight: .medium),
                textColor: NSColor.white.withAlphaComponent(0.75),
                horizontalPadding: 11)
            btn.layer?.cornerRadius = 7
            btn.translatesAutoresizingMaskIntoConstraints = false
            btn.heightAnchor.constraint(equalToConstant: 24).isActive = true
            tabStack.addArrangedSubview(btn)
            tabButtons.append(btn)
        }
        updateTabStyles()
    }

    private func updateTabStyles() {
        for (idx, btn) in tabButtons.enumerated() {
            let active = idx == selectedIndex
            btn.layer?.backgroundColor = active
                ? NSColor(calibratedRed: 0.98, green: 0.45, blue: 0.60, alpha: 0.90).cgColor
                : NSColor.white.withAlphaComponent(0.08).cgColor
            btn.setPillTextColor(active ? .white : NSColor.white.withAlphaComponent(0.75))
        }
    }

    @objc private func tabClicked(_ sender: NSButton) {
        selectedIndex = sender.tag
        updateTabStyles()
        renderSelectedPackage()
    }

    private func renderSelectedPackage() {
        for v in gridStack.arrangedSubviews {
            gridStack.removeArrangedSubview(v)
            v.removeFromSuperview()
        }
        itemActions.removeAll()
        guard packages.indices.contains(selectedIndex) else {
            showMessage("暂无可用直播表情")
            return
        }
        let items = packages[selectedIndex].items
        guard !items.isEmpty else {
            showMessage("该表情包暂无内容")
            return
        }
        statusLabel.isHidden = true

        // Top single-row "最近使用" strip when available
        if let storageKey = recentStorageKey {
            let recentKeys = UserDefaults.standard.stringArray(forKey: storageKey) ?? []
            if !recentKeys.isEmpty {
                var byKey: [String: LiveEmoticonItem] = [:]
                for pkg in packages {
                    for it in pkg.items {
                        if byKey[it.unique] == nil { byKey[it.unique] = it }
                        if byKey[it.emoji] == nil { byKey[it.emoji] = it }
                    }
                }
                var recentItems: [LiveEmoticonItem] = []
                for k in recentKeys {
                    if let hit = byKey[k] {
                        recentItems.append(hit)
                        if recentItems.count >= 6 { break }
                    }
                }
                if !recentItems.isEmpty {
                    let hdr = NSTextField(labelWithString: "最近使用")
                    hdr.font = .systemFont(ofSize: 10.5, weight: .medium)
                    hdr.textColor = NSColor.white.withAlphaComponent(0.55)
                    gridStack.addArrangedSubview(hdr)

                    let rRow = NSStackView()
                    rRow.orientation = .horizontal
                    rRow.alignment = .centerY
                    rRow.spacing = 6
                    rRow.translatesAutoresizingMaskIntoConstraints = false
                    for (rIdx, rItem) in recentItems.enumerated() {
                        let tag = -1000 - rIdx
                        rRow.addArrangedSubview(makeEmoteButton(item: rItem, tag: tag, cellSize: 44, iconSize: 28))
                    }
                    gridStack.addArrangedSubview(rRow)

                    let sep = NSView()
                    sep.wantsLayer = true
                    sep.layer?.backgroundColor = NSColor.white.withAlphaComponent(0.10).cgColor
                    sep.translatesAutoresizingMaskIntoConstraints = false
                    sep.heightAnchor.constraint(equalToConstant: 1).isActive = true
                    sep.widthAnchor.constraint(equalToConstant: 292).isActive = true
                    gridStack.addArrangedSubview(sep)
                }
            }
        }

        let isStickerPack = items.contains(where: { $0.isSticker })
        let cols = isStickerPack ? 4 : 6
        let cellSize: CGFloat = isStickerPack ? 68 : 44
        let iconSize: CGFloat = isStickerPack ? 52 : 28

        var rowStack: NSStackView?
        for (idx, item) in items.enumerated() {
            if idx % cols == 0 {
                let row = NSStackView()
                row.orientation = .horizontal
                row.alignment = .centerY
                row.spacing = 6
                row.translatesAutoresizingMaskIntoConstraints = false
                gridStack.addArrangedSubview(row)
                rowStack = row
            }
            rowStack?.addArrangedSubview(makeEmoteButton(item: item, tag: idx, cellSize: cellSize, iconSize: iconSize))
        }
        gridScroll.contentView.scroll(to: .zero)
        gridScroll.reflectScrolledClipView(gridScroll.contentView)
    }

    private func makeEmoteButton(item: LiveEmoticonItem, tag: Int, cellSize: CGFloat, iconSize: CGFloat) -> NSButton {
        let btn = NSButton(title: "", target: self, action: #selector(itemClicked(_:)))
        btn.tag = tag
        btn.isBordered = false
        btn.wantsLayer = true
        btn.layer?.cornerRadius = 8
        btn.layer?.backgroundColor = NSColor.white.withAlphaComponent(0.05).cgColor
        btn.alphaValue = item.unlocked ? 1.0 : 0.42
        let hint = (item.unlockHint ?? "").isEmpty ? "" : "（\(item.unlockHint!)）"
        btn.toolTip = item.unlocked ? item.emoji : "\(item.emoji)\(hint)"
        btn.translatesAutoresizingMaskIntoConstraints = false
        NSLayoutConstraint.activate([
            btn.widthAnchor.constraint(equalToConstant: cellSize),
            btn.heightAnchor.constraint(equalToConstant: cellSize)
        ])

        if item.url.isEmpty {
            let lbl = NSTextField(labelWithString: item.emoji)
            lbl.font = .systemFont(ofSize: 11)
            lbl.textColor = .white
            lbl.alignment = .center
            lbl.lineBreakMode = .byTruncatingTail
            lbl.translatesAutoresizingMaskIntoConstraints = false
            btn.addSubview(lbl)
            NSLayoutConstraint.activate([
                lbl.leadingAnchor.constraint(equalTo: btn.leadingAnchor, constant: 2),
                lbl.trailingAnchor.constraint(equalTo: btn.trailingAnchor, constant: -2),
                lbl.centerYAnchor.constraint(equalTo: btn.centerYAnchor)
            ])
        } else {
            let iv = ClickThroughImageView()
            iv.animates = true
            iv.imageScaling = .scaleProportionallyUpOrDown
            iv.translatesAutoresizingMaskIntoConstraints = false
            btn.addSubview(iv)
            NSLayoutConstraint.activate([
                iv.centerXAnchor.constraint(equalTo: btn.centerXAnchor),
                iv.centerYAnchor.constraint(equalTo: btn.centerYAnchor),
                iv.widthAnchor.constraint(equalToConstant: iconSize),
                iv.heightAnchor.constraint(equalToConstant: iconSize)
            ])
            let url = item.url
            Task { [weak self, weak iv] in
                guard let self, let iv, let loader = self.imageLoader else { return }
                if let img = await loader(url) {
                    iv.image = img
                }
            }
        }

        itemActions[tag] = item
        return btn
    }

    @objc private func itemClicked(_ sender: NSButton) {
        guard let item = itemActions[sender.tag] else { return }
        if item.unlocked, let storageKey = recentStorageKey {
            var list = UserDefaults.standard.stringArray(forKey: storageKey) ?? []
            let key = item.unique.isEmpty ? item.emoji : item.unique
            list.removeAll { $0 == key || $0 == item.emoji }
            list.insert(key, at: 0)
            if list.count > 12 { list = Array(list.prefix(12)) }
            UserDefaults.standard.set(list, forKey: storageKey)
        }
        if item.isSticker {
            onPickSticker?(item)
        } else {
            onPickInline?(item.emoji)
        }
        if recentStorageKey != nil && !item.isSticker {
            renderSelectedPackage()
        }
    }
}
