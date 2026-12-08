import AudioBalanceCore
import CoreAudio
import Foundation

/// A Core Audio call that failed, with what was being attempted. OSStatus values are often
/// four-character codes, so both forms are shown.
struct CoreAudioError: Error, CustomStringConvertible {
    let status: OSStatus
    let action: String

    var description: String {
        let value = UInt32(bitPattern: status)
        let bytes = [24, 16, 8, 0].map { UInt8((value >> UInt32($0)) & 0xFF) }
        let printable = bytes.allSatisfy { $0 >= 32 && $0 < 127 }
        let code = printable ? "'\(String(decoding: bytes, as: UTF8.self))'" : "\(status)"
        return "\(action) failed (\(code))"
    }
}

@inline(__always) func check(_ status: OSStatus, _ action: @autoclosure () -> String) throws {
    if status != noErr { throw CoreAudioError(status: status, action: action()) }
}

extension AudioObjectID {
    static let system = AudioObjectID(kAudioObjectSystemObject)
    static let unknown = AudioObjectID(kAudioObjectUnknown)

    private func address(_ selector: AudioObjectPropertySelector,
                         _ scope: AudioObjectPropertyScope,
                         _ element: AudioObjectPropertyElement) -> AudioObjectPropertyAddress {
        AudioObjectPropertyAddress(mSelector: selector, mScope: scope, mElement: element)
    }

    func has(_ selector: AudioObjectPropertySelector,
             scope: AudioObjectPropertyScope = kAudioObjectPropertyScopeGlobal,
             element: AudioObjectPropertyElement = kAudioObjectPropertyElementMain) -> Bool {
        var a = address(selector, scope, element)
        return AudioObjectHasProperty(self, &a)
    }

    func isSettable(_ selector: AudioObjectPropertySelector,
                    scope: AudioObjectPropertyScope = kAudioObjectPropertyScopeGlobal,
                    element: AudioObjectPropertyElement = kAudioObjectPropertyElementMain) -> Bool {
        var a = address(selector, scope, element)
        var settable: DarwinBoolean = false
        return AudioObjectIsPropertySettable(self, &a, &settable) == noErr && settable.boolValue
    }

    /// A fixed-size property.
    func read<T>(_ selector: AudioObjectPropertySelector,
                 scope: AudioObjectPropertyScope = kAudioObjectPropertyScopeGlobal,
                 element: AudioObjectPropertyElement = kAudioObjectPropertyElementMain,
                 initial: T) throws -> T {
        var a = address(selector, scope, element)
        var value = initial
        var size = UInt32(MemoryLayout<T>.size)
        let status = withUnsafeMutablePointer(to: &value) {
            AudioObjectGetPropertyData(self, &a, 0, nil, &size, $0)
        }
        try check(status, "Reading property \(selector) of object \(self)")
        return value
    }

    /// A fixed-size property sent with a qualifier (such as a process id to translate).
    func read<T, Q>(_ selector: AudioObjectPropertySelector, qualifier: Q, initial: T) throws -> T {
        var a = address(selector, kAudioObjectPropertyScopeGlobal, kAudioObjectPropertyElementMain)
        var value = initial
        var size = UInt32(MemoryLayout<T>.size)
        var q = qualifier
        let status = withUnsafeMutablePointer(to: &q) { qualifierPointer in
            withUnsafeMutablePointer(to: &value) {
                AudioObjectGetPropertyData(self, &a, UInt32(MemoryLayout<Q>.size), qualifierPointer, &size, $0)
            }
        }
        try check(status, "Reading property \(selector) of object \(self)")
        return value
    }

    /// An array property.
    func readArray<T>(_ selector: AudioObjectPropertySelector,
                      scope: AudioObjectPropertyScope = kAudioObjectPropertyScopeGlobal,
                      element: AudioObjectPropertyElement = kAudioObjectPropertyElementMain,
                      of _: T.Type) throws -> [T] {
        var a = address(selector, scope, element)
        var size: UInt32 = 0
        try check(AudioObjectGetPropertyDataSize(self, &a, 0, nil, &size), "Sizing property \(selector)")

        let count = Int(size) / MemoryLayout<T>.stride
        guard count > 0 else { return [] }

        let pointer = UnsafeMutablePointer<T>.allocate(capacity: count)
        defer { pointer.deallocate() }
        try check(AudioObjectGetPropertyData(self, &a, 0, nil, &size, pointer), "Reading property \(selector)")

        let filled = Int(size) / MemoryLayout<T>.stride
        return Array(UnsafeBufferPointer(start: pointer, count: filled))
    }

    /// A CFString property.
    func readString(_ selector: AudioObjectPropertySelector,
                    scope: AudioObjectPropertyScope = kAudioObjectPropertyScopeGlobal) -> String? {
        var a = address(selector, scope, kAudioObjectPropertyElementMain)
        var value: Unmanaged<CFString>?
        var size = UInt32(MemoryLayout<Unmanaged<CFString>?>.size)
        let status = withUnsafeMutablePointer(to: &value) {
            AudioObjectGetPropertyData(self, &a, 0, nil, &size, $0)
        }
        guard status == noErr, let value else { return nil }
        return value.takeRetainedValue() as String
    }

    func write<T>(_ selector: AudioObjectPropertySelector,
                  scope: AudioObjectPropertyScope = kAudioObjectPropertyScopeGlobal,
                  element: AudioObjectPropertyElement = kAudioObjectPropertyElementMain,
                  value: T) throws {
        var a = address(selector, scope, element)
        var v = value
        let status = withUnsafeMutablePointer(to: &v) {
            AudioObjectSetPropertyData(self, &a, 0, nil, UInt32(MemoryLayout<T>.size), $0)
        }
        try check(status, "Writing property \(selector) of object \(self)")
    }
}

/// The default output device: which it is, its master volume, and when it changes.
enum OutputDevice {
    static func current() -> AudioObjectID? {
        let id = try? AudioObjectID.system.read(kAudioHardwarePropertyDefaultOutputDevice,
                                                 initial: AudioObjectID.unknown)
        guard let id, id != .unknown else { return nil }
        return id
    }

    static func uid(of device: AudioObjectID) -> String? {
        device.readString(kAudioDevicePropertyDeviceUID)
    }

    static func name(of device: AudioObjectID) -> String {
        device.readString(kAudioObjectPropertyName) ?? "output \(device)"
    }

    static func inputStreamCount(of device: AudioObjectID) -> Int {
        (try? device.readArray(kAudioDevicePropertyStreams, scope: kAudioObjectPropertyScopeInput,
                               of: AudioObjectID.self).count) ?? 0
    }

    /// The elements that carry the device's volume: the main element if it has one,
    /// otherwise the first two channels (many USB and built-in devices only have those).
    private static func volumeElements(of device: AudioObjectID) -> [AudioObjectPropertyElement] {
        let scope = kAudioObjectPropertyScopeOutput
        if device.has(kAudioDevicePropertyVolumeScalar, scope: scope, element: kAudioObjectPropertyElementMain) {
            return [kAudioObjectPropertyElementMain]
        }
        return [1, 2].filter { device.has(kAudioDevicePropertyVolumeScalar, scope: scope, element: $0) }
    }

    /// False for devices whose volume is fixed (HDMI and many digital outputs). The panel
    /// disables the Master bar for them.
    static func hasVolume(_ device: AudioObjectID) -> Bool {
        volumeElements(of: device).contains {
            device.isSettable(kAudioDevicePropertyVolumeScalar, scope: kAudioObjectPropertyScopeOutput, element: $0)
        }
    }

    /// The master volume, 0 to 1 - the same one the volume keys move.
    static func volume(of device: AudioObjectID) -> Float? {
        let elements = volumeElements(of: device)
        guard !elements.isEmpty else { return nil }

        var total: Float = 0
        for element in elements {
            total += (try? device.read(kAudioDevicePropertyVolumeScalar, scope: kAudioObjectPropertyScopeOutput,
                                       element: element, initial: Float32(0))) ?? 0
        }
        return total / Float(elements.count)
    }

    static func setVolume(_ volume: Float, on device: AudioObjectID) {
        let value = Float32(min(max(volume, 0), 1))
        for element in volumeElements(of: device) {
            do {
                try device.write(kAudioDevicePropertyVolumeScalar, scope: kAudioObjectPropertyScopeOutput,
                                 element: element, value: value)
            } catch {
                Log.warn("Master volume could not be set: \(error)")
            }
        }
    }

    /// Calls `handler` on `queue` whenever the default output device changes. Returns a
    /// token that removes the listener.
    static func observeDefaultDevice(on queue: DispatchQueue, _ handler: @escaping () -> Void) -> () -> Void {
        var address = AudioObjectPropertyAddress(mSelector: kAudioHardwarePropertyDefaultOutputDevice,
                                                 mScope: kAudioObjectPropertyScopeGlobal,
                                                 mElement: kAudioObjectPropertyElementMain)
        let block: AudioObjectPropertyListenerBlock = { _, _ in handler() }
        let status = AudioObjectAddPropertyListenerBlock(.system, &address, queue, block)
        if status != noErr { Log.warn("Cannot watch the default output device (\(status)).") }

        return {
            var address = address
            AudioObjectRemovePropertyListenerBlock(.system, &address, queue, block)
        }
    }

    /// Calls `handler` when a device's sample rate changes or the device disappears.
    static func observe(_ device: AudioObjectID, on queue: DispatchQueue, _ handler: @escaping () -> Void) -> () -> Void {
        let selectors = [kAudioDevicePropertyNominalSampleRate, kAudioDevicePropertyDeviceIsAlive]
        let block: AudioObjectPropertyListenerBlock = { _, _ in handler() }

        for selector in selectors {
            var address = AudioObjectPropertyAddress(mSelector: selector, mScope: kAudioObjectPropertyScopeGlobal,
                                                     mElement: kAudioObjectPropertyElementMain)
            AudioObjectAddPropertyListenerBlock(device, &address, queue, block)
        }

        return {
            for selector in selectors {
                var address = AudioObjectPropertyAddress(mSelector: selector, mScope: kAudioObjectPropertyScopeGlobal,
                                                         mElement: kAudioObjectPropertyElementMain)
                AudioObjectRemovePropertyListenerBlock(device, &address, queue, block)
            }
        }
    }
}
