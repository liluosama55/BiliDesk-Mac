import Foundation
import AVFoundation
import CryptoKit
import Darwin

/// Private automatic cache, separate from user downloads. Active files hold shared advisory locks.
@MainActor
final class VideoCache {
    static let maxBytes: Int64 = 1_073_741_824
    static var active: FileHandle?
    static var hit = false
    static func release() { try? active?.close(); active = nil; hit = false }
    static func location(_ descriptor: Descriptor) -> URL? {
        guard let root = descriptor.cacheDirectory, !root.isEmpty, let bvid = descriptor.bvid, !bvid.isEmpty, let cid = descriptor.cid, cid > 0,
              let seconds = descriptor.durationSeconds, seconds > 0, seconds <= 180 else { return nil }
        let key = "mac-v1|\(bvid)|\(cid)|\(descriptor.qualityQn ?? 0)"
        let name = SHA256.hash(data: Data(key.utf8)).map { String(format:"%02x",$0) }.joined()
        return URL(fileURLWithPath:root,isDirectory:true).appendingPathComponent(name + ".mp4")
    }
    static func acquire(_ path: URL) -> URL? {
        let fd = open(path.path,O_RDONLY); guard fd >= 0 else { return nil }
        guard flock(fd,LOCK_SH | LOCK_NB) == 0 else { close(fd); return nil }
        let attributes = try? FileManager.default.attributesOfItem(atPath:path.path)
        guard let size = attributes?[.size] as? NSNumber, size.int64Value > 0 else { close(fd); return nil }
        try? active?.close(); active = FileHandle(fileDescriptor:fd,closeOnDealloc:true)
        try? FileManager.default.setAttributes([.modificationDate:Date()],ofItemAtPath:path.path)
        return path
    }
    static func invalidate(_ descriptor: Descriptor) {
        release(); guard let path = location(descriptor) else { return }; let fd = open(path.path,O_RDONLY); guard fd >= 0 else { return }; defer { close(fd) }; if flock(fd,LOCK_EX | LOCK_NB) == 0 { try? FileManager.default.removeItem(at:path) }
    }
    static func existing(_ descriptor: Descriptor) -> URL? {
        guard let path = location(descriptor), let found = acquire(path) else { return nil }; hit = true; return found
    }
    static func store(_ asset: AVAsset,descriptor: Descriptor) async -> URL? {
        guard let path = location(descriptor) else { return nil }
        if let already = acquire(path) { return already }
        let root = path.deletingLastPathComponent(); let partial = root.appendingPathComponent(UUID().uuidString + ".partial")
        do {
            try FileManager.default.createDirectory(at:root,withIntermediateDirectories:true,attributes:[.posixPermissions:0o700])
            guard let exporter = AVAssetExportSession(asset:asset,presetName:AVAssetExportPresetPassthrough), exporter.supportedFileTypes.contains(.mp4) else { return nil }
            exporter.outputURL = partial; exporter.outputFileType = .mp4; exporter.shouldOptimizeForNetworkUse = true
            defer { try? FileManager.default.removeItem(at:partial) }
            await withTaskCancellationHandler(operation: {
                await withCheckedContinuation { (continuation: CheckedContinuation<Void,Never>) in exporter.exportAsynchronously { continuation.resume() } }
            },onCancel: { exporter.cancelExport() })
            try Task.checkCancellation()
            guard exporter.status == .completed else { return nil }
            let size = (try FileManager.default.attributesOfItem(atPath:partial.path)[.size] as? NSNumber)?.int64Value ?? 0
            guard size > 0 && size <= 536_870_912 else { return nil }
            try FileManager.default.setAttributes([.posixPermissions:0o600],ofItemAtPath:partial.path)
            if !FileManager.default.fileExists(atPath:path.path) { try FileManager.default.moveItem(at:partial,to:path) }
            let result = acquire(path); prune(root); return result
        } catch { return nil } // Cache/export failure never prevents normal playback.
    }
    static func prune(_ root: URL) {
        guard let files = try? FileManager.default.contentsOfDirectory(at:root,includingPropertiesForKeys:[.fileSizeKey,.contentModificationDateKey],options:[.skipsHiddenFiles]) else { return }
        let entries = files.filter { $0.pathExtension == "mp4" }.compactMap { file -> (URL,Int64,Date)? in guard let value = try? file.resourceValues(forKeys:[.fileSizeKey,.contentModificationDateKey]) else { return nil }; return (file,Int64(value.fileSize ?? 0),value.contentModificationDate ?? .distantPast) }.sorted { $0.2 < $1.2 }
        var total = entries.reduce(Int64(0)) { $0 + $1.1 }
        for (file,size,date) in entries where total > maxBytes || date < Date().addingTimeInterval(-7*86400) {
            let fd = open(file.path,O_RDONLY); guard fd >= 0 else { continue }; defer { close(fd) }
            guard flock(fd,LOCK_EX | LOCK_NB) == 0 else { continue }
            do { try FileManager.default.removeItem(at:file); total -= size } catch { }
        }
    }
}
