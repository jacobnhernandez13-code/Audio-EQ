import ABDSP
import AppKit
import AudioBalanceCore
import CoreAudio
import Foundation

/// What the panel shows for one application. A copy, so the panel never touches engine
/// state from the main thread.
struct SourceSnapshot: Identifiable, Equatable {
    let id: String
    let name: String
    let path: String
    let category: AppCategory
    let userGain: Double
    let appliedGain: Double
    let peak: Double
    let eqDb: Double
    let isMetered: Bool
    let settled: Bool
    let isPriority: Bool
    let exemptFromDucking: Bool
    let memorySeconds: Double
    let hasOwnMemory: Bool
    let unavailableReason: String?
}

struct EngineSnapshot: Equatable {
    var sources: [SourceSnapshot] = []
    var bypassed = false
    var isDucking = false
    var calibrating = false
    var measuring = 0
    var autoMemorySeconds = 60.0
    var problem: String?
    var outputName = ""
    var masterVolume: Double?
}

/// The engine. Orchestrates what AudioEngine.cs did on Windows, over a different audio
/// path (see TapMixer): finds applications once a second, recomputes gains every 50 ms
/// and hands them to the mixer, runs the output trim, and handles calibration and bypass.
///
/// Every piece of state lives on one serial queue. Public methods hop onto it; the panel
/// reads snapshots.
final class AudioEngine {
    static let dataFolder: URL = {
        let base = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask).first
            ?? URL(fileURLWithPath: NSHomeDirectory()).appendingPathComponent("Library/Application Support")
        return base.appendingPathComponent("AudioBalance", isDirectory: true)
    }()

    private let queue = DispatchQueue(label: "AudioBalance.engine", qos: .userInitiated)
    private let config: Configuration
    private let equalizer = Equalizer()
    private let ducker = Ducker()
    private let catalog = ProcessCatalog()
    private let tapMixer = TapMixer()

    private var sources: [String: AudioSource] = [:]
    private var identities: [String: AppIdentity] = [:]
    private var processObjects: [String: [AudioObjectID]] = [:]
    private var runningOutput: Set<String> = []
    private var meters: [String: LoudnessMeter] = [:]
    private var slots: [String: Int] = [:]
    private var everPlayed: Set<String> = []

    private var outputMeter: LoudnessMeter?
    private var outputTrim: OutputTrimController

    private var pollTimer: DispatchSourceTimer?
    private var tickTimer: DispatchSourceTimer?
    private var lastTick = DispatchTime.now()
    private var removeDeviceObserver: (() -> Void)?
    private var removeDeviceStateObserver: (() -> Void)?

    private var running = false
    private var retryAfter = DispatchTime.now()
    private var bypassed = false
    private var calibrating = false
    private var problem: String?
    private var autoMemorySeconds = 60.0
    private var diagnosticTicks = 0
    private var meterScratch = [Float](repeating: 0, count: 16384)

    init(debug: Bool) {
        try? FileManager.default.createDirectory(at: Self.dataFolder, withIntermediateDirectories: true)
        Log.open(Self.dataFolder.appendingPathComponent("engine.log"))

        config = Configuration.load(from: Self.dataFolder.appendingPathComponent("config.json"))
        if debug || config.debugLogging { Log.minimumLevel = .debug }
        outputTrim = OutputTrimController(correctionDb: config.levellingLearnedGainDb)
    }

    // ---- Lifecycle ------------------------------------------------------------------------

    func start() {
        queue.async { [self] in
            guard !running else { return }
            Log.info("=== AudioBalance engine starting (macOS, process taps) ===")

            equalizer.enabled = config.equalizerEnabled
            equalizer.levelDb = 0
            equalizer.boostAvailable = true
            equalizer.maxCorrectionDb = config.eqMaxCorrectionDb
            equalizer.rateDbPerSecond = config.eqRateDbPerSecond
            equalizer.memorySeconds = config.eqMemorySeconds
            ducker.enabled = config.duckingEnabled
            ducker.duckDepthDb = config.duckDepthDb
            ducker.attackSeconds = config.duckAttackSeconds
            ducker.holdSeconds = config.duckHoldSeconds
            ducker.releaseSeconds = config.duckReleaseSeconds

            removeDeviceObserver = OutputDevice.observeDefaultDevice(on: queue) { [weak self] in
                self?.deviceChanged("default output changed")
            }

            running = true
            lastTick = .now()

            let poll = DispatchSource.makeTimerSource(queue: queue)
            poll.schedule(deadline: .now() + 0.2, repeating: 1.0)
            poll.setEventHandler { [weak self] in self?.poll() }
            poll.resume()
            pollTimer = poll

            // Ducking has to react within about 80 ms of someone starting to speak.
            let tick = DispatchSource.makeTimerSource(queue: queue)
            tick.schedule(deadline: .now() + 0.05, repeating: 0.05, leeway: .milliseconds(5))
            tick.setEventHandler { [weak self] in self?.tick() }
            tick.resume()
            tickTimer = tick
        }
    }

    func stop() {
        queue.sync {
            guard running else { return }
            running = false
            pollTimer?.cancel(); pollTimer = nil
            tickTimer?.cancel(); tickTimer = nil
            removeDeviceObserver?(); removeDeviceObserver = nil
            removeDeviceStateObserver?(); removeDeviceStateObserver = nil

            for source in sources.values { saveProfile(source) }
            config.levellingLearnedGainDb = outputTrim.correctionDb
            config.save()

            // Removing the taps un-mutes every application.
            tapMixer.stop()
            sources = [:]
            meters = [:]
            slots = [:]
            Log.info("=== AudioBalance engine stopped ===")
            Log.close()
        }
    }

    private func deviceChanged(_ reason: String) {
        guard running else { return }
        Log.warn("Output device changed (\(reason)) - re-attaching.")

        // The mixer and its meters belong to the old device's sample rate.
        tapMixer.stop()
        outputMeter = nil
        meters = [:]
        for source in sources.values { source.isMetered = false }
        poll()
    }

    // ---- Discovery ------------------------------------------------------------------------

    /// Once a second: which applications are there, and is the tap set still right.
    private func poll() {
        guard running else { return }

        var objects: [String: [AudioObjectID]] = [:]
        var found: [String: AppIdentity] = [:]
        var playing: Set<String> = []

        for process in catalog.audioProcesses() {
            guard let identity = catalog.identity(of: process) else { continue }
            objects[identity.id, default: []].append(process.objectID)
            found[identity.id] = identity
            if process.isRunningOutput {
                everPlayed.insert(identity.id)
                playing.insert(identity.id)
            }
        }

        runningOutput = playing

        // An application is listed once it has played something. Core Audio lists every
        // process that has ever opened audio - dozens of system daemons that never make a
        // sound - and the Windows panel listed applications with audio sessions, which is
        // closer to "has played".
        var changed = false
        for id in Array(sources.keys) where objects[id] == nil {
            removeSource(id)
            changed = true
        }

        for (id, identity) in found where everPlayed.contains(id) {
            if identity.isSystemSounds && !config.balanceSystemSounds { continue }
            let processes = objects[id, default: []].sorted()

            if let known = sources[id] {
                if processObjects[id] != processes {
                    processObjects[id] = processes
                    changed = true
                }
                known.displayName = identity.name
                continue
            }

            let source = AudioSource(id: id, displayName: identity.name, path: identity.path)
            identities[id] = identity
            processObjects[id] = processes
            applyProfile(source)
            sources[id] = source
            changed = true
            Log.info("Found \(identity.name) (\(id)).")
        }

        if changed || (!tapMixer.isRunning && DispatchTime.now() >= retryAfter) { rebuildTaps() }
        updateAutoMemory()
    }

    /// Makes the tap set match the listed applications.
    private func rebuildTaps() {
        guard let device = OutputDevice.current() else {
            problem = "There is no output device."
            tapMixer.stop()
            return
        }

        var members: [TapMixer.Member] = []

        // Bypassed: no taps at all, so every application is heard directly. Calibration
        // taps everything regardless, because silencing everything else is its first step.
        if !bypassed || calibrating {
            for (id, source) in sources where !source.excluded {
                let slot = slotFor(id)
                guard let slot else { continue }
                members.append(TapMixer.Member(slot: slot, processes: processObjects[id] ?? [], name: source.displayName))
            }
        }

        let previousDevice = tapMixer.outputDevice

        do {
            try tapMixer.update(device: device, wanted: members) { [weak self] slot in
                guard let self, let id = self.slots.first(where: { $0.value == slot })?.key,
                      let source = self.sources[id] else { return 1 }
                return self.calibrating ? 0 : self.mixerGain(for: source)
            }
            if problem?.hasPrefix("Audio could not") == true { problem = nil }
        } catch {
            problem = "Audio could not be routed through AudioBalance: \(error). Everything is playing directly."
            Log.error("Tap rebuild failed - trying again in 10 seconds", error)
            tapMixer.stop()
            retryAfter = .now() + 10
        }

        if tapMixer.outputDevice != previousDevice && tapMixer.outputDevice != .unknown {
            removeDeviceStateObserver?()
            removeDeviceStateObserver = OutputDevice.observe(tapMixer.outputDevice, on: queue) { [weak self] in
                self?.deviceChanged("sample rate or device state changed")
            }
            Log.info("Output: \(OutputDevice.name(of: tapMixer.outputDevice)).")
        }

        // Meters follow the mixer's sample rate.
        let rate = tapMixer.sampleRate
        let tapped = Set(members.map(\.slot))
        for (id, source) in sources {
            guard let slot = slots[id], tapped.contains(slot), tapMixer.failures[slot] == nil, rate > 0 else {
                source.isMetered = false
                source.meterUnavailableReason = slots[id].flatMap { tapMixer.failures[$0] }
                meters[id] = nil
                continue
            }
            if meters[id] == nil {
                let meter = LoudnessMeter(sampleRate: rate, channels: 2)
                meter.memorySeconds = config.profile(for: id).memorySeconds ?? config.eqMemorySeconds
                meters[id] = meter
            }
            source.isMetered = true
            source.meterUnavailableReason = nil
        }

        if rate > 0 && outputMeter == nil {
            // A longer window than riding uses, so the trim sees the overall level rather
            // than the passage of the moment and the two controls do not fight.
            let meter = LoudnessMeter(sampleRate: rate, channels: 2)
            meter.memorySeconds = 15
            outputMeter = meter
        }

        silentSince = nil
        applyGains()
    }

    private func slotFor(_ id: String) -> Int? {
        if let slot = slots[id] { return slot }
        let used = Set(slots.values)
        guard let free = (0..<Int(AB_MAX_SOURCES)).first(where: { !used.contains($0) }) else {
            Log.warn("More than \(AB_MAX_SOURCES) applications - \(id) is left alone.")
            return nil
        }
        slots[id] = free
        return free
    }

    // ---- Gain tick ------------------------------------------------------------------------

    private func tick() {
        guard running else { return }

        let now = DispatchTime.now()
        let elapsed = Double(now.uptimeNanoseconds - lastTick.uptimeNanoseconds) / 1e9
        lastTick = now
        guard elapsed > 0 && elapsed <= 1 else { return }

        drainMeters()
        watchForSilentTaps(elapsed)

        guard !bypassed && !calibrating else {
            if calibrating { applyGains() }
            return
        }

        let list = Array(sources.values)
        guard !list.isEmpty else { return }

        applyPassageRiding()
        equalizer.update(list, elapsedSeconds: elapsed)
        ducker.update(list, elapsedSeconds: elapsed)
        applyGains()
        updateOutputTrim(elapsed)
        logDiagnostics()
    }

    private func drainMeters() {
        guard let mixer = tapMixer.mixer else { return }

        meterScratch.withUnsafeMutableBufferPointer { scratch in
            for (id, source) in sources {
                guard let slot = slots[id], let meter = meters[id] else { continue }
                while true {
                    let read = Int(ab_mixer_read_source_meter(mixer, UInt32(slot), scratch.baseAddress, UInt32(scratch.count)))
                    if read == 0 { break }
                    meter.add(UnsafeBufferPointer(rebasing: scratch[0..<read]))
                }
                source.absorb(meter)
                source.peakLevel = ab_mixer_take_source_peak(mixer, UInt32(slot))
                if source.peakLevel > 0 { heardAnything = true }
                source.ceilingFraction = ab_mixer_source_ceiling_fraction(mixer, UInt32(slot))
            }

            if let outputMeter {
                while true {
                    let read = Int(ab_mixer_read_output_meter(mixer, scratch.baseAddress, UInt32(scratch.count)))
                    if read == 0 { break }
                    outputMeter.add(UnsafeBufferPointer(rebasing: scratch[0..<read]))
                }
            }
        }
    }

    // ---- The permission watchdog ----------------------------------------------------------
    //
    // The one way this design can leave you in silence. A tap is created muted; if macOS
    // has not granted AudioBalance permission to capture audio, the tap still mutes the
    // application but hands us nothing but zeros. Rather than trust that the permission
    // prompt was answered, the engine checks: if no tap has ever delivered a single
    // non-zero sample while Core Audio says applications are playing, for ten seconds, or
    // the audio callback is not running at all for three, it bypasses (removing every
    // tap, so everything is heard directly again) and says why in the panel.
    //
    // "Ever", not "lately": browsers keep their output open and play digital silence
    // while paused, which is indistinguishable from a denied tap. Once any tap has
    // delivered sound, permission is known to be granted for as long as we run.

    private var silentSince: DispatchTime?
    private var lastCycles: UInt64 = 0
    private var heardAnything = false

    private func watchForSilentTaps(_ elapsed: Double) {
        guard !bypassed, tapMixer.isRunning, let mixer = tapMixer.mixer else {
            silentSince = nil
            return
        }

        let cycles = ab_mixer_cycles(mixer)
        let callbackStalled = cycles == lastCycles
        lastCycles = cycles

        let playing = sources.values.filter { runningOutput.contains($0.id) && $0.isMetered }
        let allSilent = !heardAnything && !playing.isEmpty

        guard callbackStalled || allSilent else {
            silentSince = nil
            return
        }

        if silentSince == nil { silentSince = .now() }
        let patience: UInt64 = callbackStalled ? 3_000_000_000 : 10_000_000_000
        guard let since = silentSince, DispatchTime.now().uptimeNanoseconds - since.uptimeNanoseconds > patience else { return }

        silentSince = nil
        problem = callbackStalled
            ? "The audio callback is not running, so AudioBalance has stepped aside. Everything is playing directly."
            : "macOS is not letting AudioBalance hear applications, so it has stepped aside. Allow it under "
              + "System Settings › Privacy & Security › Screen & System Audio Recording, then press Resume."
        Log.warn(problem ?? "")
        setBypassedLocked(true)
    }

    // ---- Gains ----------------------------------------------------------------------------

    private var levelling: Bool { config.limiterEnabled && !bypassed && !calibrating }

    private func mixerGain(for source: AudioSource) -> Float {
        source.excluded ? 1 : source.effectiveGain
    }

    /// Hands every application's gain chain, the ceilings, and the mix stage to the mixer.
    private func applyGains() {
        guard let mixer = tapMixer.mixer else { return }

        let ceilingDb = Policies.appCeilingDb(levelling: levelling, perAppLimiter: config.perAppLimiter,
                                              loudestSlider: Double(sources.values.filter { !$0.excluded }
                                                  .map(\.userGain).max() ?? 1))
        let ceiling = ceilingDb.map { Float(dbToLinear($0)) } ?? 0

        // macOS's system sounds follow the quietest application, as Windows' did: a chime
        // should never be the loudest thing that happens.
        let quietest = sources.values.filter { !$0.excluded && identities[$0.id]?.isSystemSounds != true }
            .map(\.appliedGain).min() ?? 1

        for (id, source) in sources {
            guard let slot = slots[id] else { continue }

            var gain: Float
            if calibrating {
                gain = 0
            } else if identities[id]?.isSystemSounds == true {
                gain = max(0.05, min(1, quietest))
            } else {
                gain = mixerGain(for: source)
            }

            ab_mixer_set_source_gain(mixer, UInt32(slot), gain)
            ab_mixer_set_source_ceiling(mixer, UInt32(slot), ceiling)
            source.appliedGain = gain
        }

        let drive = Float(dbToLinear(Policies.levellingDriveDb))
        let mixCeiling = Float(dbToLinear(Policies.levellingCeilingDb))
        ab_mixer_set_levelling(mixer, levelling, drive, mixCeiling)

        let trimDb = levelling ? outputTrim.writtenGainDb(sliderGain: config.levellingOutputGain) : 0
        ab_mixer_set_output_gain(mixer, Float(dbToLinear(trimDb)))
    }

    private func applyPassageRiding() {
        let riding = levelling

        // Levelling implies balancing: it cannot be honoured with the slow half off.
        equalizer.enabled = config.equalizerEnabled || riding
        equalizer.maxCorrectionDb = riding
            ? max(config.eqMaxCorrectionDb, Policies.ridingMaxCorrectionDb)
            : config.eqMaxCorrectionDb
        equalizer.deadZoneDb = 1
        equalizer.riseFactor = riding ? 0.6 : 0.3
    }

    private var outputTargetLufs: Double {
        (config.calibratedOutputLufs ?? CalibrationSignal.referenceLufs) + Policies.gainToDb(config.levellingOutputGain)
    }

    private func updateOutputTrim(_ elapsed: Double) {
        guard levelling, let outputMeter else { return }

        outputTrim.step(measuredLufs: outputMeter.hasSettled ? outputMeter.integratedLufs : nil,
                        shortTermLufs: outputMeter.shortTermLufs,
                        targetLufs: outputTargetLufs,
                        sliderGain: config.levellingOutputGain,
                        elapsedSeconds: elapsed)
        config.levellingLearnedGainDb = outputTrim.correctionDb
    }

    /// Picks each application's memory window. Once per poll.
    private func updateAutoMemory() {
        if levelling {
            // While riding, every application uses the short memory, whatever it was set
            // to: the passage being played is what needs levelling.
            for (id, meter) in meters {
                meter.memorySeconds = Policies.ridingMemorySeconds
                sources[id]?.memorySeconds = Policies.ridingMemorySeconds
            }
            equalizer.memorySeconds = Policies.ridingMemorySeconds
            autoMemorySeconds = Policies.ridingMemorySeconds
            return
        }

        var sum = 0.0
        var count = 0

        for (id, meter) in meters {
            let source = sources[id]

            if let own = config.profile(for: id).memorySeconds {
                meter.memorySeconds = own
                source?.memorySeconds = own
                source?.hasOwnMemory = true
                continue
            }

            source?.hasOwnMemory = false

            if config.eqAutoMemory {
                let chosen = Policies.memoryForContent(rangeLu: meter.loudnessRangeLu,
                                                       integratedLufs: source?.integratedLufs ?? -Double.infinity,
                                                       category: source?.category ?? .unknown)
                // Eased, not stepped: a jump in window length jumps the target.
                meter.memorySeconds += (chosen - meter.memorySeconds) * 0.1
            } else {
                meter.memorySeconds = config.eqMemorySeconds
            }

            source?.memorySeconds = meter.memorySeconds
            sum += meter.memorySeconds
            count += 1
        }

        if count > 0 && config.eqAutoMemory {
            equalizer.memorySeconds = sum / Double(count)
            autoMemorySeconds = sum / Double(count)
        } else if !config.eqAutoMemory {
            equalizer.memorySeconds = config.eqMemorySeconds
        }
    }

    // ---- Profiles -------------------------------------------------------------------------

    /// Restores saved settings, guesses defaults the first time, and seeds the
    /// equalization gain from last time's loudness so there is no warm-up.
    private func applyProfile(_ source: AudioSource) {
        source.category = AppClassifier.classify(id: source.id, path: source.path, displayName: source.displayName)

        var profile = config.profile(for: source.id)
        if !profile.seeded {
            profile.seeded = true
            if source.category != .unknown {
                Log.info("\(source.displayName) looks like a \(AppClassifier.describe(source.category)).")
            }
            if AppClassifier.suggestedDuckExempt(source.category) { profile.exemptFromDucking = true }
            let seeded = profile
            config.updateProfile(for: source.id) { $0 = seeded }
            config.save()
        }

        source.userGain = profile.userGain
        source.isPriority = profile.isPriority
        source.exemptFromDucking = profile.exemptFromDucking
        source.excluded = profile.excluded

        if let learned = profile.learnedLufs, equalizer.enabled {
            let correction = Policies.seededCorrectionDb(learnedLufs: learned, levelDb: equalizer.levelDb,
                                                         maxCorrectionDb: equalizer.maxCorrectionDb,
                                                         boostAvailable: true)
            source.equalizationGain = Float(dbToLinear(correction))
            Log.debug("\(source.displayName) seeded from profile: \(fmt(learned)) LUFS -> \(fmt(correction, sign: true)) dB")
        }
    }

    private func saveProfile(_ source: AudioSource) {
        config.updateProfile(for: source.id) { profile in
            profile.userGain = source.userGain
            profile.isPriority = source.isPriority
            profile.exemptFromDucking = source.exemptFromDucking
            profile.excluded = source.excluded

            // Only a settled measurement: two seconds of a notification is valid
            // loudness and a bad starting point.
            if source.measurementSettled && source.integratedLufs != -Double.infinity {
                profile.learnedLufs = source.integratedLufs
            }
        }
    }

    private func removeSource(_ id: String) {
        guard let source = sources.removeValue(forKey: id) else { return }
        saveProfile(source)
        config.save()
        meters[id] = nil
        slots[id] = nil
        processObjects[id] = nil
        identities[id] = nil
        Log.info("Released \(source.displayName).")
    }

    // ---- Diagnostics ----------------------------------------------------------------------

    /// Every ten seconds at debug level: what each application measured and was given.
    private func logDiagnostics() {
        guard Log.debugEnabled else { return }
        diagnosticTicks += 1
        guard diagnosticTicks >= 200 else { return }
        diagnosticTicks = 0

        let output = outputMeter.map { fmt($0.integratedLufs) } ?? "-"
        let cycles = tapMixer.mixer.map { ab_mixer_cycles($0) } ?? 0
        let mismatches = tapMixer.mixer.map { ab_mixer_layout_mismatches($0) } ?? 0
        Log.debug("output: measured=\(output) LUFS target=\(fmt(outputTargetLufs)) " +
                  "correction=\(fmt(outputTrim.correctionDb, sign: true))dB levelling=\(levelling) " +
                  "cycles=\(cycles) layoutMismatches=\(mismatches)")

        for source in sources.values {
            Log.debug("state \(source.displayName): metered=\(source.isMetered) settled=\(source.measurementSettled) " +
                      "loud=\(fmt(source.loudLufs)) quiet=\(fmt(source.quietLufs)) int=\(fmt(source.integratedLufs)) " +
                      "range=\(fmt(source.loudnessRangeLu)) eq=\(fmt(linearToDb(Double(source.equalizationGain)), sign: true))dB " +
                      "applied=\(Int((source.appliedGain * 100).rounded()))% onceiling=\(Int((source.ceilingFraction * 100).rounded()))% " +
                      "playing=\(runningOutput.contains(source.id))")
        }
    }

    // ---- Public API (any thread) ----------------------------------------------------------

    func snapshot() -> EngineSnapshot {
        queue.sync { () -> EngineSnapshot in
            var snapshot = EngineSnapshot()
            snapshot.sources = sources.values
                .filter { identities[$0.id]?.isSystemSounds != true }
                .sorted { $0.displayName.localizedCaseInsensitiveCompare($1.displayName) == .orderedAscending }
                .map { s in
                    SourceSnapshot(id: s.id, name: s.displayName, path: s.path, category: s.category,
                                   userGain: Double(s.userGain), appliedGain: Double(s.appliedGain),
                                   peak: Double(min(1, s.peakLevel * s.appliedGain)),
                                   eqDb: linearToDb(Double(s.equalizationGain)),
                                   isMetered: s.isMetered, settled: s.measurementSettled,
                                   isPriority: s.isPriority, exemptFromDucking: s.exemptFromDucking,
                                   memorySeconds: s.memorySeconds, hasOwnMemory: s.hasOwnMemory,
                                   unavailableReason: s.meterUnavailableReason)
                }
            snapshot.bypassed = bypassed
            snapshot.isDucking = ducker.isDucking
            snapshot.calibrating = calibrating
            snapshot.measuring = sources.values.filter { $0.isMetered && !$0.measurementSettled }.count
            snapshot.autoMemorySeconds = autoMemorySeconds
            snapshot.problem = problem
            if let device = OutputDevice.current() {
                snapshot.outputName = OutputDevice.name(of: device)
                snapshot.masterVolume = OutputDevice.hasVolume(device) ? OutputDevice.volume(of: device).map(Double.init) : nil
            }
            return snapshot
        }
    }

    var settings: Configuration { queue.sync { config } }

    /// Runs a change on the engine's queue, saving the configuration afterwards.
    private func change(_ body: @escaping () -> Void) {
        queue.async { [self] in
            body()
            config.save()
            applyGains()
        }
    }

    func setUserGain(_ id: String, _ gain: Double) {
        change { [self] in
            let value = Float(min(max(gain, 0), 2))
            sources[id]?.userGain = value
            config.updateProfile(for: id) { $0.userGain = value }
        }
    }

    /// Makes one application the priority, or clears the priority with nil.
    func setPriority(_ id: String?) {
        change { [self] in
            for source in sources.values { source.isPriority = source.id == id }
            for index in config.applications.indices {
                config.applications[index].isPriority = config.applications[index].id == id
            }
        }
    }

    func setDuckExempt(_ id: String, _ exempt: Bool) {
        change { [self] in
            sources[id]?.exemptFromDucking = exempt
            config.updateProfile(for: id) { $0.exemptFromDucking = exempt }
        }
    }

    /// Cycles an application's memory: auto, 30 s, 1 min, 2 min, 5 min.
    func cycleMemory(_ id: String) {
        change { [self] in
            let cycle: [Double?] = [nil, 30, 60, 120, 300]
            let current = config.profile(for: id).memorySeconds
            let index = cycle.firstIndex { value in
                guard let value else { return current == nil }
                guard let current else { return false }
                return abs(current - value) < 1
            } ?? 0
            let next = cycle[(index + 1) % cycle.count]
            config.updateProfile(for: id) { $0.memorySeconds = next }
            if let meter = meters[id] { meter.memorySeconds = next ?? config.eqMemorySeconds }
            sources[id]?.hasOwnMemory = next != nil
            if let next { sources[id]?.memorySeconds = next }
        }
    }

    /// Forgets what an application has learned and measures it again.
    func resetMeasurement(_ id: String) {
        change { [self] in
            meters[id]?.reset()
            if let source = sources[id] {
                source.integratedLufs = -Double.infinity
                source.shortTermLufs = -Double.infinity
                source.measurementSettled = false
            }
        }
    }

    func setEqualizerEnabled(_ on: Bool) { change { [self] in config.equalizerEnabled = on; equalizer.enabled = on } }
    func setEqAutoMemory(_ on: Bool) { change { [self] in config.eqAutoMemory = on } }
    func setEqMemorySeconds(_ seconds: Double) { change { [self] in config.eqMemorySeconds = min(max(seconds, 10), 900) } }
    func setEqMaxCorrectionDb(_ db: Double) { change { [self] in config.eqMaxCorrectionDb = db } }
    func setEqRate(_ rate: Double) { change { [self] in config.eqRateDbPerSecond = rate; equalizer.rateDbPerSecond = rate } }
    func setDuckingEnabled(_ on: Bool) { change { [self] in config.duckingEnabled = on; ducker.enabled = on } }
    func setDuckDepthDb(_ db: Double) { change { [self] in config.duckDepthDb = db; ducker.duckDepthDb = db } }
    func setDuckHoldSeconds(_ s: Double) { change { [self] in config.duckHoldSeconds = s; ducker.holdSeconds = s } }
    func setLevelling(_ on: Bool) { change { [self] in config.limiterEnabled = on } }
    func setLevellingOutputGain(_ gain: Double) { change { [self] in config.levellingOutputGain = min(max(gain, 0), 2) } }
    func setAdvancedMode(_ on: Bool) { change { [self] in config.advancedMode = on } }

    func setBypassed(_ on: Bool) {
        queue.async { [self] in
            if !on { problem = nil }
            setBypassedLocked(on)
        }
    }

    private func setBypassedLocked(_ on: Bool) {
        guard bypassed != on else { return }
        bypassed = on
        Log.info(on ? "Bypass ON - every application is playing directly." : "Bypass OFF - processing again.")
        rebuildTaps()
    }

    // ---- Master volume and calibration ----------------------------------------------------

    var masterVolume: Double {
        get { OutputDevice.current().flatMap { OutputDevice.volume(of: $0) }.map(Double.init) ?? 1 }
        set { if let device = OutputDevice.current() { OutputDevice.setVolume(Float(newValue), on: device) } }
    }

    private var bypassedBeforeCalibration = false

    /// Silences every application (through its tap, so it stays silent however it is
    /// set), switches the mix processing off, and plays the reference phrase through the
    /// mixer so the output meter measures it exactly as it is heard.
    func beginCalibration() -> Bool {
        queue.sync { () -> Bool in
            guard running, !calibrating else { return false }
            bypassedBeforeCalibration = bypassed
            calibrating = true
            rebuildTaps()

            guard let mixer = tapMixer.mixer else {
                calibrating = false
                rebuildTaps()
                return false
            }

            ab_mixer_set_calibrating(mixer, false)
            let phrase = CalibrationSignal.makePhrase(sampleRate: tapMixer.sampleRate)
            phrase.withUnsafeBufferPointer { _ = ab_mixer_set_phrase(mixer, $0.baseAddress, UInt32($0.count / 2)) }
            outputMeter?.reset()
            applyGains()
            ab_mixer_set_calibrating(mixer, true)
            Log.info("Calibration started; \(sources.count) application(s) silenced.")
            return true
        }
    }

    /// Ends calibration. With `keep`, records how loud the reference measured at the
    /// output and the volume chosen; without, changes nothing.
    func endCalibration(keep: Bool, chosenVolume: Double) {
        queue.sync {
            guard calibrating else { return }

            if keep {
                if let meter = outputMeter, meter.hasSettled, meter.integratedLufs != -Double.infinity {
                    config.calibratedOutputLufs = meter.integratedLufs
                    Log.info("Calibration reference measured \(fmt(meter.integratedLufs)) LUFS at the output " +
                             "(generated at \(fmt(CalibrationSignal.referenceLufs))).")
                } else {
                    Log.warn("Calibration reference was not measurable at the output - keeping the previous target.")
                }
                config.calibratedMasterVolume = chosenVolume
                config.levellingOutputGain = 1
                config.save()
                Log.info("Calibrated: master \(Int((chosenVolume * 100).rounded()))%.")
            }

            if let mixer = tapMixer.mixer {
                ab_mixer_set_calibrating(mixer, false)
                _ = ab_mixer_set_phrase(mixer, nil, 0)
            }
            calibrating = false
            bypassed = bypassedBeforeCalibration
            outputMeter?.reset()
            rebuildTaps()
        }
    }
}

/// Numbers for the log: one decimal, "-" for silence.
func fmt(_ value: Double, sign: Bool = false) -> String {
    guard value.isFinite else { return "-" }
    return String(format: sign ? "%+.1f" : "%.1f", value)
}
