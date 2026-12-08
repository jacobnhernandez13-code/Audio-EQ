// swift-tools-version:5.9
//
// AudioBalance for macOS. Build with scripts/build-app.sh, which also makes the .app
// bundle the system needs before it will let the program hear other applications.

import PackageDescription

let package = Package(
    name: "AudioBalance",
    // 14.2 is the first macOS with Core Audio process taps, which the whole port rests on.
    platforms: [.macOS("14.2")],
    targets: [
        // The real-time mixer, in C: it runs on Core Audio's I/O thread. See ABDSP.h.
        .target(
            name: "ABDSP",
            path: "Sources/ABDSP",
            linkerSettings: [.linkedFramework("CoreAudio")]
        ),
        // Measurement, balancing, ducking, settings: no Apple frameworks beyond Foundation,
        // so it is tested on its own.
        .target(
            name: "AudioBalanceCore",
            path: "Sources/AudioBalanceCore"
        ),
        .executableTarget(
            name: "AudioBalance",
            dependencies: ["ABDSP", "AudioBalanceCore"],
            path: "Sources/AudioBalance",
            linkerSettings: [
                .linkedFramework("CoreAudio"),
                .linkedFramework("AppKit"),
                .linkedFramework("ServiceManagement")
            ]
        ),
        .testTarget(
            name: "AudioBalanceCoreTests",
            dependencies: ["AudioBalanceCore"],
            path: "Tests/AudioBalanceCoreTests"
        )
    ],
    cLanguageStandard: .c11
)
