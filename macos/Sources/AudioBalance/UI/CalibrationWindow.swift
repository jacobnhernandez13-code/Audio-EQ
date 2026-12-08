import AppKit
import AudioBalanceCore
import SwiftUI

/// Loudness calibration. The same three steps as CalibrationWindow.xaml.cs: raise the
/// volume until the reference is too loud, lower it until too quiet, and accept the
/// midpoint (geometric, since loudness is heard logarithmically).
///
/// Every way out - Done, Cancel, the close button, Command-W - puts the applications and
/// the engine back as they were; only Done keeps anything, and only Cancel or closing
/// puts the volume back too.
enum CalibrationWindow {
    @MainActor
    static func make(model: EngineModel, onClose: @escaping () -> Void) -> NSWindow {
        let controller = CalibrationController(model: model)
        let window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 420, height: 260),
                              styleMask: [.titled, .closable], backing: .buffered, defer: false)
        window.title = "Calibrate preferred loudness"
        window.isReleasedWhenClosed = false
        window.center()
        window.contentView = NSHostingView(rootView: CalibrationView(controller: controller))
        controller.window = window

        let delegate = CalibrationWindowDelegate(controller: controller, onClose: onClose)
        window.delegate = delegate
        // The window holds its delegate only weakly; keep it alive as long as the window.
        objc_setAssociatedObject(window, &CalibrationWindowDelegate.key, delegate, .OBJC_ASSOCIATION_RETAIN)

        controller.start()
        return window
    }
}

private final class CalibrationWindowDelegate: NSObject, NSWindowDelegate {
    static var key = 0
    let controller: CalibrationController
    let onClose: () -> Void

    init(controller: CalibrationController, onClose: @escaping () -> Void) {
        self.controller = controller
        self.onClose = onClose
    }

    func windowWillClose(_ notification: Notification) {
        Task { @MainActor in
            controller.abandon()
            onClose()
        }
    }
}

@MainActor
final class CalibrationController: ObservableObject {
    private let model: EngineModel
    weak var window: NSWindow?

    @Published var volume: Double = 0.4 { didSet { model.engine.masterVolume = volume } }
    @Published private(set) var step = 0
    @Published private(set) var failed = false

    private var loudBound = 0.0
    private var quietBound = 0.0
    private let originalVolume: Double
    private var finished = false

    /// Where the slider starts: low enough that nobody is startled.
    private static let startingVolume = 0.4

    init(model: EngineModel) {
        self.model = model
        originalVolume = model.engine.masterVolume
    }

    func start() {
        guard model.engine.beginCalibration() else {
            failed = true
            finished = true
            return
        }
        volume = Self.startingVolume
    }

    func advance() {
        switch step {
        case 0:
            loudBound = volume
            step = 1
        case 1:
            quietBound = volume
            step = 2
            volume = min(max((loudBound * quietBound).squareRoot(), 0.02), 1)
        default:
            finish()
        }
    }

    func finish() {
        guard !finished else { return }
        finished = true
        model.engine.endCalibration(keep: true, chosenVolume: volume)
        model.levellingOutputGain = 1
        window?.close()
    }

    func cancel() {
        abandon()
        window?.close()
    }

    func abandon() {
        guard !finished else { return }
        finished = true
        model.engine.endCalibration(keep: false, chosenVolume: originalVolume)
        model.engine.masterVolume = originalVolume
    }

    var instructions: String {
        if failed { return "The calibration phrase could not be played - AudioBalance is not running audio right now. Close this window and check the panel." }
        switch step {
        case 0:
            return "You'll hear a short repeating phrase at a fixed loudness, with everything else muted. The slider is your system volume.\n\nRaise it until it is clearly too loud - not painful, just past where you would want to listen. Then press Too loud."
        case 1:
            return "Now lower it until it is clearly too quiet - still audible, but below where you would want to listen. Then press Too quiet."
        default:
            return "This is halfway between your two limits, which is where you are most likely to be comfortable.\n\nAdjust if you want, then press Done."
        }
    }

    var hint: String {
        switch step {
        case 0: return "Finding your upper limit."
        case 1: return "Finding your lower limit."
        default: return "Your volume stays here, and levelled audio is held at this loudness."
        }
    }

    var nextTitle: String { ["Too loud", "Too quiet", "Done"][min(step, 2)] }
}

struct CalibrationView: View {
    @ObservedObject var controller: CalibrationController

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            Text(controller.instructions).fixedSize(horizontal: false, vertical: true)

            HStack {
                Slider(value: $controller.volume, in: 0.02...1)
                Text("\(Int((controller.volume * 100).rounded()))%").monospacedDigit().frame(width: 44, alignment: .trailing)
            }
            .disabled(controller.failed)

            Text(controller.hint).font(.caption).foregroundStyle(.secondary)

            HStack {
                Spacer()
                Button("Cancel") { controller.cancel() }.keyboardShortcut(.cancelAction)
                Button(controller.nextTitle) { controller.advance() }
                    .keyboardShortcut(.defaultAction)
                    .disabled(controller.failed)
            }
        }
        .padding(20)
        .frame(width: 420)
    }
}
