import AppKit
import AVFoundation

@main
struct DanmakuRegression {
    @MainActor static func main() {
        _ = NSApplication.shared
        let window = NSWindow(contentRect:NSRect(x:0,y:0,width:960,height:540),styleMask:[.titled],backing:.buffered,defer:false)
        let overlay = DanmakuOverlay(frame:NSRect(x:0,y:0,width:960,height:540))
        window.contentView = overlay
        var failures = 0
        func check(_ name:String,_ value:Bool) { print("\(value ? "PASS" : "FAIL") \(name)"); if !value { failures += 1 } }
        var entries: [DanmakuEntry] = []
        for i in 0..<120 {
            let mode = [1,6,5,4][i % 4]
            entries.append(DanmakuEntry(time:Double(i)/8,text:"第\(i)条 · 长短交错 Mixed caption",mode:mode,color:i % 2 == 0 ? 0xFFFFFF : 0xFB7299))
        }
        // Reverse input order deliberately: layout and render must still be timeline-safe.
        overlay.load(DanmakuPayload(cid:1,items:Array(entries.reversed()),options:DanmakuOptions(areaPercent:100,opacityPercent:85,fontScalePercent:100,speedLevel:2,colorful:true)))
        var collisions = 0, observed = 0
        for step in 0..<400 { overlay.update(time:Double(step)/20); collisions += overlay.collisionCount(); observed = max(observed,overlay.drawnCount) }
        check("mixed-modes-shared-row-reservations",collisions == 0 && observed >= 4)
        overlay.update(time:3); let first = overlay.drawnCount; overlay.update(time:13); overlay.update(time:3)
        check("seek-back-restores-identical-visible-timeline",overlay.drawnCount == first && overlay.collisionCount() == 0)
        overlay.setFrameSize(NSSize(width:640,height:360)); overlay.update(time:3)
        check("resize-rebuilds-track-geometry",overlay.drawnCount > 0 && overlay.collisionCount() == 0)
        overlay.load(DanmakuPayload(cid:1,items:[DanmakuEntry(time:0,text:"白色实心文字 WHITE",mode:5,color:0xFF0000)],options:DanmakuOptions(areaPercent:100,opacityPercent:100,fontScalePercent:100,speedLevel:2,colorful:false)))
        overlay.update(time:1)
        var white = 0, red = 0
        if let png = overlay.snapshotPNG(), let bitmap = NSBitmapImageRep(data:png) {
            try? png.write(to:URL(fileURLWithPath:"artifacts/danmaku-0.4.1-white.png"))
            for y in 0..<bitmap.pixelsHigh { for x in 0..<bitmap.pixelsWide {
                guard let c = bitmap.colorAt(x:x,y:y)?.usingColorSpace(.sRGB), c.alphaComponent > 0.8 else { continue }
                if c.redComponent > 0.9 && c.greenComponent > 0.9 && c.blueComponent > 0.9 { white += 1 }
                if c.redComponent > 0.7 && c.greenComponent < 0.3 && c.blueComponent < 0.3 { red += 1 }
            } }
        }
        check("solid-white-fill-no-inverted-color",white > 100 && red == 0)
        overlay.enabled = false; check("disable-removes-all-caption-layers",overlay.drawnCount == 0)
        overlay.enabled = true; overlay.update(time:1); check("reenable-restores-captions",overlay.drawnCount > 0)
        overlay.clear(); check("clear-removes-stale-captions",overlay.drawnCount == 0)
        print("Failures: \(failures)"); exit(failures == 0 ? 0 : 1)
    }
}
