import Foundation

/// Auto-balance and passage riding: turns each application's measured loudness into its
/// equalization gain. A port of Equalizer.cs, whose comments explain every rule below;
/// they are summarised here, not repeated.
///
/// One difference from Windows: boost is always available. Windows could only turn an
/// application UP through Equalizer APO's preamp; here gain above unity is applied in our
/// own mixer, so `boostAvailable` is true unless a caller says otherwise.
public final class Equalizer {
    /// Every application is corrected toward this loudness.
    public static let referenceLufs = CalibrationSignal.referenceLufs

    public var levelDb = -2.0
    public var maxCorrectionDb = 12.0
    public var deadZoneDb = 1.0
    /// Turning up is slower than turning down; riding brings the two closer.
    public var riseFactor = 0.3
    /// Short-term this far under integrated means a sound is ending: hold still.
    public var fadeHoldLu = 8.0
    public var rateDbPerSecond = 1.0
    public var memorySeconds = 60.0
    public var boostAvailable = true
    public var enabled = true

    public var silenceThresholdLufs = -48.0
    public var steadyActivityThreshold = 0.7

    /// At or above this share on the ceiling, an application is not turned up further.
    public var ceilingHoldFraction: Float = 0.8
    /// At or above this, it is eased back.
    public var ceilingReleaseFraction: Float = 0.95
    public var ceilingReleaseDbPerSecond = 3.0

    public init() {}

    public func update(_ sources: [AudioSource], elapsedSeconds: Double) {
        guard elapsedSeconds > 0 else { return }

        for source in sources where !source.excluded {
            let currentDb = linearToDb(Double(source.equalizationGain))

            if !enabled {
                // Disabled means unity, and it has to actually get there: no dead zone.
                if abs(currentDb) < 0.05 {
                    source.equalizationGain = 1
                    continue
                }

                let step = maxStep(for: currentDb, elapsed: elapsedSeconds)
                source.equalizationGain = Float(dbToLinear(currentDb + clamp(-currentDb, -step, step)))
                continue
            }

            if !source.measurementSettled || source.integratedLufs == -Double.infinity {
                // No usable measurement yet: sit where a typical application sits rather
                // than at unity, which would leave it the loudest thing playing purely
                // because it could not be measured.
                let parked = clamp(levelDb, -maxCorrectionDb, 0)
                let difference = parked - currentDb
                let step = maxStep(for: difference, elapsed: elapsedSeconds)

                if abs(difference) > deadZoneDb {
                    source.equalizationGain = Float(dbToLinear(currentDb + clamp(difference, -step, step)))
                }
                continue
            }

            if source.shortTermLufs == -Double.infinity
                || (source.shortTermLufs < silenceThresholdLufs
                    && source.activityFraction < steadyActivityThreshold) {
                // Nothing meaningful playing from an intermittent source: nothing to learn.
                continue
            }

            if source.shortTermLufs < source.integratedLufs - fadeHoldLu {
                // Falling away fast - usually something ending. Hold still rather than
                // pumping up the tail of every song and video.
                continue
            }

            let correction = levelDb + (Self.referenceLufs - source.integratedLufs)
            let upper = boostAvailable ? levelDb + maxCorrectionDb : min(0, levelDb + maxCorrectionDb)
            let desiredDb = clamp(correction, levelDb - maxCorrectionDb, upper)
            let difference = desiredDb - currentDb

            // Flat against its own limiter and not asking for a cut: ease it back out.
            if source.ceilingFraction >= ceilingReleaseFraction && difference > -deadZoneDb {
                let eased = max(levelDb - maxCorrectionDb,
                                currentDb - ceilingReleaseDbPerSecond * elapsedSeconds)
                source.equalizationGain = Float(dbToLinear(eased))
                continue
            }

            if abs(difference) < deadZoneDb { continue }

            // Mostly against its own limiter: more volume cannot make it louder, so do not
            // climb. Turning down is never blocked.
            if difference > 0 && source.ceilingFraction >= ceilingHoldFraction { continue }

            let limit = maxStep(for: difference, elapsed: elapsedSeconds)
            var step = clamp(difference, -limit, limit)

            // Down is urgent, up usually is not.
            if step > 0 { step *= riseFactor }

            source.equalizationGain = Float(dbToLinear(currentDb + step))
        }
    }

    private func maxStep(for differenceDb: Double, elapsed: Double) -> Double {
        // Faster for larger errors (1 dB at 1.5x the base rate, 12 dB at 7x) and for
        // shorter memories (60 s is the reference).
        let errorFactor = 1.0 + abs(differenceDb) / 2.0
        let memoryFactor = clamp(60.0 / max(5.0, memorySeconds), 0.25, 4.0)
        return rateDbPerSecond * errorFactor * memoryFactor * elapsed
    }
}
