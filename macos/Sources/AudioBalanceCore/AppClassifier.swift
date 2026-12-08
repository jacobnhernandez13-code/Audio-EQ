import Foundation

/// What kind of thing an application is, as far as audio is concerned.
public enum AppCategory: String, Codable {
    case unknown, call, music, game, video
}

/// Guesses what an application is for, so its settings can start somewhere sensible.
/// A port of AppClassifier.cs with Mac names added. These are starting points, used once
/// when an application is first seen; anything the user changes afterwards is theirs.
///
/// Matching is on the bundle identifier, the executable or bundle name, and the display
/// name; install paths catch games, which no list can name.
public enum AppClassifier {
    private static let callApps = [
        "discord", "teams", "ms-teams", "zoom", "zoom.us", "skype", "slack", "webex",
        "whatsapp", "telegram", "signal", "mumble", "teamspeak", "ventrilo", "facetime",
        "com.apple.facetime", "us.zoom", "com.microsoft.teams", "com.tinyspeck.slackmacgap"
    ]

    private static let musicApps = [
        "spotify", "itunes", "applemusic", "com.apple.music", "music", "tidal", "deezer",
        "vox", "swinsian", "doppler", "qobuz", "soundcloud", "amazonmusic", "audirvana",
        "podcasts", "com.apple.podcasts", "overcast"
    ]

    private static let videoApps = [
        "vlc", "iina", "mpv", "infuse", "plex", "netflix", "quicktime", "com.apple.quicktimeplayerx",
        "com.apple.tv", "chrome", "firefox", "safari", "webkit", "msedge", "microsoft edge",
        "opera", "brave", "company.thebrowser", "app.zen-browser", "librewolf", "orion", "vivaldi"
    ]

    /// Folders that almost always mean "this is a game".
    private static let gamePathMarkers = [
        "/steamapps/", "/epic games/", "/riot games/", "/gog galaxy/", "/battle.net/",
        "/ubisoft/", "/ea games/", "/.minecraft/", "/roblox", "/lunarclient/", "/curseforge/",
        "/library/application support/steam/", "/crossover/", "/whisky/"
    ]

    private static let gameApps = [
        "minecraft", "roblox", "valorant", "league of legends", "leagueclient", "cs2", "dota2",
        "overwatch", "fortnite", "world of warcraft", "hearthstone", "factorio",
        "stardew", "baldur", "com.mojang", "steam_osx"
    ]

    public static func classify(id: String, path: String, displayName: String) -> AppCategory {
        let lowerPath = path.lowercased()
        let lowerId = id.lowercased()
        let name = ((path as NSString).lastPathComponent as NSString).deletingPathExtension.lowercased()
        let display = displayName.lowercased()

        // Path markers beat names: a game launched through a launcher is a game whatever
        // its executable is called. Java is the classic case (Minecraft).
        for marker in gamePathMarkers where lowerPath.contains(marker) { return .game }

        let candidates = [lowerId, name, display]
        if matches(candidates, callApps) { return .call }
        if matches(candidates, musicApps) { return .music }
        if matches(candidates, gameApps) { return .game }
        if matches(candidates, videoApps) { return .video }
        return .unknown
    }

    private static func matches(_ candidates: [String], _ list: [String]) -> Bool {
        for value in candidates where !value.isEmpty {
            for entry in list where value.contains(entry) { return true }
        }
        return false
    }

    /// The memory window an application of this kind usually wants, in seconds.
    public static func suggestedMemorySeconds(_ category: AppCategory) -> Double? {
        switch category {
        case .call: return 30
        case .music: return 300
        case .video: return 180
        case .game: return 120
        case .unknown: return nil
        }
    }

    /// Nothing starts exempt from ducking; see AppClassifier.cs for why it is kept.
    public static func suggestedDuckExempt(_ category: AppCategory) -> Bool { false }

    public static func describe(_ category: AppCategory) -> String {
        category == .unknown ? "" : category.rawValue
    }
}
