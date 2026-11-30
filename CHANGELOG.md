# Changelog

## [1.0.2] - 2026-11-13
### Added
- **Mimic Hive-Mind (`MimicHiveMind`):** Multi-mimic cooperation and shared intelligence across the moon.
  - **Disguise De-Confliction:** Living mimics prefer impersonating different players in the lobby.
  - **Stalking, Room & Scrap Splitting:** Undercover mimics split up across different crewmates, choose separated room search nodes, and avoid targeting the same scrap item simultaneously.
  - **Mimic-to-Mimic Cooperative Banter:** Two undercover mimics passing near each other within earshot of a player can hold a two-part conversation using their impersonated crewmates' voices.
  - **Speech Turn-Taking:** Prevents multiple nearby mimics from talking over each other at the exact same moment when answering a player.
  - **Telepathic Sight Relay:** Mimics share live player sightings; if a chasing mimic loses line of sight, a partner mimic with fresh eyes on the target relays live coordinates to maintain pursuit.
  - **Coordinated Pincer Ambush:** When one mimic initiates an ambush or is exposed, nearby mimics (`<= 24m`) launch a coordinated pincer attack while distant mimics escalate their paranoia hostility (`+20%`).
- **Overhead Name Tag Removal (`HidePlayerNameBillboards`):** Hid floating player username billboards above real players' heads by default so players cannot tell who is real vs. a mimic by hovering their crosshair over them.
- **Bundled 3D-Scanned Ship Furniture:** Temporarily combined real-life scanned **Desk Lamp** (`desklamp`), **Wooden Mask** (`woodenmask`), and **Fake Plant** (`fakeplant`) ship decor items (`$10` each, always in stock in the Terminal) directly into Phoney.

### Fixed
- **Mineshaft Elevator Overhaul:** Replaced vanilla `UseElevator` with direct elevator boarding and multi-mimic elevator arbitration (`RideMineshaftElevator`).
  - Fixed mimics camping the elevator call button without boarding due to vanilla floor-level linecast false positives.
  - Fixed opposite-floor elevator tug-of-war when two mimics are at opposite ends of the Mineshaft.
  - Added same-floor elevator carpooling (mimics hold the elevator up to `4.5s` for an approaching partner on the same floor).
  - Fixed upper-floor Mineshaft scrap hauling so mimics on the top floor carry loot to the Main Entrance door rather than back into the elevator.
- **Ladder Two-Handed Traversal:** Fixed an issue where mimics holding visual two-handed tools or dropping two-handed scrap at the top of a ladder could abort climbing in a loop.
- **Mod Manager Native Library Self-Healing:** Automatically restores the `runtimes/win-x64` native library layout if a mod manager flattens the plugin directory on import.

## [1.0.1] - 2026-11-08
### Changed
- Balanced default cross-moon spawn weights (`MoonSpawnRarity = 20`, `OutsideSpawnRarity = 10`, `MaskedOnlySpawns = false`, `MaxMimicCount = 2`) so Masked mimics spawn naturally alongside all vanilla monsters.
- Disabled debug hotkeys (`TestModeEnabled = false`) by default for standard gameplay.
- Added Dissonance local voice capture fallback and chunked reliable network audio syncing so all clients record and hear mimic voices reliably.

## [1.0.0] - 2026-10-02
### Added
- Initial release of **Phoney**: real-time Whisper voice capture & transcription, contextual dialogue brain, 4-phase deceptive crewmate AI, real scrap looting & hauling, door/ladder/elevator navigation, bloody ambush transformation, demonic attack voice filter, and `MoreCompany` / VR compatibility.
