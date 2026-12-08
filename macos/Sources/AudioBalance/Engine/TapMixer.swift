import ABDSP
import AudioBalanceCore
import CoreAudio
import Foundation

/// The audio path on macOS: one Core Audio process tap per application, all of them in one
/// private aggregate device whose main sub-device is the real output, and one I/O
/// callback (the C mixer) that reads every tap and writes the mix to the output.
///
/// WHY THIS SHAPE, given that the Windows design rests on "the audio never passes through
/// this program". macOS offers no other way to control one application's level: no
/// per-application mixer, and no system effect slot an unsigned program can install into
/// (Equalizer APO's role). A tap with the "muted" behaviour silences the application at
/// the source and hands us its audio; we play it again. What that costs, and how each cost
/// the Windows design worried about comes out here:
///
///  - Delay: one I/O cycle of the aggregate plus the limiters' look-ahead (about 6 ms),
///    not the 40-60 ms of Windows' first, capture-and-replay version.
///  - Doubling: impossible - a tapped application is muted by the system, not by us.
///  - A crash leaving things silent: impossible - taps belong to our process and vanish
///    with it, and the system un-mutes the application.
///  - Exclusive mode: there is no such thing on macOS; every application goes through
///    the HAL and can be tapped.
///
/// And it buys a lot: real gain above 100% without Equalizer APO, the limiters built in,
/// and measurement exactly as each application sent its audio.
///
/// All methods are called on the engine's queue.
final class TapMixer {
    struct Member: Equatable {
        let slot: Int
        let processes: [AudioObjectID]
        let name: String
    }

    private struct Tap {
        let id: AudioObjectID
        let uid: String
        let processes: [AudioObjectID]
    }

    private(set) var mixer: OpaquePointer?
    private(set) var sampleRate: Double = 0
    private(set) var outputDevice: AudioObjectID = .unknown

    private var aggregate: AudioObjectID = .unknown
    private var ioProc: AudioDeviceIOProcID?
    private var taps: [Int: Tap] = [:]
    private var members: [Member] = []

    /// Slots that could not be tapped, with why.
    private(set) var failures: [Int: String] = [:]

    var isRunning: Bool { ioProc != nil }

    deinit { stop() }

    /// Makes the tapped set exactly `wanted` on `device`, rebuilding the aggregate if
    /// anything changed. `initialGain` gives the gain a newly tapped application starts at.
    func update(device: AudioObjectID, wanted: [Member], initialGain: (Int) -> Float) throws {
        let sorted = wanted.sorted { $0.slot < $1.slot }
        if device == outputDevice && sorted == members && isRunning { return }

        stopIO()

        // Taps whose application went, or whose processes changed, go first.
        let wantedBySlot = Dictionary(uniqueKeysWithValues: sorted.map { ($0.slot, $0) })
        for (slot, tap) in taps where wantedBySlot[slot]?.processes != tap.processes {
            destroyTap(tap)
            taps[slot] = nil
            if let mixer { ab_mixer_deactivate_source(mixer, UInt32(slot)) }
        }

        failures = [:]
        var created: [Int] = []
        for member in sorted where taps[member.slot] == nil {
            do {
                taps[member.slot] = try createTap(for: member)
                created.append(member.slot)
            } catch {
                failures[member.slot] = "\(error)"
                Log.warn("No tap for \(member.name): \(error)")
            }
        }

        if device != outputDevice || aggregate == .unknown || !created.isEmpty || taps.count != members.count {
            destroyAggregate()
            try createAggregate(on: device)
        }

        let rate = (try? aggregate.read(kAudioDevicePropertyNominalSampleRate, initial: Float64(0))) ?? 0
        guard rate > 0 else { throw CoreAudioError(status: -1, action: "Reading the output's sample rate") }

        // A new device or a new rate means a new mixer; every application is re-readied.
        if mixer == nil || rate != sampleRate {
            if let mixer { ab_mixer_destroy(mixer) }
            mixer = ab_mixer_create(rate)
            sampleRate = rate
            created = Array(taps.keys)
            Log.info("Mixer running at \(Int(rate)) Hz.")
        }

        guard let mixer else { throw CoreAudioError(status: -1, action: "Creating the mixer") }

        for slot in created where !ab_mixer_activate_source(mixer, UInt32(slot), initialGain(slot)) {
            Log.warn("Could not ready mixer slot \(slot).")
        }

        try buildInputMap(mixer)
        members = sorted.filter { taps[$0.slot] != nil }
        outputDevice = device
        try startIO(mixer)
    }

    /// Removes every tap and the aggregate. Every application is heard directly again.
    func stop() {
        stopIO()
        destroyAggregate()
        for tap in taps.values { destroyTap(tap) }
        taps = [:]
        members = []
        if let mixer { ab_mixer_destroy(mixer) }
        mixer = nil
        sampleRate = 0
        outputDevice = .unknown
    }

    // ---- Taps -----------------------------------------------------------------------------

    private func createTap(for member: Member) throws -> Tap {
        let description = CATapDescription(stereoMixdownOfProcesses: member.processes.map { NSNumber(value: $0) })
        description.uuid = UUID()
        description.name = "AudioBalance: \(member.name)"
        description.isPrivate = true

        // Muted outright rather than "muted when tapped". With the latter the application
        // is only silenced while our I/O is running, so every rebuild of the aggregate (an
        // application starting or quitting) let a burst through at its raw level - the
        // kind of jump this program exists to stop. Muted, a rebuild is a short gap.
        description.muteBehavior = .muted

        var tapID: AudioObjectID = .unknown
        try check(AudioHardwareCreateProcessTap(description, &tapID), "Creating a tap for \(member.name)")
        return Tap(id: tapID, uid: description.uuid.uuidString, processes: member.processes)
    }

    private func destroyTap(_ tap: Tap) {
        let status = AudioHardwareDestroyProcessTap(tap.id)
        if status != noErr { Log.warn("Destroying tap \(tap.id) returned \(status).") }
    }

    // ---- Aggregate device -----------------------------------------------------------------

    private func createAggregate(on device: AudioObjectID) throws {
        guard let outputUID = OutputDevice.uid(of: device) else {
            throw CoreAudioError(status: -1, action: "Reading the output device's identity")
        }

        let tapList: [[String: Any]] = taps.keys.sorted().compactMap { slot in
            guard let tap = taps[slot] else { return nil }
            return [kAudioSubTapUIDKey: tap.uid, kAudioSubTapDriftCompensationKey: true]
        }

        let description: [String: Any] = [
            kAudioAggregateDeviceNameKey: "AudioBalance",
            kAudioAggregateDeviceUIDKey: "AudioBalance-\(UUID().uuidString)",
            kAudioAggregateDeviceMainSubDeviceKey: outputUID,
            kAudioAggregateDeviceIsPrivateKey: true,
            kAudioAggregateDeviceIsStackedKey: false,
            kAudioAggregateDeviceTapAutoStartKey: true,
            kAudioAggregateDeviceSubDeviceListKey: [[kAudioSubDeviceUIDKey: outputUID]],
            kAudioAggregateDeviceTapListKey: tapList
        ]

        var id: AudioObjectID = .unknown
        try check(AudioHardwareCreateAggregateDevice(description as CFDictionary, &id), "Creating the aggregate device")
        aggregate = id
    }

    private func destroyAggregate() {
        guard aggregate != .unknown else { return }
        let status = AudioHardwareDestroyAggregateDevice(aggregate)
        if status != noErr { Log.warn("Destroying the aggregate device returned \(status).") }
        aggregate = .unknown
    }

    /// Tells the mixer which input stream is which application.
    ///
    /// The aggregate's input streams are the output device's own inputs, if it has any (a
    /// headset's microphone), followed by one stream per tap. Each tap stream is matched to
    /// its tap by the stream's owner where Core Audio reports it, and otherwise by
    /// position: the taps in the order they were listed. Either way the result is logged,
    /// because if this is ever wrong, applications get each other's volume.
    private func buildInputMap(_ mixer: OpaquePointer) throws {
        let streams = (try? aggregate.readArray(kAudioDevicePropertyStreams, scope: kAudioObjectPropertyScopeInput,
                                                of: AudioObjectID.self)) ?? []
        let slotByTapID = Dictionary(uniqueKeysWithValues: taps.map { ($0.value.id, $0.key) })
        let orderedSlots = taps.keys.sorted()

        var map = [Int32](repeating: -1, count: streams.count)
        var byOwner = 0
        for (index, stream) in streams.enumerated() {
            if let owner = try? stream.read(kAudioObjectPropertyOwner, initial: AudioObjectID.unknown),
               let slot = slotByTapID[owner] {
                map[index] = Int32(slot)
                byOwner += 1
            }
        }

        let method: String
        if byOwner == orderedSlots.count {
            method = "by owner"
        } else {
            let deviceInputs = max(0, streams.count - orderedSlots.count)
            map = [Int32](repeating: -1, count: streams.count)
            for (position, slot) in orderedSlots.enumerated() where deviceInputs + position < streams.count {
                map[deviceInputs + position] = Int32(slot)
            }
            method = "by position, after \(deviceInputs) device input stream(s)"
        }

        if streams.count < orderedSlots.count {
            Log.warn("The aggregate device has \(streams.count) input stream(s) for \(orderedSlots.count) tap(s).")
        }

        map.withUnsafeBufferPointer { ab_mixer_set_input_map(mixer, $0.baseAddress, UInt32($0.count)) }
        Log.info("Mixing \(orderedSlots.count) application(s) from \(streams.count) stream(s), matched \(method).")
    }

    // ---- I/O ------------------------------------------------------------------------------

    private func startIO(_ mixer: OpaquePointer) throws {
        var procID: AudioDeviceIOProcID?
        try check(AudioDeviceCreateIOProcID(aggregate, ab_ioproc_pointer(), UnsafeMutableRawPointer(mixer), &procID),
                  "Creating the audio callback")
        guard let procID else { throw CoreAudioError(status: -1, action: "Creating the audio callback") }

        do {
            try check(AudioDeviceStart(aggregate, procID), "Starting audio")
        } catch {
            AudioDeviceDestroyIOProcID(aggregate, procID)
            throw error
        }
        ioProc = procID
    }

    private func stopIO() {
        guard let procID = ioProc else { return }
        AudioDeviceStop(aggregate, procID)
        AudioDeviceDestroyIOProcID(aggregate, procID)
        ioProc = nil
    }
}
