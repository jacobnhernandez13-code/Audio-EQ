# AudioBalance for macOS

The macOS port of AudioBalance: a menu-bar program that controls how loud each
application is. It has the same features as the Windows program: per-app volume with real
boost above 100%, auto-balance, priority ducking, levelling and calibration. Everything
for the Mac lives in this folder. The Windows program in `../src` is unchanged.

**Requires macOS 14.2 or later.** Building it needs Xcode 15.2 or later.

## Build

```
macos/scripts/build-app.sh               # this Mac's architecture
macos/scripts/build-app.sh --universal   # Apple silicon and Intel
```

This produces `macos/build/AudioBalance.app` and a zip of it. The version is read from
`../Directory.Build.props`, the same place the Windows installer reads it from.

To work on it in Xcode, open `macos/Package.swift`. To run the tests:

```
cd macos && swift test           # measurement, balancing, ducking, settings
make -C macos/Tests/dsp          # the real-time mixer (runs on Linux too)
```

## Install and first run

Drag `AudioBalance.app` to `/Applications` and open it. It is signed ad hoc, not with a
developer certificate, so on a Mac other than the one that built it, open it the first
time with right-click › **Open**.

macOS then asks whether AudioBalance may record the computer's audio. **Allow it.**
AudioBalance needs this to take each application's sound and play it back at its new
level. Nothing is recorded or kept. If you refuse, AudioBalance notices within about ten
seconds and steps aside, and every application plays normally. You can change your answer
later under System Settings › Privacy & Security › **Screen & System Audio Recording**,
then press **Resume** in the panel.

## Use

Click the slider icon in the menu bar. The panel works like the Windows one:

- **Master**: the system volume of your output.
- **Slider per application**: 0 to 200%. Snaps at 25, 50, 100, 125 and 150%.
- **Star**: makes that application the priority. Everything else ducks while it is making
  sound.
- **Never duck**: keeps an application at its level while others duck.
- **Auto-balance loudness**: evens every application out.
- **Hold every sound to one level**: levelling. The **Volume** slider under it sets how
  loud the levelled result is.
- **Calibrate preferred loudness**: run this once. It finds your listening volume.
- **Advanced**: shows the numbers behind all of the above.
- **Bypass**: every application plays directly, as if AudioBalance were not running.
- **⋯ › Quit**.

Unlike on Windows, nothing else needs installing. Boost and levelling work out of the
box; Equalizer APO and LoudMax have no part in the Mac version.

## Where things are

| | |
|---|---|
| Settings | `~/Library/Application Support/AudioBalance/config.json` (plain JSON, hand-editable) |
| Log | `~/Library/Application Support/AudioBalance/engine.log`, set aside as `engine.old.log` past 2 MB |
| Start at login | System Settings › General › Login Items (the panel's checkbox sets it) |

Start the program with `--debug`, or set `"DebugLogging": true`, to get a line every ten
seconds per application showing what it measured and what it was given:

```
/Applications/AudioBalance.app/Contents/MacOS/AudioBalance --debug
```

## How it differs from Windows, and why

The Windows design rests on one idea: *the audio never passes through the program*. Every
feature ends as a volume written to Windows' per-application mixer, or as a line in
Equalizer APO's configuration. macOS has neither of those, so that idea cannot carry
over:

- There is no per-application volume to write to.
- There is no system effect slot that an unsigned program can install into.

The only supported way to change how loud one application is on a Mac is to take its
audio and play it yourself. macOS 14.2 added **process taps** for exactly this.

So on macOS, each application's audio is tapped and muted at the source. One private
aggregate device carries every tap plus the real output, and a real-time mixer (C, in
`Sources/ABDSP`) plays them back:

```
 application A --tap (muted at source)--[gain A]--[A's limiter*]--+
 application B --tap (muted at source)--[gain B]--[B's limiter*]--+--[mix limiter*]--[trim*]--[safety limiter]--> output --> master volume
 application C --tap (muted at source)--[gain C]--[C's limiter*]--+                                             |
        |                                                                                                       |
        +--> loudness meter (raw, before our gain)                                       output meter <---------+
                 |
                 +--> auto-balance, ducking, riding (Swift, every 50 ms) --> gains, ceilings, trim

 * only while levelling is on. They stay in the path either way, so the delay never changes.
```

The Windows design doc lists the costs that ruled out this shape on Windows. Here is how
each one comes out on macOS:

| Cost on Windows | On macOS |
|---|---|
| 40-60 ms of added delay | One I/O cycle of the aggregate device, plus about 6 ms of limiter look-ahead |
| Doubled audio when a session escaped the mute | Cannot happen: the system mutes a tapped application, not us |
| A crash could leave applications silent | Cannot happen: taps belong to our process and vanish with it |
| Exclusive-mode applications bypassed it | macOS has no exclusive mode that skips the system mixer |

The same shape also simplifies a lot:

- Boost above 100% is just gain. There's no preamp, and no lowering of every other
  application to make room.
- The two LoudMax instances become two of our own look-ahead limiters: one per
  application before the mix, and one on the mix itself. Their settings match the
  Windows ones: +30 dB of drive into a 0 dBFS ceiling, and per-application ceilings 8 dB
  above the -16 LUFS level everything is held to.
- Measurement is taken before our own gain, so nothing has to be divided back out.
- The crash journal and the "left at 6%" bookkeeping are gone, because the program never
  changes an application's own volume.

The control logic was ported line for line from the Windows engine: the BS.1770 meter,
auto-balance and its rules, passage riding, the 1.0.4 ceiling rules, the ducker's gate,
the automatic memory window, the output trim and calibration. The comments in the C# code
still explain every rule, and the Swift code points to them rather than repeating them.

| Windows file | macOS file |
|---|---|
| `Audio/LoudnessMeter.cs` | `Sources/AudioBalanceCore/LoudnessMeter.swift` |
| `Audio/Equalizer.cs` | `Sources/AudioBalanceCore/Equalizer.swift` |
| `Audio/Ducker.cs` | `Sources/AudioBalanceCore/Ducker.swift` |
| `Configuration.cs`, `AppClassifier.cs`, `CalibrationSignal.cs` | same names in `Sources/AudioBalanceCore` |
| `AudioEngine.cs` (policies) | `Sources/AudioBalanceCore/Policies.swift` |
| `AudioEngine.cs` (orchestration) | `Sources/AudioBalance/Engine/AudioEngine.swift` |
| `SessionMonitor.cs`, `ProcessTree.cs` | `Sources/AudioBalance/Engine/ProcessCatalog.swift` |
| `ProcessCaptureStream.cs`, `EqualizerApoPreamp.cs` | `Sources/AudioBalance/Engine/TapMixer.swift` and `Sources/ABDSP` |
| `DeviceWatcher.cs`, master volume | `Sources/AudioBalance/Engine/CoreAudioSupport.swift` |
| `PopupWindow.xaml`, `CalibrationWindow.xaml` | `Sources/AudioBalance/UI` |
| `StartupRegistration.cs` | `LoginItem` in `UI/EngineModel.swift` (SMAppService) |
| `VolumeJournal.cs` | not needed (see above) |

### What makes an application

An application is one panel row and one tap. To decide which application a process
belongs to, AudioBalance checks these in order:

1. the outermost `.app` bundle the process lives in, which groups Chrome's, Discord's and
   Spotify's helper processes under their application;
2. the nearest parent process that is a regular application;
3. a running application whose bundle id this process's bundle id extends.

Otherwise the process counts as an application of its own. Profiles are keyed by bundle
identifier, so they survive updates. On Windows they were keyed by executable path, and
Discord started a fresh profile on every update.

An application appears once it has played something. Core Audio lists many system
processes that hold audio open without ever making a sound.

## Known limits

- **Not yet run on a Mac.** The port was written on Linux, where the C mixer was built and
  tested (`Tests/dsp`) but the Swift code could not be compiled. Expect a round of
  compile fixes in Xcode before the first run. After that, the first thing to check is the
  `Mixing N application(s) ... matched by ...` line in the log. It says how each tap's
  stream was matched to its application. If applications ever get each other's volume,
  that matching is the cause.
- **Starting or quitting an application rebuilds the aggregate device**, which causes a
  gap of a fraction of a second in everything being played. Taps are created muted rather
  than muted-while-read, so this is a short silence, never a burst at the raw level.
- **A new application is at its own volume for up to a second** before it is first seen,
  as on Windows.
- **Safari's audio comes from a shared WebKit process**, so it appears as "Safari and web
  views". Every app that plays web content shares that row.
- **Everything is played on the default output.** An application set to play on a
  different device is moved to the default one while it is tapped.
- **Up to 64 applications** at once. Any beyond that are left alone.
- **Not signed with a developer certificate.** See Install.
