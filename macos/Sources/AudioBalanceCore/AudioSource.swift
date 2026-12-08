import Foundation

/// One application, as the engine sees it. Mirrors AudioSource.cs.
///
/// Identity is the application's bundle identifier where it has one, or its executable
/// path where it does not. On Windows it was always the executable path, which meant
/// programs that install each update into a new folder (Discord) started a fresh profile
/// every update; a bundle identifier survives updates.
///
/// Not thread-safe: owned by the engine's queue. The panel works from snapshots.
public final class AudioSource {
    public let id: String
    public var displayName: String
    /// Path of the application bundle or executable, for its icon and for classification.
    public var path: String

    public init(id: String, displayName: String, path: String) {
        self.id = id
        self.displayName = displayName
        self.path = path
    }

    // ---- Gain chain -------------------------------------------------------------------
    // final = equalizationGain * userGain * duckGain
    //
    // Three separate multipliers because each belongs to a different part of the system
    // and none may overwrite another: pulling the slider down moves you down FROM whatever
    // auto-balance decided, and auto-balance keeps working underneath.

    /// Auto-balance and riding. Up to 32x (+30 dB); each caller clamps to its own limit.
    public var equalizationGain: Float = 1.0 { didSet { equalizationGain = min(max(equalizationGain, 0), 32) } }
    /// The slider, 0 to 2.
    public var userGain: Float = 1.0 { didSet { userGain = min(max(userGain, 0), 2) } }
    /// The ducker, 0 to 1.
    public var duckGain: Float = 1.0 { didSet { duckGain = min(max(duckGain, 0), 1) } }

    public var effectiveGain: Float { equalizationGain * userGain * duckGain }

    public var isPriority = false
    public var exemptFromDucking = false
    public var excluded = false

    // ---- Live state -------------------------------------------------------------------

    /// Largest raw sample since the last gain tick, 0 to 1 - what the application sent,
    /// before our gain. The ducker's gate reads it.
    public var peakLevel: Float = 0

    public var shortTermLufs = -Double.infinity
    public var integratedLufs = -Double.infinity
    public var measurementSettled = false
    public var loudnessRangeLu = 0.0
    public var activityFraction = 0.0
    public var loudLufs = -Double.infinity
    public var quietLufs = -Double.infinity

    /// Share of this application's loud audio that is flat against its own limiter.
    public var ceilingFraction: Float = 0

    public var category: AppCategory = .unknown
    public var memorySeconds = 60.0
    public var hasOwnMemory = false

    /// The gain actually being sent to the mixer.
    public var appliedGain: Float = 1.0

    /// True while the application has a working tap.
    public var isMetered = false
    public var meterUnavailableReason: String?

    /// Process ids currently making up this application (the app and its helpers).
    public var processIds: [Int32] = []

    /// Copies everything the measurement produced.
    public func absorb(_ meter: LoudnessMeter) {
        shortTermLufs = meter.shortTermLufs
        integratedLufs = meter.integratedLufs
        measurementSettled = meter.hasSettled
        loudnessRangeLu = meter.loudnessRangeLu
        activityFraction = meter.activityFraction
        loudLufs = meter.loudLufs
        quietLufs = meter.quietLufs
    }
}

/// Linear gain to dB with silence treated as -80, as on Windows.
@inline(__always) public func linearToDb(_ linear: Double) -> Double {
    linear <= 0.0001 ? -80.0 : 20.0 * log10(linear)
}

@inline(__always) public func dbToLinear(_ db: Double) -> Double {
    pow(10.0, db / 20.0)
}

@inline(__always) func clamp<T: Comparable>(_ value: T, _ low: T, _ high: T) -> T {
    min(max(value, low), high)
}
