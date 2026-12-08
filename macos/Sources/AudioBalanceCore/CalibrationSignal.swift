import Foundation

/// The calibration phrase: a short rising and falling arpeggio, normalised to a known
/// loudness. A port of CalibrationSignal.cs. On macOS it is played by our own mixer
/// rather than as a file, so it is generated at whatever rate the output device runs at
/// and handed over as samples.
public enum CalibrationSignal {
    /// The loudness the phrase is generated at, and the level every application is
    /// balanced toward.
    public static let referenceLufs = -16.0

    private static let durationSeconds = 4.0

    /// Stereo interleaved samples at the given rate, measuring referenceLufs.
    public static func makePhrase(sampleRate: Double) -> [Float] {
        let frames = Int(sampleRate * durationSeconds)
        var samples = generate(frames: frames, sampleRate: sampleRate)

        let meter = LoudnessMeter(sampleRate: sampleRate, channels: 2)
        meter.memorySeconds = durationSeconds + 1
        meter.add(samples)

        var measured = meter.integratedLufs
        if measured == -Double.infinity { measured = -23 }   // should not happen; be safe

        let gain = Float(dbToLinear(referenceLufs - measured))
        var peak: Float = 0
        for index in samples.indices {
            samples[index] *= gain
            peak = max(peak, abs(samples[index]))
        }

        if peak > 0.98 {
            let trim = 0.98 / peak
            for index in samples.indices { samples[index] *= trim }
        }

        return samples
    }

    private static func generate(frames: Int, sampleRate: Double) -> [Float] {
        var samples = [Float](repeating: 0, count: frames * 2)
        let notes = [261.63, 329.63, 392.00, 523.25, 392.00, 329.63]
        let noteFrames = Int(sampleRate * durationSeconds / Double(notes.count))

        for (noteIndex, frequency) in notes.enumerated() {
            let start = noteIndex * noteFrames
            var frame = 0
            while frame < noteFrames && start + frame < frames {
                let t = Double(frame) / sampleRate
                let envelope = min(1.0, t / 0.06) * exp(-t * 1.6)
                let value = sin(2 * .pi * frequency * t) * 0.6
                    + sin(2 * .pi * frequency * 2 * t) * 0.2
                    + sin(2 * .pi * frequency * 3 * t) * 0.08
                let sample = Float(value * envelope * 0.5)
                samples[(start + frame) * 2] = sample
                samples[(start + frame) * 2 + 1] = sample
                frame += 1
            }
        }

        return samples
    }
}
