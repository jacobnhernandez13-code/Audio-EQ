#!/bin/bash
# Builds AudioBalance.app and a zip of it.
#
#     macos/scripts/build-app.sh            # release build for this Mac's architecture
#     macos/scripts/build-app.sh --universal  # Apple silicon and Intel in one app
#
# Needs Xcode 15.2 or later (the macOS 14.2 SDK, which has process taps).
#
# The result is signed "ad hoc" - with no developer identity. That is enough for macOS to
# remember the audio-capture permission for it. It is not enough for Gatekeeper on
# another Mac, where the first launch has to be through right-click > Open (or System
# Settings > Privacy & Security > Open Anyway). The proper fix, as on Windows, is a real
# signature: a Developer ID certificate and notarisation.
set -euo pipefail

cd "$(dirname "$0")/.."

# The version comes from the same place as the Windows build's.
VERSION=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' ../Directory.Build.props | head -1)
VERSION=${VERSION:-0.0.0}

ARCHS=(--arch "$(uname -m)")
if [[ "${1:-}" == "--universal" ]]; then ARCHS=(--arch arm64 --arch x86_64); fi

echo "Building AudioBalance $VERSION..."
swift build -c release "${ARCHS[@]}"
BIN_DIR=$(swift build -c release "${ARCHS[@]}" --show-bin-path)

APP=build/AudioBalance.app
rm -rf "$APP"
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"

cp "$BIN_DIR/AudioBalance" "$APP/Contents/MacOS/AudioBalance"
sed "s/__VERSION__/$VERSION/g" Resources/Info.plist > "$APP/Contents/Info.plist"

# Hardened runtime on, so the same bundle can later be notarised unchanged.
codesign --force --options runtime --sign - "$APP"
codesign --verify --strict "$APP"

(cd build && rm -f "AudioBalance-$VERSION.zip" && ditto -c -k --keepParent AudioBalance.app "AudioBalance-$VERSION.zip")

echo
echo "Built $APP and build/AudioBalance-$VERSION.zip"
echo "Install: drag AudioBalance.app to /Applications and open it."
