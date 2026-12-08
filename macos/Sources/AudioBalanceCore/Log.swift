import Foundation

public enum LogLevel: Int, Comparable {
    case debug, info, warn, error

    public static func < (a: LogLevel, b: LogLevel) -> Bool { a.rawValue < b.rawValue }

    var label: String {
        switch self {
        case .debug: return "Debug"
        case .info: return "Info "
        case .warn: return "Warn "
        case .error: return "Error"
        }
    }
}

/// The engine log. Same shape as the Windows one: Info level by default, a line every ten
/// seconds per application at Debug, set aside as engine.old.log past 2 MB.
public enum Log {
    private static let lock = NSLock()
    private static var handle: FileHandle?
    public static var minimumLevel: LogLevel = .info

    public static var debugEnabled: Bool { minimumLevel <= .debug }

    private static let maximumBytes: UInt64 = 2 * 1024 * 1024

    private static let formatter: DateFormatter = {
        let f = DateFormatter()
        f.locale = Locale(identifier: "en_US_POSIX")
        f.dateFormat = "yyyy-MM-dd HH:mm:ss.SSS"
        return f
    }()

    public static func open(_ url: URL) {
        lock.lock()
        defer { lock.unlock() }

        try? handle?.close()
        handle = nil

        let manager = FileManager.default
        try? manager.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)

        if let attributes = try? manager.attributesOfItem(atPath: url.path),
           let size = attributes[.size] as? UInt64, size >= maximumBytes {
            let old = url.deletingPathExtension().appendingPathExtension("old.log")
            try? manager.removeItem(at: old)
            try? manager.moveItem(at: url, to: old)
        }

        if !manager.fileExists(atPath: url.path) {
            manager.createFile(atPath: url.path, contents: nil)
        }

        handle = try? FileHandle(forWritingTo: url)
        _ = try? handle?.seekToEnd()
    }

    public static func close() {
        lock.lock()
        defer { lock.unlock() }
        try? handle?.close()
        handle = nil
    }

    public static func debug(_ message: @autoclosure () -> String) {
        if debugEnabled { write(.debug, message()) }
    }

    public static func info(_ message: String) { write(.info, message) }
    public static func warn(_ message: String) { write(.warn, message) }

    public static func error(_ message: String, _ error: Error? = nil) {
        write(.error, error.map { "\(message) :: \($0)" } ?? message)
    }

    private static func write(_ level: LogLevel, _ message: String) {
        guard level >= minimumLevel else { return }

        lock.lock()
        defer { lock.unlock() }

        let line = "\(formatter.string(from: Date())) [\(level.label)] \(message)\n"
        if let data = line.data(using: .utf8) { handle?.write(data) }
    }
}
