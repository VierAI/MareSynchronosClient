# PSync changelog

> **!!! YOU MUST UNINSTALL THE OFFICIAL PLAYERSYNC RELEASE FIRST !!!** Running both at once is not supported.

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

**1.15.6.413**: the transfer usage page (Settings > VierAI > Downloads, or the chart icon in the main window title bar) now says how many files the upload check found already on the server, next to the uploaded bytes, for example "Uploaded 0 B (148 files already on server)". It is shown for this session, for each session in the list, for this month and in each month's hover text. Each file is counted once per session and once per month, however often the check runs again, and a file that was really uploaded is not counted; the count is saved in transfer-usage.json (old files still load, with 0), and files from before this version are not included. Two small follow-ups to 1.15.6.412: a restart that could not start the emote no longer sets the mode back to a looping emote (it is only logged), a restart skipped by the second pose check no longer marks the friend as noisy again, and the sound restart never touches your own character. Dependencies updated: MessagePack 3.1.9 and SignalR 10.0.13 (fixes for their published security advisories); ImageSharp stays at 3.1.12 because 3.2.0 needs a paid license key. Internal diagnostic lines for sitting friends no longer exist in the public build at all, and the public build script now says so when its leak check is skipped. Internal builds also log why a sound-only change skipped or forced a redraw (changed file types, whether face/hair/tail/transients or manip/Glamourer/heels/customize data differed, and the final decision).

**1.15.6.414**: DJ music with "skip the redraw for sound-only changes" turned on. When a DJ changed tracks, the plugin swapped the sound file and restarted their dance, but the game kept the old track loaded, so the new music did not play. The plugin now makes the game reload the dance's files before restarting it, then checks for about 3 seconds that the new track really loaded; if it did not, it redraws that player once (the old behaviour). The setting itself and its default are unchanged. Also: an internal source check for names and local folders in the code and tests.

**1.15.6.415**: crash protection no longer hides people's outfits after a crash that was not their fault. Before, when the game crashed while a friend's model files were loading, every one of those files was blocked for 7 days after a single crash, even when another plugin caused it, so a friend could lose half of their outfit (and the missing-parts fix gave up on them). Now one crash only marks those files as suspects, and they keep being used; a file is blocked only if the game crashes a second time while that same file is loading. If the game's crash log shows that another plugin crashed the game, nothing is blocked at all (the reason is written to the log). Files that an older version blocked after a single crash are turned back into suspects when this version first starts, so affected friends show up correctly again without clearing anything by hand. After you unblock or clear blocked files, the missing-parts fix tries again for the pairs involved, and when files are skipped because they are blocked you now get a short chat note (at most once every 30 minutes per pair) pointing to Settings > VierAI > Pairs & Files > Blocked files. Also: the DJ sound check from 1.15.6.414 now only runs for players whose sounds it can actually see, never redraws a player who just left, and stops cleanly when a newer change comes in; the internal source check also catches forward-slash user folders.

**1.15.6.416**: a new "Clamp >4k to 4k" option on Settings > VierAI > Texture Cap. When it is on (the default), other players' textures wider or taller than 4096 pixels are reduced so the longest side is 4096, keeping the aspect ratio, using the same method as the size options. It works even when the size cap is off, and even on models too large for any size; a smaller size that is switched on still wins. Your own textures are never changed. Existing settings get the option on when this version first loads (it can be turned off). The eye-texture size control is now a number dropdown followed by "px max for eye textures" (same values as before).


**1.15.6.417**: a new About tab under Settings > VierAI lists the fork's behind-the-scenes changes compared with official PlayerSync. Also: crash protection now only reads the crashing thread of the game's crash log (another plugin sitting idle on a different thread no longer decides whether files are blocked), and you get a short chat note if a friend's files were loading during another plugin's crash (they are still not blocked). The public source tree no longer fails its build when the internal leak-check script is not included.

**1.15.6.418**: the Memory budget has a new "Sort within a priority tier" setting with an (i) help icon. "Nearest first" (the default, same as before) holds the farthest people first when you are over the budget. "Cheapest first" orders people by their estimated VRAM instead, lowest first, so the most people fit; ties go to the nearer person. The priority tiers (listed, friends, party and alliance, direct pairs, everyone else) always come first and the setting only orders people inside a tier. To stop people popping in and out, nearly equal costs count as equal, someone who is already shown counts as a bit cheaper than they are, and the existing resume margin and minimum hold time still apply. People whose VRAM is not known yet (nothing downloaded) are placed after everyone with a known cost in their tier. Existing settings keep "Nearest first". The Memory budget screen also has Apply and Revert buttons now: changes you make there (including the on/off box, the cap amounts and the sort setting) are kept as pending and shown with an "Unsaved changes" note, and only take effect, are saved and re-check who is shown (once) when you press Apply; Revert drops them, and leaving the tab or closing settings keeps them pending. On that screen the options of the mode you did not pick are greyed out and show what they stand for, without changing your saved values: with Auto selected, the Manual cap field is greyed and shows the cap Auto is using right now (if Auto cannot run on your PC, the manual cap stays editable because it is the one in use), and with Manual selected, the Auto headroom fields are greyed and show your saved values and what Auto would keep free. The greyed fields follow the mode in the dropdown even before you press Apply. The crowded cap, resume margin and hold time apply in both modes and stay editable. The About tab mentions the sort option and Apply. Also: a shrunk texture copy that fails to save no longer leaves a stray temporary file behind.

**1.15.6.419**: the eye-texture size control is now a real maximum: other players' eye textures larger than the chosen size (for example 2048) on their longest side are reduced to it, keeping their aspect ratio, and ones already at or under that size are left alone. The size tiers never shrink eyes; the 4K clamp is already satisfied because the sizes go up to 2048. Existing settings keep their chosen size, and the label is still "px max for eye textures". Also: when only the 4K clamp is on, oversized textures are found by reading the file header instead of parsing every model (so the default-on clamp is cheaper), and turning the clamp or a size off takes effect the next time that player is applied. Crash logs from the game are read the way Dalamud actually writes them (the exception text in Additional Information, and managed names that include an argument list). In Cheapest first, people with no VRAM estimate yet are ordered like a typical person in their tier and can be shown so their size can be measured, instead of staying hidden.

**1.15.6.420**: build tooling only, no change to how the plugin behaves (it plays exactly like 1.15.6.419). The public source tree builds cleanly with CI=true, and the internal-only leak-check scripts are kept out of it again.

**1.15.6.421**: Texture Cap: the clamp is now "Clamp max texture size to" with a 1k, 2k or 4k dropdown, indented under the size cap. Existing settings keep the clamp on at 4k. With a clamp below 4k, the shrink sizes at or above it are greyed out (a 2k clamp greys out 2048) and eye textures are kept at or under the clamp too. The eye dropdown now shows the size with px inside the dropdown (256px, 512px, ...) followed by "max for eye textures". Muting a player now stops their music again when "skip the redraw for sound-only changes" is on (the mute was treated as a sound-only change, so nothing was reloaded). Also: a texture cap change now takes effect for players whose smaller copies were already on disk; smaller copies older than 30 days, or beyond 4 GB, are deleted at startup and made again when needed, and making a copy reads only the part of the file it keeps; crash protection recognises more of its own code in crash logs (lambda and async frames); profile pictures are decoded only as PNG or JPEG, one frame and without metadata, which keeps known image-library issues (TIFF and color-profile parsing) out of reach; a hand-edited eye size in the settings file is kept between 256 and 4096 px.

**1.15.6.422**: The image library (ImageSharp) is updated to 3.2.1, which fixes its known security issues. Profile pictures are still decoded only as PNG or JPEG, one frame and without metadata. A muted DJ no longer gets a full reload on every track change when "skip the redraw for sound-only changes" is on.

**1.15.6.423**: Unmuting a player right after muting them brings their sound back again. Before, an unmute that arrived while the mute was still reloading the character was dropped; it now waits for that reload and then runs once, using whatever mute setting is current by then.

**1.15.6.424**: new option on the Noises screen, under "Auto-unmute when a muted player plays a whitelisted sound": "Prioritize players playing a whitelisted sound" (off by default). When a player's data holds a sound on your Noises whitelist (a DJ's tracks), their downloads go first, in the top priority tier, including files already waiting; when their next data has no whitelisted sound they go back to their normal tier. It only changes download order and never mutes or unmutes anyone. Also: a reapply that was queued behind a running one keeps whether it was forced, and a reapply that stops early (the player left view or is held) no longer leaves its "reapply by hand" flags set for the next apply; more tests around the 422 and 423 fixes. Noises window: after you blacklist a sound and the auto-mute strips it, that player's row now shows as "(blocked)", dimmed, with the tooltip "Blocked (blacklisted) - Sound removed, not playing", and is dropped after a few seconds; loads of a stripped sound no longer restart the row's fade timer.

**1.15.6.425**: Adding a word to the Noises blacklist now silences a player who is already playing a matching sound right away: they are re-applied and redrawn at once, so a looping sound stops instead of playing on until their next change. A blocked sound still does not auto-mute the whole player. "Prioritize players playing a whitelisted sound" now moves only that player's sound files to the front of the download queue (their other files keep their normal place), and editing the whitelist re-sorts downloads that are already waiting. A player's sounds no longer start and then restart when they first load: with the texture size cap on, their first load now waits a few seconds at most for the smaller textures and applies once, instead of applying full size and redrawing them again a few seconds later. More tests.

**1.15.6.426**: The texture size cap no longer redraws players to swap in smaller textures. Clothing, accessories and weapons switch to the smaller copy in place (the item reloads, the player is not redrawn, sounds keep playing). New choice next to "Enable texture size cap": "Gear only" (default) or "Gear and bodies". Gear only never shrinks skin, faces, hair, ears, tails or mounts; existing settings start as Gear only. Gear and bodies also shrinks those, and since a body texture only reloads on a redraw, a player gets at most one redraw for it (none for a settings change; it shows on their next load). Cap decisions are remembered between sessions, so a returning player loads with the smaller textures straight away, and the short first-load wait now only happens for textures never seen before (and not when many players are loading). Players coming back into view, crowd holds lifting and cutscene-end reapplies no longer redraw anyone when nothing changed, and a quick in-and-out of view only reapplies once. A change in a player's meta data alone no longer forces a redraw. Each forced reapply is now logged with what asked for it. The texture cap tab shows the VRAM saved this session and in total (gear and body), kept across sessions. Also: a whitelist edit that newly blocks a playing sound silences it right away, a cancelled silence no longer redraws a later unrelated apply, and only files used purely as sounds get the whitelisted-sound download boost. More tests.

**1.15.6.427**: A player coming back into view is only reapplied without a redraw when their files are all still there; if any file is missing, was evicted, or the cache was cleaned, the full reapply runs and downloads it again. Changes that only touch height, scale, skeleton or other body shape settings (RSP, EST, GMP, ATCH, SHP, ATR) redraw the player so they show; other small manipulation changes (gear, item and equipment settings) still do not redraw. When a sound-only change skipped the redraw but the player turns out not to be in a looping emote when the restart is due, they are redrawn once instead of left silent. The saved texture cap decisions file is smaller, capped in size and saved without blocking, and the forced-reapply log (light reapplies at debug level, players named by alias or ID) were tidied. The download queue no longer gets stuck on "+N waiting": idle upper-tier shares are lent down (only a small reserve stays for listed, friend and party players), a slot handed to a download that was cancelled at the same moment is given back, finished or disconnected transfers always leave the overlay (rows with no work for two minutes are dropped and logged), every download end is logged, and the overlay names the waiting players.

**1.15.6.428**: A cancelled download no longer frees a slot that another download of the same file is using. Download-end and stuck-row logs name players by alias or ID (or the batch type), not character names, and empty batches are logged at debug.

**1.15.6.436**: The Noises list in the main window no longer fills up with default game sounds (footsteps, weapon and ability sounds) or with players who only have sound files loaded but have not played one. A sound is listed only when a player actually plays a custom sound file, and players whose sounds are all on game volume channels you muted are hidden in the main window the same way the Noises window hides them. Muting, the blacklist and height pause are unchanged.

**1.15.6.437**: Downloads no longer sit on "Finalizing" while the cache drive catches up. A finished download used to hold one of the finishing slots until its file was written, and every write went through a single disk thread, so a big burst queued up behind it. Now a file gives its slot back as soon as it is unpacked and checked, and three write workers save files to the cache on a PC (Wine and Mac keep one). Unpacked files waiting to be written are capped at about 384 MB, so a burst of a thousand files cannot fill memory. A file still counts as done, and is saved to the cache list, only after its write finishes.

**1.15.6.438**: Auto Height Pausing is back under Settings > Performance, in the same place and layout as before 434, without the removed whitelist-sound override. The VierAI > Height Pause tab and the one-line pointer on the Performance page are gone. Your existing height-pause settings are unchanged.

**1.15.6.439**: Finishing downloaded files now respects download priority. Before, a priority player's files could wait behind a big batch from someone else at every step after the download (the finishing slots, the memory cap for unpacked files, and the cache write threads), because each step went strictly in arrival order. Now each step serves the best tier first (your priority list, then in-game friends, party, direct syncs, everyone else), and files in the same tier still go in the order they arrived. A file that is already being unpacked or written is never interrupted. If the same file arrives from two batches at the same moment it is now written once, instead of one copy failing to save and being downloaded again. No settings changed.

**1.15.6.444**: Security and stability fixes for the public release. Downloads and other web requests no longer follow redirects automatically; redirects are followed only after each step is checked against the same address rules, and every address a server name resolves to is checked so a name cannot point at a local or private address. The Discord login link a server sends is opened only when it is a normal https link. File swaps from other players or character files with unsafe paths are skipped. After a redraw, Customize+ and heels are reapplied on the game thread again. A cancelled or failed apply can no longer leave a player's updates stuck. The public release check now also scans documentation and settings files.

**1.15.6.443**: DJs and whitelisted sound players now load first and their sound shows up reliably. A player whose sound is on your whitelist now gets the top download and finishing priority for their whole batch (it used to be only the sound file itself), including in the crowd budget and the "not drawn yet" defer. The sound-only check now waits up to 8 seconds (it was 3) for the new track to load and, if the track never loaded, does one full redraw with an emote stop and restart and then checks once more instead of replaying the old track. A late load cancels the pending redraw. When another player's sound is removed while a looping emote runs, and it is not a mute or blacklist removal, the full redraw is skipped. New rate-limited diagnostics help trace missing or cut-off tracks. The main-window performance warning shows the triangle delta symbol again.

**1.15.6.442**: Texture size cap savings are now accurate: the "saving now" number counts only players currently in view (players who leave, unload, pause or zone out drop off) and uses estimated texture memory read from each texture's header instead of file size. The per-player list moved to its own window (button in Settings, or `/psync texcap`) with a 2-hour graph of saved memory and % of your GPU's VRAM, markers where cap settings changed, and a breakdown by size rule. Settings keeps a one-line summary.

**1.15.6.441**: Finishing downloaded files always follows your download priorities again. 1.15.6.440 let any file that had waited 4 seconds go next regardless of priority, so with long waits a zone-sync file could finish before a prioritized one. That waiting rule is removed: the best priority tier is always served first in the finishing slots, the unpack memory budget and the cache write threads, and files in the same tier stay in arrival order. A lower-tier file never takes memory budget that a waiting higher-tier file needs, and a very large top-tier file still goes through once nothing else is being unpacked. The per-file finishing-time log line now shows the priority tier, and the one-minute summary adds count and p50/p90 wait per tier.

**1.15.6.440**: Finishing downloaded files is faster and fairer. The cache write threads now run at normal disk priority (6 on PC instead of 3; Mac/Wine unchanged), a file that has waited more than a few seconds is served next whatever its priority tier, and the unpack memory cap now reserves room for a file before it takes a finishing slot, so a slot is never held while waiting for memory and the cap still holds during big bursts. The file-type cache database (xivdatastorage.json) is saved at most once a minute (and on exit) without a backup copy every time, and the cache check memo at most every 45 seconds, which removes a large amount of constant disk writing. A one-line finishing-time summary is logged once a minute. Security: login tokens and keys are no longer written to the log, download links and gateway names from the server are checked before use (https only, no local or private addresses unless your configured server is one), signed download links are shortened in logs, and an unpacked file can no longer grow past a sane size. Redraw fixes: three automatic fixes no longer leave a stray full redraw armed when their reapply is dropped, and a queued light reapply stays light. Noises: the blacklist option is now called "Remove blacklisted sounds" (still on by default); muting the whole player when a blacklisted sound plays is a separate option that is off by default.

**1.15.6.435**: The option to let players playing a whitelisted sound past the height limit has been removed. Height auto-pause is again a normal two-way pause: oversized players are paused on the server, so they also stop receiving your look. Auto Height Pausing stays under VierAI settings. The rest of 434 is unchanged: transfer bars show "Finalizing", more files can finish at once on a typical PC, and healthy textures are not re-downloaded as broken.

**1.15.6.434**: Transfer bars show "Finalizing" (with a file count) while files are being unpacked after the download finishes, instead of sitting at a full X/X MB. More files can finish at once on a typical PC (Mac and Wine are unchanged). Healthy textures in the cache are no longer treated as broken and re-downloaded (the header check was misreading some mip offsets). The height-pause whitelist override still works after a plugin reload, and a player who was height-paused before their sound starts will unpause when that sound is received, then be checked again for height about 30 seconds after it stops. Auto Height Pausing, including the whitelist override, is now under VierAI settings (your existing settings are unchanged).

**1.15.6.429**: New option next to Auto Height Pausing: "Allow players playing a whitelisted sound past the height limit" (off by default). When it is on, a player playing a sound on your Noises whitelist (for example a DJ's track) is not auto-paused for height. Blacklisted sounds do not count. If that sound stops, the height pause can apply again after about 30 seconds so a track change does not flicker. The download "Priority tier" log now names players by alias or ID (or the batch type), not character names.

**1.15.6.430**: The "Allow players playing a whitelisted sound past the height limit" option no longer pauses someone for height just because they went offline or their files were gone after a track change. Height is checked again only when their data can be reapplied, using the same ignore list, direct-pair exemption and height limit as usual. The option's help text now says it uses the same file-name match as the Noises whitelist, not a check that the sound is currently playing. A skip of the height pause is logged once when that decision changes, not on every apply.

**1.15.6.433**: Remembered sound file names for the height-pause whitelist override are no longer cleared when a player goes offline. Turning the option on, or adding a sound to the Noises whitelist, can unpause a player who was already paused only for height even after they have gone offline.

**1.15.6.432**: Sound file names used for the height-pause whitelist override are now remembered whenever a player's sounds change, and they are kept even when the option is off. Turning the option on, or adding a sound to the Noises whitelist, can unpause a player who was already paused only for height. Those remembered names are cleared when the player is unpaired or blocked, when they no longer have any sound files, or when everyone is cleared on disconnect.

**1.15.6.431**: After a player playing a whitelisted sound stops, the height pause is checked again after about 30 seconds when they are still present (a bug in 430 skipped that check). Turning the option on, or editing the Noises lists, can also unpause someone who was paused only for height even if they are offline, using their last known sound file names.

### Features

- **VierAI settings page** *(in testing)* [1.15.6.302]: every VierAI setting now lives on one "VierAI" page in Settings, with tabs for Noises, Animations, Downloads, Pairs & Files, Texture Cap, Memory and Diagnostics. Nothing was reset: your saved settings carry over. The Noises window gear opens the Noises tab.
- Noises window and Noises folder in the main window: see who is playing modded sounds, hover a row to target them, mute or pause from the list; detection counts only a player's own sounds; unmuting or Reapply Last Data restores their music, looping emote sounds and speaker icon
- Sound icon next to pairs (active or fading) with a speaker wave; optional speaker on name tags
- Download priority: five tiers (listed players, in-game friends, party and alliance members, direct pairs, everyone else), Priority settings tab, Prioritize in the Pair Data menu; nearer players first within a tier (whole alliance in the party tier *(in testing, 1216)*)
- Downloads window shows only active transfers with names; bars show Waiting when idle and keep a transfer's progress between file groups
- Texture size cap (off by default): shrinks oversized textures on tiny models, judged by the model's real size; eyes keep at least 2K
- Syncshells show how many members you can only reach through that shell, as a green (N)
- Noises: configurable fade time (10-300 s); stable row order; buttons on hover; red icon for muted rows
- Right-click menu: Reapply Last Data moved to the top level and Send Pair Request moved into the Pair Data submenu (the Reapply and Send Pair Request actions themselves are upstream PlayerSync; VierAI only moved them)
- *(in testing, 1216)* Right-click menu: Override auto pause for players paused by the VRAM, triangle or height threshold
- *(in testing, 1216)* Settings > Debug: 'Allow local debug tools to read pair info' (off by default)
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
- *(in testing, 1417)* Settings > Sync: count of blocked files, with a button to clear them
- *(in testing, 1424)* Help > Their Pair Data > Workload tab: how many pairs are online, visible, loaded, waiting, applying or paused, with total file size, estimated VRAM and triangles, and a sortable top list
- *(in testing, 1423)* Local debug tools (only with 'Allow local debug tools to read pair info' on) can read per-pair file size, VRAM and triangle estimates
- *(internal debug builds only, not in public releases)* Settings > Debug > "Dump all sync info" (or /psync dump): writes one local text file with every player and pair in view (permissions incl. sounds/animations/VFX off, noise state), the files received and applied per pair by type (game path -> file and source: PS cache, local mod, file swap or raw), what Penumbra has loaded on them now, recent sound (.scd, incl. VFX-bound under vfx/) and VFX/animation loads per object with a modded flag, and the sounds the game is playing right now matched to the nearest object. Read-only; mute behavior is unchanged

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
