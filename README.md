# Phoney — Conversational Voice-Mimicking & Deceptive Imposter AI

**Phoney** overhauls Masked enemies in *Lethal Company* into convincing, deceptive "fake crewmates" that record and index your friends' real voices in real time, answer questions contextually in their voices, loot and haul real scrap like human players, traverse doors, ladders, and Mineshaft elevators, and coordinate with other mimics via a shared **Mimic Hive-Mind**.

---

## Key Features

### 1. Real-Time Voice Capture & Contextual AI Dialogue
- **Authentic Crewmate Voices:** Captures and indexes real microphone audio from players in the lobby—preserving genuine laughs, stutters, panic, and mic quality.
- **Unfiltered & Local (100% Free):** Uses an embedded local `Whisper.net` (`ggml-tiny`) speech-to-text engine inside C#. No external servers, Python installs, or paid API keys required.
- **Contextual Responses:** When you talk near a mimic (*"Did you find anything?"*, *"Where is everyone?"*, *"Follow me"*), its dialogue brain classifies your intent and replies in your friend's actual voice after a natural human hesitation delay (`0.7s`).
- **Voice Accusation Detection:** Calling a mimic out in voice chat (*"That's a mimic!"*, *"Wait, you're fake!"*) immediately blows its cover and triggers a violent ambush!

### 2. Undercover Crewmate Simulation
- **Natural Player Posture & Equipment:** Hides the comedy/tragedy mask while undercover, keeps zombie arms down, clones `MoreCompany` cosmetics and suit colors, and visually carries a working flashlight, walkie-talkie, or shovel matching the impersonated player.
- **Hidden Overhead Name Tags:** Removes floating username billboards above real players' heads (`HidePlayerNameBillboards = true`) so you can never meta-check whether someone is real or a mimic just by hovering your crosshair over them.
- **Real Scrap Looting & Hauling:** Scans rooms for real scrap, crouches to pick items up (up to 4 inventory slots, obeying two-handed item rules), and hauls loot back to the Main Entrance door, the Mineshaft elevator, or the Ship late in the day.
- **Subtle Imposter Tell ("Mimic Touch"):** Scrap handled by a mimic loses a small configurable amount of value (`$3–$14`) as a subtle clue for observant crews.
- **Full Facility Navigation:** Smoothly opens and crosses interior/exterior entrance doors, climbs ladders with authentic climbing animations, and rides the Mineshaft elevator up and down.

### 3. Multi-Mimic Hive-Mind Cooperation (`v1.0.2+`)
- **Identity & Target De-Confliction:** Multiple mimics prefer impersonating *different* players, split up across different crewmates and rooms, and avoid targeting the same piece of scrap.
- **Mimic-to-Mimic Banter:** When two undercover mimics pass near each other within earshot of a player, they can hold a two-part conversation with each other using two different teammates' voices!
- **Telepathic Sight Relay:** If a chasing mimic loses direct line of sight, any partner mimic that has spotted the target within the last `3s` relays live coordinates to keep the pursuit going.
- **Coordinated Pincer Ambush:** When one mimic strikes or has its cover blown, nearby mimics (`<= 24m`) launch a synchronized pincer attack while distant mimics escalate their paranoia hostility.
- **Smart Mineshaft Elevator Sharing:** Mimics carpool when traveling in the same direction and yield the call button when a partner mimic is boarding on the opposite floor.

### 4. Paranoia Escalation, Bloody Reveal & Fair Pursuit Pacing
- **Paranoia Timer:** Every 2 minutes (configurable), an undercover mimic rolls an escalating hostility check (`45%` base, `+25%` per peaceful roll). Once primed—or after 10:00 PM (`LateNightAggression`)—it stalks its target until in ambush range.
- **Bloody Transformation & Demonic Voice:** On ambush, the mimic freezes for `1.1s` in a violent bone-snapping spasm as dark blood drenches its suit, its mask eyes ignite, and its stolen voice warps into a deep, distorted demonic scream.
- **Stamina Burst & Breather Pacing:** During pursuit, mimics alternate between `3.8s` sprint bursts (`7.8 m/s`) and `3.2s` winded recovery jogs (`3.6 m/s`), giving observant players a fair window to manage stamina, cross doors, and escape.
- **Tactical Retreat & Re-Disguise:** If you escape and break line of sight for `18s`, the mimic breaks off pursuit, retreats into the facility, cleans the blood off its suit, and shifts its disguise to a new teammate.

---

## Installation (r2modman / Thunderstore Mod Manager)

1. Install **Phoney** from the **Online** tab in **r2modman** or **Thunderstore Mod Manager** (or via **Settings -> Import local mod** if installing from a `.zip`).
2. **Multiplayer Note:** Every player in the lobby (**Host and Clients**) should have **Phoney** installed so everyone's voice is captured, synced across the network, and audible on all clients.
3. **First Launch:** On your very first launch, if `models/ggml-tiny.bin` (`~75 MB`) is not yet in the plugin folder, Phoney automatically downloads it in the background.

---

## Configuration (`BepInEx/config/com.user.phoney.cfg`)

All settings are generated automatically on first launch and can be edited in r2modman's **Config editor**:

| Section | Setting | Default | Description |
| :--- | :--- | :--- | :--- |
| **General** | `EnableMimicAI` | `true` | Master toggle for Phoney mimic AI and voice mimicry. |
| **General** | `EnableUnfilteredBanter` | `true` | Preserve raw speech, profanity, screams, and banter without filtering. |
| **Behavior** | `Aggressiveness` | `0.7` | Proactive voice banter frequency (`0.1` = quiet, `1.0` = chatty). |
| **Behavior** | `ResponseDelaySeconds` | `0.7` | Natural hesitation delay (seconds) before answering player speech. |
| **Cosmetic** | `HideMask` | `true` | Hide the comedy/tragedy mask while undercover. |
| **Cosmetic** | `HidePlayerNameBillboards` | `true` | Hide floating username tags above real players' heads so mimics blend in completely. |
| **Cosmetic** | `EnableHeldItems` | `true` | Equip mimics with visual flashlights, walkie-talkies, or weapons. |
| **Cosmetic** | `EnableBloodyReveal` | `true` | Drench suit in blood with gore particles and neck-snap spasm on ambush. |
| **DeceptiveAI** | `EnableDeceptiveAI` | `true` | Enable the undercover crewmate looting, door/elevator, and ambush AI. |
| **DeceptiveAI** | `AmbushDistanceThreshold` | `16.0` | Proximity range (meters) to trigger an ambush when primed. |
| **DeceptiveAI** | `ParanoiaIntervalSeconds` | `120.0` | Seconds between paranoia hostility checks (`120s` = 2 minutes). |
| **DeceptiveAI** | `InitialHostilityChance` | `0.45` | Base chance (`0.0–1.0`) to become hostile on the first paranoia roll. |
| **DeceptiveAI** | `EnableScrapLooting` | `true` | Allow undercover mimics to pick up and haul real scrap items. |
| **DeceptiveAI** | `EnableVoiceAccusationAggression` | `true` | Immediately ambush if a player accuses the mimic in voice chat. |
| **Voice** | `EnableDemonicAttackVoice` | `true` | Apply deep pitch & overdrive distortion to stolen voices during attacks. |
| **Spawning** | `EnableCrossMoonSpawning` | `true` | Allow Masked mimics to spawn naturally across all moons. |
| **Spawning** | `MoonSpawnChance` | `100.0` | Percentage chance (`0–100`) per round that mimics are added to moon spawn tables. |
| **Spawning** | `MoonSpawnRarity` | `20` | Indoor spawn weight (`20` = natural ~6–10% chance alongside other monsters). |
| **Spawning** | `EnableOutsideSpawning` | `true` | Also allow mimics to spawn outside at `OutsideSpawnRarity` (`10`). |
| **Spawning** | `MaskedOnlySpawns` | `false` | Debug option: when `true`, only Masked mimics spawn. Keep `false` for normal play. |
| **Spawning** | `MaxMimicCount` | `2` | Maximum number of living mimics allowed on a moon simultaneously. |
| **Testing** | `TestModeEnabled` | `false` | Enable optional debug hotkeys (`F6`–`F10`) for testing. |

---

## Host Chat Commands (Optional Testing)
The lobby host can also use in-game chat commands for testing:
- `/phoney spawn` — Spawn a mimic ahead of the host.
- `/phoney phase` — Cycle the nearest mimic's AI phase.
- `/phoney stats` — Display recorded voice clip vault statistics.
- `/phoney synth` — Inject synthetic test voice clips into the vault.
- `/phoney blood` — Trigger the bloody ambush transformation on the nearest mimic.

---

## Bundled 3D-Scanned Ship Furniture (Temporary)
Phoney currently bundles 3 real-life 3D-scanned ship decor items (converted from Gaussian splats, always in stock in the Terminal store for `10` credits each):
- **Desk Lamp** (`desklamp` / `lamp`): Counter/floor placement with `[E]` toggleable HDRP lights & emissive bulb (`[B]` move, `[R]` rotate, `[X]` store).
- **Wooden Mask** (`woodenmask` / `mask`): Wall-mountable or counter/floor carved wooden mask.
- **Fake Plant** (`fakeplant` / `plant` / `monstera`): Full-height (`2.15` units) potted monstera floor plant.
