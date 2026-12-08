# AudioBalance

A Windows 11 tray program that controls how loud each application is: per-app volume
with real boost above 100%, automatic balancing so everything is the same loudness,
priority ducking, and levelling that holds every sound to one volume.

The audio never passes through the program, so it adds no delay.

**On a Mac?** There is a macOS port in [`macos/`](macos/README.md): a menu-bar program
with the same features, for macOS 14.2 and later. It needs nothing else installed.

## Install

Run `installer\out\AudioBalance-<version>.msi`. It installs for the current user only,
needs no administrator rights, and puts **AudioBalance** in the Start Menu and in
Windows start-up.

Boost above 100% and levelling need two free tools made by other people:
[Equalizer APO](https://sourceforge.net/projects/equalizerapo/) and
[LoudMax](https://loudmax.blogspot.com). The Start Menu entry **Set up boost and
levelling** downloads and installs both from their makers. Without them the rest still
works: sliders to 100%, auto-balance by cutting, ducking.

## Use

Click the tray icon.

- **Master** - the bar at the top. It is the Windows volume: how loud everything is.
- **Slider per application** - 0 to 200%. Snaps at 25, 50, 100, 125 and 150%.
- **Star** - makes that application the priority; everything else ducks while it is
  making sound.
- **Never duck** - keeps an application at its level while others duck.
- **Auto-balance loudness** - evens every application out.
- **Hold every sound to one level** - levelling. The **Volume** slider under it sets how
  loud the levelled result is.
- **Calibrate preferred loudness** - run once; it finds your listening volume.
- **Advanced** - the numbers behind all of the above. Every one has a working default.
- **Bypass** - puts every application back as it was and stops processing.

If the panel says Equalizer APO is not switched on for your output, use the link beside
it. Windows silently detaches Equalizer APO from a device when that device's driver is
updated.

## Build

```
dotnet build -c Debug
powershell -ExecutionPolicy Bypass -File installer\build.ps1
```

.NET 8 SDK; WiX 5 for the installer (`dotnet tool install --global wix --version 5.0.2`).
Raise the version in `Directory.Build.props` before building a new installer.

## When something sounds wrong

Start it with `--debug` and read `%APPDATA%\AudioBalance\engine.log`. Every ten seconds
it writes what each application measured and what volume it was given.

## More

`macos/README.md` - the macOS port: how to build it, and how and why it differs.

`audio-balancer-design.md` - how it works, why it is built this way, what was tried and
dropped, and what is known not to work.
