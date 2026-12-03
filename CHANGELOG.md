# Changelog

## 4.20.08 - 2026-12-03 (app build 2000065, Tortugarr plugin 1.3.0.49, Moonfin 3.0.0)

**About the version numbers:** there is no 4.20.06. It was skipped by mishap: the number was
set for a build that was never published, and the next release came out as 4.20.07. Nothing is
missing, everything from it is in 4.20.07. From here on every release is the next number.

**Server** (Tortugarr plugin 1.3.0.49)

- **Norwegian and other non-English titles are also searched by their own name.** Radarr and
  Sonarr search by the English title, and an indexer that only searches by text never finds a
  release named in the original language: "Vikings vs Nazis" found nothing while the tracker had
  "Vikinger.Vs.Nazister.S01". When the original title differs, Tortugarr now also asks Prowlarr
  for it, keeps only releases that really are this title (and the asked season, episode or
  year), applies Sonarr's or Radarr's release profiles to them, and hands the one you pick to
  Sonarr or Radarr together with the series or movie it belongs to. Sonarr and Radarr do not
  import such a download by themselves ("matched to series by ID. Automatic import is not
  possible"), although they have matched every file: Tortugarr now confirms that import for them
  every minute, taking only the files they have no objection to, as their Manual Import would.
  An episode is searched as itself and as its season, since a Nordic tracker often has only the
  season pack ("Vikingane S01E01" found nothing, "Vikingane S01" found six): picking a pack
  downloads the whole season. Before handing it over, Tortugarr marks the series and the
  episodes the release brings as monitored, because Sonarr takes a handed-over release only for
  monitored episodes. Titles with å, ä, ö, é and other accented letters match release names
  spelled without them ("Pa.Sporet" for "På sporet") on every server, also one where .NET runs
  without its language library.

- **Releases from a private tracker are marked in the release list.** A tracker Prowlarr calls
  private (where every download counts against the account's ratio) now shows a warning on each
  of its releases in the app's list: "NOTE: private tracker, this download counts against your
  ratio". Tortugarr finds out which trackers are private from Prowlarr by itself; nothing to set.

- **Private trackers: downloads keep seeding from the library.** Torrents from a private tracker
  (where a bad ratio costs the account) are no longer dropped after the
  import. Tortugarr keeps the torrent, lets Radarr or Sonarr move the file into the library as
  before (seconds, no copy, no extra space), then adds the torrent again in its own category
  (`tortugarr-seeding`) on the library file and seeds it: at least 7 days, then until ratio 1.0,
  at most 30 days (all three are settings). Removing a seeding torrent never deletes the file.
  Public torrents are not affected. In Prowlarr, leave Seed Ratio and Seed Time empty for the
  private tracker: Tortugarr does the seeding. Works with qBittorrent 5.x, which wants two more
  settings when the share limits are set; if adding the torrent again fails half way, Tortugarr
  takes it away again (never the file) and tries again 10 minutes later instead of leaving it
  stopped.

- **A night of downloads no longer fills one drive.** Where a download goes now counts what is
  still on its way to each drive, not only the free space right now. A batch of grabs used to
  see the same free space for every one of them: three seasons of a series (109 GB) were all
  sent to a drive with less than that, it filled up, and since the stuck downloads held every
  download slot, nothing else moved either. Every 20 seconds Tortugarr now also moves new
  downloads off a drive that would run out, to the drive with room, and keeps the download
  folders pointed there. It also switches off qBittorrent's "pre-allocate disk space", which
  reserved the full size of a season the moment it started.
- **Moonbase is never updated by itself any more.** Each Tortugarr release now names the
  Moonbase version it was tested with (3.1.0 for this one), and only a Tortugarr update moves
  Moonbase on. A newer Moonbase is still checked twice a day, but only to tell the administrator
  once that it exists and whether it would fit; it stays held back. Until now a newer version
  that kept the settings and routes the app uses was approved on its own, which is how Moonbase
  3.1.0 arrived untested on 2026-11-15.
- **No more "directory does not appear to exist" warning in Sonarr.** When Tortugarr points
  downloads at a library's hidden `.incoming` folder, it now also creates the `sonarr` or
  `radarr` folder inside it with a small `.keep` file. Sonarr and Radarr delete empty folders in
  a library on every disk scan, so the folder used to disappear before the first download came
  and Sonarr reported a remote path mapping problem.

**App**

- **Films requested in 4K no longer turn "Deleted" overnight in Requests.** Tortugarr keeps
  every quality in one library, but Seerr's nightly availability check looks for the 4K copy on
  a separate 4K server, finds none and marks it deleted. A 4K request now reads Available as
  long as the title is in the library; a title that really was deleted still reads Deleted.

- **Episodes and seasons show their genres.** A season or episode page now shows the series'
  genres (for example "Documentary" or "Science Fiction · Action · Comedy") when it has none of
  its own. Jellyfin never gives seasons genres and many episodes lack them, so these pages used
  to show none at all, while the series and every film did.

- **Private-tracker releases carry a warning in the release list.** An amber warning with the
  text "NOTE: private tracker, this download counts against your ratio" sits under each such
  release, so nobody spends the account's ratio on one by mistake. Needs the Tortugarr plugin
  1.3.0.45 or newer; with an older plugin the list looks as before.

**Installer**

- **Clean names for new downloads.** Setup now switches on renaming in Sonarr and Radarr, so a
  downloaded episode or movie is named after the title (for example
  `Blade Runner 2099 - S01E01 - Hades`). Some releases carry an indexer's advert in front of the
  name, and with renaming off it ended up as the episode's title in the app
  ("www.UIndex.org - Blade Runner"). A naming format you have set yourself is kept. Files already
  in the library keep their names; renaming them would reset what has been watched.
- **New series and movies always get the right details.** Their folders now carry the title's
  id, for example `Blade Runner 2099 (2026) [tvdbid-424855]` or `Dune (2021) [tmdbid-438631]`,
  so Jellyfin matches them straight away. Blade Runner 2099 was too new for Jellyfin's search by
  name and stayed without a description, pictures or episode titles. Only the stock folder
  format is replaced, and existing folders keep their names.

## 4.20.07 - 2026-11-14 (app build 2000064, Tortugarr plugin 1.3.0.38, Moonfin 3.0.0)

**App**

- **The side menu can always be reached again after deleting a title.** Deleting a movie from
  a page opened through Seerr went Home with the menu out of reach (Left did nothing; only
  restarting the app helped). The menu link now always follows the newest menu still on
  screen, however pages are closed.
- **Harbor: hold to glide.** Holding Left or Right glides through the cards by itself, faster
  the longer it is held, and stops the moment the key is let go (it used to move one card per
  press). Holding Down or Up moves through the decks. The backdrop and the trailer wait until
  the glide settles, so it stays smooth.
- **Harbor: one deck flows into the next.** Right on the last card brings in the next deck from
  the right, with its name sliding in and a brass rule sweeping under it. A glide brakes there
  for a moment and builds up speed again, so the new deck is seen.
- **Harbor trailer in a frame.** The trailer now plays sharp in a box in the corner by default
  (Settings › Home › Harbor trailer), framed in worn brass with rivets and a strip of film
  draped over the corner, and starts after 1.5 s on a title instead of 2.5 s.
- **"4K · Downloaded!" instead of "4K · Deleted".** With one Radarr for every quality, Seerr's
  nightly availability sync calls the 4K copy of a title deleted although it is in the
  library. While the title is available the badge now says Downloaded!.
- **Picking an episode plays it.** In a season's episode list, selecting an episode used to open
  its page, which showed the same list again and needed a second press. It now starts playing
  (resuming a started one), as its Play button does, and Back from the player returns to the
  season page. A long press opens the menu with "Go to details" first.
- **Phones and tablets:** the system navigation bar no longer sits on top of Harbor. It stays
  hidden on Home and comes back for a moment with a swipe from the edge.

**Installer**

- `doctor` no longer warns about a nearly full download drive while another one has room
  (Tortugarr fills the fullest drive first and skips a full one), and says when downloads go
  straight into the library, where imports are moves of seconds.
- `doctor` no longer counts Radarr's "downloads in the root folder" warning: downloads go into
  a hidden `.incoming` folder inside the library on purpose (the app's health card already
  skipped it).
- **WSL: a library drive missing after a Windows restart is mounted again by itself.** A
  drive guard checks every minute that each drive the containers use is mounted and readable,
  remounts a missing or dead one, and restarts the containers that cannot see it (at most once
  every 10 minutes). It deletes nothing. `doctor` reports drive problems.

**Server** (Tortugarr plugin 1.3.0.38)

- **Real downloads are never deleted when a library drive is missing.** After a restart where
  a drive was not mounted yet, Radarr could not reach two finished films and the fake-download
  sweeper removed them as fakes. Import failures caused by an unreachable path no longer count
  as fakes, and before removing anything the sweeper checks the torrent's file list: a real
  video file (or a list it cannot read) is kept, and the administrator is told once that a
  library drive is probably not connected.

## 4.20.05 - 2026-11-12 (app build 2000062, Tortugarr plugin 1.3.0.37, Moonfin 3.0.0)

**App**

- **Welcome tour:** five short cards over Harbor the first time the app opens: moving around
  (remote or touch), the poster badges, getting a title, making Home yours, and SmartTube when
  it is installed. Settings › About › Welcome tour shows it again.

## 4.20.04 - 2026-11-12 (app build 2000061, Tortugarr plugin 1.3.0.37, Moonfin 3.0.0)

**App**

- **New theme: Tortuga**, on from the start (Settings › Appearance › Theme). Dark wood,
  parchment text, brass accents, pirate headings and a soft lantern glow on the focused card;
  everything you read stays in the normal font. No blur, so it stays smooth on slower TVs. An
  app updated from Moonfin's default theme moves to Tortuga once; a theme you pick later stays.
  Under Tortuga the side menu has pirate names (Harbor, Spyglass, Booty, Captain's Quarters …),
  also shown in brackets under Settings › Navigation.
- **Harbor, a new Home** (Settings › Home Screen › Row Type › Harbor, the default): the
  focused title fills the screen, one row at a time as a 3D cover flow, a Spotlight of random
  titles, My Media as wide library tiles, Networks/Studios/Genres as logo tiles, collections as
  a small stack and big rank numbers on real rankings only. The focused title's trailer plays
  muted after a moment, in the background or a corner box (or off). On phones and tablets:
  swipe sideways through the cards, up and down between rows, tap to open.
- **Poster badges:** BB (blockbuster) and MB (mockbuster) on movies, and the studio or network
  logo on movies, series and episodes, everywhere posters are shown. Settings › Home Screen ›
  Poster badges: colours, opacity, corner, size, logo or app icon, and *Show mockbusters* to
  hide mockbusters from Home.
- **Top lists:** eight new lists (Trending, Netflix Top 10, Rotten Tomatoes, Certified Fresh)
  next to the four from before; each one can be switched on or off (Settings › Home Screen ›
  Top lists). Streaming rows "Popular on Netflix / HBO Max / Disney+ / Apple TV+ / Prime Video
  / SkyShowtime" show what is popular there now (External Sources).
- **New rows:** *On the way in* (Booty) shows your downloads with progress and time left;
  *Fits tonight* shows unwatched films under 1 h 45 and the next episode of your series.
- **SmartTube** (by Yuriy Liskov), when it is installed: an entry in the side menu, trailers
  from a title's page play there (*Play trailers in SmartTube*, Settings › Appearance › Details Page; off
  plays them in Tortugarr), and a search without results offers *Search in SmartTube*. Never
  the YouTube app. Install SmartTube first. *Show SmartTube button* under Settings ›
  Navigation; credit in About.
- **Requests:** a 4K request shows Available once the title is in the library.
- The download bar names the title being downloaded.
- Home rows switched off stay listed under Settings › Home Screen › Rows, so they can be
  switched on again (Seerr, IMDb and TMDB rows used to disappear).
- Switches are visible on a focused settings row.
- The app says Tortugarr, not Moonfin, where it means itself.

**Server** (Tortugarr plugin 1.3.0.37)

- **Imports in seconds:** movies, documentaries and series download into a hidden `.incoming`
  folder inside their own library on the drive being filled, so Radarr and Sonarr move the
  finished file instead of copying it. A download started in the app goes to the library its
  title lives in.
- Finished torrents are no longer moved between drives when the download folder changes drive
  (qBittorrent's *relocate on category change* is switched off).
- The movie and series download folders follow the drive to fill, also for what Radarr, Sonarr
  and Seerr grab on their own.
- Seerr's 4K status is kept in step with the library.
- Servers still on the first four top lists get the eight new ones.
- Installer: Jellyfin's library folders are writable, so titles can be deleted from the app;
  the streaming rows are added to Seerr (switched off until chosen in the app).

**Installer**

- **Windows: no false "network is Public" warning with a VPN.** `doctor` and setup now check
  the network the server's address is on. Before, a VPN or virtual network listed first by
  Windows (WireGuard, Hyper-V) gave "the firewall blocks other devices", and setup could offer
  to change that network instead of your home network.

## 4.20.03 - 2026-11-08 (app build 2000060, Tortugarr plugin 1.3.0.32, Moonfin 3.0.0)

**App**

- **Now based on Moonfin 3.0.0.** Everything new from Moonfin since 2.7.0 is the work of the
  [Moonfin team and contributors](https://github.com/Moonfin-Client/Moonfin-Core/releases); see
  their release notes for what it brings. Tortugarr's own changes are kept on top, and a
  routine with checks (`docs/MOONFIN-UPSTREAM.md`) makes sure a Moonfin update cannot quietly
  undo them. The points below are Tortugarr's own work.
- **Release picker:** most seeders first, live seeder counts from the trackers, dead torrents
  hidden, and Left/Right switches resolution tier straight from the list, with sound badges per
  release.
- **Held seek speeds up** gently, on the seek bar too (20x, 40x, 90x, 180x, up to 300x); a
  single press still skips by the step you set.
- **Subtitles:** the menu shows only the languages you picked; untagged tracks only when there
  is no track in your language.
- **Home rows from top lists** (IMDb Top 250, Trakt, weekly Top 10).
- **Administration on TV** works with the remote everywhere: focus starts on the page list,
  stays on screen, Back goes one step at a time, Left goes to the menu.
- **Server health** card on the admin dashboard: services, library drives and *arr warnings.
- **Plugin settings open inside the app**, signed in; Tortugarr's own settings are a native
  screen made for the remote.
- The activity count on the dashboard counts only new warnings and errors.
- Downloads: an imported title leaves *Importing* at once; series without a TVDB id on TMDB can
  be downloaded; Seerr *Requests* also lists series downloaded in the app.
- XXX: titles can be deleted, and the search box keeps its text.
- The intro video starts only once its first picture is on screen (no stutter at start).

**Server** (Tortugarr plugin 1.3.0.32)

- **Fill the fullest drive first:** new movies, series and downloads go to the drive with the
  least free space that still keeps 25 GB free (*Fill drives down to* setting; 0 = always the
  roomiest drive). No more downloads dead-ending on a full drive: a title is moved to a drive
  with room before the grab, and a held import is moved to the roomiest drive.
- **Torrent clients:** Transmission and Deluge work as well as qBittorrent.
- **Phone notifications** through the stack's own ntfy server: download ready, problems that
  need the admin.
- **Stuck downloads** are handled: a nudge when data stops, a swap, delete or stop after 3
  hours, a watchdog for torrents stuck at 100 %, fake downloads removed, and a video check on
  every torrent.
- Releases for a different movie are dropped, Radarr's own grabs of early "mockbuster"
  releases are refused, and a title whose folder is taken gets a tagged folder.
- Moonbase updates only after an app-contract check; playlists and collections can be deleted
  again.
- Installer: ntfy in the stack, OMDb off for TV libraries, and `doctor` checks ntfy's folder
  and library path mappings without false alarms.

## 4.20.02 - 2026-10-27

**App**

- **Automatic player** (Android TV): each film starts on Media3 or mpv, whichever plays that
  kind of file best, and the app switches by itself when playback stutters or never gets going.
  The new *Player* button in the player picks one by hand for a film.
- **Download limits** for users who are not administrators: a size limit per movie and per
  episode and a number per week. Files over the limit are greyed out; the server refuses a
  download over a limit. Set them under Administration > Users > a user > Permissions.
- Audio: the language you chose wins over the file's default track (a release that marks an
  Italian dub as default now starts in English for someone who picked English).
- Norwegian: about 1,700 texts that showed in English are translated.
- Seerr: the Networks and Studios rows (Netflix, HBO, Disney+, Viaplay …) are back, *Recently
  Added* shows titles again, and the search button opens the main search on its Seerr tab.
- Cancel in a release search closes at once, also after a quick double tap.
- Android TV: the mouse wheel scrolls again with a wireless keyboard + mouse receiver, and
  Down in the admin menu moves one step (Library and People were skipped).
- Settings: Administration and Language at the top, *Picture & Sound System* in Playback, and
  About has check for updates, diagnostics, licenses and the privacy policy again.
- New users are asked in the setup wizard whether Trending and Popular show only titles in
  their languages.

**Server** (Tortugarr plugin 1.3.0.0, Moonfin plugin 2.4.0.0)

- The plugin's page in Jellyfin (Dashboard > Plugins > Tortugarr) holds all its settings:
  connections with a Test button, download limits per user, download folders, the adult
  library and the release filters. Keys and passwords are never shown.
- New series and movies get a quality profile named `720p-2160p` when Radarr/Sonarr have one,
  and a download no longer moves a movie off a profile that already takes its quality.
- The installer retries a library import that hit Radarr's collection race, and `doctor`
  reports a user folder that Radarr or Sonarr lost.

## 4.20.01 - 2026-10-21

**App** (now built on Moonfin 2.7.0, with Moonfin's full git history)

- The phone app does everything the TV app does, and has a remote control for the TV.
- Download progress shows from the moment a file is picked, also for episodes of a series that
  is otherwise complete. Cancelling a request stops its download.
- Missing episodes: the file list has 2160p / 1080p / 720p / other / all tabs, as for movies.
- Subtitles: one menu with only your languages, and size, height and colour at the bottom.
  Showing two subtitle tracks at once is gone.
- Settings: *Short intro*, *Loading logo size* (25-100 %), and language filter changes that
  show at once on an open Seerr page.

**Server** (Tortugarr plugin 1.2.8.0, Moonfin plugin 2.4.0.0)

- VPN: any provider gluetun knows, or *custom* with your own WireGuard `.conf` or OpenVPN
  `.ovpn` file.
- Answer *no* at the summary to go through the questions again, with your answers kept.
- Every Prowlarr indexer gets the `flaresolverr` tag, so sites behind Cloudflare work.
- A new folder type *Documentaries*: only documentaries go there, also when requested in Seerr.
  On one drive a new movie goes to the folder that already holds the most movies.
- Tortugarr's own empty movie and series folders leave Radarr and Sonarr when you have your own.
- An uninstall that deletes the settings keeps every backup, in `/var/backups/tortugarr`.
- The adult library is switched on by an administrator in Jellyfin: Dashboard > Plugins >
  Tortugarr > Adult library.
- Installer: answers can be edited with the arrow keys, and arrow up brings back earlier ones.
  Ubuntu 26.04 is supported.
- Tested together and pinned: Jellyfin 12.2.0, Seerr 3.5.0, Sonarr 4.0.20, Radarr 6.4.4,
  Prowlarr 2.6.5, Bazarr 1.6.2, FlareSolverr 3.5.2.

## 4.20.0 - 2026-10-07

First release of Tortugarr: your own streaming service at home.

**Server**

- One installer sets up and connects Jellyfin, Seerr, Sonarr, Radarr, Prowlarr, Bazarr, the
  download client and the Tortugarr plugin on Ubuntu 22.04 or 24.04.
- The app signs in with a short code from the TV, typed into a phone.
- The Tortugarr Jellyfin plugin does the downloads, deletes and subtitles on the server, so the
  app holds no keys or passwords.
- Optional Windows helper for an install inside WSL2 (not supported, best effort).

**App** (Android TV / Google TV, and Android phones and tablets; based on Moonfin)

- Browse what is trending, popular and coming soon, right on the TV, with the remote.
- *Download Now*: see every release with its quality, size and seeders, and pick the exact file.
- Cinema recordings, fake releases and hidden `.exe` files are filtered and blocked.
- Series: see which episodes are missing, grab one or a whole season, or let a season follow
  itself as new episodes air. Film series show the parts you have, miss and are coming.
- Subtitles are fetched automatically, and can be searched from the TV.
- Delete from the TV removes the file, the download and the request; low disk space is shown
  with what is safe to remove.
- Nothing phones home: the app talks to your server only.

**Known limits**

- Tortugarr features are for Jellyfin administrators only in this version.
- Usenet, VPN, Transmission and Deluge are set up by the installer but not tested end to end.
