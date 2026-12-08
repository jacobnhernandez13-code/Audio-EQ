# Brawl Draft Helper 2.0

A ranked pick & ban assistant for Brawl Stars. It's one Java file with no libraries.

## Run it

You need Java 17 or newer (free from adoptium.net).

| How | Steps |
|---|---|
| **As an app (Windows)** | Double-click `build.bat` once, then double-click `BrawlDraftHelper.jar` from then on. |
| **As an app (Mac/Linux)** | `./build.sh`, then `java -jar BrawlDraftHelper.jar` |
| **Without building** | `java BrawlDraftHelper.java` |
| **BlueJ** | New Class `BrawlDraftHelper`, paste the file, Compile, then right-click → `main`. |

To get a real installer with Java bundled, so friends don't need to install Java, build the jar first and then run:
`jpackage --input . --main-jar BrawlDraftHelper.jar --name "Brawl Draft Helper"`

## Drafting fast

The search box always has the keyboard, so you never need the mouse during a pick timer.

| Key | Does |
|---|---|
| type `kenj` | jumps to Kenji (white outline, "ENTER") |
| **Enter** | picks it into the box that's picking next (yellow outline) |
| **Shift+Enter** | bans it |
| Up / Down | moves to another match |
| **Ctrl+1 … Ctrl+8** | locks suggestion #1–#8 for your team |
| Ctrl+Z | undoes the last change |
| Esc | clears the search |

Short names work too: `lnl` (Larry & Lawrie), `mrp`, `8bit`, `rt`, `jae`. You can add your own with `alias` lines.

## Menu

* **My Brawlers**: click a brawler to cycle *Not owned → Owned → Power 11 → Season*. Right-click it to set its Buffies (0–3).
  Since the November 2026 update, Ranked needs **Power 11 brawlers at every rank**, and you get **6 free maxed brawlers per season**.
  Mark those 6 as *Season*. Set *SUGGEST* on the draft screen to *Ranked-ready* so you're only offered brawlers you can actually play.
* **Update Data**: all the meta knowledge lives in a text file (`draftdata.txt`). It holds the ranked map pool,
  the tier list, counters, the free brawlers for the season and strong picks per mode.
  * *Open my data file*: edit it yourself, then click *Reload*.
  * *Download & use*: paste a "raw" link (for example a GitHub Gist) to update with one click each season.
  * *Refresh brawlers & faces*: gets new brawlers, their official class and rarity, and their pictures from Brawlify.
* **Google Account**: saves your brawler list to your Google Drive (see below).

## Saving your brawlers to Google

Your list is always saved on your computer (`~/.brawldrafthelper/collection.txt`).

To also keep it in your Google account, you do a one-time free setup. Google requires every app to have its own "Client ID":

1. Go to https://console.cloud.google.com and create a project.
2. Go to **APIs & Services → Library**, find **Google Drive API** and enable it.
3. Go to **OAuth consent screen**, choose *External* and add your own Gmail under *Test users*.
4. Go to **Credentials → Create credentials → OAuth client ID** and pick type **Desktop app**.
5. Paste the Client ID and secret into the app (Menu → Google Account), then click **Sign in with Google**.

The app can only see its own hidden app folder in your Drive, not your other files. It syncs on startup and after every change. Whichever copy was changed most recently wins.

## What changed from 1.0

**Look**

* New dark slate theme with one amber accent, muted team colors and flat, clean buttons and cards.
* The brawler grid is grouped by class (Damage Dealer, Tank, Assassin, Marksman, Artillery, Controller, Support), like the new in-game Pick & Ban screen.
* Real brawler pictures, downloaded from Brawlify and cached on your computer. Each tile shows a thin rarity bar under the picture.

**Speed**

* **Keyboard drafting**: type and press Enter instead of hunting through the grid with the mouse.
  There are no more 4 pop-ups at the start of a match. Mode, map, first pick and your pick number are all on screen and remembered.
* **Picture scaling**: pictures are scaled once per size and cached.
  The old `getScaledInstance(SCALE_SMOOTH)` was very slow and caused repeated repaints.
* **Downloads**: brawler pictures download 6 at a time instead of one by one.
  Cached pictures show instantly on startup, before the internet list arrives.
* **Suggestions**: the list is drawn directly instead of rebuilding HTML labels on every click.
* **Counter lookups**: counters, the tier list and mode picks are turned into lookup tables once.
  Scoring a whole draft now takes about 3 ms.
* **Fonts and repaints**: fonts and text sizes are cached, and tiles repaint only when something actually changed.

## Keeping it up to date

The built-in data (Dec 8, 2026) combines three sources:

* **Brawlers**: the official classes and rarities from Brawlify, plus the November 2026 update (Thunder Frogs, Rey, Ruby).
* **Ranked maps and win rates**: from Timesaver, using brawltime.ninja data from September 2026.
* **Balance changes**: the November 2026 patch notes, as summarized by GameLeap.

Map pools rotate every few weeks, so check them against the game each season:

* Mark the ranked maps with `ranked`.
* Update the `tier` lines.
* Update the `free` line.

New brawlers appear automatically when you're online.
