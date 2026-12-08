import Foundation

/// ITU-R BS.1770-4 / EBU R128 loudness meter. A line-for-line port of the Windows
/// LoudnessMeter.cs, which has the full reasoning; the short version:
///
/// K-weight the audio the way a head and ear respond to it, take the mean square over
/// 100 ms sub-blocks, combine four into overlapping 400 ms blocks, and average the blocks
/// with gating so silence and near-silence do not drag the answer down. Gated integrated
/// loudness is deliberately slow and ignores the quiet parts, so what comes out is "these
/// two sources are equally loud", not "everything is the same volume all the time".
///
/// Not thread-safe. The engine feeds it from its own queue, from the samples the audio
/// thread leaves in the source's meter ring.
public final class LoudnessMeter {
    private static let absoluteGateLufs = -70.0
    private static let relativeGateOffset = -10.0
    private static let loudnessOffset = -0.691   // the BS.1770 constant

    private let channels: Int
    private var shelf: [Biquad]
    private var highPass: [Biquad]

    /// Sub-block length: 100 ms, giving 400 ms blocks with 75% overlap.
    private let subBlockFrames: Int
    private var subBlockSum: [Double]
    private var subBlockFilled = 0

    /// The last 30 sub-blocks (3 s), for momentary and short-term loudness.
    private var recent: [[Double]] = []

    /// Gated block loudness, oldest first, as LUFS and as power (so the integrated value
    /// does not need a pow per block on every recompute).
    private var gatedLufs = Deque<Double>()
    private var gatedPower = Deque<Double>()

    private var blocksSinceRange = 0

    /// How far back the integrated measurement remembers, in seconds.
    public var memorySeconds: Double = 60.0

    public private(set) var shortTermLufs = -Double.infinity
    public private(set) var momentaryLufs = -Double.infinity
    public private(set) var integratedLufs = -Double.infinity

    /// Share of recent time with audible sound, 0 to 1, over about 30 s.
    public private(set) var activityFraction = 0.0
    private static let activityAlpha = 0.1 / 30.0

    /// The spread between the 10th and 95th percentile of gated blocks, LU.
    public private(set) var loudnessRangeLu = 0.0
    public private(set) var loudLufs = -Double.infinity
    public private(set) var quietLufs = -Double.infinity

    public var gatedBlockCount: Int { gatedLufs.count }

    /// About three seconds of non-silent audio.
    public var hasSettled: Bool { gatedLufs.count >= 30 }

    public init(sampleRate: Double, channels: Int) {
        self.channels = max(1, channels)
        subBlockFrames = max(1, Int(sampleRate) / 10)
        subBlockSum = Array(repeating: 0, count: self.channels)

        // K-weighting coefficients are derived for the actual sample rate, not hard-coded
        // for 48 kHz: a 44.1 kHz device would otherwise be measured through a subtly
        // wrong filter.
        shelf = (0..<self.channels).map { _ in
            Biquad.highShelf(sampleRate: sampleRate, frequency: 1681.974450955533,
                             q: 0.7071752369554196, gainDb: 3.999843853973347)
        }
        highPass = (0..<self.channels).map { _ in
            Biquad.highPass(sampleRate: sampleRate, frequency: 38.13547087602444, q: 0.5003270373238773)
        }
    }

    /// Adds interleaved samples.
    public func add(_ interleaved: UnsafeBufferPointer<Float>) {
        let frames = interleaved.count / channels

        for frame in 0..<frames {
            let base = frame * channels

            for channel in 0..<channels {
                var sample = Double(interleaved[base + channel])
                sample = shelf[channel].process(sample)
                sample = highPass[channel].process(sample)
                subBlockSum[channel] += sample * sample
            }

            subBlockFilled += 1
            if subBlockFilled < subBlockFrames { continue }

            var meanSquares = [Double](repeating: 0, count: channels)
            for channel in 0..<channels {
                meanSquares[channel] = subBlockSum[channel] / Double(subBlockFrames)
                subBlockSum[channel] = 0
            }

            subBlockFilled = 0
            pushSubBlock(meanSquares)
        }
    }

    public func add(_ interleaved: [Float]) {
        interleaved.withUnsafeBufferPointer { add($0) }
    }

    private func pushSubBlock(_ meanSquares: [Double]) {
        recent.append(meanSquares)
        if recent.count > 30 { recent.removeFirst(recent.count - 30) }

        if recent.count >= 4 {
            momentaryLufs = loudnessOfLast(4)

            let audible = momentaryLufs > Self.absoluteGateLufs

            // Every slice counts toward activity, sound or not - that ratio is the point.
            activityFraction += ((audible ? 1.0 : 0.0) - activityFraction) * Self.activityAlpha

            // A block enters the integrated measurement only if it clears the absolute
            // gate. Silence between sentences must not count as quiet audio.
            if audible {
                gatedLufs.append(momentaryLufs)
                gatedPower.append(pow(10.0, (momentaryLufs - Self.loudnessOffset) / 10.0))

                // Ten blocks a second.
                let capacity = max(10, Int(memorySeconds * 10.0))
                while gatedLufs.count > capacity {
                    gatedLufs.removeFirst()
                    gatedPower.removeFirst()
                }

                recomputeIntegrated()

                blocksSinceRange += 1
                if blocksSinceRange >= 10 {
                    blocksSinceRange = 0
                    recomputeRange()
                }
            }
        }

        if recent.count >= 30 { shortTermLufs = loudnessOfLast(30) }
    }

    private func loudnessOfLast(_ subBlocks: Int) -> Double {
        var total = 0.0
        let start = recent.count - subBlocks

        for channel in 0..<channels {
            var sum = 0.0
            for index in start..<recent.count { sum += recent[index][channel] }

            // BS.1770 channel weights: fronts 1.0, surrounds 1.41.
            let weight = channels > 2 && channel >= 4 ? 1.41 : 1.0
            total += weight * (sum / Double(subBlocks))
        }

        return total <= 0 ? -Double.infinity : Self.loudnessOffset + 10.0 * log10(total)
    }

    private func recomputeRange() {
        guard gatedLufs.count >= 40 else {
            loudnessRangeLu = 0
            return
        }

        let sorted = gatedLufs.elements.sorted()
        let low = Int(Double(sorted.count) * 0.10)
        let high = min(Int(Double(sorted.count) * 0.95), sorted.count - 1)

        loudnessRangeLu = max(0, sorted[high] - sorted[low])
        loudLufs = sorted[high]
        quietLufs = sorted[low]
    }

    private func recomputeIntegrated() {
        guard gatedLufs.count > 0 else {
            integratedLufs = -Double.infinity
            return
        }

        // Ungated mean, in power - averaging decibels would under-weight the loud blocks.
        var ungatedSum = 0.0
        for power in gatedPower.elements { ungatedSum += power }

        let ungatedMean = Self.loudnessOffset + 10.0 * log10(ungatedSum / Double(gatedPower.count))
        let relativeGate = ungatedMean + Self.relativeGateOffset

        // The relative gate drops anything more than 10 LU below that mean.
        var gatedSum = 0.0
        var gatedCount = 0
        for (lufs, power) in zip(gatedLufs.elements, gatedPower.elements) where lufs > relativeGate {
            gatedSum += power
            gatedCount += 1
        }

        integratedLufs = gatedCount == 0
            ? ungatedMean
            : Self.loudnessOffset + 10.0 * log10(gatedSum / Double(gatedCount))
    }

    public func reset() {
        gatedLufs.removeAll()
        gatedPower.removeAll()
        recent.removeAll()
        for channel in 0..<channels { subBlockSum[channel] = 0 }
        subBlockFilled = 0
        integratedLufs = -Double.infinity
        shortTermLufs = -Double.infinity
        momentaryLufs = -Double.infinity
        loudLufs = -Double.infinity
        quietLufs = -Double.infinity
        loudnessRangeLu = 0
    }
}

/// A queue with O(1) removal from the front, for the gated block history. Swift's Array
/// removes from the front in O(n), and at ten blocks a second with a 15-minute window
/// that would be 9000 moves per block.
struct Deque<Element> {
    private var storage: [Element] = []
    private var head = 0

    var count: Int { storage.count - head }

    mutating func append(_ element: Element) { storage.append(element) }

    mutating func removeFirst() {
        head += 1
        // Compact once the dead prefix is as large as the live part.
        if head > 64 && head * 2 >= storage.count {
            storage.removeFirst(head)
            head = 0
        }
    }

    mutating func removeAll() {
        storage.removeAll(keepingCapacity: true)
        head = 0
    }

    /// The live elements, oldest first. A slice: its indices start wherever the live part
    /// starts, not at zero, so iterate it rather than index it.
    var elements: ArraySlice<Element> { storage[head...] }
}

struct Biquad {
    private var b0 = 0.0, b1 = 0.0, b2 = 0.0, a1 = 0.0, a2 = 0.0
    private var x1 = 0.0, x2 = 0.0, y1 = 0.0, y2 = 0.0

    mutating func process(_ x: Double) -> Double {
        let y = b0 * x + b1 * x1 + b2 * x2 - a1 * y1 - a2 * y2
        x2 = x1; x1 = x
        y2 = y1; y1 = y
        return y
    }

    static func highShelf(sampleRate: Double, frequency: Double, q: Double, gainDb: Double) -> Biquad {
        let a = pow(10.0, gainDb / 40.0)
        let w0 = 2.0 * Double.pi * frequency / sampleRate
        let cosine = cos(w0)
        let alpha = sin(w0) / (2.0 * q)
        let sqrtA = a.squareRoot()

        let b0 = a * ((a + 1) + (a - 1) * cosine + 2 * sqrtA * alpha)
        let b1 = -2 * a * ((a - 1) + (a + 1) * cosine)
        let b2 = a * ((a + 1) + (a - 1) * cosine - 2 * sqrtA * alpha)
        let a0 = (a + 1) - (a - 1) * cosine + 2 * sqrtA * alpha
        let a1 = 2 * ((a - 1) - (a + 1) * cosine)
        let a2 = (a + 1) - (a - 1) * cosine - 2 * sqrtA * alpha

        return normalised(b0, b1, b2, a0, a1, a2)
    }

    static func highPass(sampleRate: Double, frequency: Double, q: Double) -> Biquad {
        let w0 = 2.0 * Double.pi * frequency / sampleRate
        let cosine = cos(w0)
        let alpha = sin(w0) / (2.0 * q)

        return normalised((1 + cosine) / 2, -(1 + cosine), (1 + cosine) / 2,
                          1 + alpha, -2 * cosine, 1 - alpha)
    }

    private static func normalised(_ b0: Double, _ b1: Double, _ b2: Double,
                                   _ a0: Double, _ a1: Double, _ a2: Double) -> Biquad {
        var filter = Biquad()
        filter.b0 = b0 / a0
        filter.b1 = b1 / a0
        filter.b2 = b2 / a0
        filter.a1 = a1 / a0
        filter.a2 = a2 / a0
        return filter
    }
}
