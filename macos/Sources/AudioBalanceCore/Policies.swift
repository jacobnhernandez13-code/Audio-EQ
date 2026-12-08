import Foundation

/// The decisions AudioEngine.cs made inline, pulled out as plain functions so they can be
/// tested without any audio hardware. Each keeps the Windows constants; the reasoning
/// behind each is in AudioEngine.cs at the place named.
public enum Policies {

    // ---- Automatic memory window (MemoryForContent) -----------------------------------

    /// Picks a memory window from how variable an application's loudness is, how loud it
    /// is, and what kind of application it is.
    public static func memoryForContent(rangeLu: Double, integratedLufs: Double,
                                        category: AppCategory) -> Double {
        let steadyRange = 6.0, dynamicRange = 16.0
        let longMemory = 300.0, shortMemory = 25.0

        if rangeLu <= 0 { return AppClassifier.suggestedMemorySeconds(category) ?? 120 }

        let t = clamp((rangeLu - steadyRange) / (dynamicRange - steadyRange), 0, 1)
        var memory = longMemory + t * (shortMemory - longMemory)

        // Near the gate the measurement gets unreliable: stretch toward 1.5x.
        if integratedLufs != -Double.infinity && integratedLufs < -30 {
            let quietness = clamp((-30 - integratedLufs) / 20, 0, 1)
            memory *= 1 + 0.5 * quietness
        }

        // Blend with what this kind of application usually wants - geometrically, since
        // these are time constants.
        if let typical = AppClassifier.suggestedMemorySeconds(category) {
            memory = (memory * typical).squareRoot()
        }

        return clamp(memory, 20, 900)
    }

    // ---- Passage riding ---------------------------------------------------------------

    /// Memory while levelling: long enough to measure a passage, short enough to follow a
    /// scene change.
    public static let ridingMemorySeconds = 8.0

    /// How far a passage may be moved while levelling, either way.
    public static let ridingMaxCorrectionDb = 30.0

    // ---- Levelling's mix stage --------------------------------------------------------

    /// How hard the mix is driven into its limiter while levelling: LoudMax's threshold
    /// of -30 dB on Windows, i.e. everything above -30 dBFS pinned to the ceiling.
    public static let levellingDriveDb = 30.0

    /// The mix limiter's ceiling: LoudMax's output of 0 dB.
    public static let levellingCeilingDb = 0.0

    // ---- Per-application limiter (UpdateAppCeilingLocked) ---------------------------

    /// How far above the level every application is held to its own ceiling sits.
    public static let appHeadroomDb = 8.0

    /// The ceiling for each application's own limiter, in dBFS, or nil for none.
    ///
    /// On Windows the per-application stage saw each stream after its Windows volume,
    /// which levelling had divided by a fixed +24 dB preamp, so the formula subtracted the
    /// preamp. Here the limiter sits right after our own gain, which is the whole gain, so
    /// there is nothing to subtract. It still rises with the highest slider, so a boosted
    /// application is not flattened back to 100%, and is rounded to whole decibels.
    public static func appCeilingDb(levelling: Bool, perAppLimiter: Bool, loudestSlider: Double) -> Double? {
        guard levelling && perAppLimiter else { return nil }
        let slider = max(1.0, loudestSlider)
        return (Equalizer.referenceLufs + appHeadroomDb + 20 * log10(slider)).rounded()
    }

    // ---- Seeding from the profile (ApplyProfile) --------------------------------------

    /// The equalization gain to start an application at, from what it measured last time.
    public static func seededCorrectionDb(learnedLufs: Double, levelDb: Double,
                                          maxCorrectionDb: Double, boostAvailable: Bool) -> Double {
        let upper = boostAvailable ? levelDb + maxCorrectionDb : min(0, levelDb + maxCorrectionDb)
        return clamp(levelDb + (Equalizer.referenceLufs - learnedLufs), levelDb - maxCorrectionDb, upper)
    }

    /// Slider gain to dB, with zero treated as effectively silent.
    public static func gainToDb(_ gain: Double) -> Double {
        gain <= 0.001 ? -60 : 20 * log10(gain)
    }
}

/// The output loudness controller: steers the trim after the mix limiter until the
/// levelled output measures the calibrated loudness, plus the Volume slider. A port of
/// UpdateOutputLevelLocked and its helpers in AudioEngine.cs.
///
/// Proportional and rate-limited: a slow overall trim (0.3 dB/s, ignoring errors under
/// 1 dB) so it never chases the passages riding is already handling - except when the
/// output is 4 dB or more too loud, which comes down at up to 6 dB/s.
public struct OutputTrimController {
    public static let maxOutputGainDb = 12.0
    public static let minOutputGainDb = -60.0

    /// The controller's own correction, dB. Remembered between runs; never includes the
    /// slider's offset, which is added at write time so the slider cannot ratchet.
    public var correctionDb: Double

    public init(correctionDb: Double) {
        self.correctionDb = correctionDb
    }

    /// The gain to apply: correction plus slider, clamped only here.
    public func writtenGainDb(sliderGain: Double) -> Double {
        clamp(correctionDb + Policies.gainToDb(sliderGain),
              Self.minOutputGainDb, Self.maxOutputGainDb)
    }

    /// One step. `measuredLufs` is the output's integrated loudness over its window,
    /// `shortTermLufs` its last three seconds; nil when not measurable.
    public mutating func step(measuredLufs: Double?, shortTermLufs: Double?, targetLufs: Double,
                              sliderGain: Double, elapsedSeconds: Double) {
        guard let measured = measuredLufs, let shortTerm = shortTermLufs,
              measured != -Double.infinity, shortTerm != -Double.infinity, shortTerm > -45 else {
            // Only steer while something is playing: silence reads as "far too quiet".
            return
        }

        let error = targetLufs - measured
        guard abs(error) > 1 else { return }

        let step: Double
        if error < -4 {
            step = max(error * 0.5 * elapsedSeconds, -6 * elapsedSeconds)
        } else {
            step = clamp(error * 0.08 * elapsedSeconds, -0.3 * elapsedSeconds, 0.3 * elapsedSeconds)
        }

        // No wind-up against a limit.
        let written = writtenGainDb(sliderGain: sliderGain)
        let pinnedHigh = written >= Self.maxOutputGainDb - 0.01 && step > 0
        let pinnedLow = written <= Self.minOutputGainDb + 0.01 && step < 0

        if !pinnedHigh && !pinnedLow {
            correctionDb = clamp(correctionDb + step, -40, Self.maxOutputGainDb)
        }
    }
}
