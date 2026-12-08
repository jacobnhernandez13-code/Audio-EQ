import AppKit
import AudioBalanceCore
import Combine
import Foundation
import ServiceManagement

/// The panel's view of the engine: a snapshot refreshed ten times a second while the
/// panel is open (once a second otherwise, for the menu-bar icon), and the settings,
/// mirrored here so the controls have something to bind to.
@MainActor
final class EngineModel: ObservableObject {
    let engine: AudioEngine

    @Published private(set) var snapshot = EngineSnapshot()

    @Published var equalizerEnabled: Bool { didSet { engine.setEqualizerEnabled(equalizerEnabled) } }
    @Published var autoMemory: Bool { didSet { engine.setEqAutoMemory(autoMemory) } }
    @Published var memorySeconds: Double { didSet { engine.setEqMemorySeconds(memorySeconds) } }
    @Published var maxCorrectionDb: Double { didSet { engine.setEqMaxCorrectionDb(maxCorrectionDb) } }
    @Published var rateDbPerSecond: Double { didSet { engine.setEqRate(rateDbPerSecond) } }
    @Published var levelling: Bool { didSet { engine.setLevelling(levelling) } }
    @Published var levellingOutputGain: Double { didSet { engine.setLevellingOutputGain(levellingOutputGain) } }
    @Published var duckingEnabled: Bool { didSet { engine.setDuckingEnabled(duckingEnabled) } }
    @Published var duckDepthDb: Double { didSet { engine.setDuckDepthDb(duckDepthDb) } }
    @Published var duckHoldMs: Double { didSet { engine.setDuckHoldSeconds(duckHoldMs / 1000) } }
    @Published var advanced: Bool { didSet { engine.setAdvancedMode(advanced) } }

    @Published var startAtLogin: Bool {
        didSet {
            guard startAtLogin != LoginItem.isEnabled else { return }
            LoginItem.set(startAtLogin)
            startAtLogin = LoginItem.isEnabled
        }
    }

    private var timer: Timer?
    private var calibrationWindow: NSWindow?

    init(engine: AudioEngine) {
        self.engine = engine
        let c = engine.settings
        equalizerEnabled = c.equalizerEnabled
        autoMemory = c.eqAutoMemory
        memorySeconds = c.eqMemorySeconds
        maxCorrectionDb = c.eqMaxCorrectionDb
        rateDbPerSecond = c.eqRateDbPerSecond
        levelling = c.limiterEnabled
        levellingOutputGain = c.levellingOutputGain
        duckingEnabled = c.duckingEnabled
        duckDepthDb = c.duckDepthDb
        duckHoldMs = c.duckHoldSeconds * 1000
        advanced = c.advancedMode
        startAtLogin = LoginItem.isEnabled
        refreshEvery(1.0)
    }

    func panelVisible(_ visible: Bool) {
        refreshEvery(visible ? 0.1 : 1.0)
        if visible { refresh() }
    }

    private func refreshEvery(_ seconds: TimeInterval) {
        timer?.invalidate()
        timer = Timer.scheduledTimer(withTimeInterval: seconds, repeats: true) { [weak self] _ in
            Task { @MainActor in self?.refresh() }
        }
    }

    func refresh() {
        let next = engine.snapshot()
        if next != snapshot { snapshot = next }
    }

    // ---- Actions --------------------------------------------------------------------------

    func setUserGain(_ id: String, _ gain: Double) { engine.setUserGain(id, gain) }
    func togglePriority(_ source: SourceSnapshot) { engine.setPriority(source.isPriority ? nil : source.id) }
    func setDuckExempt(_ id: String, _ on: Bool) { engine.setDuckExempt(id, on) }
    func cycleMemory(_ id: String) { engine.cycleMemory(id) }
    func resetMeasurement(_ id: String) { engine.resetMeasurement(id) }
    func toggleBypass() { engine.setBypassed(!snapshot.bypassed) }

    var masterVolume: Double {
        get { snapshot.masterVolume ?? 1 }
        set {
            engine.masterVolume = newValue
            snapshot.masterVolume = newValue
        }
    }

    func showCalibration() {
        if let window = calibrationWindow {
            window.makeKeyAndOrderFront(nil)
            NSApp.activate(ignoringOtherApps: true)
            return
        }

        let window = CalibrationWindow.make(model: self) { [weak self] in self?.calibrationWindow = nil }
        calibrationWindow = window
        window.makeKeyAndOrderFront(nil)
        NSApp.activate(ignoringOtherApps: true)
    }

    func openLogFolder() {
        NSWorkspace.shared.open(AudioEngine.dataFolder)
    }

    func openPrivacySettings() {
        if let url = URL(string: "x-apple.systempreferences:com.apple.preference.security?Privacy_AudioCapture") {
            NSWorkspace.shared.open(url)
        }
    }
}

/// "Start at login", through the system's own login items (macOS 13+). Shows up in
/// System Settings › General › Login Items, where it can also be switched off.
enum LoginItem {
    static var isEnabled: Bool { SMAppService.mainApp.status == .enabled }

    static func set(_ on: Bool) {
        do {
            if on { try SMAppService.mainApp.register() } else { try SMAppService.mainApp.unregister() }
        } catch {
            Log.warn("Could not \(on ? "register" : "unregister") the login item: \(error)")
        }
    }
}

enum DuckPercent {
    /// "Turn down by 50%" to decibels, and back - as the Windows panel shows it.
    static func depth(forPercent percent: Double) -> Double {
        let remaining = 1 - min(max(percent, 0), 100) / 100
        if remaining <= 0.001 { return -40 }
        return min(max(20 * log10(remaining), -40), 0)
    }

    static func percent(forDepth depth: Double) -> Double {
        let remaining = pow(10, min(max(depth, -40), 0) / 20)
        return min(max((1 - remaining) * 100, 0), 100)
    }
}
