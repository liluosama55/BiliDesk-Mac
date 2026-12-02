import AppKit
import Foundation

struct RelatedVideoItem: Decodable {
    var bvid: String
    var title: String
    var author: String
    var cover: String?
    var duration: String?
    var viewCountText: String?
}

struct VideoDetailPayload: Decodable {
    var bvid: String
    var aid: Int64
    var title: String
    var desc: String
    var owner: String
    var ownerMid: Int64
    var ownerFace: String?
    var viewCount: Int64
    var likeCount: Int64
    var coinCount: Int64
    var favoriteCount: Int64
    var danmakuCount: Int64
    var pubdate: Int64
    var hasLogin: Bool
    var liked: Bool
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

struct CommentEntry: Decodable {
    var rpid: Int64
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
    var replyCount: Int
    var replies: [CommentEntry]?
}

struct CommentsPagePayload: Decodable {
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
    private static let timeRegex = try? NSRegularExpression(pattern: "(?<![0-9:])(\\d{1,2})[：:](\\d{2})(?:[：:](\\d{2}))?(?![0-9:])")

    init(text: String, fontSize: CGFloat = 12.5, textColor: NSColor = NSColor.white.withAlphaComponent(0.92), maxSeconds: Double = .infinity, onSeek: ((Double, String) -> Void)?) {
        self.onSeek = onSeek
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
            .foregroundColor: NSColor(calibratedRed: 0.42, green: 0.78, blue: 1.0, alpha: 1.0),
            .cursor: NSCursor.pointingHand
        ]
        setRichText(text, fontSize: fontSize, textColor: textColor, maxSeconds: maxSeconds)
    }

    required init?(coder: NSCoder) { fatalError("init(coder:) is not supported") }

    func setRichText(_ text: String, fontSize: CGFloat, textColor: NSColor, maxSeconds: Double) {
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
        textStorage?.setAttributedString(attr)
        invalidateIntrinsicContentSize()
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
        if let url = link as? URL, url.scheme == "bilidesk-seek", let host = url.host, let secs = Double(host) {
            let comps = URLComponents(url: url, resolvingAgainstBaseURL: false)
            let label = comps?.queryItems?.first(where: { $0.name == "label" })?.value ?? "\(Int(secs))s"
            onSeek?(secs, label)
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
        layer?.backgroundColor = NSColor.white.withAlphaComponent(0.05).cgColor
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
        title.font = .systemFont(ofSize: 12.5, weight: .medium)
        title.textColor = NSColor.white.withAlphaComponent(0.94)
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
            heightAnchor.constraint(equalToConstant: 76),
            coverView.leadingAnchor.constraint(equalTo: leadingAnchor, constant: 8),
            coverView.centerYAnchor.constraint(equalTo: centerYAnchor),
            coverView.widthAnchor.constraint(equalToConstant: 112),
            coverView.heightAnchor.constraint(equalToConstant: 63),
            duration.trailingAnchor.constraint(equalTo: coverView.trailingAnchor, constant: -3),
            duration.bottomAnchor.constraint(equalTo: coverView.bottomAnchor, constant: -3),
            title.leadingAnchor.constraint(equalTo: coverView.trailingAnchor, constant: 9),
            title.trailingAnchor.constraint(equalTo: trailingAnchor, constant: -8),
            title.topAnchor.constraint(equalTo: coverView.topAnchor, constant: 1),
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

    override func mouseDown(with event: NSEvent) {
        onClick()
    }
}

@MainActor
final class DetailPanelView: NSView {
    private let scroll = NSScrollView()
    private let content = FlippedView()
    private let stack = NSStackView()
    private let loadingLabel = NSTextField(labelWithString: "正在加载视频简介…")
    private var detail: VideoDetailPayload?
    private var descExpanded = false
    private var avatarTask: Task<Void, Never>?

    var loadImage: ((String) async -> NSImage?)!
    var onInteract: ((String, [String: Any]) async throws -> Void)!
    var onFetchFavFolders: (() async throws -> [FavFolderItem])!
    var onPlayBvid: ((String) -> Void)!
    var onOpenSpace: ((Int64) -> Void)?
    var onSeek: ((Double, String) -> Void)!
    var onToast: ((String) -> Void)!
    var maxDurationSeconds: Double = .infinity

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
        rebuild()
    }

    private func rebuild() {
        guard let d = detail else { return }
        avatarTask?.cancel()
        for v in stack.arrangedSubviews { stack.removeArrangedSubview(v); v.removeFromSuperview() }

        let pink = NSColor(calibratedRed: 0.984, green: 0.447, blue: 0.600, alpha: 1)

        // 1. UP 主信息行
        let upRow = NSView()
        upRow.translatesAutoresizingMaskIntoConstraints = false
        let avatar = NSImageView()
        avatar.wantsLayer = true
        avatar.layer?.cornerRadius = 18
        avatar.layer?.masksToBounds = true
        avatar.layer?.backgroundColor = NSColor.white.withAlphaComponent(0.12).cgColor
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
        upName.textColor = .white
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
        followBtn.isBordered = false
        followBtn.wantsLayer = true
        followBtn.layer?.cornerRadius = 12
        followBtn.font = .systemFont(ofSize: 11.5, weight: .semibold)
        followBtn.contentTintColor = d.followed ? NSColor.white.withAlphaComponent(0.85) : .white
        followBtn.layer?.backgroundColor = d.followed ? NSColor.white.withAlphaComponent(0.14).cgColor : pink.cgColor
        followBtn.translatesAutoresizingMaskIntoConstraints = false

        upRow.addSubview(avatar); upRow.addSubview(upName); upRow.addSubview(followBtn)
        NSLayoutConstraint.activate([
            upRow.heightAnchor.constraint(equalToConstant: 38),
            avatar.leadingAnchor.constraint(equalTo: upRow.leadingAnchor),
            avatar.centerYAnchor.constraint(equalTo: upRow.centerYAnchor),
            avatar.widthAnchor.constraint(equalToConstant: 36),
            avatar.heightAnchor.constraint(equalToConstant: 36),
            upName.leadingAnchor.constraint(equalTo: avatar.trailingAnchor, constant: 10),
            upName.trailingAnchor.constraint(lessThanOrEqualTo: followBtn.leadingAnchor, constant: -8),
            upName.centerYAnchor.constraint(equalTo: upRow.centerYAnchor),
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
        titleLabel.textColor = .white
        titleLabel.translatesAutoresizingMaskIntoConstraints = false
        stack.addArrangedSubview(titleLabel)
        titleLabel.widthAnchor.constraint(equalTo: stack.widthAnchor).isActive = true

        let stats = [
            "\(formatCompactCount(d.viewCount)) 播放",
            "\(formatCompactCount(d.danmakuCount)) 弹幕",
            formatPubdate(d.pubdate),
            d.bvid
        ].filter { !$0.isEmpty }.joined(separator: "  ·  ")
        let statsLabel = NSTextField(labelWithString: stats)
        statsLabel.font = .systemFont(ofSize: 11)
        statsLabel.textColor = .secondaryLabelColor
        statsLabel.lineBreakMode = .byTruncatingTail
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
            b.layer?.backgroundColor = active ? pink.withAlphaComponent(0.22).cgColor : NSColor.white.withAlphaComponent(0.08).cgColor
            b.translatesAutoresizingMaskIntoConstraints = false
            b.heightAnchor.constraint(equalToConstant: 48).isActive = true
            b.setAccessibilityLabel(title)

            let tint = active ? pink : NSColor.white.withAlphaComponent(0.9)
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

        actionBar.addArrangedSubview(makeActionBtn(symbol: d.liked ? "hand.thumbsup.fill" : "hand.thumbsup", title: formatCompactCount(d.likeCount), active: d.liked, action: #selector(toggleLike)))
        actionBar.addArrangedSubview(makeActionBtn(symbol: "yensign.circle", title: formatCompactCount(d.coinCount), active: false, action: #selector(showCoinMenu(_:))))
        actionBar.addArrangedSubview(makeActionBtn(symbol: d.favorited ? "star.fill" : "star", title: formatCompactCount(d.favoriteCount), active: d.favorited, action: #selector(showFavMenu(_:))))
        actionBar.addArrangedSubview(makeActionBtn(symbol: d.inWatchLater ? "clock.badge.checkmark" : "clock.badge.plus", title: d.inWatchLater ? "已加入" : "稍后再看", active: d.inWatchLater, action: #selector(toggleWatchLater)))

        stack.addArrangedSubview(actionBar)
        actionBar.widthAnchor.constraint(equalTo: stack.widthAnchor).isActive = true

        // 4. 简介正文卡片
        let cleanDesc = d.desc.trimmingCharacters(in: .whitespacesAndNewlines)
        if !cleanDesc.isEmpty && cleanDesc != "-" {
            let descCard = NSView()
            descCard.wantsLayer = true
            descCard.layer?.cornerRadius = 10
            descCard.layer?.backgroundColor = NSColor.white.withAlphaComponent(0.06).cgColor
            descCard.translatesAutoresizingMaskIntoConstraints = false

            let displayDesc = (!descExpanded && cleanDesc.count > 130) ? String(cleanDesc.prefix(130)) + "…" : cleanDesc
            let descText = TimestampTextView(text: displayDesc, fontSize: 12, textColor: NSColor.white.withAlphaComponent(0.84), maxSeconds: maxDurationSeconds, onSeek: onSeek)
            descText.translatesAutoresizingMaskIntoConstraints = false
            descCard.addSubview(descText)

            var constraints = [
                descText.topAnchor.constraint(equalTo: descCard.topAnchor, constant: 10),
                descText.leadingAnchor.constraint(equalTo: descCard.leadingAnchor, constant: 10),
                descText.trailingAnchor.constraint(equalTo: descCard.trailingAnchor, constant: -10)
            ]
            if cleanDesc.count > 130 {
                let toggle = NSButton(title: descExpanded ? "收起简介" : "展开全部简介", target: self, action: #selector(toggleDescExpand))
                toggle.isBordered = false
                toggle.font = .systemFont(ofSize: 11.5, weight: .medium)
                toggle.contentTintColor = pink
                toggle.translatesAutoresizingMaskIntoConstraints = false
                descCard.addSubview(toggle)
                constraints.append(contentsOf: [
                    toggle.topAnchor.constraint(equalTo: descText.bottomAnchor, constant: 6),
                    toggle.leadingAnchor.constraint(equalTo: descCard.leadingAnchor, constant: 10),
                    toggle.bottomAnchor.constraint(equalTo: descCard.bottomAnchor, constant: -8)
                ])
            } else {
                constraints.append(descText.bottomAnchor.constraint(equalTo: descCard.bottomAnchor, constant: -10))
            }
            NSLayoutConstraint.activate(constraints)
            stack.addArrangedSubview(descCard)
            descCard.widthAnchor.constraint(equalTo: stack.widthAnchor).isActive = true
        }

        // 5. 相关推荐
        if !d.related.isEmpty {
            let relHeader = NSTextField(labelWithString: "相关推荐")
            relHeader.font = .systemFont(ofSize: 13.5, weight: .semibold)
            relHeader.textColor = NSColor.white.withAlphaComponent(0.9)
            stack.addArrangedSubview(relHeader)

            for item in d.related {
                let row = RelatedRowButton(item: item, loader: loadImage) { [weak self] in
                    self?.onPlayBvid(item.bvid)
                }
                stack.addArrangedSubview(row)
                row.widthAnchor.constraint(equalTo: stack.widthAnchor).isActive = true
            }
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

    @objc private func showCoinMenu(_ sender: NSButton) {
        let menu = NSMenu()
        for count in [1, 2] {
            let item = NSMenuItem(title: "投 \(count) 枚硬币", action: #selector(sendCoin(_:)), keyEquivalent: "")
            item.target = self; item.tag = count
            menu.addItem(item)
        }
        menu.popUp(positioning: nil, at: NSPoint(x: 0, y: sender.bounds.height + 4), in: sender)
    }

    @objc private func sendCoin(_ sender: NSMenuItem) {
        let count = sender.tag
        Task {
            do {
                try await onInteract("coin", ["count": count])
                detail?.coinCount += Int64(count)
                rebuild()
                onToast("已投 \(count) 枚硬币")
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
                detail?.favorited = target
                detail?.favoriteCount += target ? 1 : -1
                rebuild()
                onToast(target ? "已收藏到「\(folder.title)」" : "已从「\(folder.title)」移出")
            } catch { onToast(error.localizedDescription) }
        }
    }
}

@MainActor
final class CommentsPanelView: NSView, NSTextFieldDelegate {
    private let countLabel = NSTextField(labelWithString: "评论")
    private let hotBtn = NSButton(title: "最热", target: nil, action: nil)
    private let newBtn = NSButton(title: "最新", target: nil, action: nil)
    private let refreshBtn = NSButton(title: "", target: nil, action: nil)
    private let scroll = NSScrollView()
    private let content = FlippedView()
    private let stack = NSStackView()
    private let loadMoreBtn = NSButton(title: "加载更多评论", target: nil, action: nil)

    private let composerBar = NSView()
    private let replyBanner = NSStackView()
    private let replyLabel = NSTextField(labelWithString: "")
    private let cancelReplyBtn = NSButton(title: "×", target: nil, action: nil)
    private let inputField = NSTextField()
    private let sendBtn = NSButton(title: "发送", target: nil, action: nil)

    private var mode = 3 // 3 hot, 2 latest
    private var page = 1
    private var total: Int64 = 0
    private var items: [CommentEntry] = []
    private var seenIds = Set<Int64>()
    private var replyRoot: Int64 = 0
    private var replyParent: Int64 = 0
    private var busy = false
    private var avatarTasks: [Task<Void, Never>] = []

    var loadImage: ((String) async -> NSImage?)!
    var onFetchComments: ((Int, Int) async throws -> CommentsPagePayload)!
    var onFetchReplies: ((Int64, Int) async throws -> RepliesPagePayload)!
    var onInteract: ((String, [String: Any]) async throws -> Void)!
    var onSeek: ((Double, String) -> Void)!
    var onToast: ((String) -> Void)!
    var maxDurationSeconds: Double = .infinity

    override init(frame frameRect: NSRect) {
        super.init(frame: frameRect)
        translatesAutoresizingMaskIntoConstraints = false

        let pink = NSColor(calibratedRed: 0.984, green: 0.447, blue: 0.600, alpha: 1)

        // Header bar
        let header = NSView()
        header.translatesAutoresizingMaskIntoConstraints = false
        countLabel.font = .systemFont(ofSize: 12.5, weight: .semibold)
        countLabel.textColor = NSColor.white.withAlphaComponent(0.9)
        countLabel.translatesAutoresizingMaskIntoConstraints = false

        for btn in [hotBtn, newBtn] {
            btn.isBordered = false; btn.wantsLayer = true; btn.layer?.cornerRadius = 7
            btn.font = .systemFont(ofSize: 11.5, weight: .medium)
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
            newBtn.widthAnchor.constraint(equalToConstant: 42), newBtn.heightAnchor.constraint(equalToConstant: 22),
            hotBtn.trailingAnchor.constraint(equalTo: newBtn.leadingAnchor, constant: -4),
            hotBtn.centerYAnchor.constraint(equalTo: header.centerYAnchor),
            hotBtn.widthAnchor.constraint(equalToConstant: 42), hotBtn.heightAnchor.constraint(equalToConstant: 22)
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

        loadMoreBtn.target = self; loadMoreBtn.action = #selector(loadMore)
        loadMoreBtn.isBordered = false; loadMoreBtn.wantsLayer = true; loadMoreBtn.layer?.cornerRadius = 8
        loadMoreBtn.layer?.backgroundColor = NSColor.white.withAlphaComponent(0.08).cgColor
        loadMoreBtn.contentTintColor = NSColor.white.withAlphaComponent(0.85)
        loadMoreBtn.font = .systemFont(ofSize: 12, weight: .medium)
        loadMoreBtn.translatesAutoresizingMaskIntoConstraints = false
        loadMoreBtn.heightAnchor.constraint(equalToConstant: 32).isActive = true

        // Composer bar
        composerBar.wantsLayer = true
        composerBar.layer?.backgroundColor = NSColor.black.withAlphaComponent(0.28).cgColor
        composerBar.translatesAutoresizingMaskIntoConstraints = false

        let divider = NSView()
        divider.wantsLayer = true; divider.layer?.backgroundColor = NSColor.white.withAlphaComponent(0.1).cgColor
        divider.translatesAutoresizingMaskIntoConstraints = false

        replyLabel.font = .systemFont(ofSize: 11); replyLabel.textColor = pink
        cancelReplyBtn.isBordered = false; cancelReplyBtn.font = .systemFont(ofSize: 13, weight: .bold)
        cancelReplyBtn.contentTintColor = .secondaryLabelColor
        cancelReplyBtn.target = self; cancelReplyBtn.action = #selector(clearReplyTarget)
        replyBanner.orientation = .horizontal; replyBanner.spacing = 6; replyBanner.isHidden = true
        replyBanner.addArrangedSubview(replyLabel); replyBanner.addArrangedSubview(cancelReplyBtn)
        replyBanner.translatesAutoresizingMaskIntoConstraints = false

        inputField.placeholderString = "发一条友善的评论（支持回车发送）"
        inputField.font = .systemFont(ofSize: 12.5)
        inputField.isBezeled = true; inputField.bezelStyle = .roundedBezel
        inputField.delegate = self
        inputField.translatesAutoresizingMaskIntoConstraints = false

        sendBtn.isBordered = false; sendBtn.wantsLayer = true; sendBtn.layer?.cornerRadius = 8
        sendBtn.layer?.backgroundColor = pink.cgColor; sendBtn.contentTintColor = .white
        sendBtn.font = .systemFont(ofSize: 12, weight: .semibold)
        sendBtn.target = self; sendBtn.action = #selector(sendComment)
        sendBtn.translatesAutoresizingMaskIntoConstraints = false

        let inputRow = NSStackView(views: [inputField, sendBtn])
        inputRow.orientation = .horizontal; inputRow.spacing = 8; inputRow.translatesAutoresizingMaskIntoConstraints = false
        sendBtn.widthAnchor.constraint(equalToConstant: 54).isActive = true
        sendBtn.heightAnchor.constraint(equalToConstant: 28).isActive = true

        let composerStack = NSStackView(views: [replyBanner, inputRow])
        composerStack.orientation = .vertical; composerStack.alignment = .leading; composerStack.spacing = 4
        composerStack.translatesAutoresizingMaskIntoConstraints = false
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
    }

    required init?(coder: NSCoder) { fatalError("init(coder:) is not supported") }
    deinit { for t in avatarTasks { t.cancel() } }

    func resetAndLoad() {
        clearReplyTarget()
        page = 1
        items = []
        seenIds.removeAll()
        clearList("正在加载评论…")
        fetchPage(reset: true)
    }

    private func updateSortStyle() {
        let pink = NSColor(calibratedRed: 0.984, green: 0.447, blue: 0.600, alpha: 1)
        hotBtn.contentTintColor = mode == 3 ? pink : .secondaryLabelColor
        hotBtn.layer?.backgroundColor = mode == 3 ? pink.withAlphaComponent(0.18).cgColor : NSColor.clear.cgColor
        newBtn.contentTintColor = mode == 2 ? pink : .secondaryLabelColor
        newBtn.layer?.backgroundColor = mode == 2 ? pink.withAlphaComponent(0.18).cgColor : NSColor.clear.cgColor
    }

    @objc private func selectHot() { if mode != 3 { mode = 3; updateSortStyle(); resetAndLoad() } }
    @objc private func selectNew() { if mode != 2 { mode = 2; updateSortStyle(); resetAndLoad() } }
    @objc private func reloadComments() { resetAndLoad() }
    @objc private func loadMore() { if !busy { page += 1; fetchPage(reset: false) } }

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
        let reqMode = mode; let reqPage = page
        Task {
            defer { busy = false }
            do {
                let payload = try await onFetchComments(reqMode, reqPage)
                guard reqMode == self.mode else { return }
                total = payload.total
                countLabel.stringValue = "评论 \(formatCompactCount(total))"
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
                if items.isEmpty {
                    clearList("暂无评论，来抢个沙发吧")
                } else if added > 0 {
                    stack.addArrangedSubview(loadMoreBtn)
                    loadMoreBtn.widthAnchor.constraint(equalTo: stack.widthAnchor).isActive = true
                }
            } catch {
                if reset { clearList("评论加载失败：\(error.localizedDescription)") }
                else { onToast("加载更多失败：\(error.localizedDescription)") }
            }
        }
    }

    private func makeCommentCard(_ item: CommentEntry, rootRpid: Int64, isSub: Bool) -> NSView {
        let pink = NSColor(calibratedRed: 0.984, green: 0.447, blue: 0.600, alpha: 1)
        let card = NSView()
        card.wantsLayer = true
        card.layer?.cornerRadius = isSub ? 7 : 10
        card.layer?.backgroundColor = NSColor.white.withAlphaComponent(isSub ? 0.04 : 0.06).cgColor
        card.translatesAutoresizingMaskIntoConstraints = false

        let avatarSize: CGFloat = isSub ? 22 : 28
        let avatar = NSImageView()
        avatar.wantsLayer = true
        avatar.layer?.cornerRadius = avatarSize / 2
        avatar.layer?.masksToBounds = true
        avatar.layer?.backgroundColor = NSColor.white.withAlphaComponent(0.12).cgColor
        avatar.imageScaling = .scaleProportionallyUpOrDown
        avatar.translatesAutoresizingMaskIntoConstraints = false
        if let face = item.userFace, !face.isEmpty {
            let t = Task { [weak avatar, weak self] in
                guard let self, let img = await self.loadImage(face) else { return }
                avatar?.image = img
            }
            avatarTasks.append(t)
        }

        var nameParts = item.userName
        if !item.levelText.isEmpty { nameParts += " \(item.levelText)" }
        if item.isUp { nameParts += " [UP]" }
        if item.isPinned { nameParts = "[置顶] " + nameParts }
        let nameLabel = NSTextField(labelWithString: nameParts)
        nameLabel.font = .systemFont(ofSize: isSub ? 11.5 : 12, weight: .semibold)
        nameLabel.textColor = (item.isUp || item.isPinned) ? pink : NSColor.white.withAlphaComponent(0.88)
        nameLabel.lineBreakMode = .byTruncatingTail
        nameLabel.translatesAutoresizingMaskIntoConstraints = false

        let metaStr = [item.rcTime, item.location].filter { !$0.isEmpty }.joined(separator: " · ")
        let metaLabel = NSTextField(labelWithString: metaStr)
        metaLabel.font = .systemFont(ofSize: 10.5)
        metaLabel.textColor = .secondaryLabelColor
        metaLabel.translatesAutoresizingMaskIntoConstraints = false

        let bodyView = TimestampTextView(text: item.content, fontSize: isSub ? 12 : 12.5, maxSeconds: maxDurationSeconds, onSeek: onSeek)
        bodyView.translatesAutoresizingMaskIntoConstraints = false

        let actions = NSStackView()
        actions.orientation = .horizontal
        actions.spacing = 12
        actions.translatesAutoresizingMaskIntoConstraints = false

        var liked = item.isLiked
        var likes = item.likeCount
        let likeBtn = NSButton(title: likes > 0 ? "\(likes)" : "", target: nil, action: nil)
        likeBtn.isBordered = false
        likeBtn.imagePosition = .imageLeading
        likeBtn.imageHugsTitle = true
        likeBtn.font = .monospacedDigitSystemFont(ofSize: 11, weight: .regular)
        func refreshLikeBtn() {
            likeBtn.contentTintColor = liked ? pink : .secondaryLabelColor
            likeBtn.image = NSImage(systemSymbolName: liked ? "hand.thumbsup.fill" : "hand.thumbsup", accessibilityDescription: "赞")
            likeBtn.title = likes > 0 ? " \(likes)" : ""
        }
        refreshLikeBtn()
        likeBtn.target = ClosureTarget.attach(to: likeBtn) { [weak self, weak likeBtn] in
            guard let self, likeBtn != nil else { return }
            let next = !liked
            Task {
                do {
                    try await self.onInteract("comment_like", ["rpid": item.rpid, "value": next])
                    liked = next; likes = max(0, likes + (next ? 1 : -1))
                    refreshLikeBtn()
                } catch { self.onToast(error.localizedDescription) }
            }
        }
        likeBtn.action = #selector(ClosureTarget.invoke)
        actions.addArrangedSubview(likeBtn)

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

        let vStack = NSStackView(views: [nameLabel, metaLabel, bodyView, actions])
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

    func control(_ control: NSControl, textView: NSTextView, doCommandBy commandSelector: Selector) -> Bool {
        if commandSelector == #selector(NSResponder.insertNewline(_:)) {
            sendComment()
            return true
        }
        return false
    }

    @objc private func sendComment() {
        let text = inputField.stringValue.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !text.isEmpty else { return }
        sendBtn.isEnabled = false
        let root = replyRoot; let parent = replyParent
        Task {
            defer { sendBtn.isEnabled = true }
            do {
                try await onInteract("post_comment", ["content": text, "root": root, "parent": parent])
                inputField.stringValue = ""
                clearReplyTarget()
                onToast("评论已发送")
                resetAndLoad()
            } catch {
                onToast(error.localizedDescription)
            }
        }
    }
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
