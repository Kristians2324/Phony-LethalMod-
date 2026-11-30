using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using GameNetcodeStuff;
using Phoney.Audio;
using Phoney.Network;
using Phoney.Vault;
using Unity.Netcode;
using UnityEngine;

namespace Phoney.AI;

/// <summary>
/// Shared intelligence ("Hive-Mind") and multi-mimic coordinator.
/// Allows living Phoney mimics to:
///   1. Coordinate Mineshaft elevator usage (preventing opposite-floor button wars and enabling same-floor carpooling).
///   2. Share live player sightings, positions, and isolation status across the map.
///   3. De-conflict disguises, stalking targets, room searches, and scrap targets so mimics divide and infiltrate naturally.
///   4. Coordinate double-ambushes and share paranoia when a teammate mimic's cover is blown.
///   5. Converse with each other in impersonated crewmate voices when passing nearby within earshot of players.
/// </summary>
public class MimicHiveMind
{
    private static MimicHiveMind? _instance;
    public static MimicHiveMind Instance => _instance ??= new MimicHiveMind();

    public sealed class PlayerSighting
    {
        public PlayerControllerB Player = null!;
        public Vector3 Position;
        public float Timestamp;
        public bool IsInsideFactory;
        public bool IsOnUpperFloor;
        public bool IsIsolated;
        public PhoneyDeceptiveAI? Spotter;
    }

    private sealed class ElevatorIntentState
    {
        public PhoneyDeceptiveAI Mimic = null!;
        public bool WantToGoUp;
        public bool IsOnUpperFloor;
        public bool IsInsideCar;
        public float UpdatedTime;
    }

    private readonly List<PhoneyDeceptiveAI> _activeMimics = new();
    private readonly Dictionary<ulong, PlayerSighting> _sharedSightings = new();
    private readonly Dictionary<PhoneyDeceptiveAI, ElevatorIntentState> _elevatorIntents = new();

    private PhoneyDeceptiveAI? _activeElevatorOwner;
    private float _elevatorReservationUntil;
    private float _lastElevatorCallTime = -99f;
    private float _elevatorLastArrivedTime = -99f;
    private bool _lastObservedElevatorFinished = true;
    private float _nextMimicBanterTime;

    // ─── Registration & Lifecycle ─────────────────────────────────────────────

    public void Register(PhoneyDeceptiveAI mimic)
    {
        if (mimic == null) return;
        PruneDead();
        if (!_activeMimics.Contains(mimic))
        {
            _activeMimics.Add(mimic);
            PhoneyPlugin.Logger.LogInfo(
                $"[HiveMind] Registered mimic '{mimic.Masked?.gameObject.name ?? "Masked"}'. Active mimics linked: {_activeMimics.Count}");
        }
    }

    public void Unregister(PhoneyDeceptiveAI mimic)
    {
        if (mimic == null) return;
        _activeMimics.Remove(mimic);
        _elevatorIntents.Remove(mimic);
        if (ReferenceEquals(_activeElevatorOwner, mimic))
        {
            _activeElevatorOwner = null;
            _elevatorReservationUntil = 0f;
        }
    }

    public void Clear()
    {
        _activeMimics.Clear();
        _sharedSightings.Clear();
        _elevatorIntents.Clear();
        _activeElevatorOwner = null;
        _elevatorReservationUntil = 0f;
        _lastElevatorCallTime = -99f;
        _elevatorLastArrivedTime = -99f;
        _lastObservedElevatorFinished = true;
        _nextMimicBanterTime = 0f;
    }

    public void PruneDead()
    {
        for (int i = _activeMimics.Count - 1; i >= 0; i--)
        {
            var m = _activeMimics[i];
            if (m == null || m.Masked == null || m.Masked.isEnemyDead || !m.gameObject.activeInHierarchy)
            {
                if (m != null)
                {
                    _elevatorIntents.Remove(m);
                    if (ReferenceEquals(_activeElevatorOwner, m))
                    {
                        _activeElevatorOwner = null;
                        _elevatorReservationUntil = 0f;
                    }
                }
                _activeMimics.RemoveAt(i);
            }
        }
    }

    public IReadOnlyList<PhoneyDeceptiveAI> GetActiveMimics()
    {
        PruneDead();
        return _activeMimics;
    }

    // ─── 1. Disguise, Target, Room & Scrap De-confliction ─────────────────────

    /// <summary>
    /// Returns the SteamIDs currently impersonated by other living mimics so a spawning or re-disguising
    /// mimic can pick a distinct crewmate identity whenever possible.
    /// </summary>
    public HashSet<ulong> GetCurrentlyImpersonatedSteamIds(PhoneyDeceptiveAI? excludeSelf = null)
    {
        PruneDead();
        var set = new HashSet<ulong>();
        for (int i = 0; i < _activeMimics.Count; i++)
        {
            var m = _activeMimics[i];
            if (m == null || ReferenceEquals(m, excludeSelf) || m.Masked == null) continue;
            var emitter = m.GetComponent<PhoneyVoiceEmitter>();
            if (emitter != null && emitter.ImpersonatedSteamId != 0)
            {
                set.Add(emitter.ImpersonatedSteamId);
            }
            else if (m.Masked.mimickingPlayer != null && m.Masked.mimickingPlayer.playerSteamId != 0)
            {
                set.Add(m.Masked.mimickingPlayer.playerSteamId);
            }
        }
        return set;
    }

    /// <summary>
    /// Checks if another living undercover mimic is already stalking the given player.
    /// Used so multiple mimics naturally split up across different crewmates when 2+ players are available.
    /// </summary>
    public bool IsPlayerStalkedByOtherMimic(PhoneyDeceptiveAI self, PlayerControllerB player)
    {
        if (player == null) return false;
        PruneDead();
        for (int i = 0; i < _activeMimics.Count; i++)
        {
            var other = _activeMimics[i];
            if (other == null || ReferenceEquals(other, self)) continue;
            if (other.TargetPlayer == player) return true;
        }
        return false;
    }

    /// <summary>
    /// Checks if another mimic has already committed to searching a room node within minSeparation metres.
    /// Prevents two mimics from walking in lockstep to the exact same corner.
    /// </summary>
    public bool IsRoomTargetClaimedByOther(PhoneyDeceptiveAI self, Vector3 candidatePos, float minSeparation = 8.0f)
    {
        PruneDead();
        for (int i = 0; i < _activeMimics.Count; i++)
        {
            var other = _activeMimics[i];
            if (other == null || ReferenceEquals(other, self)) continue;
            if (Vector3.Distance(other.CurrentRoomTarget, candidatePos) < minSeparation)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Checks if another mimic is already approaching or holding the given scrap item.
    /// </summary>
    public bool IsScrapTargetedByOther(MaskedPlayerEnemy? selfMasked, GrabbableObject? item)
    {
        if (item == null) return false;
        PruneDead();
        for (int i = 0; i < _activeMimics.Count; i++)
        {
            var other = _activeMimics[i];
            if (other == null || other.Masked == null || ReferenceEquals(other.Masked, selfMasked)) continue;
            if (ReferenceEquals(other.CurrentTargetScrap, item)) return true;
        }
        return false;
    }

    // ─── 2. Shared Sight & Telepathic Player Intel ────────────────────────────

    /// <summary>
    /// Records a live player sighting from a mimic into the shared hive-mind memory.
    /// </summary>
    public void ReportPlayerSighting(PhoneyDeceptiveAI spotter, PlayerControllerB player, bool isOnUpperFloor)
    {
        if (spotter == null || player == null || player.isPlayerDead || !player.isPlayerControlled) return;

        bool isolated = IsPlayerIsolatedFromTeammates(player, 14.0f);
        ulong id = player.playerClientId;

        if (!_sharedSightings.TryGetValue(id, out var sighting))
        {
            sighting = new PlayerSighting();
            _sharedSightings[id] = sighting;
        }

        sighting.Player = player;
        sighting.Position = player.transform.position;
        sighting.Timestamp = Time.time;
        sighting.IsInsideFactory = player.isInsideFactory;
        sighting.IsOnUpperFloor = isOnUpperFloor;
        sighting.IsIsolated = isolated;
        sighting.Spotter = spotter;
    }

    /// <summary>
    /// Queries whether another mimic has spotted the target player within maxAgeSeconds.
    /// Allows a pursuing mimic that lost line-of-sight to receive live target coordinates from a partner mimic!
    /// </summary>
    public bool TryGetFreshSighting(
        PlayerControllerB? player,
        PhoneyDeceptiveAI requester,
        float maxAgeSeconds,
        out Vector3 sharedPosition,
        out PhoneyDeceptiveAI? spotter)
    {
        sharedPosition = Vector3.zero;
        spotter = null;
        if (player == null) return false;

        if (_sharedSightings.TryGetValue(player.playerClientId, out var sighting))
        {
            if (sighting.Player != null && !sighting.Player.isPlayerDead &&
                !ReferenceEquals(sighting.Spotter, requester) &&
                Time.time - sighting.Timestamp <= maxAgeSeconds)
            {
                sharedPosition = sighting.Position;
                spotter = sighting.Spotter;
                return true;
            }
        }
        return false;
    }

    public static bool IsPlayerIsolatedFromTeammates(PlayerControllerB player, float radius = 14.0f)
    {
        var allPlayers = StartOfRound.Instance?.allPlayerScripts;
        if (allPlayers == null) return true;
        for (int i = 0; i < allPlayers.Length; i++)
        {
            var other = allPlayers[i];
            if (other == null || other == player || !other.isPlayerControlled || other.isPlayerDead) continue;
            if (other.isInsideFactory != player.isInsideFactory) continue;
            if (Vector3.Distance(player.transform.position, other.transform.position) <= radius)
            {
                return false;
            }
        }
        return true;
    }

    // ─── 3. Coordinated Ambush & Shared Paranoia ──────────────────────────────

    /// <summary>
    /// Broadcasts to all other living mimics that a mimic has launched an AmbushStrike (or had its cover blown).
    /// Nearby mimics in the same area coordinate a pincer attack; distant mimics escalate their paranoia hostility!
    /// </summary>
    public void BroadcastAmbushTriggered(PhoneyDeceptiveAI initiator, PlayerControllerB? primaryTarget, string reason)
    {
        if (initiator == null || initiator.Masked == null) return;
        PruneDead();

        for (int i = 0; i < _activeMimics.Count; i++)
        {
            var ally = _activeMimics[i];
            if (ally == null || ReferenceEquals(ally, initiator) || ally.Masked == null || ally.Masked.isEnemyDead)
                continue;

            ally.OnAllyMimicLaunchedAmbush(initiator, primaryTarget, reason);
        }
    }

    // ─── 4. Mimic-to-Mimic Cooperative Voice Banter ───────────────────────────

    /// <summary>
    /// When two undercover mimics pass near each other within earshot of a living player,
    /// allows them to exchange a natural two-part conversation using their impersonated crewmates' voices.
    /// </summary>
    public void TryTriggerMimicToMimicBanter(PhoneyDeceptiveAI initiator)
    {
        if (initiator == null || initiator.Masked == null || initiator.Masked.isEnemyDead) return;
        if (Time.time < _nextMimicBanterTime) return;
        if (initiator.CurrentPhase != MimicPhase.UndercoverLooting) return;

        var nm = NetworkManager.Singleton;
        if (nm == null || (!nm.IsServer && !nm.IsHost)) return;

        PruneDead();
        if (_activeMimics.Count < 2) return;

        var emitterA = initiator.GetComponent<PhoneyVoiceEmitter>();
        if (emitterA == null || !emitterA.CanSpeak) return;

        // Find a nearby undercover partner mimic within 10m in the same environment
        PhoneyDeceptiveAI? partner = null;
        PhoneyVoiceEmitter? emitterB = null;
        for (int i = 0; i < _activeMimics.Count; i++)
        {
            var other = _activeMimics[i];
            if (other == null || ReferenceEquals(other, initiator) || other.Masked == null) continue;
            if (other.CurrentPhase != MimicPhase.UndercoverLooting) continue;
            if (other.Masked.isOutside != initiator.Masked.isOutside) continue;

            float d = Vector3.Distance(initiator.transform.position, other.transform.position);
            if (d <= 10.5f)
            {
                var eb = other.GetComponent<PhoneyVoiceEmitter>();
                if (eb != null && eb.CanSpeak)
                {
                    partner = other;
                    emitterB = eb;
                    break;
                }
            }
        }

        if (partner == null || emitterB == null) return;

        // Ensure at least one living player is within 24m so the conversation is actually heard!
        bool playerWithinEarshot = false;
        var allPlayers = StartOfRound.Instance?.allPlayerScripts;
        if (allPlayers != null)
        {
            for (int i = 0; i < allPlayers.Length; i++)
            {
                var p = allPlayers[i];
                if (p == null || !p.isPlayerControlled || p.isPlayerDead) continue;
                if (Vector3.Distance(initiator.transform.position, p.transform.position) <= 24.0f ||
                    Vector3.Distance(partner.transform.position, p.transform.position) <= 24.0f)
                {
                    playerWithinEarshot = true;
                    break;
                }
            }
        }
        if (!playerWithinEarshot) return;

        var openClip = ClipVault.Instance.FindProactiveClip(emitterA.ImpersonatedSteamId);
        if (openClip == null) return;

        _nextMimicBanterTime = Time.time + UnityEngine.Random.Range(50f, 80f);
        ClipVault.Instance.RecordClipPlayed(openClip);
        PhoneyNetworkManager.Instance.SyncAndPlayClip(initiator.Masked, emitterA, openClip, 0.15f);

        float replyDelay = Mathf.Clamp(openClip.DurationSeconds + UnityEngine.Random.Range(0.55f, 1.05f), 1.2f, 5.5f);
        var replyClip = DialogueBrain.Instance.ChooseResponse(
            emitterB.ImpersonatedSteamId,
            openClip.Transcript,
            PhoneyPlugin.EnableUnfilteredBanter.Value,
            out _) ?? ClipVault.Instance.FindProactiveClip(emitterB.ImpersonatedSteamId);

        if (replyClip != null && partner.Masked != null)
        {
            ClipVault.Instance.RecordClipPlayed(replyClip);
            PhoneyNetworkManager.Instance.SyncAndPlayClip(partner.Masked, emitterB, replyClip, replyDelay);
            PhoneyPlugin.Logger.LogInfo(
                $"[HiveMind] Mimic-to-Mimic conversation! '{emitterA.ImpersonatedPlayerName}' (Mimic 1) said \"{openClip.Transcript}\" -> '{emitterB.ImpersonatedPlayerName}' (Mimic 2) replying in {replyDelay:F1}s: \"{replyClip.Transcript}\"");
        }
    }

    // ─── 5. Mineshaft Elevator Multi-Mimic Coordination ──────────────────────

    /// <summary>
    /// Tracks elevator movement transitions so mimics know when the elevator just arrived at a floor.
    /// </summary>
    public void UpdateElevatorObservation(MineshaftElevatorController? elevator)
    {
        if (elevator == null) return;

        if (!_lastObservedElevatorFinished && elevator.elevatorFinishedMoving)
        {
            _elevatorLastArrivedTime = Time.time;
        }
        _lastObservedElevatorFinished = elevator.elevatorFinishedMoving;

        // Clean up stale elevator intents (> 2.5s without reporting)
        PruneDead();
        var stale = _elevatorIntents.Where(kv => Time.time - kv.Value.UpdatedTime > 2.5f).Select(kv => kv.Key).ToList();
        for (int i = 0; i < stale.Count; i++)
        {
            _elevatorIntents.Remove(stale[i]);
        }

        if (_activeElevatorOwner != null && Time.time > _elevatorReservationUntil)
        {
            _activeElevatorOwner = null;
        }
    }

    /// <summary>
    /// Reports that a mimic currently wants to ride the Mineshaft elevator.
    /// </summary>
    public void ReportElevatorIntent(PhoneyDeceptiveAI mimic, bool wantToGoUp, bool isOnUpperFloor, bool isInsideCar)
    {
        if (mimic == null) return;
        if (!_elevatorIntents.TryGetValue(mimic, out var state))
        {
            state = new ElevatorIntentState { Mimic = mimic };
            _elevatorIntents[mimic] = state;
        }
        state.WantToGoUp = wantToGoUp;
        state.IsOnUpperFloor = isOnUpperFloor;
        state.IsInsideCar = isInsideCar;
        state.UpdatedTime = Time.time;
    }

    public void ClearElevatorIntent(PhoneyDeceptiveAI mimic)
    {
        if (mimic == null) return;
        _elevatorIntents.Remove(mimic);
        if (ReferenceEquals(_activeElevatorOwner, mimic))
        {
            _activeElevatorOwner = null;
            _elevatorReservationUntil = 0f;
        }
    }

    /// <summary>
    /// Checks if the elevator car is physically at the Upper Floor (true) or Bottom Floor (false).
    /// Uses physical Y distance to elevatorTopPoint/elevatorBottomPoint so it never gets fooled by stale flags.
    /// </summary>
    public static bool IsElevatorAtUpperFloor(MineshaftElevatorController elevator)
    {
        if (elevator.elevatorInsidePoint != null && elevator.elevatorTopPoint != null && elevator.elevatorBottomPoint != null)
        {
            float distTop = Mathf.Abs(elevator.elevatorInsidePoint.position.y - elevator.elevatorTopPoint.position.y);
            float distBottom = Mathf.Abs(elevator.elevatorInsidePoint.position.y - elevator.elevatorBottomPoint.position.y);
            return distTop < distBottom;
        }
        return !elevator.elevatorIsAtBottom;
    }

    /// <summary>
    /// Determines whether a mimic waiting inside the elevator car should hold the door for a few seconds
    /// so a partner mimic on the SAME floor can board and ride together.
    /// </summary>
    public bool ShouldWaitForPartnerToBoard(
        PhoneyDeceptiveAI self,
        MineshaftElevatorController elevator,
        bool wantToGoUp,
        bool selfOnUpperFloor,
        float waitedInsideSeconds)
    {
        if (waitedInsideSeconds >= 4.5f) return false; // Never wait longer than 4.5s
        PruneDead();

        Vector3 insidePos = elevator.elevatorInsidePoint != null
            ? elevator.elevatorInsidePoint.position
            : elevator.transform.position;

        foreach (var kv in _elevatorIntents)
        {
            var other = kv.Key;
            var intent = kv.Value;
            if (other == null || ReferenceEquals(other, self) || other.Masked == null) continue;
            if (Time.time - intent.UpdatedTime > 2.0f) continue;

            // Partner is on the same floor and wants to ride in the same direction
            if (intent.IsOnUpperFloor == selfOnUpperFloor && intent.WantToGoUp == wantToGoUp)
            {
                if (!intent.IsInsideCar && Vector3.Distance(other.transform.position, insidePos) <= 15.0f)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Determines whether a mimic standing at the call button on one floor MUST NOT press the call button
    /// because:
    ///   1. Another mimic is already boarding or riding the elevator on the opposite floor (which will bring the elevator to us anyway!),
    ///   2. Another mimic currently holds the active elevator reservation,
    ///   3. The elevator just arrived at the opposite floor (< 5s ago) or was just called (< 6s ago).
    /// This completely prevents two mimics at opposite ends of the shaft from fighting over the elevator!
    /// </summary>
    public bool ShouldYieldElevatorCall(
        PhoneyDeceptiveAI self,
        MineshaftElevatorController elevator,
        bool wantToGoUp,
        bool selfOnUpperFloor)
    {
        UpdateElevatorObservation(elevator);

        // 1. Global call cooldown so no mimic ever spams CallElevatorOnServer
        if (Time.time - _lastElevatorCallTime < 6.0f)
            return true;

        // 2. Give anyone on the floor where the elevator just arrived at least 5.0s to exit or board
        if (Time.time - _elevatorLastArrivedTime < 5.0f)
            return true;

        // 3. Active reservation by another mimic
        if (_activeElevatorOwner != null && !ReferenceEquals(_activeElevatorOwner, self) && Time.time < _elevatorReservationUntil)
            return true;

        // 4. If another mimic is on the floor where the elevator currently sits and wants to ride it toward us,
        //    NEVER yank the elevator away from them — let them board and ride it to our floor!
        bool elevAtUpper = IsElevatorAtUpperFloor(elevator);
        foreach (var kv in _elevatorIntents)
        {
            var other = kv.Key;
            var intent = kv.Value;
            if (other == null || ReferenceEquals(other, self) || other.Masked == null) continue;
            if (Time.time - intent.UpdatedTime > 2.5f) continue;

            if (intent.IsInsideCar)
            {
                // Partner is already inside the elevator car! Never press the outside call button!
                return true;
            }

            if (intent.IsOnUpperFloor == elevAtUpper && intent.IsOnUpperFloor != selfOnUpperFloor)
            {
                // Partner is on the opposite floor where the elevator car ALREADY is, and also wants the elevator!
                // Yield so they board and ride it to our floor!
                return true;
            }
        }

        // 5. Also yield if a real living player is currently inside the elevator car about to use it
        var allPlayers = StartOfRound.Instance?.allPlayerScripts;
        if (allPlayers != null && elevator.elevatorBounds != null)
        {
            for (int i = 0; i < allPlayers.Length; i++)
            {
                var p = allPlayers[i];
                if (p != null && p.isPlayerControlled && !p.isPlayerDead &&
                    elevator.elevatorBounds.bounds.Contains(p.transform.position))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public void NotifyElevatorCalled(PhoneyDeceptiveAI caller, bool wantToGoUp)
    {
        _activeElevatorOwner = caller;
        _elevatorReservationUntil = Time.time + 18.0f;
        _lastElevatorCallTime = Time.time;
        PhoneyPlugin.Logger.LogInfo(
            $"[HiveMind] '{caller.Masked?.gameObject.name}' reserved Mineshaft elevator call (wantToGoUp={wantToGoUp}) for 18s.");
    }

    public void NotifyElevatorDeparting(PhoneyDeceptiveAI rider, bool goingUp)
    {
        _activeElevatorOwner = rider;
        _elevatorReservationUntil = Time.time + 16.0f;
        _lastElevatorCallTime = Time.time;
        PhoneyPlugin.Logger.LogInfo(
            $"[HiveMind] '{rider.Masked?.gameObject.name}' departed in Mineshaft elevator (going {(goingUp ? "UP" : "DOWN")}). Reserved for 16s.");
    }
}
