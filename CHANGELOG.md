# PSync changelog

The fork's own changes (VierAI) come first, split into features, testing items and fixes. The official PlayerSync team's changes are listed separately at the bottom.

## PSync (VierAI) changes

Everything in this section is VierAI's fork work, not part of the official PlayerSync. Items marked *(in testing)* were added after the first public release (1.15.5.1209); the version in brackets is the build that added them, and all of them are included in 1.15.5.1700.

**1.15.6.001** is based on the official PlayerSync 1.15.6.0 (API 40) and includes every VierAI change listed below.

**1.15.6.401** is based on official PlayerSync 1.15.6.4 (API 40). It brings in the official blocklist (Settings > Privacy & Access > Blocked Pairs), pause notes and the pause-note popup, a file-cache integrity check when the database opens, and hiding the profile picture on flagged profiles. The VierAI Memory blocklist is unchanged and still only stops downloads.

**1.15.6.402**: the About tab shows the official PlayerSync version and the VierAI-fied build number; the eye-icon tooltip shows base height, heels offset and the combined total (the height filter still uses base height only); the main-window Noises section lists every sound maker, and the Noises window lists only active or recent sounds; Texture Cap has per-size checkboxes (256, 512, 1024, 2048); the Wine checkbox is back on the first-run setup screen; later official 1.15.6.4 commits (click-to-copy UIDs, the colour picker and Moodles) are included.

**1.15.6.403**: height parsing never fails a pair's apply (bad or missing Glamourer/heels data is treated as unknown); lowering a Texture Cap px max auto-ticks the larger size boxes; broken Texture Cap size lists migrate like an old single cap; the heels tooltip shows n/a for bad values and prefers an active temp offset; the "whitelisted sound is still heard" hover only appears for your mute or the blacklist auto-mute; the unused muted-noise hide delay setting and its linger code are removed (the saved config key is still read).

**1.15.6.404**: the main-window Noises list only shows people who are actually making a sound or were heard recently (the same rule as the Noises window), so it no longer grows from everyone who merely has sound files in their sync data; the main window title is "PlayerSync {version}-VierAI"; direct pairs you have paused keep the normal list color instead of the new direct-pair color; if the height filter is on and a player's appearance data is present but unreadable, they are paused or warned instead of slipping through; the public leak check catches short drive-path literals and more absolute paths.

**1.15.6.405**: the main-window Noises list shows people who recently played a sound (with the same fade as the Noises window), and people whose sounds are muted because you paused sounds with them or whose game sound channel is muted, each with the mute reason. People who only have sound files in their sync data and have not been heard are still left out. Monthly and session upload totals now count the compressed bytes actually sent (they were almost always missed on current .NET); files the server already has are still not counted, and the usage labels say so. The public leak check flags short leftover drive paths such as F:\Foo\bar, paths that contain $ or |, and /mnt/ paths.

**1.15.6.406**: when a player's synced files change only in sound files (.scd), those sounds are updated without a full redraw, so a DJ loading the next track no longer disappears for a second or two (Settings > VierAI > Noises, on by default in this build). A sound already playing from the same path may keep the old file until it is played again. Appearance, animation, or VFX file changes still redraw as usual. The public leak check no longer drops a short leftover path that contains $ when it is followed by metadata.

**1.15.6.407**: a sound-only change still skips the full redraw when the player is in a looping emote: the emote is restarted from the start so the new track plays (the VFX that carry the sound spawn again). If they are not in a looping emote, a full redraw is used so the next song still starts. The public leak check no longer ignores a leftover single folder name such as F:\Secret, and it flags drive paths that contain non-ASCII letters such as café.

**1.15.6.408**: after a sound-only change that falls back to a full redraw, PlayerSync waits for the character to finish drawing and re-applies Customize+ and Heels, the same as any other redraw (407 skipped that follow-up). The public leak check flags a drive path that contains non-Latin letters (Cyrillic, Greek or CJK) when an ASCII path component or extension follows that text, so D:\Пользователь\x\y is flagged, and a UTF-16 misalignment leftover such as Z:\users\ followed by non-Latin garbage is not.

**1.15.6.409**: crash safety around redraws. A redraw that was waiting for a character to finish loading is now tied to that character: if the character despawns and someone else appears at the same spot in the object table, the waiting redraw is dropped instead of being sent to the new character, and an apply that fails or is cancelled drops its waiting redraw too. After a "draw object missing" failure the first retry waits 3 s instead of 1 s. An apply whose files are not all downloaded yet is held and retried (at most twice per data version, then it applies what is there), and a redraw for a player is held while a download for that player is still running. Cached files that are empty or no longer the size they were saved at are removed and downloaded again, at most twice per file per session. The redraw flag is always cleared when an apply stops early. The public leak check is back to the 407 rule as its base (so a leaked drive path next to other strings in the binary is caught again) and flags non-Latin paths only as an extra rule that looks for an ASCII path after the first non-Latin letter; heap-layout cases were added to its tests. The redraw decision tests and, in CI, the leak-check tests now run with every build.

**1.15.6.410**: the texture size cap is now four independent switches, 256, 512, 1024 and 2048 px, each with its own model size in cm (Settings > VierAI > Texture Cap). A switched-on size shrinks the textures on models up to that many cm so their longest side is at most that many px, keeping the aspect ratio and never enlarging; when a model matches several sizes the smallest px wins. The old Tiny/Small/Medium rows and their "apply to" boxes are gone; existing settings carry over (each old rule switches on the size it capped to, with its cm, and a rule that shrank nothing stays off). Also: the wait after a redraw is decided in one place from the live change list; a cached reapply held because files are still downloading is queued for later instead of being dropped; a redraw held by a running download is released after 60 s; the redraw flag is only cleared by the apply that set it; and the cache check now also catches truncated textures and cached files (up to 8 MB) whose contents no longer match their hash.

**1.15.6.411**: fixes a friend who is sitting going back to the default sit when you redraw or reapply them: the sound restart after a redraw (and after Reapply Last Data or an unmute) no longer touches anyone who is sitting, sitting on the ground, dozing or in a changed pose, and puts the pose back if the game changed it. Converting the old Tiny/Small/Medium texture cap settings is now logged when the smallest-size-wins rule shrinks some textures more than the old rules did (for example an old Tiny rule with no ticked sizes followed by a Small rule), so check Texture Cap after updating if you used custom rules. Also: the 60 s limit on a redraw held by a running download is tracked per download and cannot go stale; cached files are checked for truncation once per file state and their hash check runs in the background instead of during an apply; and a cached reapply held for downloads no longer reports a failure every second.

**1.15.6.412**: second attempt at a friend who is sitting going back to the default sit when you redraw or reapply them. The sound restart now leaves anyone alone whose current emote is a sitting, ground sitting, dozing or lying one (read from the game's emote list, not only from the pose state), and when it does restart a standing dance it puts the pose, mode and mode parameter back afterwards; a changed idle pose alone no longer stops a standing dancer's restart. The guard is checked again after the short gap between stopping and restarting an emote, and a friend whose restart was skipped is not shown as making noise again. Internal builds also log the pose state around a redraw to help find any remaining cause. Also: cached textures that are valid but have tiny trailing mip levels past the end of the file are no longer reported as cut short and downloaded again every session; a cached file is deleted before its database entry is dropped (so a file that is in use keeps its entry); and a file removed by the background hash check is fetched again right away through one cached reapply.

### Features

- **VierAI settings page** *(in testing)* [1.15.6.302]: every VierAI setting now lives on one "VierAI" page in Settings, with tabs for Noises, Animations, Downloads, Pairs & Files, Texture Cap, Memory and Diagnostics. Nothing was reset: your saved settings carry over. The Noises window gear opens the Noises tab.
- Noises window and Noises folder in the main window: see who is playing modded sounds, hover a row to target them, mute or pause from the list; detection counts only a player's own sounds; unmuting or Reapply Last Data restores their music, looping emote sounds and speaker icon
- Sound icon next to pairs (active or fading) with a speaker wave; optional speaker on name tags
- Download priority: five tiers (listed players, in-game friends, party and alliance members, direct pairs, everyone else), Settings > VierAI > Downloads, Prioritize in the Pair Data menu; nearer players first within a tier (whole alliance in the party tier *(in testing, 1216)*)
- Downloads window shows only active transfers with names; bars show Waiting when idle and keep a transfer's progress between file groups
- Texture size cap (off by default): shrinks oversized textures on tiny models, judged by the model's real size; eyes keep at least 2K
- Syncshells show how many members you can only reach through that shell, as a green (N)
- Noises: configurable fade time (10-300 s); stable row order; buttons on hover; red icon for muted rows
- Right-click menu: Reapply Last Data moved to the top level and Send Pair Request moved into the Pair Data submenu (the Reapply and Send Pair Request actions themselves are upstream PlayerSync; VierAI only moved them)
- *(in testing, 1216)* Right-click menu: Override auto pause for players paused by the VRAM, triangle or height threshold
- *(in testing, 1216)* Settings > VierAI > Diagnostics: 'Allow local debug tools to read pair info' (off by default)
- *(in testing, 1217)* Players the game is not drawing show a "Not drawn" icon; their downloads wait unless they are listed, in-game friends or party/alliance members
- *(in testing, 1217)* Pair tooltip shows why a player is waiting (tier, queue position, downloading, not drawn, budget, waiting for data) and where their files came from
- *(in testing, 1217)* Visible pairs show their approximate VRAM and triangles inline (e.g. "312 MB, 450k tris"), yellow or red over your thresholds
- *(in testing, 1217)* Force re-download for one player (main window menu and right-click Pair Data menu)
- *(in testing, 1217)* Optional memory budget (off by default): manual MB cap, stricter cap in crowded areas, or Auto from live GPU memory (manual on Wine/Mac and integrated GPUs); holds the lowest-priority, farthest players first, both ways, and resumes them automatically
- *(in testing, 1217; UID-only 1218)* Blocklist: block a player (by UID) so nothing of theirs downloads or applies (separate from pause, kept across restarts)
- *(in testing, 1413; list layout 1417)* Pair request window: one line per request with avatar and name, accept, decline and block buttons inline, opens automatically when a request arrives
- *(in testing, 1417)* Pair request window: hover a request to focus that player, right-click to target them
- *(in testing, 1414)* Hovering a pair targets them only while hovered (builds on upstream PlayerSync's "target pairs on hover" option, which is the official team's work)
- *(in testing, 1417)* Player names in PSync chat warnings are clickable
- *(in testing, 1417)* Settings > VierAI > Pairs & Files: count of blocked files, with a button to clear them
- *(in testing, 1424)* Help > Their Pair Data > Workload tab: how many pairs are online, visible, loaded, waiting, applying or paused, with total file size, estimated VRAM and triangles, and a sortable top list
- *(in testing, 1423)* Local debug tools (only with 'Allow local debug tools to read pair info' on) can read per-pair file size, VRAM and triangle estimates
- *(internal debug builds only, not in public releases)* Settings > VierAI > Diagnostics > "Dump all sync info" (or /psync dump): writes one local text file with every player and pair in view (permissions incl. sounds/animations/VFX off, noise state), the files received and applied per pair by type (game path -> file and source: PS cache, local mod, file swap or raw), what Penumbra has loaded on them now, recent sound (.scd, incl. VFX-bound under vfx/) and VFX/animation loads per object with a modded flag, and the sounds the game is playing right now matched to the nearest object. Read-only; mute behavior is unchanged

### Fixes

- Wine/macOS-safe file reads; file validation fails closed on read errors
- Warning when the cache folder is inside a cloud-synced folder
- Fixed an error in the height check when Glamourer data is missing
- Freeze mitigations: wait for draw again, skip redundant redraws, one apply per character at a time
- Customize+ and Heels reapply after a redraw once the skeleton is loaded (fixes half-loaded players)
- No more endless retry loop after Penumbra restarts; retries back off up to 60 s
- Duplicate applies are debounced
- *(in testing, 1210-1216)* Busy areas: finished downloads are kept when their batch is cancelled, players stuck not drawing back off, busy sound files are re-read, the compactor retries files in use
- *(in testing, 1210-1216)* Noises: a song tied to an emote fades when the emote ends; a song started outside an emote ends when the player walks away
- *(in testing, 1216)* Outfit changes that arrive while a redraw is still pending get their own redraw (fixes stale outfits and missing legs)
- *(in testing, 1216)* Data for players not on your list is ignored quietly; a mass reapply is spread over about 3 seconds
- *(in testing, 1225)* Crash guard: mods and redraws for a player wait until the game has finished drawing them
- *(in testing, 1414)* A player whose draw timed out is retried once the game has finished drawing them
- *(in testing, 1414)* Follow-up redraws and Customize+/Heels reapplies are capped
- *(in testing, 1417)* Model (.mdl) files are checked for a valid structure before use; bad files are remembered in the file cache database and not applied again
- *(in testing, 1417)* Crash-loop quarantine: files tied to repeated game crashes are held back, with a chat warning
- *(in testing, 1421; 25 files 1425)* Mac/Wine: download batches are split into groups of at most 25 files, with a short pause between groups
- *(in testing, 1426)* Mac/Wine: downloaded files are saved to the cache one at a time, with a short pause after each, to limit disk load
- *(in testing, 1701)* Blocked files: a file cache database restore from its backup or a database reset no longer brings back cleared blocked files, loses the blocked list, or falsely quarantines files from stale apply markers
- *(in testing, 1701)* Animation (.pap) check: the C198 SummonId warning no longer fires for the valid values 0 and 1 (upstream check was always true)
- *(in testing, 1702)* Pair request list: hovering or right-clicking a request now targets the player who sent it even when their pair entry points at another character or they were not hashed yet (falls back to the request's ident, then the character name)
- *(in testing, 1704)* Noises: sounds a pair's synced animations or VFX play under paths they did not sync (vanilla sounds, .scd under vfx/, raw not-redirected loads) now count as that pair's noise, not only their own synced .scd files
- *(in testing, 1704)* Mute / sounds disabled now also silences those sounds for that pair only (redirected in their own Penumbra collection to a path that does not exist); other players and your own sounds are untouched
- *(in testing, 1702)* Pair request list: Escape no longer hides it (it has no title bar, so it could not be found again); right-click a player who sent you a request and pick "View Pair Request" to open the list and target them, and the chat link now always opens it

### Performance

- *(in testing, 1705)* Mac/Linux (Wine): at most 2 downloads run at once for the whole plugin, and every batch spaces file starts 50 ms apart, to stop crashes during download bursts; Windows is unchanged
- *(in testing, 1706)* Noises window: on by default and fully visible (new Only show window on hover option in Interface > Game UI), gear button opens those settings, and names glow while a player plays a matching sound (configurable rules, defaults plap red and bpmloop green)
- *(in testing, 1706)* Texture size cap: smaller copies are swapped in right away (the pair is re-applied once they are made), so In use and VRAM saved show real numbers; Capped counts only textures with a real smaller copy
- *(in testing, 1706)* Fixed a KeyNotFoundException in the RSP height check for race and gender combinations without a height factor; the check is skipped for them

- *(in testing, 1701)* File cache database backup: skipped at startup when the last backup is under an hour old, and no longer holds up downloads and cache writes while it copies
- *(in testing, 1701)* Database rebuild: counts the files once instead of re-reading the whole folder tree after every batch
- Pair data is applied across several frames instead of one
- Lighter per-frame work for name plates, sound polling, the Noises list and the Penumbra callback
- Logins and plugin start hash at most 8 new players per frame
- Downloads use free slots in strict priority order
- *(in testing, 1419)* Pair data applies and redraws run two at a time instead of four

### Security

- Server file hashes and file paths are validated so files stay inside the cache folder
- *(in testing, 1217/1218)* Downloads are limited to game mod file types, and files that look like programs or archives are refused and logged

### Other

- Fork-only settings live in their own vierai-config.json (migrated automatically once)
- New plugin icon and AI-generated code disclosure
- *(in testing, 1414)* Missing files are no longer re-downloaded automatically (use Force re-download for one player instead)
## Upstream PlayerSync changes

Changes made by the official PlayerSync developers, included in this fork through merges from upstream. They are not VierAI's work; credit goes to the PlayerSync team. Summarized from the upstream history.

### 1.15.6.0 (November 2026)

- Server API version 40 (required to connect to the current PlayerSync servers)
- Build updated to Dalamud.NET.Sdk 15 and .NET 10; Stagehand 0.5.5
- Intro wording: the file cache is now FileCache.db


### 1.15.5.16 and 1.15.5.17 (November 2026)

Fixes:

- Animation (.pap) files are now validated before they are applied, like .avfx and .tmb files
- Database lifecycle and recovery reworked; database driver updated
- Fix for mod filtering
- Fix for the server connection not shutting down cleanly
- Turning off height auto-pause now unpauses the players it paused
- NUL characters are cleaned up during the CSV cache migration
- Startup waits correctly when PlayerSync and Penumbra are updated at the same time
- A draw-wait timeout while building character data is now a warning and no longer stops the build
- File upload checks (FilesSend) are retried up to 3 times on network errors

All of these are merged into PSync 1.15.5.1700.

### 1.15.5.15 (November 2026)

Fixes:

- A new upload no longer starts while an earlier one is still running; the earlier upload is cancelled first (merged into PSync 1.15.5.1500)

### 1.15.6 (experimental, October 2026)

- Data application moved further off the game thread: async refactors, memory cache preload (including Penumbra), a fast path for full data applications, fewer database calls
- Max data applications default changed from 0 to 10
- Redraws are tracked per player; the old redraw manager and census code were removed; pets and minions no longer wait for render
- Waits for the initial redraw before calling Glamourer; downloaded bytes are hashed before the file is saved
- Competitive alternates: atex support and other improvements
- Fixes for stale migrations, partial data updates during uploads and large uploads; unused help tabs disabled

### 1.15.5 (August to October 2026)

- Option to target pairs on hover in the main window (upstream PlayerSync; the VierAI hover-only targeting builds on it)
- Service gateways to work around Cloudflare connectivity issues, with connection checks and a token refresh notification
- Phase two UI: hub window, location chooser, subscription and find tabs, change notifications
- Client-side pause list; option to turn off name plate colors in dungeons and PvP
- Stagehand stages: all-world stages, a banner and disabled buttons when Stagehand is missing, owner list limited to owned or moderated shells, too-new file format check
- Syncshell admin changes; upload timeout
- Fixes for stuck downloads, forbidden transfers, loading cached pair data, MCDF loading, and cache paths with any FFXIV-readable characters

### Earlier (July 2026)

- AVFX expansion validation with unit tests; more reliable expansion checks
- Concurrent download handling, partial data updates, empty file checks
- Dalamud v4 compatibility; fixes for addon plugin data and mod filtering; hover targeting for multiple target types
