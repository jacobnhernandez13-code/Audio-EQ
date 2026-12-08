import AppKit
import AudioBalanceCore
import SwiftUI
import UniformTypeIdentifiers

/// The panel that drops down from the menu-bar icon. Same controls, in the same order, as
/// the Windows tray panel; the help text on each is the Windows tooltip.
struct PanelView: View {
    @EnvironmentObject var model: EngineModel

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            header

            if let problem = model.snapshot.problem {
                VStack(alignment: .leading, spacing: 4) {
                    Text(problem).font(.callout).foregroundStyle(.orange).fixedSize(horizontal: false, vertical: true)
                    if problem.contains("Privacy") {
                        Button("Open Privacy & Security") { model.openPrivacySettings() }.buttonStyle(.link)
                    }
                }
            }

            master

            Divider()

            if model.snapshot.sources.isEmpty {
                Text("Nothing is playing audio.").foregroundStyle(.secondary).padding(.vertical, 6)
            } else {
                ScrollView {
                    VStack(spacing: 12) {
                        ForEach(model.snapshot.sources) { source in
                            AppRow(source: source)
                        }
                    }
                }
                .frame(maxHeight: 380)
            }

            Divider()

            DisclosureGroup("Settings") { SettingsSection().padding(.top, 6) }

            Button("Calibrate preferred loudness…") { model.showCalibration() }
                .help("Plays a reference phrase and finds the volume you actually like, by bracketing between too loud and too quiet. Levelled audio is then held at that loudness.")

            footer
        }
        .padding(14)
        .frame(width: 400)
        .onAppear { model.panelVisible(true) }
        .onDisappear { model.panelVisible(false) }
    }

    private var header: some View {
        HStack {
            Text("AudioBalance").font(.headline)
            Spacer()
            Text(model.snapshot.bypassed ? "bypassed" : model.snapshot.isDucking ? "ducking" : "")
                .font(.caption).foregroundStyle(.secondary)
        }
    }

    private var master: some View {
        HStack {
            Text("Master").fontWeight(.semibold).frame(width: 52, alignment: .leading)
            Slider(value: Binding(get: { model.masterVolume }, set: { model.masterVolume = $0 }), in: 0...1)
                .disabled(model.snapshot.masterVolume == nil)
            Text(model.snapshot.masterVolume.map { "\(Int(($0 * 100).rounded()))%" } ?? "fixed")
                .monospacedDigit().frame(width: 44, alignment: .trailing)
        }
        .help("How loud everything is - the system volume of \(model.snapshot.outputName), the same one the volume keys move. Auto-balance and levelling make things equally loud; this decides how loud that is.")
    }

    private var footer: some View {
        HStack {
            Toggle("Start at login", isOn: $model.startAtLogin).toggleStyle(.checkbox)
            Toggle("Advanced", isOn: $model.advanced).toggleStyle(.checkbox)
                .help("Show the numbers behind auto-balance and ducking. Off, both run on their defaults and choose their own settings.")
            Spacer()
            Button(model.snapshot.bypassed ? "Resume" : "Bypass") { model.toggleBypass() }
                .help("Stop all processing: every application plays directly, exactly as it would without AudioBalance.")
            Menu {
                Button("Open log folder") { model.openLogFolder() }
                Divider()
                Button("Quit AudioBalance") { NSApp.terminate(nil) }
            } label: { Image(systemName: "ellipsis.circle") }
                .menuStyle(.borderlessButton).fixedSize()
        }
    }
}

/// One application.
struct AppRow: View {
    @EnvironmentObject var model: EngineModel
    let source: SourceSnapshot

    /// The slider's position while it is being dragged, so the refresh does not fight it.
    @State private var dragging: Double?

    var body: some View {
        VStack(alignment: .leading, spacing: 4) {
            HStack(spacing: 6) {
                Button { model.togglePriority(source) } label: {
                    Image(systemName: source.isPriority ? "star.fill" : "star")
                        .foregroundStyle(source.isPriority ? Color.yellow : Color.secondary)
                }
                .buttonStyle(.plain)
                .help("Priority source. While this is making sound, everything else drops.")

                Image(nsImage: AppIcons.icon(for: source.path)).resizable().frame(width: 18, height: 18)
                Text(source.name).fontWeight(.semibold).lineLimit(1)
                if !AppClassifier.describe(source.category).isEmpty {
                    Text(AppClassifier.describe(source.category)).font(.caption).foregroundStyle(.secondary)
                }
                Spacer()
                if model.advanced {
                    Text("\(Int((source.appliedGain * 100).rounded()))%").font(.caption).foregroundStyle(.secondary)
                        .help("The gain actually applied: slider × auto-balance × ducking.")
                }
            }

            HStack {
                Slider(value: Binding(
                    get: { dragging ?? GainCurve.position(forGain: source.userGain) },
                    set: { position in
                        dragging = position
                        model.setUserGain(source.id, GainCurve.snap(GainCurve.gain(forPosition: position)))
                    }), in: 0...1, onEditingChanged: { editing in if !editing { dragging = nil } })
                    .help("Volume for this app. The scale is finer around 100%, so the centre is easy to hit. Above 100% is real boost.")
                Text("\(Int((GainCurve.gain(forPosition: dragging ?? GainCurve.position(forGain: source.userGain)) * 100).rounded()))%")
                    .monospacedDigit().frame(width: 44, alignment: .trailing)
            }

            // What the application is sending right now, after our gain.
            GeometryReader { geometry in
                Capsule().fill(Color.accentColor.opacity(0.7))
                    .frame(width: max(0, min(1, source.peak)) * geometry.size.width, height: 3)
            }
            .frame(height: 3)

            HStack {
                Toggle("Never duck", isOn: Binding(get: { source.exemptFromDucking },
                                                   set: { model.setDuckExempt(source.id, $0) }))
                    .toggleStyle(.checkbox).font(.caption)
                    .help("Keep this app at its level even while the priority app is talking.")

                if model.advanced {
                    Button(memoryText) { model.cycleMemory(source.id) }
                        .buttonStyle(.link).font(.caption)
                        .foregroundStyle(source.hasOwnMemory ? Color.accentColor : Color.secondary)
                        .help("How far back this app's loudness measurement remembers. Click to cycle: auto, then fixed windows.")
                }

                Spacer()

                Button(eqText) { model.resetMeasurement(source.id) }
                    .buttonStyle(.link).font(.caption).foregroundStyle(.secondary)
                    .help(source.unavailableReason ?? "The automatic loudness correction being applied. Click to forget what this app has learned and measure it again.")
            }
        }
    }

    private var eqText: String {
        if !source.isMetered { return "no measurement" }
        if !source.settled { return "learning…" }
        return String(format: "auto %+.1f dB", source.eqDb)
    }

    private var memoryText: String {
        let seconds = source.memorySeconds
        let length = seconds >= 90 ? String(format: "%.1f min", seconds / 60) : "\(Int(seconds.rounded())) s"
        return source.hasOwnMemory ? "mem \(length)" : "mem \(length) (auto)"
    }
}

struct SettingsSection: View {
    @EnvironmentObject var model: EngineModel

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            HStack {
                Toggle("Auto-balance loudness", isOn: $model.equalizerEnabled).toggleStyle(.checkbox)
                    .help("Measures how loud each app actually sounds and evens them out, so a call and a video sit at the same level.")
                Spacer()
                if model.snapshot.measuring > 0 {
                    Text("measuring \(model.snapshot.measuring)…").font(.caption).foregroundStyle(.secondary)
                }
            }

            if model.advanced {
                VStack(alignment: .leading, spacing: 4) {
                    labelled("Memory", value: memoryLabel) {
                        Slider(value: $model.memorySeconds, in: 10...600).disabled(model.autoMemory)
                    }
                    Toggle("Choose memory automatically", isOn: $model.autoMemory).toggleStyle(.checkbox).font(.caption)
                        .help("Let each app choose its own memory from how much its loudness varies.")
                    labelled("Max change", value: "±\(Int(model.maxCorrectionDb)) dB") {
                        Slider(value: $model.maxCorrectionDb, in: 0...20, step: 1)
                    }
                    labelled("Speed", value: String(format: "%.1f dB/s", model.rateDbPerSecond)) {
                        Slider(value: $model.rateDbPerSecond, in: 0.25...6)
                    }
                }
                .padding(.leading, 16)
            }

            Toggle("Hold every sound to one level", isOn: $model.levelling).toggleStyle(.checkbox)
                .help("Levelling: quiet passages are lifted, loud ones pulled down, and individual loud sounds are caught by a limiter before they get through.")
            labelled("Volume", value: "\(Int((model.levellingOutputGain * 100).rounded()))%") {
                Slider(value: Binding(get: { GainCurve.position(forGain: model.levellingOutputGain) },
                                      set: { model.levellingOutputGain = GainCurve.snap(GainCurve.gain(forPosition: $0)) }),
                       in: 0...1)
            }
            .disabled(!model.levelling)
            .opacity(model.levelling ? 1 : 0.4)
            .padding(.leading, 16)
            .help("Volume of the levelled sound, like an app's own slider but for everything. 100% is the loudness you calibrated.")

            HStack {
                Toggle("Duck others for priority", isOn: $model.duckingEnabled).toggleStyle(.checkbox)
                    .help("While the starred app is actually making sound, everything else drops. Nothing is ducked until an app is starred.")
                Spacer()
                if model.duckingEnabled && !model.snapshot.sources.contains(where: \.isPriority) {
                    Text("star an app").font(.caption).foregroundStyle(.secondary)
                }
            }

            VStack(alignment: .leading, spacing: 4) {
                if model.advanced {
                    labelled("Depth", value: "\(Int(model.duckDepthDb)) dB") {
                        Slider(value: $model.duckDepthDb, in: -40...0, step: 1)
                    }
                    labelled("Hold", value: "\(Int(model.duckHoldMs)) ms") {
                        Slider(value: $model.duckHoldMs, in: 100...1200, step: 10)
                    }
                    .help("How long ducking stays engaged after the priority app goes quiet. Bridges the gaps between words.")
                } else {
                    labelled("Turn down", value: "\(Int(DuckPercent.percent(forDepth: model.duckDepthDb).rounded()))%") {
                        Slider(value: Binding(get: { DuckPercent.percent(forDepth: model.duckDepthDb) },
                                              set: { model.duckDepthDb = DuckPercent.depth(forPercent: $0) }),
                               in: 0...100)
                    }
                    .help("How much quieter everything else gets while the starred app is making sound. 100% silences them.")
                }
            }
            .padding(.leading, 16)
        }
    }

    private var memoryLabel: String {
        let seconds = model.autoMemory ? model.snapshot.autoMemorySeconds : model.memorySeconds
        return seconds >= 90 ? String(format: "%.1f min", seconds / 60) : "\(Int(seconds.rounded())) s"
    }

    private func labelled<Content: View>(_ label: String, value: String, @ViewBuilder _ content: () -> Content) -> some View {
        HStack {
            Text(label).frame(width: 76, alignment: .leading)
            content()
            Text(value).monospacedDigit().font(.caption).frame(width: 64, alignment: .trailing)
        }
    }
}

/// Application icons, cached by path.
enum AppIcons {
    private static var cache: [String: NSImage] = [:]

    static func icon(for path: String) -> NSImage {
        if let cached = cache[path] { return cached }
        let image = path.isEmpty
            ? NSWorkspace.shared.icon(for: .application)
            : NSWorkspace.shared.icon(forFile: path)
        cache[path] = image
        return image
    }
}
