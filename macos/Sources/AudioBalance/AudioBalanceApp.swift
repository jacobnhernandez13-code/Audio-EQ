import AppKit
import AudioBalanceCore
import SwiftUI

/// A menu-bar program (no Dock icon, LSUIElement in Info.plist): the macOS counterpart of
/// the Windows tray icon and its panel.
@main
struct AudioBalanceApp: App {
    @NSApplicationDelegateAdaptor(AppDelegate.self) private var delegate

    var body: some Scene {
        MenuBarExtra {
            PanelView().environmentObject(delegate.model)
        } label: {
            MenuBarIcon(model: delegate.model)
        }
        .menuBarExtraStyle(.window)
    }
}

private struct MenuBarIcon: View {
    @ObservedObject var model: EngineModel

    var body: some View {
        Image(systemName: model.snapshot.bypassed ? "speaker.slash" : "slider.vertical.3")
    }
}

@MainActor
final class AppDelegate: NSObject, NSApplicationDelegate {
    let engine: AudioEngine
    let model: EngineModel

    override init() {
        let debug = CommandLine.arguments.contains("--debug")
        engine = AudioEngine(debug: debug)
        model = EngineModel(engine: engine)
        super.init()
    }

    func applicationDidFinishLaunching(_ notification: Notification) {
        // One copy at a time: two would tap the same applications twice.
        if let id = Bundle.main.bundleIdentifier {
            let others = NSRunningApplication.runningApplications(withBundleIdentifier: id)
                .filter { $0.processIdentifier != getpid() }
            if !others.isEmpty {
                NSApp.terminate(nil)
                return
            }
        }

        engine.start()
    }

    func applicationWillTerminate(_ notification: Notification) {
        // Removing the taps is what hands every application back to the system. A crash
        // does the same (the taps die with the process), but a clean exit also saves what
        // each application learned.
        engine.stop()
    }
}
