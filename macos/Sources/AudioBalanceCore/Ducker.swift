import Foundation

/// Priority ducking: while the starred application is actually making sound, everything
/// else comes down. A port of Ducker.cs.
///
/// Not a boost - the priority application stays where it is - and not triggered by an
/// application merely having audio open: the trigger is measured sound, through a gate
/// with separate open and close levels and a hold that bridges the gaps inside speech.
public final class Ducker {
    public var openThresholdDbfs = -45.0
    public var closeThresholdDbfs = -55.0
    public var attackSeconds = 0.08
    public var holdSeconds = 0.35
    public var releaseSeconds = 0.4
    public var duckDepthDb = -6.0
    public var enabled = true

    private var gateOpen = false
    private var holdRemaining = 0.0
    private(set) public var currentDepthDb = 0.0

    /// The application that was priority most recently, while the duck releases, so that
    /// un-starring something does not turn it down on the way out.
    private var releasingPriorityId: String?

    public var isDucking: Bool { gateOpen || currentDepthDb < -0.05 }

    public init() {}

    public func update(_ sources: [AudioSource], elapsedSeconds: Double) {
        guard elapsedSeconds > 0 else { return }

        let priority = sources.first { $0.isPriority && !$0.excluded }

        guard let priority, enabled else {
            // With nothing starred there is nothing for ducking to be FOR: everything at
            // full, immediately, with no envelope to reason about. A hard rule.
            gateOpen = false
            holdRemaining = 0
            currentDepthDb = 0
            releasingPriorityId = nil
            for source in sources { source.duckGain = 1 }
            return
        }

        releasingPriorityId = priority.id
        updateGate(priority, elapsedSeconds)

        let target = gateOpen ? duckDepthDb : 0
        rampTowards(target, gateOpen ? attackSeconds : releaseSeconds, elapsedSeconds)
        apply(to: sources, priority: priority)
    }

    private func updateGate(_ priority: AudioSource, _ elapsed: Double) {
        // The application's own level, before our gain, so the gate does not change
        // behaviour because the priority app happens to be turned down.
        let level = priority.peakLevel <= 0.00001 ? -100.0 : 20.0 * log10(Double(priority.peakLevel))

        if gateOpen {
            if level > closeThresholdDbfs {
                holdRemaining = holdSeconds
            } else {
                holdRemaining -= elapsed
                if holdRemaining <= 0 { gateOpen = false }
            }
        } else if level > openThresholdDbfs {
            gateOpen = true
            holdRemaining = holdSeconds
        }
    }

    private func rampTowards(_ targetDb: Double, _ rampSeconds: Double, _ elapsed: Double) {
        guard rampSeconds > 0 else {
            currentDepthDb = targetDb
            return
        }

        // In dB, not linear gain: a dB ramp sounds even, because hearing is logarithmic.
        let maxStep = abs(duckDepthDb) * (elapsed / rampSeconds)
        let difference = targetDb - currentDepthDb

        if abs(difference) <= maxStep { currentDepthDb = targetDb }
        else { currentDepthDb += (difference > 0 ? 1 : -1) * maxStep }
    }

    private func apply(to sources: [AudioSource], priority: AudioSource) {
        let duckGain = Float(dbToLinear(currentDepthDb))

        for source in sources {
            let exempt = source.excluded
                || source.exemptFromDucking
                || source.id == releasingPriorityId
                || source === priority

            source.duckGain = exempt ? 1 : duckGain
        }
    }
}
