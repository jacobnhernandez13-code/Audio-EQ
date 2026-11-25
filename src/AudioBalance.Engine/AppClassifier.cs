using System;
using System.IO;

namespace AudioBalance.Engine;

/// <summary>What kind of thing an application is, as far as audio is concerned.</summary>
public enum AppCategory
{
    Unknown,
    Call,
    Music,
    Game,
    Video
}

/// <summary>
/// Guesses what an application is for, so its settings can start somewhere sensible.
///
/// The right memory window, and whether an app should be ducked, depend on what the app
/// IS - and the user knows that instantly while the program has to infer it. A voice
/// call wants a short window and should not be ducked by something else; music wants a
/// long one; a game wants to keep its level while a call is ducking everything.
///
/// These are STARTING POINTS, applied once when an application is first seen and never
/// again. Anything the user changes afterwards is theirs and is not revisited - a guess
/// that keeps reasserting itself is worse than no guess at all.
///
/// Matching is on the executable name first and the install path second. Paths catch
/// the case names cannot: no list can name every game, but almost every game lives under
/// a launcher's library folder.
/// </summary>
public static class AppClassifier
{
    private static readonly string[] CallApps =
    {
        "discord", "teams", "ms-teams", "zoom", "skype", "slack", "webex",
        "whatsapp", "telegram", "signal", "mumble", "teamspeak", "ventrilo",
        "gameoverlayui", "xboxapp", "gamebar"
    };

    private static readonly string[] MusicApps =
    {
        "spotify", "itunes", "applemusic", "music.ui", "tidal", "deezer",
        "foobar2000", "aimp", "musicbee", "winamp", "audacious", "qobuz",
        "soundcloud", "amazonmusic"
    };

    private static readonly string[] VideoApps =
    {
        "vlc", "mpv", "mpc-hc", "mpc-be", "potplayer", "plex", "netflix",
        "chrome", "firefox", "msedge", "opera", "brave", "zen", "librewolf"
    };

    /// <summary>Folders that almost always mean "this is a game".</summary>
    private static readonly string[] GamePathMarkers =
    {
        @"\steamapps\", @"\epic games\", @"\riot games\", @"\gog galaxy\",
        @"\battle.net\", @"\ubisoft\", @"\origin games\", @"\ea games\",
        @"\xboxgames\", @"\windowsapps\microsoft.minecraft", @"\.minecraft\",
        @"\roblox\", @"\lunarclient\", @"\curseforge\"
    };

    private static readonly string[] GameApps =
    {
        "javaw", "minecraft", "roblox", "isaac-ng", "valorant", "league of legends",
        "csgo", "cs2", "dota2", "overwatch", "fortnite", "gta5", "rdr2"
    };

    public static AppCategory Classify(string executablePath, string displayName)
    {
        string name = Path.GetFileNameWithoutExtension(executablePath).ToLowerInvariant();
        string path = executablePath.ToLowerInvariant();
        string display = displayName.ToLowerInvariant();

        // Path markers beat names: a game launched through a launcher is a game whatever
        // its executable is called, and this is the only thing that catches javaw.exe
        // being Minecraft rather than some other Java program.
        foreach (string marker in GamePathMarkers)
        {
            if (path.Contains(marker, StringComparison.Ordinal)) return AppCategory.Game;
        }

        if (MatchesAny(name, display, CallApps)) return AppCategory.Call;
        if (MatchesAny(name, display, MusicApps)) return AppCategory.Music;
        if (MatchesAny(name, display, GameApps)) return AppCategory.Game;
        if (MatchesAny(name, display, VideoApps)) return AppCategory.Video;

        return AppCategory.Unknown;
    }

    private static bool MatchesAny(string name, string display, string[] candidates)
    {
        foreach (string candidate in candidates)
        {
            if (name.Contains(candidate, StringComparison.Ordinal)) return true;
            if (display.Contains(candidate, StringComparison.Ordinal)) return true;
        }

        return false;
    }

    /// <summary>
    /// The memory window to start an application on, in seconds, or null to leave it to
    /// the global setting and the automatic choice.
    ///
    /// Calls get a short window because speech needs the level to move when a different
    /// person starts talking. Music and video get long ones because each has a single
    /// character worth describing rather than chasing. Games sit in between: mostly
    /// steady ambience, punctuated by things that should stay punctuated.
    /// </summary>
    public static double? SuggestedMemorySeconds(AppCategory category) => category switch
    {
        AppCategory.Call => 30.0,
        AppCategory.Music => 300.0,
        AppCategory.Video => 180.0,
        AppCategory.Game => 120.0,
        _ => null
    };

    /// <summary>
    /// Whether an application should start out exempt from ducking.
    ///
    /// Nothing does. Games were exempted here on the reasoning that ducking a game
    /// because someone spoke turns down the audio you need - which is a real argument,
    /// and is the user's to make, not this program's. Plenty of people want the game to
    /// duck for a call; that is the main reason the feature exists.
    ///
    /// Kept as a function rather than deleted because the categories are the right place
    /// for this kind of default if one is ever genuinely warranted.
    /// </summary>
    public static bool SuggestedDuckExempt(AppCategory category) => false;

    public static string Describe(AppCategory category) => category switch
    {
        AppCategory.Call => "call",
        AppCategory.Music => "music",
        AppCategory.Game => "game",
        AppCategory.Video => "video",
        _ => ""
    };
}
