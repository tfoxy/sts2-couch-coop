# Changelog

What changed in CouchCoop, written for the people who play with it. Each release on
[GitHub](https://github.com/tfoxy/sts2-couch-coop/releases) carries the section below it verbatim.

The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and versions follow
[semantic versioning](https://semver.org/spec/v2.0.0.html). Sections are drafted from the
`Changelog:` trailers on commits — see [docs/commit-and-release.md](docs/commit-and-release.md).

## [Unreleased]

## [0.7.4] - 2026-12-18

### Added

- Hand cards follow your finger or mouse right away in the new renderer, instead of waiting for the host.
- While art loads, the new renderer shows a blurred preview of cards, relics and characters, and no longer shows white shapes for creatures that are still loading.
- Enemy intents bob and animate smoothly in the new renderer.
- Taps and drags on the stream show sooner, and an experimental setting in the stream options answers touches from a background worker.
- Phones and tablets use compressed textures in the new renderer, using less memory. Hosts can prepare them ahead of time from the QR dialog.
- Resizing the browser, going fullscreen or another player joining no longer reloads the new renderer.
- Browser audio also works when watching the host's own game.
- On game v0.115 and later, the HTTPS setup file is saved in the game's mod data folder.

### Changed

- Phones and tablets start with lighter stream effects for faster taps: only the room background is frozen, so other effects keep moving. Settings can restore the full effects.
- The new renderer preloads card, relic and interface art while you wait in the lobby, and redraws unchanged text with less work.
- Streamed combat and event backgrounds run much smoother on phones.

### Fixed

- On the stable game branch, the QR panel hotkey and the keys in couch dialogs work again.
- Card handling in the new renderer matches the game: a card let go before the play area goes back to your hand, a card that needs a target rises as soon as you drag it into play, an unplayable card no longer floats above your hand, and a held card lifts and drops at the game's play line.
- With Raise Hand on, a dragged card's arrow and return point follow your finger, and "Raise held card" works again.
- Hand cards, and the number above each one, move smoothly and together on phones.
- Mods that use their own network channel reach couch seats, and couch seats in a Steam-hosted game no longer count as missing mods.
- Player seats no longer sometimes fail to join the lobby when another mod changes how the game starts.
- Host music and ambience reach browser players again when RitsuLib is installed.
- Particles and animated effects in the new renderer no longer play in slow motion.
- Faded effects such as the low-health vignette show at full strength again.
- Older Android phones and tablets no longer freeze on the first frame, and Mali-G615 phones no longer show white flickering blocks.
- Phones returning from another app get the host view back without a reload.
- The player list, the streamed view and a seat's sound cues no longer sometimes stop after the game drops a scheduled update.
- A watching browser no longer keeps access after the host turns couch play off, and with every screen shared the host view no longer flashes a notice on screen changes.
- The static background setting matches the shop again, and interface art is preloaded in the lobby again, on current game versions.
- Streaming seats no longer create files outside the game's mod storage.
- The Linux installer checks both the `root` and `steam` links in the Steam configuration directory.

## [0.7.3] - 2026-12-02

### Added

- Install or update CouchCoop from GitHub with one command on Windows, Linux or macOS.
- Sound effects arrive on time on slow phones instead of queueing behind music downloads, and repeated ones start on time after a reconnect.

### Fixed

- Music, ambience and sound effects in the browser hold up much better on slow phones: they no longer go silent mid-session, fall seconds behind, or glitch as often, and they recover when Chrome suddenly starts playing them late.
- Sound effects play for viewers of the experimental stream audio even when a seat cannot capture them.
- Players whose game cannot load the new renderer, including Windows players with Smart App Control and games that cannot load its audio, get the classic view instead of a crash.
- The treasure chest, and the relics inside an opened one, show again on iPhones and Safari instead of a black room.
- A game texture no longer stays missing after the new renderer resyncs, and shader outlines stay in place on textures a phone shrinks to fit.
- The native seat app's input indicator shows when a tap went through.

### Changed

- The host stutters less when the join code is opened and when a viewer's stream starts.
- Phones use far less memory for game textures once they have been drawn.

## [0.7.2] - 2026-11-26

### Fixed

- CouchCoop runs on game v0.114.0. If a later game update breaks one part of the mod, such as the host button's hotkey, only that part switches off and the rest keeps working.
- Animated characters and monsters no longer go missing from the new renderer when the host plays in a window.
- Opening the new renderer on the host no longer freezes the game for half a second.

### Changed

- CouchCoop now needs game v0.111.0 or newer, on the normal game or the public beta. The separate build for v0.107 is gone, since the normal game has moved past it.

## [0.7.1] - 2026-11-23

### Added

- Map drawings and other in-game overlays now appear in the new renderer.
- A host started with --headless can show its own game with the new renderer.
- New-renderer options for weak devices: still spines, still particles, still shaders, static background.
- Static background on the new renderer now also covers the character-select screen.
- Many animations in the new renderer now play smoothly in your browser, even on a slow network
- The new renderer keeps several frames in flight, so slower networks don't halve it.
- The host can show its own game with the new renderer while playing in a window, letterboxed to the viewer's screen.
- New renderer: a Stream pacing option can save host work on the same machine or a local network, and switches back by itself on slower networks.
- Host errors now show a page with a report you can copy to paste directly in the Workshop discussion.

### Fixed

- A headless host now shuts down promptly and cleanly when it is stopped.
- A windowed host now saves and exits cleanly when it is stopped, and closing the game while a phone is joined no longer crashes it.
- Falling Star and other cards with a missing sound no longer mute browser audio.
- Fix brief particle flashes missing with still particles on the new renderer.
- Fixed static backgrounds staying live after rejoining a browser seat.
- The new renderer now follows Widescreen stretch and window resizes, and a shared seat
- The new renderer now places enlarged event options and reward text where the old one did.
- Static background in the new renderer no longer reloads the view or turns live again.
- The new renderer responds a frame sooner, most noticeably on slower networks.
- The new renderer no longer falls back to the old one when a phone rotates or resizes.
- The error page now shows where the game's log file is without scrolling.

### Changed

- Scenes in the new renderer can load their textures and shaders sooner
- The new renderer stutters less when a phone enters a scene with many effects.
- The new renderer frees the old renderer's graphics memory while it draws.
- Static shaders also make the stream redraw only what changed, much faster on weak phones.

## [0.7.0] - 2026-11-16

### Fixed

- Let browsers play single player with Couch play.
- Display the new renderer checkbox in the mirror settings.
- Fix many glitches of mirror settings not working correctly in the new renderer. Now it behaves more like the old renderer.
- Keep the new renderer running when an asset cannot be downloaded.
- Renderer switching keeps the screen aligned, and streaming uses the browser address.
- Give slow Mac seats time to start before stopping them

### Changed

- The new renderer uses less CPU on phones and browsers, especially on busy screens

## [0.6.0] - 2026-11-13

### Added

- Support for the new beta (v0.113.0)
  - Blitz and Dread runs can be joined.
    - Blitz shop shows the confirm button
  - The Fool
    - Impaled arrows show in the enemies
    - Melodies and arrow count (to the left of the energy count) show properly
- The new renderer (hidden for now)

## [0.5.3] - 2026-10-22

### Fixed

- List Wi-Fi ahead of other non-ethernet adapters

## [0.5.2] - 2026-10-21

### Fixed

- Support serving frontend files when Vortex mod-manager symlinks the install dir.

## [0.5.1] - 2026-10-19

### Added

- Choose whether the game stays clear of screen cutouts and the home indicator with Safe-area padding, on by default for iPhone.

### Fixed

- Keep the game clear of phone cutouts and home indicators (thanks KyleJKistner).
- Avoid duplicate asset extraction when several browsers join together (thanks KyleJKistner).
- Reconnect phones after sleep or interrupted connections without immediately restarting their game (thanks KyleJKistner).
- Keep loading work active and avoid delaying healthy connection reports behind another player's launch (thanks KyleJKistner).
- Preserve player names across restarts and saved-run joins (thanks KyleJKistner).

Thanks to [KyleJKistner](https://github.com/KyleJKistner) for the reports, patches, and macOS/device testing behind these fixes.

## [0.5.0] - 2026-10-16

### Added

- You can now invite couch co-op players from Daily Challenge and Custom Mode using the QR button.
- Host browser access now pauses outside multiplayer play and while native menus are open.
- Connect directly by IP over HTTPS after installing your host's public certificate.
- Audio (Beta) is now visible in mirror settings.

### Fixed

- Choose your network and connection method separately, with clearer explanations when an option is unavailable.
- Connection methods now show their URLs, with clearer guidance for unavailable choices.

## [0.4.2] - 2026-10-10

### Fixed

- Fixed Windows players failing to join when another mod unpacks files to the temp folder
- Fixed Linux and macOS seats crashing the host or failing to join over shared temp files
- When a player's game is refused because a mod failed to load in it, the connections panel now says so and points at that player's log, instead of reporting a lost connection.
- Connection reports for a player's game that never answers now say what the host observed, which makes the cause easier to find.

## [0.4.1] - 2026-10-09

### Added

- Browser players can join through the host's one browser port, with direct seat ports available when preferred.
- Players can turn on game audio in the mirror settings (hidden until stable enough); it follows their own in-game volume settings.
  - Game sounds on the secure (HTTPS) phone link no longer lag during busy combat turns.
  - Clarify the beta audio setting and its performance and HTTPS tradeoffs.

### Fixed

- Card descriptions, Ancient text and tooltips with inline icons now appear in Canvas across languages.
- Fixed the web client freezing mid-animation (rewards not appearing) after an enemy dies to Doom.
- Fixed browser refresh preventing players from rejoining a saved multiplayer lobby.
- Couch players can join saved multiplayer runs without changing .NET JIT settings, and connection reports explain when the host transport did not start.
- HTTPS setup starts only after its QR option is selected.
- Fixed unreadable Stage and text rendering choices in WebKit.

## [0.4.0] - 2026-10-04

### Added

- Mirror viewers can choose a Rust canvas stage in Settings while DOM remains the default, except for WebKit browsers (Safari on macOS and any browser in iOS).
- Add an optional MSDF text setting for the canvas view.

### Fixed

- Canvas specific:
  - Canvas keeps supported map content visible and offers retry on renderer failure.
  - Fixed black reward screens on the canvas stage so reward text and taps work again.
  - Event choices now show styled text and energy icons on the canvas stage.
  - Canvas viewers can see selected-card ripples, rarity glows, and event text.
  - Hand cards stay in the correct place on wide canvas screens.
  - Phones no longer redraw the whole combat every frame once the end-turn button glows
  - Canvas text no longer sits slightly up and to the left of where the game draws it.
  - Fixed outlined/tinted label colours on the canvas renderer matching the game.
  - Dragging the map on the canvas stage no longer makes it jump back and forth.

### Changed

- Canvas specific:
  - The canvas renderer uses noticeably less CPU during busy combat.
  - The canvas renderer uses far less CPU during busy combat.
  - Dragging and aiming cards on wide phones is much smoother.
  - Aiming and dragging cards on wide phones does less work per frame.
  - The canvas renderer copies one fewer full screen per frame, so phones do less work.
  - Phones spend less GPU time presenting each frame of the game view.
  - Idle combat no longer wakes the browser for frames the game view does not draw
  - Idle combat animations cost the browser less CPU on phones
  - Idle animations in combat are smooth on the canvas renderer.
  - Combat uses less battery on phones while nothing is happening.
  - Combat uses less CPU on phones with the canvas renderer.
  - Playing a card no longer makes the browser view stutter while its text redraws.

## [0.3.4] - 2026-09-26

### Fixed

- Drive hosting-end detection off the screen event, not a poll, improving performance
- Read the roster on game signals, not a state subscription
- Read the lobby player cap without a full state snapshot
- Decide detach-versus-release without a full state snapshot
- Read the lobby gates without a full state snapshot
- Lobby character and name changes now reach every connected viewer.

### Changed

- Couch seats that dropped mid-run are now cleared only after you leave the run and lobby.

## [0.3.3] - 2026-09-25

### Fixed

- Fixed couch players getting stuck at run start when a Steam friend joins.
- Stop idle scene monitoring when browsers disconnect while keeping active multiplayer seats available for reconnection with a fresh scene.
- Every translation was reviewed: mistranslated and machine-sounding text is fixed in all 13 languages, the Couch Co-Op name is no longer translated, and phone screens no longer show raw placeholders such as {値}.
- The phone's settings panel title now reads naturally in every language.
- The mod now calls the game 《杀戮尖塔2》 in Simplified Chinese, as the game itself does.

### Changed

- Hosting with phones connected does much less background work per phone, reducing stutter and memory growth during long sessions.

## [0.3.2] - 2026-09-23

### Fixed

- Fix browser taps and keys doing nothing while BaseLib's log window is open.
- A player's game that can't reach the host is no longer reported as a Steam Cloud risk.

## [0.3.1] - 2026-09-23

### Fixed

- A controller on the host PC now controls only the host's game, instead of also moving every browser player's game at the same time. The fix now targets Steam Input (without it it was working fine).
- Players on a phone or browser see the ancient, shop and combat backgrounds again when Static background is on.
- The shop's static background is centred again instead of showing only its top-left corner.

## [0.3.0] - 2026-09-22

### Added

- A gamepad now plays the browser client — phone or Steam Deck — over an HTTPS join link.
- A keyboard attached to the browser client now plays the game.
- Quality is now a mirror setting: pick a level and the effect options follow it.
- The join QR screen can turn off a mod for browser players when it crashes their game.
- The join QR code is now in the pause menu, so a player whose phone dropped out can scan back in without abandoning the run.
- Couch Co-Op now copies your save profile aside before the first browser player joins.
- When co-op can't start because the game runtime never attached, the log now says exactly that instead of reporting the lobby as "not host".
- Add stand in for a creature whose spine art is late or absent
- Add a quiet copy button beside the QR dialog's join URL
- Animate the game's rich-text effects in the browser client

### Fixed

- A player's game is stopped if it cannot promise to leave your Steam Cloud saves alone.
- A player's game that joins then stops responding is no longer reported as a save problem.
- Headless co-op seats no longer respond to the host controller.
- A hand card no longer dips below its place in the fan and drifts back when it stops being focused.
- A hand card no longer dips below its place in the fan and drifts back when it stops being focused on the canvas stage.
- Browser diagnostics now show stage fit without accumulating duplicate animation rules.
- Static backgrounds no longer restore live scenery when a still image fails to load.
- Fixed a crash that could take the game down a few seconds after startup.
- Windows players no longer get a "mod will not be loaded" error in their log at launch.
- Browser players' games no longer crash as a run starts with a mod like Minty Spire 2 on.
- A browser player's game now loads its mods in the same order as the host's.

### Changed

- The mod no longer keeps a timer running four times a second for the whole session — it now only does work while a co-op lobby is actually on screen.
- Reduce initial browser memory use when joining the Neow event.
- Start iPhones with shaders and particles off to avoid crashes. Show baked stills when shaders or particles are off (card ripple and glow)
- Add an opt-in retained canvas subtree cache for performance validation.

## [0.2.3] - 2026-09-16

### Fixed

- The extra games launched for browser players no longer write into your Steam Cloud saves, or take
  over the run you had in progress. If an earlier version overwrote your profile, see
  [docs/save-recovery.md](docs/save-recovery.md) for how to get it back.
- Fix custom sounds from other mods crashing the client (e.g. selecting Downfall character in the character select screen)
- The mod now loads on a macOS install instead of refusing because it could not tell which game build it is.
- macOS browser players now use isolated local game profiles.
- A cache that cannot be set up no longer stops the mod from loading.
- A cache write is no longer refused for the rest of a session when free space cannot be measured.
- The host no longer claims nothing can reach it while phones are already connecting.
- A taken seat port now tells you to close whatever is holding it, rather than to restart the game.
- The host's connection panel now tells you when a player's device cannot reach the game it was given, instead of telling you to reload their browser.
- The host is now warned when another program on the computer is using one of the ports Couch Co-Op gives players, instead of finding out only when a rejoin fails.
- A phone that cannot reach its own game view now waits for it instead of making the host restart that player's game over and over, and a join refused because of a blocked or busy port now says what to do about it.

## [0.2.2] - 2026-09-15

### Changed

- Serve both game branches from one payload

## [0.2.1] - 2026-09-14

### Fixed

- Cache now keeps two version folders at most, named by version

## [0.2.0] - 2026-09-14

### Added

- CouchCoop now runs on the game's public-beta branch.
- Steam Workshop metadata is localized for all supported Slay the Spire 2 languages.
- Log in lobby was replaced with a Connections panel in the QR code dialog. For each device, it shows connection progress and any issue that may have happened.

### Fixed

- Taking a reward on a phone now goes through the game's own button, so a potion you have no room for is declined instead of vanishing
- Fixed a reward row being taken instead of highlighted when you tapped it again after tapping somewhere else
- Hosting with a player-limit mod installed now really admits more than four players.
- CouchCoop's in-game buttons (e.g. QR code dialog button, other buttons inside the QR dialog interface) can now be activated with a controller (such as when hosting from the SteamDeck and using its controller to open/close the QR code dialog).
- A player's game now refuses to join when it is running a different copy of the mod than the host, and says which one it loaded, instead of failing with an unexplained timeout.
- Cached art is now kept per game version and per Steam branch, so switching between the stable and
  beta branches — or playing after a game update — no longer shows art left over from the other
  build. Phones drop their saved copies on the same change, and the host keeps at most two caches
  and clears out anything older.
- A player's game window is no longer closed for taking too long to start on a slower host.
- Player names now appear correctly in the host's activity panel in every language.

### Changed

- Workshop uploads now record which build they came from, so a published item can be traced back to
  the release it was packaged from.

## [0.1.1] - 2026-09-11

### Changed

- Raise-hand cards now start switched off on every device, phones included. Turn them on per device
  if you want them; the setting is remembered, and a `?raiseHand=` link still wins.

## [0.1.0] - 2026-09-11

First public release. Turn the phones, tablets and laptops on your network into browser clients for
a local Slay the Spire 2 co-op session — no app to install on the other devices, and no `sts2` CLI
needed to run the mod.

[Unreleased]: https://github.com/tfoxy/sts2-couch-coop/compare/v0.7.4...HEAD
[0.7.4]: https://github.com/tfoxy/sts2-couch-coop/releases/tag/v0.7.4
[0.7.3]: https://github.com/tfoxy/sts2-couch-coop/releases/tag/v0.7.3
[0.7.2]: https://github.com/tfoxy/sts2-couch-coop/releases/tag/v0.7.2
[0.7.1]: https://github.com/tfoxy/sts2-couch-coop/releases/tag/v0.7.1
[0.7.0]: https://github.com/tfoxy/sts2-couch-coop/releases/tag/v0.7.0
[0.6.0]: https://github.com/tfoxy/sts2-couch-coop/releases/tag/v0.6.0
[0.5.3]: https://github.com/tfoxy/sts2-couch-coop/releases/tag/v0.5.3
[0.5.2]: https://github.com/tfoxy/sts2-couch-coop/releases/tag/v0.5.2
[0.5.1]: https://github.com/tfoxy/sts2-couch-coop/releases/tag/v0.5.1
[0.5.0]: https://github.com/tfoxy/sts2-couch-coop/releases/tag/v0.5.0
[0.4.2]: https://github.com/tfoxy/sts2-couch-coop/releases/tag/v0.4.2
[0.4.1]: https://github.com/tfoxy/sts2-couch-coop/releases/tag/v0.4.1
[0.4.0]: https://github.com/tfoxy/sts2-couch-coop/releases/tag/v0.4.0
[0.3.4]: https://github.com/tfoxy/sts2-couch-coop/releases/tag/v0.3.4
[0.3.3]: https://github.com/tfoxy/sts2-couch-coop/releases/tag/v0.3.3
[0.3.2]: https://github.com/tfoxy/sts2-couch-coop/releases/tag/v0.3.2
[0.3.1]: https://github.com/tfoxy/sts2-couch-coop/releases/tag/v0.3.1
[0.3.0]: https://github.com/tfoxy/sts2-couch-coop/releases/tag/v0.3.0
[0.2.3]: https://github.com/tfoxy/sts2-couch-coop/releases/tag/v0.2.3
[0.2.2]: https://github.com/tfoxy/sts2-couch-coop/releases/tag/v0.2.2
[0.2.1]: https://github.com/tfoxy/sts2-couch-coop/releases/tag/v0.2.1
[0.2.0]: https://github.com/tfoxy/sts2-couch-coop/releases/tag/v0.2.0
[0.1.0]: https://github.com/tfoxy/sts2-couch-coop/releases/tag/v0.1.1
[0.1.0]: https://github.com/tfoxy/sts2-couch-coop/releases/tag/v0.1.0
