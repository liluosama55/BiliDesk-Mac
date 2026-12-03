import AppKit
import AVFoundation
import QuartzCore

struct DanmakuEntry: Decodable {
    var time: Double
    var text: String
    var mode: Int
    var color: UInt32
}
struct DanmakuOptions: Decodable {
    var areaPercent: Int
    var opacityPercent: Int
    var fontScalePercent: Int
    var speedLevel: Int
    var colorful: Bool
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
}

/// Rasterize each caption once; move independent GPU layers at the display cadence.
/// Media time is authoritative for VOD; live mode uses a monotonic playback clock.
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
    }
    private struct LiveGlyph {
        let id: Int
        let glyph: Glyph
    }
    private struct Reservation { let mode: Int; let ready: Double; let end: Double }
    private var source: DanmakuPayload?
    private var glyphs: [Glyph] = []
    private var isLiveMode = false
    private var liveGlyphs: [LiveGlyph] = []
    private var liveReservations: [Reservation?] = []
    private var liveClock = 0.0
    private var lastLiveTick = 0.0
    private var nextLiveId = 1
    private var options = DanmakuOptions(areaPercent: 25, opacityPercent: 80, fontScalePercent: 100, speedLevel: 2, colorful: true)
    private var speed: CGFloat = 150
    private var clock = -1.0
    private var maxLifetime = 0.0
    private var scheduledSize = NSSize.zero
    private var rasterScale: CGFloat = 2
    private let padding: CGFloat = 4
    private var activeLayers: [Int:CALayer] = [:]
    private var images: [Int:CGImage] = [:]
    private var imageBytes = 0
    private weak var player: AVPlayer?
    private var frameTimer: Timer?
    var enabled = true { didSet { isHidden = !enabled; if enabled { startClock() } else { stopClock() }; render(time: max(0,clock),force: true) } }
    private(set) var drawnCount = 0
    private(set) var renderedFrameCount = 0
    override var isFlipped: Bool { true }
    override var isOpaque: Bool { false }
    override var wantsUpdateLayer: Bool { true }
    override func updateLayer() { } // No AppKit text repainting/trails; sublayers own the captions.
    override func hitTest(_ point: NSPoint) -> NSView? { nil }

    override init(frame frameRect: NSRect) {
        super.init(frame: frameRect)
        wantsLayer = true
        layer?.backgroundColor = NSColor.clear.cgColor
        layer?.masksToBounds = true
        layer?.isGeometryFlipped = true
        autoresizingMask = [.width,.height]
    }
    required init?(coder: NSCoder) { super.init(coder: coder) }
    deinit { frameTimer?.invalidate() }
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
    private func startClock() {
        guard frameTimer == nil, enabled, window != nil, player != nil else { return }
        lastLiveTick = CACurrentMediaTime()
        let hz = max(30,min(120,window?.screen?.maximumFramesPerSecond ?? 60))
        let timer = Timer(timeInterval: 1.0 / Double(hz),repeats: true) { [weak self] _ in
            MainActor.assumeIsolated {
                guard let self, self.enabled, self.window?.isMiniaturized == false, let player = self.player else { return }
                if self.isLiveMode {
                    let now = CACurrentMediaTime()
                    let dt = max(0, min(0.1, now - self.lastLiveTick))
                    self.lastLiveTick = now
                    if player.rate != 0 { self.liveClock += dt }
                    self.render(time: self.liveClock)
                } else {
                    self.render(time: player.currentTime().seconds)
                }
            }
        }
        timer.tolerance = 0.001
        frameTimer = timer
        RunLoop.main.add(timer,forMode: .common)
    }
    private func stopClock() { frameTimer?.invalidate(); frameTimer = nil }
    func load(_ payload: DanmakuPayload) {
        isLiveMode = false; liveGlyphs.removeAll(); liveReservations.removeAll()
        source = payload; options = payload.options
        scheduledSize = .zero; clock = -1; renderedFrameCount = 0
        render(time: player?.currentTime().seconds ?? 0,force: true)
    }
    var currentOptions: DanmakuOptions { options }
    func updateOptions(_ newOptions: DanmakuOptions) {
        options = newOptions
        if var existing = source {
            existing.options = newOptions
            source = existing
        }
        scheduledSize = .zero
        clearActiveLayersOnly()
        render(time: isLiveMode ? liveClock : (player?.currentTime().seconds ?? max(0, clock)), force: true)
    }
    private func clearActiveLayersOnly() {
        for layer in activeLayers.values { layer.removeFromSuperlayer() }
        activeLayers.removeAll()
        images.removeAll()
        imageBytes = 0
    }
    func addLocalVodDanmaku(text: String, time: Double, mode: Int = 1, color: UInt32 = 0xFFFFFF) {
        guard !isLiveMode, time.isFinite, !text.isEmpty else { return }
        let entry = DanmakuEntry(time: max(0, time), text: text, mode: mode, color: color)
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
        liveClock = 0; lastLiveTick = CACurrentMediaTime()
        scheduledSize = .zero
        startClock()
    }
    func pushLive(_ items: [LiveDanmakuItem], options: DanmakuOptions) {
        guard isLiveMode else { return }
        self.options = options
        guard bounds.width > 0, bounds.height > 0, !items.isEmpty else { return }
        rasterScale = max(1, window?.backingScaleFactor ?? 2)
        let fontSize = CGFloat(min(300, max(50, options.fontScalePercent))) * 0.25
        let font = NSFont(name: "PingFangSC-Medium", size: fontSize) ?? NSFont.systemFont(ofSize: fontSize, weight: .medium)
        let line = ceil(fontSize * 1.4) + padding * 2
        let rows = max(1, min(80, Int(max(1, bounds.height - 28) / line)))
        let areaRows = max(1, Int(Double(rows) * Double(min(100, max(25, options.areaPercent))) / 100))
        speed = CGFloat(90 + min(4, max(0, options.speedLevel)) * 30)
        if scheduledSize != bounds.size || liveReservations.count != rows {
            scheduledSize = bounds.size
            liveReservations = [Reservation?](repeating: nil, count: rows)
        }
        let now = liveClock
        for entry in items {
            guard !entry.text.isEmpty, entry.text.count <= 300 else { continue }
            let kind: Int
            switch entry.mode { case 1,2,3: kind = 1; case 4,5,6: kind = entry.mode; default: kind = 1 }
            let rgb = options.colorful ? (entry.color & 0xFFFFFF) : 0xFFFFFF
            let color = NSColor(srgbRed: CGFloat((rgb >> 16) & 255)/255, green: CGFloat((rgb >> 8) & 255)/255, blue: CGFloat(rgb & 255)/255, alpha: 1)
            let shadow = NSShadow(); shadow.shadowColor = NSColor.black.withAlphaComponent(0.95); shadow.shadowBlurRadius = 1.5; shadow.shadowOffset = NSSize(width: 0, height: -1)
            let overlayText = entry.isSuperChat == true ? "[SC] \(entry.text)" : entry.text
            let text = NSAttributedString(string: overlayText, attributes: [.font: font, .foregroundColor: color, .shadow: shadow])
            let width = ceil(text.size().width), height = ceil(text.size().height)
            let duration = kind == 4 || kind == 5 ? 4.0 : Double((bounds.width + width) / speed)
            let candidates = kind == 4 ? Array((rows - areaRows..<rows).reversed()) : Array(0..<areaRows)
            guard let row = candidates.first(where: { index in
                guard let previous = liveReservations[index] else { return true }
                return now >= (previous.mode == kind && (kind == 1 || kind == 6) ? previous.ready : previous.end)
            }) else { continue }
            let end = now + duration
            liveReservations[row] = Reservation(mode: kind, ready: now + Double((width + 30) / speed), end: end)
            let glyph = Glyph(start: now, end: end, text: text, width: width, height: height, y: 14 + CGFloat(row) * line, mode: kind)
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
        render(time: liveClock, force: true)
    }
    func clear() {
        isLiveMode = false; liveGlyphs.removeAll(); liveReservations.removeAll(); liveClock = 0
        source = nil; glyphs.removeAll(); images.removeAll(); imageBytes = 0; drawnCount = 0; renderedFrameCount = 0; clock = -1
        for value in activeLayers.values { value.removeFromSuperlayer() }; activeLayers.removeAll()
    }
    // Also used by deterministic tests; normal playback has its own high-frequency clock.
    func update(time: Double) { render(time: time) }
    private func schedule() {
        guard let source, bounds.width > 0, bounds.height > 0 else { return }
        scheduledSize = bounds.size
        rasterScale = max(1,window?.backingScaleFactor ?? 2)
        glyphs.removeAll(keepingCapacity: true); images.removeAll(); imageBytes = 0; maxLifetime = 0
        for value in activeLayers.values { value.removeFromSuperlayer() }; activeLayers.removeAll()
        let fontSize = CGFloat(min(300,max(50,options.fontScalePercent))) * 0.25
        let font = NSFont(name: "PingFangSC-Medium",size: fontSize) ?? NSFont.systemFont(ofSize: fontSize,weight: .medium)
        let line = ceil(fontSize * 1.4) + padding * 2
        let rows = max(1,min(80,Int(max(1,bounds.height - 28) / line)))
        let areaRows = max(1,Int(Double(rows) * Double(min(100,max(25,options.areaPercent))) / 100))
        var reservations = [Reservation?](repeating: nil,count: rows)
        speed = CGFloat(90 + min(4,max(0,options.speedLevel)) * 30)
        // Sorting also handles out-of-order XML and keeps the binary-search render index valid.
        for (_,entry) in source.items.prefix(6000).enumerated().sorted(by: { $0.element.time == $1.element.time ? $0.offset < $1.offset : $0.element.time < $1.element.time }) {
            guard entry.time.isFinite, entry.time >= 0, !entry.text.isEmpty, entry.text.count <= 300 else { continue }
            let kind: Int
            switch entry.mode { case 1,2,3: kind = 1; case 4,5,6: kind = entry.mode; default: continue }
            let rgb = options.colorful ? (entry.color & 0xFFFFFF) : 0xFFFFFF
            // Solid sRGB fill, one subtle black shadow. No percentage stroke/hollow glyphs.
            // Apply user opacity ONCE on the layer, not again to fill/outline/shadow.
            let color = NSColor(srgbRed: CGFloat((rgb >> 16) & 255)/255,green: CGFloat((rgb >> 8) & 255)/255,blue: CGFloat(rgb & 255)/255,alpha: 1)
            let shadow = NSShadow(); shadow.shadowColor = NSColor.black.withAlphaComponent(0.95); shadow.shadowBlurRadius = 1.5; shadow.shadowOffset = NSSize(width: 0,height: -1)
            let text = NSAttributedString(string: entry.text,attributes: [.font:font,.foregroundColor:color,.shadow:shadow])
            let width = ceil(text.size().width), height = ceil(text.size().height)
            let duration = kind == 4 || kind == 5 ? 4.0 : Double((bounds.width + width) / speed)
            let candidates = kind == 4 ? Array((rows-areaRows..<rows).reversed()) : Array(0..<areaRows)
            // All modes share physical rows. Opposite-direction/fixed text reserves the row
            // until it exits; same-direction captions may follow after the tail + 30pt gap.
            guard let row = candidates.first(where: { index in
                guard let previous = reservations[index] else { return true }
                return entry.time >= (previous.mode == kind && (kind == 1 || kind == 6) ? previous.ready : previous.end)
            }) else { continue }
            let end = entry.time + duration
            reservations[row] = Reservation(mode:kind,ready: entry.time + Double((width + 30)/speed),end:end)
            glyphs.append(Glyph(start:entry.time,end:end,text:text,width:width,height:height,y:14 + CGFloat(row)*line,mode:kind))
            maxLifetime = max(maxLifetime,duration)
        }
    }
    private func x(_ g: Glyph,time: Double) -> CGFloat {
        switch g.mode {
        case 4,5: return max(0,(bounds.width - g.width)/2)
        case 6: return -g.width + CGFloat(time-g.start)*speed
        default: return bounds.width - CGFloat(time-g.start)*speed
        }
    }
    private func image(forKey key: Int, glyph g: Glyph) -> CGImage? {
        if let found = images[key] { return found }
        let size = NSSize(width:g.width + padding*2,height:g.height + padding*2)
        // Bound huge captions' allocations; overlong captions are skipped rather than stalling.
        guard size.width * rasterScale <= 16384,
              let bitmap = NSBitmapImageRep(bitmapDataPlanes:nil,pixelsWide:Int(ceil(size.width*rasterScale)),pixelsHigh:Int(ceil(size.height*rasterScale)),bitsPerSample:8,samplesPerPixel:4,hasAlpha:true,isPlanar:false,colorSpaceName:.deviceRGB,bytesPerRow:0,bitsPerPixel:0),
              let context = NSGraphicsContext(bitmapImageRep:bitmap) else { return nil }
        NSGraphicsContext.saveGraphicsState(); NSGraphicsContext.current = context
        context.cgContext.clear(CGRect(x:0,y:0,width:bitmap.pixelsWide,height:bitmap.pixelsHigh))
        context.cgContext.scaleBy(x:rasterScale,y:rasterScale)
        context.cgContext.setShouldAntialias(true)
        g.text.draw(at:NSPoint(x:padding,y:padding))
        NSGraphicsContext.restoreGraphicsState()
        guard let result = bitmap.cgImage else { return nil }
        let bytes = result.bytesPerRow * result.height
        if images.count >= 256 || imageBytes + bytes > 33_554_432 { images.removeAll(keepingCapacity:true); imageBytes = 0 }
        images[key] = result; imageBytes += bytes; return result
    }
    private func render(time: Double,force: Bool = false) {
        guard time.isFinite else { return }
        if isLiveMode {
            let sizeChanged = scheduledSize != bounds.size
            if sizeChanged { scheduledSize = bounds.size; liveReservations.removeAll() }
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
                if enabled && visible.count < 160 && clock >= g.start {
                    let caption: CALayer
                    if let existing = activeLayers[item.id] { caption = existing }
                    else if let contents = image(forKey: item.id, glyph: g) {
                        caption = CALayer(); caption.contents = contents; caption.contentsScale = rasterScale
                        caption.opacity = Float(min(100, max(20, options.opacityPercent))) / 100
                        caption.bounds = CGRect(x: 0, y: 0, width: g.width + padding * 2, height: g.height + padding * 2)
                        caption.anchorPoint = .zero
                        layer?.addSublayer(caption); activeLayers[item.id] = caption
                    } else { continue }
                    caption.position = CGPoint(x: x(g, time: clock) - padding, y: g.y - padding)
                    visible.insert(item.id)
                }
            }
            liveGlyphs = kept
            for key in Array(activeLayers.keys) where !visible.contains(key) {
                activeLayers.removeValue(forKey: key)?.removeFromSuperlayer()
            }
            drawnCount = visible.count; renderedFrameCount += 1
            return
        }
        let sizeChanged = scheduledSize != bounds.size
        if sizeChanged { schedule() }
        guard force || sizeChanged || abs(time-clock) > 0.00001 else { return }
        clock = max(0,time)
        CATransaction.begin(); CATransaction.setDisableActions(true)
        defer { CATransaction.commit() }
        var visible = Set<Int>()
        if enabled {
            var lo = 0, hi = glyphs.count
            while lo < hi { let mid = (lo+hi)/2; if glyphs[mid].start <= clock { lo = mid+1 } else { hi = mid } }
            var index = lo-1
            while index >= 0 && visible.count < 160 {
                let g = glyphs[index]
                if clock-g.start > maxLifetime { break }
                if clock < g.end {
                    let caption: CALayer
                    if let existing = activeLayers[index] { caption = existing }
                    else if let contents = image(forKey:index, glyph:g) {
                        caption = CALayer(); caption.contents = contents; caption.contentsScale = rasterScale
                        caption.opacity = Float(min(100,max(20,options.opacityPercent))) / 100
                        caption.bounds = CGRect(x:0,y:0,width:g.width+padding*2,height:g.height+padding*2)
                        caption.anchorPoint = .zero
                        layer?.addSublayer(caption); activeLayers[index] = caption
                    } else { index -= 1; continue }
                    caption.position = CGPoint(x:x(g,time:clock)-padding,y:g.y-padding)
                    visible.insert(index)
                }
                index -= 1
            }
        }
        for index in Array(activeLayers.keys) where !visible.contains(index) { activeLayers.removeValue(forKey:index)?.removeFromSuperlayer() }
        drawnCount = visible.count; renderedFrameCount += 1
    }
    /// Measured caption rectangles (excluding shadow padding), for deterministic overlap tests.
    func collisionCount() -> Int {
        let rects = activeLayers.keys.map { i -> NSRect in let g = glyphs[i]; return NSRect(x:x(g,time:clock),y:g.y,width:g.width,height:g.height).intersection(bounds) }.filter { !$0.isEmpty }
        var count = 0
        for i in rects.indices { for j in rects.indices where j > i { if rects[i].intersects(rects[j]) { count += 1 } } }
        return count
    }
    func snapshotPNG() -> Data? {
        guard bounds.width > 0, bounds.height > 0,
              let bitmap = NSBitmapImageRep(bitmapDataPlanes:nil,pixelsWide:Int(bounds.width*rasterScale),pixelsHigh:Int(bounds.height*rasterScale),bitsPerSample:8,samplesPerPixel:4,hasAlpha:true,isPlanar:false,colorSpaceName:.deviceRGB,bytesPerRow:0,bitsPerPixel:0), let context = NSGraphicsContext(bitmapImageRep:bitmap) else { return nil }
        context.cgContext.clear(CGRect(x:0,y:0,width:bitmap.pixelsWide,height:bitmap.pixelsHigh))
        context.cgContext.translateBy(x:0,y:CGFloat(bitmap.pixelsHigh))
        context.cgContext.scaleBy(x:rasterScale,y:-rasterScale)
        layer?.render(in:context.cgContext)
        return bitmap.representation(using:.png,properties:[:])
    }
}
