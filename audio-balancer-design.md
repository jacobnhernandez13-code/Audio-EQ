# AudioBalance - design

*Rewritten 25 November 2026 to describe the program as it is. The previous version of
this document described several designs that were later abandoned; it is kept in the
backup folder `Projects\AudioBalance-backup-2026-11-25` for anyone who wants the full
blow-by-blow. What was tried and dropped is summarised in section 8, because knowing why
something is NOT here is as useful as knowing why something is.*

## 1. What it is

A Windows 11 tray program that controls how loud each application is.

- **Per-app volume**, 0-200%. Below 100% it cuts; above 100% it genuinely boosts.
- **Auto-balance**. Measures how loud each application actually sounds and evens them
  out, so a call and a video sit at the same level.
- **Priority ducking**. Star one application; while it is making sound, everything else
  drops.
- **Hold every sound to one level** ("levelling"). Quiet passages are lifted, loud ones
  pulled down, and individual loud sounds are caught before they get through.
- **Calibration**. Finds the listening volume you like and records how loud that is, so
  levelled audio lands on it.

It lives in the notification area. The only window is a panel that opens above the tray
icon.

## 2. The one idea everything rests on

**The audio never passes through this program.** Every feature ends up as a volume written
to Windows' own per-application mixer, or as a line in Equalizer APO's configuration.
That is why nothing here adds delay, nothing can double the audio, and a crash cannot
leave you with silence that needs un-muting.

It was not always so. The first version captured every application, mixed the streams
itself and played the result. It worked, and it cost 40-60 ms of latency on everything,
doubled the audio whenever one session escaped the mute, and could not handle
exclusive-mode applications. All of that to gain one feature (boost), which now comes
from somewhere else.

The price of the current design is that Windows' per-application volume can only turn
things DOWN. Everything that needs "up" - boost, lifting a quiet application, levelling -
depends on Equalizer APO (section 5).

## 3. How sound flows

```
 application A --[Windows volume A]--[own limiter*]--+
 application B --[Windows volume B]--[own limiter*]--+--> Windows mixer --> Equalizer APO --> master volume --> ears
 application C --[Windows volume C]--[own limiter*]--+                      |
        |                                                                   +-- Preamp        (boost)
        | (copy, measurement only,                                          +-- LoudMax       (levelling)
        |  taken after the limiter)                                         +-- trim Preamp   (calibrated loudness)
        v                                                                   |
   loudness meter                                                           v
        |                                                           output meter (copy, measurement only)
        +--> auto-balance, ducking, riding                                  |
                    |                                                       +--> steers the trim
                    +--> writes the Windows volumes

 * only while levelling is on. Also Equalizer APO, in its "pre-mix" stage - see 4.4.
```

Two kinds of measurement, both taken from copies that are never played back:

- **Per application**, by process loopback capture. This is what auto-balance, ducking
  and riding work from. It is captured AFTER the application's Windows volume, so the
  volume we applied is divided back out before measuring - otherwise the program would
  measure its own correction and walk every application to silence. It is also captured
  after the application's own limiter (measured on 28 Nov 2026, see 4.4), so an overshoot
  is measured as it is heard rather than as the application sent it.
- **The whole output**, by loopback of the output device. This is after Equalizer APO and
  before the master volume, both verified by experiment: a -10 dB change in Equalizer APO
  moved the reading 9.5 dB, and dropping the master volume from 32% to 8% moved it 0.2 dB.

Loudness is measured to ITU-R BS.1770 (K-weighted, 400 ms blocks, gated), in LUFS - the
scale broadcasters use, which tracks how loud something sounds rather than how large the
waveform is.

## 4. The features, one at a time

### 4.1 Per-app volume and boost

Each application has three independent multipliers, and its volume is their product:

| Multiplier | Owned by | Range |
|---|---|---|
| User gain | the slider | 0 to 2 (0-200%) |
| Equalization gain | auto-balance / riding | up to +30 dB while levelling, otherwise +/-12 dB |
| Duck gain | the ducker | 0 to 1 |

Three numbers rather than one so that nothing overwrites anything else: pulling a slider
down moves you down *from* whatever auto-balance decided, and auto-balance keeps working
underneath.

**Boost.** Windows has no volume above 100%. To put one application at 200%, Equalizer
APO's preamp is raised 6 dB and every OTHER application's Windows volume is lowered 6 dB.
The boosted one is genuinely louder; the rest sound exactly as they did, though their
numbers in the Windows mixer move. Without Equalizer APO, sliders simply stop at 100%.

### 4.2 Auto-balance

Every application is corrected toward one fixed internal loudness, -16 LUFS. One that
measures -10 is turned down 6 dB; one that measures -22 is turned up 6 dB (if boost is
available - otherwise it can only cut).

It moves slowly on purpose: about 1 dB a second, ignores differences under 1 dB, rises
more slowly than it falls, and does nothing while an application is silent. The aim is
that you never hear it working.

How far back it "remembers" each application is chosen automatically from what the
application is playing and what kind of application it is - short for speech and games,
long for music - and can be pinned per application with the memory button.

There is deliberately no loudness target to set. There used to be one, in LUFS, alongside
the Windows volume, and the two multiplied: changing either changed how loud things were,
so neither meant anything on its own. Now balancing makes applications EQUAL, and how loud
"equal" is is simply the Windows volume. The **Master** bar at the top of the panel is the
Windows volume. (Until 1.0.3 it was a slider called Level under Settings, shown only in
Advanced mode. It was moved, not copied: it is the control used most, and two sliders
for one value is one more thing to wonder about.)

### 4.3 Priority ducking

Star an application. While it is audibly making sound (above -45 dBFS, with hysteresis
down to -55), every other application is lowered by the chosen amount. It reacts in about
80 ms, holds for 350 ms after the sound stops so it does not pump between words, and
releases over 400 ms. Applications marked "Never duck" keep their level.

With nothing starred, nothing is ever ducked - that is a hard rule in the code, not a
side effect of the timing.

### 4.4 Hold every sound to one level

"Every sound the same volume" needs two stages, because sounds differ on two timescales:

- **Slow: whole passages.** A quiet scene after a loud one, a game's menu against its
  gameplay. Handled by *passage riding*: auto-balance switched to an 8-second memory,
  allowed to move +/-30 dB, rising nearly as fast as it falls. It turns each application
  up and down over a few seconds.
- **Fast: individual sounds.** A gunshot, a door slam. No volume control can react in
  time (about 100 ms, by which point the sound has been heard). Handled by **LoudMax**, a
  look-ahead limiter running inside Equalizer APO on the finished mix, which holds each
  peak down before it arrives. Its look-ahead is a few milliseconds.

While levelling is on, the preamp is held at a fixed +24 dB and every application's
Windows volume is scaled down to match (an ordinary one sits at about 6%). Fixed, rather
than following demand, because every change to the preamp rewrites Equalizer APO's
configuration and makes it reload, and doing that ten times a second was audible as the
sound jumping around. With it fixed, all the movement happens through Windows volumes,
which Windows applies smoothly.

Riding deliberately holds still in two situations: when an application is silent, and
when its sound is falling away fast (the last few seconds more than 8 LU below its recent
level). The second is what stops it pumping up the tail of every song and video.

After LoudMax, a **trim** brings the result to the calibrated loudness. An output meter
measures what actually came out and nudges the trim (at most 0.3 dB a second, ignoring
errors under 1 dB) until it matches. If the output is ever 4 dB or more too loud, it
comes down fast - 6 dB a second - because that is a problem now, not a trim to make
gradually. The "Volume" slider under the levelling checkbox offsets that target.

The honest cost of levelling this hard: music loses punch, and quiet scenes come up with
their background noise. That is inherent in making everything the same volume.

#### A limiter for each application (added in 1.0.3)

**The fault.** With levelling on and ducking off, a loud sound in one application made
the others drop out for a moment. Nothing was ducking them. LoudMax works on the finished
mix, and a limiter can only turn its whole input down: when the game's bang arrived 12 dB
over everything else, LoudMax turned the mix down 12 dB to fit it, and the music and the
call went down 12 dB with it.

**The fix.** Equalizer APO runs twice: on the finished mix ("post-mix", where everything
of ours used to live) and on each application's own stream before mixing ("pre-mix"). A
second LoudMax in the pre-mix stage is a separate limiter per application. The bang is
caught inside the game's stream, and the mix limiter never sees it.

**What had to be measured first**, because nothing documents it. A 1 kHz tone at
-12 dBFS, a limiter in the pre-mix stage, the tone's application at 100% and then 25%:

| | 100% volume | 25% volume |
|---|---|---|
| Without the limiter: application / output | -12.3 / -37.3 | -24.3 / -49.1 |
| With it: application / output | -0.4 / -25.3 | -0.4 / -25.3 |

Two facts come out of that. Windows applies an application's volume BEFORE the pre-mix
stage (the limiter undid the volume change completely). And the per-application capture
is taken AFTER it (it read the limited level).

**Why it is not the obvious design.** The obvious design is to give each application a
full-strength limiter and pin every one of them to the ceiling on its own. That would
remove the fault entirely. It would also remove the sliders, ducking and auto-balance:
with the volume applied before the limiter, turning an application down just feeds its
limiter less, and the limiter makes it straight back up. There is no per-application
volume after that point to use instead.

So the per-application limiter does not lift anything. It has no gain of its own - it is
a ceiling and nothing else - set 8 dB above the level every application is being held
to. Underneath it an application's volume works exactly as before. The lifting of quiet
sounds is still done on the mix, where it was. Being gain-neutral also means a stream
Windows does not send through the pre-mix stage (raw or exclusive-mode audio) is merely
not caught, rather than coming out at the wrong level.

**Why 8 dB.** It is a peak ceiling over a loudness target, and ordinary speech and music
have peaks 8 to 14 dB above their loudness. Higher, and a bang gets through and the fault
is back. Lower, and ordinary sound cannot reach the target because its own peaks hit the
ceiling first. The ceiling rises with the highest volume slider, so an application set to
150% is not flattened back to 100%.

**One thing it forced.** Because the meter now hears each application after its limiter,
turning an application up stops making it measure louder once it is on the ceiling. Left
alone, riding reads that as "still too quiet" and climbs to the end of its range. So each
capture keeps count of how much of the application's LOUD sound (packets within 12 dB of
the ceiling) is on the ceiling, and riding obeys two rules from it:

- at four fifths or more, the application is not turned up any further;
- at 95% or more, with the loudness not asking for a cut, it is eased back at 3 dB a
  second until it is under that again.

Four fifths is a lot on purpose. The ceiling is a peak level and the target is a
loudness, and a voice has peaks far above its loudness, so for a voice to be as loud as a
piece of music most of its syllables have to lean on the ceiling.

**What went wrong in 1.0.3**, which shipped with only the first rule and a different
count. It counted every packet within 30 dB of the ceiling and stopped at one half. On
the machine this was written for, within the hour, Discord was at +23 dB - the end of
riding's range - with every word flat against its limiter, while the count read 15%. The
gain had lifted the breaths and pauses between words into "within 30 dB", and there are
far more of those than loud syllables: the more an application was over-driven, the
lower the count went. It was found by reading the debug log of the installed program on
real applications; the tone rig could not have shown it, because a steady tone has no
quiet packets to dilute anything. Counting only loud packets, and the second rule, are
1.0.4.

**Measured result** (`tools/LevellingProbe/run.ps1`, which runs the real engine against
two tone players and reads the output; both runs with the same build, only this switched):
application B a steady tone, application A a quiet tone with a 200 ms burst 20 dB louder
every 6 seconds.

| | B pushed down by A's burst |
|---|---|
| Mix limiter only (before) | 12.2 dB, every burst |
| With the per-application limiter | 5.0 dB |

5 dB is the worst case, not the typical one. Steady tones have peaks only 3 dB above
their loudness, which leaves the burst 5 dB of room under an 8 dB ceiling. Speech, games
and most music already have their ordinary peaks at the ceiling, so a burst adds little
or nothing on top.

That last part is half measured. With 1.0.3 installed and Discord, Minecraft and Photos
playing, the debug log showed each one's loudest sample at exactly -32.0 dBFS - the
ceiling - so all three do pass through the pre-mix stage, and their ordinary peaks are
already on it (Minecraft for about 31% of its sound, Discord about 10%). What has not
been measured on real programmes is the push-down itself; the rig can only separate two
tones.

It costs one more pass through LoudMax, so about a millisecond more look-ahead. It can
be switched off with `"PerAppLimiter": false` in `config.json`; there is no control for
it in the panel because there is no reason to want the fault back.

### 4.5 Calibration

Plays a short phrase at a fixed loudness with every other application silenced and all
processing bypassed. The slider is the real Windows volume. You find "too loud", then
"too quiet", and are offered the midpoint. Two things are kept: the volume you settled
on, and the loudness the phrase measured at the output - which becomes the level that
levelling holds everything at. It is measured rather than assumed because the phrase
reaches the output through your own Equalizer APO settings as well as ours.

Every way out of the calibration window puts the applications, the engine and (if you
cancelled) the volume back as they were.

## 5. What it depends on

| | What | Needed for | Licence |
|---|---|---|---|
| **Equalizer APO** (Jonas Thedering) | A system audio effect | Boost, lifting quiet apps, levelling | GPLv2 |
| **LoudMax** (Thomas Mundt) | A limiter plugin loaded by Equalizer APO | Levelling | Freeware; "may not be distributed without explicit permission" |

Neither is shipped with AudioBalance, because neither is ours to hand out. The installer
includes `Setup-BoostAndLevelling.ps1`, which downloads each from its own maker, checks
the download against a known hash, and runs the maker's own installer.

**Equalizer APO is attached per output device, and that attachment can silently
disappear.** Its Device Selector keeps a list of devices; Windows gives a device a new
identity whenever its driver is reinstalled or updated, which drops it off the list. The
program checks this every time it binds to an output device (the registry key
`HKLM\SOFTWARE\EqualizerAPO\Child APOs\{device guid}`), and if Equalizer APO is not on
the device in use it switches boost and levelling off and says so in the panel, with a
link that opens the Device Selector.

Our settings go in our own file, `config\AudioBalance.txt`, pulled in by one `Include:`
line added to Equalizer APO's `config.txt`. Nothing else of yours is touched. On exit and
on bypass that file is reset to a flat 0 dB.

Without Equalizer APO everything else still works: sliders to 100%, auto-balance by
cutting only, ducking.

## 6. Where things are

**Source** (`src\`)

| Project | File | What it does |
|---|---|---|
| Engine | `AudioEngine.cs` | Orchestrates everything: finds applications once a second, recomputes gains every 50 ms, writes volumes, runs the output trim |
| | `EqualizerApoPreamp.cs` | Finds Equalizer APO, checks it is on the device in use, writes our config file |
| | `Audio\SessionMonitor.cs` | Lists applications with audio sessions; reads and writes their Windows volumes |
| | `Audio\ProcessCaptureStream.cs` | Measurement-only capture of one application, or of the whole output |
| | `Audio\LoudnessMeter.cs` | BS.1770 loudness over a rolling window |
| | `Audio\Equalizer.cs` | Auto-balance and passage riding: turns measurements into gains |
| | `Audio\Ducker.cs` | Priority ducking gate and envelope |
| | `Audio\VolumeJournal.cs` | Records each application's original volume so a crash cannot leave it changed |
| | `Audio\DeviceWatcher.cs` | Notices when the output device changes |
| | `AppClassifier.cs` | Guesses call / music / game / video, to seed sensible defaults once |
| | `Configuration.cs` | Settings and per-application profiles, as JSON |
| | `CalibrationSignal.cs` | Generates the calibration phrase |
| | `Interop\*` | Hand-written Windows audio interop; no third-party packages |
| App | `App.xaml.cs` | Start-up, tray icon, single-instance guard |
| | `PopupWindow.xaml(.cs)` | The panel |
| | `CalibrationWindow.xaml(.cs)` | Calibration |
| | `StartupRegistration.cs` | The "Start with Windows" registry entry |
| Harness | `Program.cs` | Console test rig for the engine |

**Installer** (`installer\`): `AudioBalance.wxs` (WiX 5), `build.ps1` (publishes and
builds the MSI), `Setup-BoostAndLevelling.ps1` (fetches Equalizer APO and LoudMax). The
version is set once, in `Directory.Build.props`.

**On your machine**

| | |
|---|---|
| Program | `%LOCALAPPDATA%\Programs\AudioBalance` |
| Settings | `%APPDATA%\AudioBalance\config.json` (plain JSON, hand-editable) |
| Log | `%APPDATA%\AudioBalance\engine.log`, set aside as `engine.old.log` past 2 MB |
| Crash journal | `%APPDATA%\AudioBalance\volume-journal.json` |
| Start with Windows | `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`, value `AudioBalance` |
| Our Equalizer APO settings | `C:\Program Files\EqualizerAPO\config\AudioBalance.txt` |

The log is at Info level. Start the program with `--debug`, or set `"DebugLogging": true`
in `config.json`, for a line every ten seconds per application showing what it measured
and what it applied - which is the first thing to look at when something sounds wrong.

## 7. Building and releasing

```
dotnet build -c Debug                                             # develop
powershell -ExecutionPolicy Bypass -File installer\build.ps1      # make the installer
```

Needs the .NET 8 SDK and, for the installer, WiX
(`dotnet tool install --global wix --version 5.0.2`). The installer is per-user, needs no
administrator rights, and contains the .NET runtime, so it works on a machine with
nothing installed. Raise `<Version>` in `Directory.Build.props` before building a new
one, or Windows Installer will treat it as already installed.

**Smart App Control.** A clean Windows 11 install has Smart App Control switched on, and
it blocks unsigned programs it is not confident about. Nothing here is signed - a
code-signing certificate costs money every year - so this is the single biggest risk to
the program working at all, and it is worth understanding exactly how it behaves:

- It judges **each file separately, by its exact contents**: `AudioBalance.exe`,
  `AudioBalance.dll` and `AudioBalance.Engine.dll` each get their own verdict.
- The verdict is not predictable. Of six release builds made on 25 November 2026, three
  had one file blocked - a different file each time - and near-identical rebuilds passed.
- A blocked file stayed blocked each time it was retried over the next few minutes.
- A file that has passed keeps passing, including when copied or installed elsewhere.

Three things in the build follow from that:

1. **Version numbers stamped inside the files are pinned** (`Directory.Build.props`), so a
   file only becomes "new" when its code changes. Going from 1.0.0 to 1.0.1 changed the
   stamp in `AudioBalance.exe`, whose code had not changed at all, and it was blocked.
2. **`build.ps1 -PublishOnly` publishes without packaging**, so the result can be started
   once from the `publish` folder before an installer is built from it.
3. **`build.ps1 -Salt <text>`** rebuilds `AudioBalance.dll` with one harmless difference,
   so that it is judged afresh. This is a stopgap and is labelled as one in the project
   file. 1.0.2 was built with `-Salt 1` because the unsalted build was blocked.

If a build is blocked the program now says so in a message box instead of dying silently.
The real fixes are a code-signing certificate, or switching Smart App Control off -
which Windows does not let you switch back on without resetting the PC.

**Upgrades overwrite every file** (`REINSTALLMODE=amus` in the installer). Windows
Installer normally skips a file whose stamped version has not gone up, which with pinned
versions would mean an upgrade silently kept the old code. Tested: installing 1.0.2 over
1.0.1 replaced the changed file and left all 244 in place.
**Running it from inside the Claude desktop app.** Anything Claude starts on the computer
runs inside that app's sandboxed view of your user profile. Settings and registry entries
written there are private to it and invisible to the rest of Windows. For two months that
is where this program's settings, its log and its "Start with Windows" entry went - so
the program you started yourself had none of the tuning, and "Start with Windows" had
never actually been registered. To run a copy that behaves as it will for you, start it
through Explorer (`explorer.exe <path to the shortcut>`) rather than directly.

## 8. What was tried and dropped, and why

| Tried | Why it went |
|---|---|
| Routing all audio through the program | 40-60 ms latency on everything, doubled audio, no exclusive mode |
| Shipping our own audio effect or driver | Needs Microsoft signing; Equalizer APO already is one |
| Boost by lowering everything else, with no preamp | One quiet application squashed the whole mix |
| A fast compressor built on volume writes | Volume control reacts in ~100 ms; the start of every sound had already been heard |
| Matching each app's loud end (95th percentile), headroom for dynamic material, a loud/quiet compromise, a peak-hold | All four were attempts to make one gain cope with sounds of very different loudness inside one application. It cannot. The limiter does that job properly |
| Look-ahead by muting the app and replaying it late | Capture is taken after the mute, so there was nothing to replay |
| Per-speaker balancing inside Discord | Needs Discord's approval for its RPC interface |
| A loudness target in LUFS beside the Windows volume | Two controls that multiplied; neither meant anything alone, and calibrating one was undone by the other |
| Calibration that inferred a target from where the volume ended up, or moved the volume to 100% | The answer depended on where the volume started and what else was playing, so it changed from day to day |
| Pink noise as the calibration signal | Unpleasant to listen to. Replaced by a short musical phrase |
| Strength and Ceiling sliders for the limiter | Neither had a second sensible setting. Ceiling only made things quieter; Strength only half-disabled the feature |
| A 5-second riding memory, and a preamp that followed demand | Followed the audio too closely and rewrote Equalizer APO's settings ten times a second; audible as the level jumping around |
| A full-strength limiter on each application, pinning each to the ceiling by itself | Not built. Windows applies an application's volume before the per-application stage, so the limiter would undo every slider, duck and balance correction. See 4.4 |

## 9. The November 2026 audit

A read-through of every file, with the program otherwise believed to be working. What it
found, most serious first. Each is explained again in a comment at the place it was fixed.

1. **Equalizer APO was no longer attached to the headphones, and the program did not
   know.** A driver update had given the device a new identity. Boost and levelling had
   been doing nothing since - and the program still turned every application DOWN to make
   room for a boost that never arrived (24 dB too quiet with levelling on). It now checks
   the device and falls back cleanly. *Re-attaching Equalizer APO needs the Device
   Selector and administrator rights; the panel links to it.*
2. **An application also controlled everything it had launched.** "Belongs to this
   application" was decided two different ways: the list of applications grouped
   processes running the same executable, but volume writes went to every process
   anywhere below the application in the process tree. A game is below Steam; Steam's
   web helper is below Steam. So Steam's row and the game's row both wrote the game's
   volume, twenty times a second, to two different values - a likely cause of games that
   were "still too loud or too quiet" and of levels jumping about. Volume reads had the
   same flaw and returned the loudest thing beneath an application instead of its own
   level. Both now use the same rule as the list. *Found by a live test that came out
   1.5 dB wrong; the same test now reads right to 0.1 dB.*
3. **This program's own audio session could be turned down, skewing every measurement.**
   A consequence of the previous one, and remembered by Windows afterwards. It is now
   kept at 100%.
4. **Applications that closed while turned down came back stuck quiet.** Windows
   remembers each application's volume. One that exited at 6% restarted at 6%, and that
   was then recorded as the level "the user had chosen" and restored on exit. Each
   application's own level and the level we left it at are now remembered separately.
5. **Loud applications dropped out of levelling entirely.** Measurement was skipped below
   5% applied volume, and levelling puts an ordinary application at about 6% - so anything
   2 dB louder than the target stopped being measured and froze. The floor is now 0.1%.
6. **Riding could lift by 12 dB, not the 24-30 it claimed.** A sanity clamp on the gain,
   set when 12 dB was the most anything could ask for, was never raised.
7. **Some applications could be listed but not controlled** (Game Bar, Photos). The fix
   that made them appear was applied to the listing and not to the volume read and write.
   Under levelling they sat at 100% while everything else was at 6%.
8. **Two copies of one program fought over a single slot** (two Minecraft instances):
   the volume was written to one per second, alternating. All instances are now tracked.
9. **Closing the calibration window with Alt+F4 left every application muted.**
10. **A start-up timer could be garbage-collected before it fired**, so the fix for
   "levelling does nothing until a slider is nudged" worked only by luck.
11. **The log had no limit** and debug logging was permanently on: 9 MB in a few evenings.
   It is now Info level, dated, and capped.
12. **Small volume changes were dropped at low levels**, making the level move in steps
    while levelling. The "has it moved enough to write" test is now relative.
13. **Two checkboxes reported the wrong state** while levelling was on, and the limiter's
    status said "needs LoudMax" whatever was actually missing.
14. **The environment repair for the start-up crash only handled an empty variable**, not
    the unexpanded `%SystemRoot%` text that can also be handed over.

Found the same day, by using it rather than by reading it:

15. **The panel's link to Equalizer APO's Device Selector opened it from the wrong
    folder**, and it died with "no Qt platform plugin could be initialized". The Device
    Selector looks for its Qt files relative to the folder it is started in. The link was
    written and never clicked before it shipped: the audit tested the engine through its
    log and never operated the panel. Fixed in 1.0.2, in the panel and in the setup
    script. The lesson is the obvious one - a button nobody pressed is not tested.

Also removed: the old loudness-target code, the unused device-listing code from the
look-ahead experiment, and a setting that was stored and never read.

## 10. Known limits

- **Boost and levelling need Equalizer APO on the output device in use.** One device at a
  time is fine; switch devices and the program rechecks.
- **Applications the program cannot or is told not to control are not scaled down** when
  the preamp goes up, so they get louder with it. The limiter still caps them at the same
  ceiling as everything else.
- **Passage riding reacts; it cannot look ahead.** There is a few seconds' lag when a
  scene changes. Looking further ahead would mean delaying all audio, which was ruled out.
- **A launcher's measurement includes what it launched.** Windows can only capture a
  process together with everything beneath it, so Steam's meter hears the game too.
  It no longer matters for volume (each row now writes only its own), but Steam's
  reading is not really Steam's.
- **An application that closes while turned down stays that way in Windows' memory**
  until AudioBalance next sees it running. If AudioBalance is not running when it
  starts, it starts quiet; AudioBalance being open, or the Windows mixer, puts it right.
- **A new application is at full volume for up to a second** before it is first seen.
- **An application's profile is keyed by its full path.** Programs that install each
  update into a new folder (Discord) start a fresh profile each time.
- **Exclusive-mode audio bypasses Windows' mixer**, and therefore all of this.
- **Not signed** - see Smart App Control above.
- **With levelling on, two applications playing at once still share one mix limiter.**
  Loud sounds no longer push other applications down by much (4.4), but the lifting of
  quiet detail is done on the mix: an application's quietest sounds come up further when
  it plays alone than when something else is playing over it.
- **The per-application limiter is per stream, not per program.** A program that opens
  several streams has each one limited separately, and they then add up.
- **A slider move or a duck on a voice-like application can take a second or two to land
  in full while levelling is on.** Such an application leans on its own limiter (4.4), so
  the first few decibels of a cut are made back by the limiter until riding has followed.
  Expected from how it works; not yet timed.
- **Riding can run out of lift.** It has 24 dB. On 28 Nov 2026 Minecraft measured about
  -41 LUFS at its own full volume and wanted 25 to 26.
- **The 1.0.4 riding rules have only been watched on Minecraft**, where they correctly did
  nothing (6 to 38% of its loud sound on the ceiling). Nobody was talking on Discord, the
  application that showed the 1.0.3 fault, between the fix and this being written.
- **A boosted or a turned-down application is held less tightly by its own limiter**
  than the loudest one, because there is one ceiling for all of them and it follows the
  highest slider.
- **The audit's fixes to levelling (5, 6, 7, 12) are not yet confirmed by ear.** Equalizer
  APO is attached again, and the 28 November test rig exercised two of them in passing -
  riding lifted an application 23.5 dB (6), and applications were measured correctly at
  10% applied volume (5). Nobody has yet listened for them specifically.
