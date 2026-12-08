import XCTest
@testable import AudioBalanceCore

final class LoudnessMeterTests: XCTestCase {
    private func sine(frequency: Double, amplitude: Double, seconds: Double, rate: Double = 48000) -> [Float] {
        let frames = Int(rate * seconds)
        var samples = [Float](repeating: 0, count: frames * 2)
        for i in 0..<frames {
            let v = Float(amplitude * sin(2 * .pi * frequency * Double(i) / rate))
            samples[2 * i] = v
            samples[2 * i + 1] = v
        }
        return samples
    }

    /// EBU Tech 3341, test 1: a stereo 1 kHz sine at -23 dBFS reads -23.0 LUFS.
    func testReferenceSineReadsItsLevel() {
        let meter = LoudnessMeter(sampleRate: 48000, channels: 2)
        meter.add(sine(frequency: 1000, amplitude: pow(10, -23.0 / 20), seconds: 20))
        XCTAssertEqual(meter.integratedLufs, -23.0, accuracy: 0.1)
        XCTAssertEqual(meter.shortTermLufs, -23.0, accuracy: 0.1)
        XCTAssertTrue(meter.hasSettled)
    }

    func testCorrectAt44100() {
        let meter = LoudnessMeter(sampleRate: 44100, channels: 2)
        meter.add(sine(frequency: 1000, amplitude: pow(10, -20.0 / 20), seconds: 10, rate: 44100))
        XCTAssertEqual(meter.integratedLufs, -20.0, accuracy: 0.15)
    }

    func testSilenceIsNotMeasured() {
        let meter = LoudnessMeter(sampleRate: 48000, channels: 2)
        meter.add([Float](repeating: 0, count: 48000 * 2 * 5))
        XCTAssertEqual(meter.integratedLufs, -Double.infinity)
        XCTAssertFalse(meter.hasSettled)
    }

    func testMemoryForgetsOldAudio() {
        let meter = LoudnessMeter(sampleRate: 48000, channels: 2)
        meter.memorySeconds = 10
        meter.add(sine(frequency: 1000, amplitude: pow(10, -10.0 / 20), seconds: 20))
        meter.add(sine(frequency: 1000, amplitude: pow(10, -30.0 / 20), seconds: 20))
        XCTAssertEqual(meter.integratedLufs, -30.0, accuracy: 0.3)
    }

    func testCalibrationPhraseMeasuresReference() {
        let phrase = CalibrationSignal.makePhrase(sampleRate: 48000)
        let meter = LoudnessMeter(sampleRate: 48000, channels: 2)
        meter.memorySeconds = 10
        meter.add(phrase)
        XCTAssertEqual(meter.integratedLufs, CalibrationSignal.referenceLufs, accuracy: 0.5)
        XCTAssertLessThanOrEqual(phrase.map { abs($0) }.max() ?? 0, 0.98)
    }
}

final class EqualizerTests: XCTestCase {
    private func settledSource(lufs: Double) -> AudioSource {
        let source = AudioSource(id: "test", displayName: "Test", path: "/Applications/Test.app")
        source.integratedLufs = lufs
        source.shortTermLufs = lufs
        source.measurementSettled = true
        source.activityFraction = 1
        return source
    }

    func testLoudApplicationComesDown() {
        let equalizer = Equalizer()
        equalizer.levelDb = 0
        let source = settledSource(lufs: -10)
        for _ in 0..<2000 { equalizer.update([source], elapsedSeconds: 0.05) }
        XCTAssertEqual(linearToDb(Double(source.equalizationGain)), -6, accuracy: 1.01)
    }

    func testQuietApplicationIsLiftedWithBoost() {
        let equalizer = Equalizer()
        equalizer.levelDb = 0
        let source = settledSource(lufs: -22)
        for _ in 0..<6000 { equalizer.update([source], elapsedSeconds: 0.05) }
        XCTAssertEqual(linearToDb(Double(source.equalizationGain)), 6, accuracy: 1.01)
    }

    func testNoLiftWhenMostlyOnCeiling() {
        let equalizer = Equalizer()
        equalizer.levelDb = 0
        let source = settledSource(lufs: -30)
        source.ceilingFraction = 0.85
        for _ in 0..<1000 { equalizer.update([source], elapsedSeconds: 0.05) }
        XCTAssertEqual(source.equalizationGain, 1, accuracy: 0.0001)
    }

    func testEndingSoundHoldsStill() {
        let equalizer = Equalizer()
        let source = settledSource(lufs: -16)
        source.shortTermLufs = -30   // fading out
        source.equalizationGain = 0.5
        equalizer.update([source], elapsedSeconds: 0.05)
        XCTAssertEqual(source.equalizationGain, 0.5)
    }

    func testDisabledReturnsExactlyToUnity() {
        let equalizer = Equalizer()
        equalizer.enabled = false
        let source = settledSource(lufs: -16)
        source.equalizationGain = Float(dbToLinear(0.8))   // inside the dead zone
        for _ in 0..<200 { equalizer.update([source], elapsedSeconds: 0.05) }
        XCTAssertEqual(source.equalizationGain, 1)
    }
}

final class DuckerTests: XCTestCase {
    func testNothingDucksWithoutPriority() {
        let ducker = Ducker()
        let a = AudioSource(id: "a", displayName: "A", path: "")
        a.peakLevel = 1
        ducker.update([a], elapsedSeconds: 0.05)
        XCTAssertEqual(a.duckGain, 1)
        XCTAssertFalse(ducker.isDucking)
    }

    func testPriorityDucksOthersAndHolds() {
        let ducker = Ducker()
        let call = AudioSource(id: "call", displayName: "Call", path: "")
        let music = AudioSource(id: "music", displayName: "Music", path: "")
        call.isPriority = true
        call.peakLevel = 0.1   // -20 dBFS, above the -45 gate

        for _ in 0..<10 { ducker.update([call, music], elapsedSeconds: 0.05) }
        XCTAssertEqual(linearToDb(Double(music.duckGain)), -6, accuracy: 0.01)
        XCTAssertEqual(call.duckGain, 1)

        // A gap shorter than the hold does not release.
        call.peakLevel = 0
        for _ in 0..<5 { ducker.update([call, music], elapsedSeconds: 0.05) }
        XCTAssertEqual(linearToDb(Double(music.duckGain)), -6, accuracy: 0.01)

        // A long silence does.
        for _ in 0..<40 { ducker.update([call, music], elapsedSeconds: 0.05) }
        XCTAssertEqual(music.duckGain, 1, accuracy: 0.001)
    }

    func testExemptIsNotDucked() {
        let ducker = Ducker()
        let call = AudioSource(id: "call", displayName: "Call", path: "")
        let game = AudioSource(id: "game", displayName: "Game", path: "")
        call.isPriority = true
        call.peakLevel = 0.5
        game.exemptFromDucking = true
        for _ in 0..<10 { ducker.update([call, game], elapsedSeconds: 0.05) }
        XCTAssertEqual(game.duckGain, 1)
    }
}

final class PolicyTests: XCTestCase {
    func testGainCurveRoundTripsAndCentres() {
        XCTAssertEqual(GainCurve.gain(forPosition: 0.5), 1, accuracy: 1e-9)
        XCTAssertEqual(GainCurve.gain(forPosition: 0), 0, accuracy: 1e-9)
        XCTAssertEqual(GainCurve.gain(forPosition: 1), 2, accuracy: 1e-9)
        for gain in stride(from: 0.0, through: 2.0, by: 0.1) {
            XCTAssertEqual(GainCurve.gain(forPosition: GainCurve.position(forGain: gain)), gain, accuracy: 1e-9)
        }
        XCTAssertEqual(GainCurve.snap(1.008), 1)
        XCTAssertEqual(GainCurve.snap(1.1234), 1.123)
    }

    func testAppCeiling() {
        XCTAssertNil(Policies.appCeilingDb(levelling: false, perAppLimiter: true, loudestSlider: 1))
        XCTAssertNil(Policies.appCeilingDb(levelling: true, perAppLimiter: false, loudestSlider: 1))
        XCTAssertEqual(Policies.appCeilingDb(levelling: true, perAppLimiter: true, loudestSlider: 1), -8)
        XCTAssertEqual(Policies.appCeilingDb(levelling: true, perAppLimiter: true, loudestSlider: 2), -2)
    }

    func testMemoryForContent() {
        XCTAssertEqual(Policies.memoryForContent(rangeLu: 0, integratedLufs: -20, category: .call), 30)
        // Steady material, no category: the long end.
        XCTAssertEqual(Policies.memoryForContent(rangeLu: 4, integratedLufs: -20, category: .unknown), 300)
        // Wildly varying: the short end.
        XCTAssertEqual(Policies.memoryForContent(rangeLu: 20, integratedLufs: -20, category: .unknown), 25)
        // Blended geometrically with the category.
        XCTAssertEqual(Policies.memoryForContent(rangeLu: 20, integratedLufs: -20, category: .music),
                       (25.0 * 300).squareRoot(), accuracy: 1e-9)
    }

    func testOutputTrimMovesSlowlyUpAndFastDown() {
        var trim = OutputTrimController(correctionDb: 0)
        trim.step(measuredLufs: -20, shortTermLufs: -20, targetLufs: -16, sliderGain: 1, elapsedSeconds: 1)
        XCTAssertEqual(trim.correctionDb, 0.3, accuracy: 1e-9)

        trim = OutputTrimController(correctionDb: 0)
        trim.step(measuredLufs: -6, shortTermLufs: -6, targetLufs: -16, sliderGain: 1, elapsedSeconds: 1)
        XCTAssertEqual(trim.correctionDb, -5, accuracy: 1e-9)

        // Silence: no change.
        trim = OutputTrimController(correctionDb: 2)
        trim.step(measuredLufs: -60, shortTermLufs: -60, targetLufs: -16, sliderGain: 1, elapsedSeconds: 1)
        XCTAssertEqual(trim.correctionDb, 2)
    }

    func testOutputSliderDoesNotRatchet() {
        let trim = OutputTrimController(correctionDb: -8)
        XCTAssertEqual(trim.writtenGainDb(sliderGain: 1), -8, accuracy: 1e-9)
        XCTAssertEqual(trim.writtenGainDb(sliderGain: 0), OutputTrimController.minOutputGainDb)
        XCTAssertEqual(trim.writtenGainDb(sliderGain: 1), -8, accuracy: 1e-9)
    }
}

final class ConfigurationTests: XCTestCase {
    func testMissingKeysTakeDefaults() throws {
        let json = #"{"LimiterEnabled": true, "Applications": [{"AppId": "com.spotify.client", "UserGain": 1.5}]}"#
        let config = try JSONDecoder().decode(Configuration.self, from: Data(json.utf8))
        XCTAssertTrue(config.limiterEnabled)
        XCTAssertEqual(config.eqMemorySeconds, 60)
        XCTAssertEqual(config.profile(for: "COM.SPOTIFY.CLIENT").userGain, 1.5)
        XCTAssertNil(config.profile(for: "com.spotify.client").learnedLufs)
    }

    func testRoundTrip() throws {
        let url = FileManager.default.temporaryDirectory
            .appendingPathComponent(UUID().uuidString).appendingPathComponent("config.json")
        let config = Configuration.load(from: url)
        config.duckDepthDb = -12
        config.calibratedOutputLufs = -17.5
        config.updateProfile(for: "us.zoom.xos") { $0.isPriority = true; $0.learnedLufs = -21 }
        config.save()

        let loaded = Configuration.load(from: url)
        XCTAssertEqual(loaded.duckDepthDb, -12)
        XCTAssertEqual(loaded.calibratedOutputLufs, -17.5)
        XCTAssertTrue(loaded.profile(for: "us.zoom.xos").isPriority)
        XCTAssertEqual(loaded.profile(for: "us.zoom.xos").learnedLufs, -21)
    }

    func testClassifier() {
        XCTAssertEqual(AppClassifier.classify(id: "us.zoom.xos", path: "/Applications/zoom.us.app", displayName: "zoom.us"), .call)
        XCTAssertEqual(AppClassifier.classify(id: "com.spotify.client", path: "/Applications/Spotify.app", displayName: "Spotify"), .music)
        XCTAssertEqual(AppClassifier.classify(id: "com.example.game", path: "/Users/x/Library/Application Support/Steam/steamapps/common/G/G.app", displayName: "G"), .game)
        XCTAssertEqual(AppClassifier.classify(id: "com.google.Chrome", path: "/Applications/Google Chrome.app", displayName: "Google Chrome"), .video)
        XCTAssertEqual(AppClassifier.classify(id: "com.apple.finder", path: "/System/Library/CoreServices/Finder.app", displayName: "Finder"), .unknown)
    }
}
