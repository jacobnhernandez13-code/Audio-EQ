import AppKit
import AudioBalanceCore
import CoreAudio
import Darwin
import Foundation

/// One process Core Audio knows about (macOS 14.2+ lists every process with audio I/O).
struct AudioProcess {
    let objectID: AudioObjectID
    let pid: pid_t
    let bundleID: String
    let isRunningOutput: Bool
}

/// Which application a process belongs to, as a row in the panel.
struct AppIdentity: Hashable {
    let id: String
    let name: String
    /// The application bundle or executable, for the icon and the classifier.
    let path: String
    /// macOS's system sound process: balanced with the quietest application, not listed.
    let isSystemSounds: Bool
}

/// Lists audio processes and works out which application each belongs to.
///
/// On Windows "an application" was an executable path, and the audit (design doc 9.2)
/// found the hard way that the list and the volume writes must use the same rule. Here
/// the rule is: the outermost .app bundle the process lives in, else the nearest parent
/// process that is a regular application, else a running application whose bundle id the
/// process's own bundle id extends (com.google.Chrome.helper -> com.google.Chrome), else
/// the process itself. All of a row's processes go into one tap, so whatever the rule
/// groups is both measured and controlled together.
final class ProcessCatalog {
    private var cache: [pid_t: AppIdentity] = [:]
    private let ownPid = getpid()

    func audioProcesses() -> [AudioProcess] {
        guard let objects = try? AudioObjectID.system.readArray(kAudioHardwarePropertyProcessObjectList,
                                                                of: AudioObjectID.self) else { return [] }
        var result: [AudioProcess] = []
        result.reserveCapacity(objects.count)

        for object in objects {
            guard let pid = try? object.read(kAudioProcessPropertyPID, initial: pid_t(0)), pid > 0 else { continue }
            if pid == ownPid { continue }

            let bundleID = object.readString(kAudioProcessPropertyBundleID) ?? ""
            let running = ((try? object.read(kAudioProcessPropertyIsRunningOutput, initial: UInt32(0))) ?? 0) != 0
            result.append(AudioProcess(objectID: object, pid: pid, bundleID: bundleID, isRunningOutput: running))
        }

        // Forget processes that have gone, so a reused pid is resolved afresh.
        let live = Set(result.map(\.pid))
        cache = cache.filter { live.contains($0.key) }
        return result
    }

    func identity(of process: AudioProcess) -> AppIdentity? {
        if let known = cache[process.pid] { return known }
        guard let resolved = resolve(process) else { return nil }
        cache[process.pid] = resolved
        return resolved
    }

    // ---- Resolution ---------------------------------------------------------------------

    private static let ignoredExecutables: Set<String> = ["coreaudiod", "audiomxd"]

    private func resolve(_ process: AudioProcess) -> AppIdentity? {
        let executable = Self.executablePath(of: process.pid) ?? ""
        let executableName = (executable as NSString).lastPathComponent

        if Self.ignoredExecutables.contains(executableName) { return nil }

        // Anything inside our own bundle (there should be nothing, but never tap ourselves).
        if !executable.isEmpty && executable.hasPrefix(Bundle.main.bundlePath + "/") { return nil }

        if executableName.lowercased().contains("systemsoundserver") {
            return AppIdentity(id: "com.apple.systemsound", name: "System sounds", path: executable, isSystemSounds: true)
        }

        // 1. The outermost .app it lives in. Catches every helper that ships inside its
        //    application's bundle: Chrome, Electron apps, Discord, Slack, Spotify.
        if let bundlePath = Self.outermostAppBundle(in: executable), let identity = Self.identity(ofBundleAt: bundlePath) {
            return identity
        }

        // 2. The nearest parent that is a regular application.
        var current = process.pid
        for _ in 0..<12 {
            if let app = NSRunningApplication(processIdentifier: current),
               app.activationPolicy != .prohibited, let identity = Self.identity(of: app) {
                return identity
            }
            guard let parent = Self.parentPid(of: current), parent > 1, parent != current else { break }
            current = parent
        }

        // 3. WebKit's shared processes: Safari's audio comes from com.apple.WebKit.GPU,
        //    which is launched by the system rather than by Safari. Shared with every app
        //    that shows web content, so it is named for what it is.
        if process.bundleID.hasPrefix("com.apple.WebKit") {
            let safari = NSWorkspace.shared.urlForApplication(withBundleIdentifier: "com.apple.Safari")?.path ?? executable
            return AppIdentity(id: "com.apple.WebKit", name: "Safari and web views", path: safari, isSystemSounds: false)
        }

        // 4. A running application whose bundle id this process's extends.
        if !process.bundleID.isEmpty {
            let owner = NSWorkspace.shared.runningApplications
                .filter { app in
                    guard let id = app.bundleIdentifier, app.activationPolicy != .prohibited else { return false }
                    return process.bundleID == id || process.bundleID.hasPrefix(id + ".")
                }
                .max { ($0.bundleIdentifier?.count ?? 0) < ($1.bundleIdentifier?.count ?? 0) }

            if let owner, let identity = Self.identity(of: owner) { return identity }
        }

        // 5. The process itself.
        let id = process.bundleID.isEmpty ? executable : process.bundleID
        guard !id.isEmpty else { return nil }
        let name = executableName.isEmpty ? process.bundleID : executableName
        return AppIdentity(id: id, name: name, path: executable, isSystemSounds: false)
    }

    private static func identity(of app: NSRunningApplication) -> AppIdentity? {
        let path = app.bundleURL?.path ?? app.executableURL?.path ?? ""
        let id = app.bundleIdentifier ?? path
        guard !id.isEmpty else { return nil }
        return AppIdentity(id: id, name: app.localizedName ?? (path as NSString).lastPathComponent,
                           path: path, isSystemSounds: false)
    }

    private static func identity(ofBundleAt path: String) -> AppIdentity? {
        guard let bundle = Bundle(path: path) else { return nil }
        let id = bundle.bundleIdentifier ?? path
        let name = (bundle.object(forInfoDictionaryKey: "CFBundleDisplayName") as? String)
            ?? (bundle.object(forInfoDictionaryKey: "CFBundleName") as? String)
            ?? ((path as NSString).lastPathComponent as NSString).deletingPathExtension
        return AppIdentity(id: id, name: name, path: path, isSystemSounds: false)
    }

    /// "/Applications/Google Chrome.app/Contents/Frameworks/.../Helper.app/Contents/MacOS/x"
    /// gives "/Applications/Google Chrome.app".
    static func outermostAppBundle(in executable: String) -> String? {
        guard let range = executable.range(of: ".app/", options: .caseInsensitive) else { return nil }
        return String(executable[..<range.lowerBound]) + ".app"
    }

    static func executablePath(of pid: pid_t) -> String? {
        var buffer = [CChar](repeating: 0, count: 4 * Int(MAXPATHLEN))
        let length = proc_pidpath(pid, &buffer, UInt32(buffer.count))
        guard length > 0 else { return nil }
        return String(cString: buffer)
    }

    static func parentPid(of pid: pid_t) -> pid_t? {
        var info = kinfo_proc()
        var size = MemoryLayout<kinfo_proc>.stride
        var mib: [Int32] = [CTL_KERN, KERN_PROC, KERN_PROC_PID, pid]
        guard sysctl(&mib, 4, &info, &size, nil, 0) == 0, size > 0 else { return nil }
        return info.kp_eproc.e_ppid
    }
}
