import Foundation

/// Per-application settings and learned loudness, kept between runs. Mirrors AppProfile in
/// Configuration.cs.
///
/// Gone on macOS: OriginalVolume and LeftAtVolume. Windows' per-application volume was
/// remembered by Windows itself, so the program had to record and restore it. Here we
/// never touch an application's own volume - its audio is tapped and replayed - and when
/// the program stops (or crashes) its taps vanish with it and every application is heard
/// directly again. There is nothing to restore.
public struct AppProfile: Codable {
    /// Bundle identifier, or executable path for programs without one.
    public var id: String
    public var userGain: Float = 1.0
    public var learnedLufs: Double?
    public var memorySeconds: Double?
    public var seeded = false
    public var isPriority = false
    public var exemptFromDucking = false
    public var excluded = false

    public init(id: String) { self.id = id }

    // JSON keys match the Windows file, so the two read alike.
    enum CodingKeys: String, CodingKey {
        case id = "AppId", userGain = "UserGain", learnedLufs = "LearnedLufs"
        case memorySeconds = "MemorySeconds", seeded = "Seeded", isPriority = "IsPriority"
        case exemptFromDucking = "ExemptFromDucking", excluded = "Excluded"
    }

    // Every key optional, so a hand-edited or older file loads with defaults for what is
    // missing instead of failing outright.
    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        id = try c.decode(String.self, forKey: .id)
        userGain = try c.decodeIfPresent(Float.self, forKey: .userGain) ?? 1.0
        learnedLufs = try c.decodeIfPresent(Double.self, forKey: .learnedLufs)
        memorySeconds = try c.decodeIfPresent(Double.self, forKey: .memorySeconds)
        seeded = try c.decodeIfPresent(Bool.self, forKey: .seeded) ?? false
        isPriority = try c.decodeIfPresent(Bool.self, forKey: .isPriority) ?? false
        exemptFromDucking = try c.decodeIfPresent(Bool.self, forKey: .exemptFromDucking) ?? false
        excluded = try c.decodeIfPresent(Bool.self, forKey: .excluded) ?? false
    }
}

/// Everything the engine keeps. Plain JSON, hand-editable on purpose, at
/// ~/Library/Application Support/AudioBalance/config.json. Mirrors Configuration.cs; the
/// meaning of each setting is documented there.
///
/// Gone on macOS: BalanceSystemSounds is kept but means "follow the quietest application"
/// for macOS's system sound process, as it did for Windows' system sounds; PanelPinned and
/// its position (a menu-bar panel always opens under its icon).
public final class Configuration: Codable {
    public var eqMaxCorrectionDb = 12.0
    public var eqRateDbPerSecond = 1.0
    public var eqMemorySeconds = 60.0
    public var eqAutoMemory = true

    public var duckDepthDb = -6.0
    public var duckAttackSeconds = 0.08
    public var duckHoldSeconds = 0.35
    public var duckReleaseSeconds = 0.4

    public var equalizerEnabled = true
    public var duckingEnabled = true
    public var balanceSystemSounds = true
    public var perAppLimiter = true

    /// "Hold every sound to one level". On Windows this needed Equalizer APO and LoudMax;
    /// here the limiters are built in, so it is always available.
    public var limiterEnabled = false
    public var levellingOutputGain = 1.0
    public var levellingLearnedGainDb = -8.0
    public var calibratedOutputLufs: Double?

    public var debugLogging = false
    public var advancedMode = false
    public var calibratedMasterVolume = 0.0

    public var applications: [AppProfile] = []

    private var url: URL?

    public init() {}

    enum CodingKeys: String, CodingKey {
        case eqMaxCorrectionDb = "EqMaxCorrectionDb", eqRateDbPerSecond = "EqRateDbPerSecond"
        case eqMemorySeconds = "EqMemorySeconds", eqAutoMemory = "EqAutoMemory"
        case duckDepthDb = "DuckDepthDb", duckAttackSeconds = "DuckAttackSeconds"
        case duckHoldSeconds = "DuckHoldSeconds", duckReleaseSeconds = "DuckReleaseSeconds"
        case equalizerEnabled = "EqualizerEnabled", duckingEnabled = "DuckingEnabled"
        case balanceSystemSounds = "BalanceSystemSounds", perAppLimiter = "PerAppLimiter"
        case limiterEnabled = "LimiterEnabled", levellingOutputGain = "LevellingOutputGain"
        case levellingLearnedGainDb = "LevellingLearnedGainDb", calibratedOutputLufs = "CalibratedOutputLufs"
        case debugLogging = "DebugLogging", advancedMode = "AdvancedMode"
        case calibratedMasterVolume = "CalibratedMasterVolume", applications = "Applications"
    }

    public required init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        func value<T: Decodable>(_ key: CodingKeys, _ fallback: T) throws -> T {
            try c.decodeIfPresent(T.self, forKey: key) ?? fallback
        }

        eqMaxCorrectionDb = try value(.eqMaxCorrectionDb, 12.0)
        eqRateDbPerSecond = try value(.eqRateDbPerSecond, 1.0)
        eqMemorySeconds = try value(.eqMemorySeconds, 60.0)
        eqAutoMemory = try value(.eqAutoMemory, true)
        duckDepthDb = try value(.duckDepthDb, -6.0)
        duckAttackSeconds = try value(.duckAttackSeconds, 0.08)
        duckHoldSeconds = try value(.duckHoldSeconds, 0.35)
        duckReleaseSeconds = try value(.duckReleaseSeconds, 0.4)
        equalizerEnabled = try value(.equalizerEnabled, true)
        duckingEnabled = try value(.duckingEnabled, true)
        balanceSystemSounds = try value(.balanceSystemSounds, true)
        perAppLimiter = try value(.perAppLimiter, true)
        limiterEnabled = try value(.limiterEnabled, false)
        levellingOutputGain = try value(.levellingOutputGain, 1.0)
        levellingLearnedGainDb = try value(.levellingLearnedGainDb, -8.0)
        calibratedOutputLufs = try c.decodeIfPresent(Double.self, forKey: .calibratedOutputLufs)
        debugLogging = try value(.debugLogging, false)
        advancedMode = try value(.advancedMode, false)
        calibratedMasterVolume = try value(.calibratedMasterVolume, 0.0)
        applications = try value(.applications, [AppProfile]())
    }

    public func encode(to encoder: Encoder) throws {
        var c = encoder.container(keyedBy: CodingKeys.self)
        try c.encode(eqMaxCorrectionDb, forKey: .eqMaxCorrectionDb)
        try c.encode(eqRateDbPerSecond, forKey: .eqRateDbPerSecond)
        try c.encode(eqMemorySeconds, forKey: .eqMemorySeconds)
        try c.encode(eqAutoMemory, forKey: .eqAutoMemory)
        try c.encode(duckDepthDb, forKey: .duckDepthDb)
        try c.encode(duckAttackSeconds, forKey: .duckAttackSeconds)
        try c.encode(duckHoldSeconds, forKey: .duckHoldSeconds)
        try c.encode(duckReleaseSeconds, forKey: .duckReleaseSeconds)
        try c.encode(equalizerEnabled, forKey: .equalizerEnabled)
        try c.encode(duckingEnabled, forKey: .duckingEnabled)
        try c.encode(balanceSystemSounds, forKey: .balanceSystemSounds)
        try c.encode(perAppLimiter, forKey: .perAppLimiter)
        try c.encode(limiterEnabled, forKey: .limiterEnabled)
        try c.encode(levellingOutputGain, forKey: .levellingOutputGain)
        try c.encode(levellingLearnedGainDb, forKey: .levellingLearnedGainDb)
        try c.encodeIfPresent(calibratedOutputLufs, forKey: .calibratedOutputLufs)
        try c.encode(debugLogging, forKey: .debugLogging)
        try c.encode(advancedMode, forKey: .advancedMode)
        try c.encode(calibratedMasterVolume, forKey: .calibratedMasterVolume)
        try c.encode(applications, forKey: .applications)
    }

    /// The profile for an application, created if it has none.
    public func profile(for id: String) -> AppProfile {
        if let existing = applications.first(where: { $0.id.caseInsensitiveCompare(id) == .orderedSame }) {
            return existing
        }
        let created = AppProfile(id: id)
        applications.append(created)
        return created
    }

    /// Changes an application's profile in place.
    public func updateProfile(for id: String, _ change: (inout AppProfile) -> Void) {
        if let index = applications.firstIndex(where: { $0.id.caseInsensitiveCompare(id) == .orderedSame }) {
            change(&applications[index])
        } else {
            var created = AppProfile(id: id)
            change(&created)
            applications.append(created)
        }
    }

    public static func load(from url: URL) -> Configuration {
        do {
            if FileManager.default.fileExists(atPath: url.path) {
                let data = try Data(contentsOf: url)
                let loaded = try JSONDecoder().decode(Configuration.self, from: data)
                loaded.url = url
                return loaded
            }
        } catch {
            // A broken config must never stop the program starting.
            Log.warn("Configuration unreadable, using defaults: \(error)")
        }

        let fresh = Configuration()
        fresh.url = url
        return fresh
    }

    public func save() {
        guard let url else { return }

        do {
            try FileManager.default.createDirectory(at: url.deletingLastPathComponent(),
                                                    withIntermediateDirectories: true)
            let encoder = JSONEncoder()
            encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
            // Written to a temporary file and moved into place, so a crash mid-write
            // cannot leave a half-written configuration.
            try encoder.encode(self).write(to: url, options: .atomic)
        } catch {
            Log.error("Could not save configuration", error)
        }
    }
}
