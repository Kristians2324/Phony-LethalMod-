using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using GameNetcodeStuff;
using Phoney.Audio;
using Phoney.Compat;
using Phoney.Core;
using Phoney.Network;
using Phoney.Vault;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.AI;

namespace Phoney.AI;

public enum MimicPhase
{
    UndercoverLooting,  // Phase 1: Pretending to be crewmate, searching rooms, hauling scrap
    LuringFollower,     // Phase 2: Companion pacing (legacy fallback)
    AmbushStrike,       // Phase 3: Violent sprint chase and kill
    TacticalRetreat     // Phase 4: Flee into darkness, reset disguise
}

public enum UndercoverSubState
{
    SeekingPlayer,          // Spawning: pathing toward a crewmate to make first contact
    Greeting,               // Saying hello once / friendly crouch nod to acknowledge teammate
    SearchingRooms,         // Moving through rooms in the player's general area (10-26m away)
    InspectingRoom,         // Pausing at a room corner or shelf (2-4s) pretending to look for loot
    ApproachingScrap,       // Walking directly up to spotted real scrap on the floor
    HaulingScrapToEntrance, // Carrying real scrap in hands toward exit door, ship, or disrupt location
    ReturningToFacility     // Walking back to the exterior door to return inside after outside delivery
}

public enum ScrapDeliveryPlan
{
    None,
    DropAtOutsideDoor,      // Exit facility, drop loot right outside the door (catwalk/landing)
    HaulToShip,             // Haul loot across the moon to the ship drop zone
    DisruptRandomDrop       // Trek to a random spot far away outside to disrupt the crew
}

public class PhoneyDeceptiveAI : MonoBehaviour
{
    public MaskedPlayerEnemy? Masked       { get; private set; }
    public MimicPhase CurrentPhase         { get; private set; } = MimicPhase.UndercoverLooting;
    public PlayerControllerB? TargetPlayer { get; private set; }

    private PhoneyVoiceEmitter? _voiceEmitter;
    private MaskedScrapManager? _scrapManager;
    private PhoneyBloodyReveal? _bloodyReveal;
    private MaskedHeldItemHolder? _itemHolder;

    private float _phaseEnteredTime;
    private float _crouchCooldownTime;
    private float _lastBumpTime = -99f;
    private bool  _performingCrouch;
    private bool  _isPickingUpScrap;
    private bool  _isUsingDoor;
    private bool  _isTraversingOffMeshLink;
    public  bool  IsClimbingLadder { get; private set; } = false;
    private RuntimeAnimatorController? _originalAnimatorController;
    private float _lastSeenPlayerTime;
    public  bool  IsPerformingFriendlyCrouch => _performingCrouch || _isPickingUpScrap;
    public  bool  IsUsingDoor => _isUsingDoor;
    public  Vector3 DoorInteractionTarget { get; private set; } = Vector3.zero;
    private float _lastDoorTransitionTime = -99f;
    private float _ambientChatterTimer;

    // ── Paranoia & Hostility Escalation System ─────────────────────────────
    private float _nextParanoiaCheckTime;
    private float _hostilityChance;
    private bool  _isHostilePrimed;
    private float _hostilePrimedTime;
    private float _lastParanoiaLogTime;
    private float _lastPrimedStatusLogTime;

    // ── Undercover Sub-state Machine ─────────────────────────────────────────
    private UndercoverSubState _subState = UndercoverSubState.SeekingPlayer;
    private float              _subStateTimer;
    private Vector3            _currentRoomTarget;
    private GrabbableObject?   _targetScrap;
    public  Vector3            CurrentRoomTarget => _currentRoomTarget;
    public  GrabbableObject?   CurrentTargetScrap => _targetScrap;
    private ScrapDeliveryPlan  _deliveryPlan = ScrapDeliveryPlan.None;
    private Vector3            _scrapDropTarget;
    private bool               _hasGreetedPlayer;
    private float              _greetingResetTime;

    // ── Companion Leash ──────────────────────────────────────────────────────
    // The followed player carries an invisible band around them. The mimic loots and
    // explores freely inside the band, drifts back when it leaves the soft limit, and only
    // actively chases the player past the hard limit. Room targets are committed (not
    // re-rolled every AI tick) so movement is smooth instead of jittering onto the player.
    private const float LeashPersonalSpace = 1.8f;
    private float   _nextLeashRepickTime;
    private float   _nextPersonalSpaceTime;
    private float   _attendPlayerUntil;
    private float   _attendPlayerCooldown;
    private readonly Queue<Vector3> _recentRoomTargets = new();

    private void SetSubState(UndercoverSubState next, string reason = "")
    {
        if (_subState != next)
        {
            PhoneyPlugin.Logger.LogInfo(
                $"[DeceptiveAI] '{Masked?.gameObject.name}' SubState: {_subState} → {next}{(string.IsNullOrEmpty(reason) ? "" : $" ({reason})")}");
            _subState = next;
        }
    }

    public float WalkSpeed             => PhoneyPlugin.FriendlyWalkSpeed != null ? PhoneyPlugin.FriendlyWalkSpeed.Value : 4.5f;
    public float UndercoverSprintSpeed => PhoneyPlugin.FriendlySprintSpeed != null ? PhoneyPlugin.FriendlySprintSpeed.Value : 9.2f;
    public float AmbushJogSpeed        => PhoneyPlugin.AmbushJogSpeed != null ? PhoneyPlugin.AmbushJogSpeed.Value : 3.6f;
    public float AmbushSprintSpeed     => PhoneyPlugin.AmbushSprintSpeed != null ? PhoneyPlugin.AmbushSprintSpeed.Value : 7.8f;
    private bool _isLateNightPermaAggressive = false;

    private float _doorEmergenceGraceUntil = 0f;
    public bool IsDoorEmergenceGraceActive => Time.time < _doorEmergenceGraceUntil;
    public float DoorEmergenceGraceRemaining => Mathf.Max(0f, _doorEmergenceGraceUntil - Time.time);

    private float _stamina       = 1.0f;
    private bool  _isSprinting   = false;
    public bool   IsSprinting    => _isSprinting;
    private bool  _networkSyncedRunning = false;
    public bool   NetworkSyncedRunning
    {
        get => _networkSyncedRunning;
        set => _networkSyncedRunning = value;
    }
    private bool    _lastSyncedRunning    = false;
    private Vector3 _currentNavDestination;
    private bool    _hasNavDestination    = false;
    private float   _sprintBurstEndTime;
    private float   _sprintBreatherUntil;

    private float _ambushStamina = 1.0f;
    private bool  _isAmbushBurst = false;
    private float _nextPursuitTauntTime;
    private float _inspectNextTurnTime;
    private Quaternion _inspectTargetRotation;
    private bool  _hadLOSLastFrame = true;
    private float _lastLOSLogTime;
    private float _nextHeadGlanceTime;
    private float _nextHotbarCycleTime;
    private float _underShipStuckTimer = 0f;

    // ─── Mineshaft Elevator Integration ───────────────────────────────────────

    private float _elevatorCooldownTime;
    private float _enteredElevatorCarTime;
    private float _elevatorThresholdStuckTimer;
    private float _minFloorStayUntil;

    /// <summary>
    /// Checks if the mimic is physically inside the Mineshaft elevator car.
    /// Uses bounds and horizontal/vertical distance to elevatorInsidePoint so NavMesh offsets never miss.
    /// </summary>
    public bool IsInsideElevatorCar(MineshaftElevatorController? elevator)
    {
        if (Masked == null || elevator == null) return false;
        if (Masked.IsInsideMineshaftElevator(transform.position)) return true;
        if (elevator.elevatorBounds != null && elevator.elevatorBounds.bounds.Contains(transform.position)) return true;
        if (elevator.elevatorInsidePoint != null)
        {
            Vector3 p = transform.position;
            Vector3 ins = elevator.elevatorInsidePoint.position;
            float hDist = Vector2.Distance(new Vector2(p.x, p.z), new Vector2(ins.x, ins.z));
            float vDist = Mathf.Abs(p.y - ins.y);
            if (hDist <= 1.55f && vDist <= 3.0f) return true;
        }
        return false;
    }

    /// <summary>
    /// Deterministic, multi-mimic coordinated Mineshaft elevator controller.
    /// Replaces vanilla Masked.UseElevator (which gets stuck on floor-level PathIsIntersectedByLineOfSight
    /// checks at the elevator threshold and causes opposite-floor mimics to ping-pong the elevator).
    /// Returns true while actively approaching, waiting for, boarding, or riding the elevator.
    /// </summary>
    private bool RideMineshaftElevator(bool wantToGoUp)
    {
        if (Masked == null) return false;
        var elevator = GetMineshaftElevator();
        if (elevator == null) return false;

        MimicHiveMind.Instance.UpdateElevatorObservation(elevator);

        bool mimicOnUpper = IsOnMineshaftUpperFloor();
        bool isInsideCar = IsInsideElevatorCar(elevator);

        // 1. Already on the desired floor!
        if (mimicOnUpper == wantToGoUp)
        {
            if (isInsideCar)
            {
                if (!elevator.elevatorFinishedMoving || !elevator.elevatorDoorOpen)
                {
                    // Still finishing arrival animation / door opening: stand still inside car
                    NavMeshUtil.SafeSetStopped(Masked.agent, true);
                    NavMeshUtil.SafeSetVelocity(Masked.agent, Vector3.zero);
                    return true;
                }

                // Door is open at our destination floor! Step out of the elevator car!
                Vector3 exitPos = mimicOnUpper
                    ? (elevator.elevatorTopPoint != null ? elevator.elevatorTopPoint.position : transform.position + transform.forward * 2.5f)
                    : (elevator.elevatorBottomPoint != null ? elevator.elevatorBottomPoint.position : transform.position + transform.forward * 2.5f);

                _enteredElevatorCarTime = 0f;
                _elevatorThresholdStuckTimer = 0f;
                _minFloorStayUntil = Time.time + 15.0f;
                MimicHiveMind.Instance.ClearElevatorIntent(this);

                NavMeshUtil.SafeSetStopped(Masked.agent, false);
                UpdateStaminaAndSpeed(exitPos);
                SetDestinationSafe(exitPos);
                return false;
            }

            _enteredElevatorCarTime = 0f;
            _elevatorThresholdStuckTimer = 0f;
            MimicHiveMind.Instance.ClearElevatorIntent(this);
            return false;
        }

        // 2. On the opposite floor and need to ride the elevator to (wantToGoUp ? Upper : Bottom)
        MimicHiveMind.Instance.ReportElevatorIntent(this, wantToGoUp, mimicOnUpper, isInsideCar);

        Vector3 insidePos = elevator.elevatorInsidePoint != null
            ? elevator.elevatorInsidePoint.position
            : (elevator.elevatorPoint != null ? elevator.elevatorPoint.position : elevator.transform.position);

        Vector3 waitPos = mimicOnUpper
            ? (elevator.elevatorTopPoint != null ? elevator.elevatorTopPoint.position : elevator.transform.position)
            : (elevator.elevatorBottomPoint != null ? elevator.elevatorBottomPoint.position : elevator.transform.position);

        // 2A. Currently inside the elevator car!
        if (isInsideCar)
        {
            _elevatorThresholdStuckTimer = 0f;
            if (_enteredElevatorCarTime <= 0f)
            {
                _enteredElevatorCarTime = Time.time;
            }

            if (!elevator.elevatorFinishedMoving)
            {
                // Elevator is moving us to the target floor: stand still inside car
                NavMeshUtil.SafeSetStopped(Masked.agent, true);
                NavMeshUtil.SafeSetVelocity(Masked.agent, Vector3.zero);
                return true;
            }

            // Elevator is stationary with us inside: make sure we are centered inside the car
            float horizDistToCenter = Vector2.Distance(
                new Vector2(transform.position.x, transform.position.z),
                new Vector2(insidePos.x, insidePos.z));

            if (horizDistToCenter > 0.95f)
            {
                if (Masked.agent != null && Masked.agent.isOnNavMesh)
                    Masked.agent.stoppingDistance = 0f;
                NavMeshUtil.SafeSetStopped(Masked.agent, false);
                UpdateStaminaAndSpeed(insidePos);
                SetDestinationSafe(insidePos);
            }
            else
            {
                NavMeshUtil.SafeSetStopped(Masked.agent, true);
                NavMeshUtil.SafeSetVelocity(Masked.agent, Vector3.zero);
                Masked.LookAtPosition(new Vector3(waitPos.x, transform.position.y + 1.4f, waitPos.z), 0.5f);
            }

            // Hold the elevator for up to 4.5s if a partner mimic on the same floor is walking over to carpool with us!
            float waitedSeconds = Time.time - _enteredElevatorCarTime;
            if (MimicHiveMind.Instance.ShouldWaitForPartnerToBoard(this, elevator, wantToGoUp, mimicOnUpper, waitedSeconds))
            {
                return true;
            }

            // Press the inside elevator button to depart!
            if (elevator.elevatorDoorOpen && Time.time >= _elevatorCooldownTime)
            {
                bool needDirectionSwitch = (wantToGoUp && elevator.elevatorMovingDown) || (!wantToGoUp && !elevator.elevatorMovingDown);
                if (needDirectionSwitch)
                {
                    _elevatorCooldownTime = Time.time + 4.0f;
                    _minFloorStayUntil = Time.time + 28.0f;
                    MimicHiveMind.Instance.NotifyElevatorDeparting(this, wantToGoUp);
                    PhoneyPlugin.Logger.LogInfo(
                        $"[Elevator] '{Masked.gameObject.name}' boarded Mineshaft elevator and pressed inside button (going {(wantToGoUp ? "UP" : "DOWN")})!");
                    elevator.PressElevatorButtonOnServer(true);
                }
            }

            return true;
        }

        // 2B. Outside the elevator car: check if the elevator is stationary at OUR floor!
        _enteredElevatorCarTime = 0f;
        bool elevatorAtOurFloor = elevator.elevatorFinishedMoving &&
                                  (MimicHiveMind.IsElevatorAtUpperFloor(elevator) == mimicOnUpper);

        if (elevatorAtOurFloor && elevator.elevatorDoorOpen && !elevator.elevatorCalled)
        {
            // Elevator is open at our floor! Walk directly into the elevator car!
            if (Masked.agent != null && Masked.agent.isOnNavMesh)
            {
                Masked.agent.stoppingDistance = 0f;
            }
            NavMeshUtil.SafeSetStopped(Masked.agent, false);
            UpdateStaminaAndSpeed(insidePos);
            SetDestinationSafe(insidePos);

            // Safeguard against NavMesh doorway seam stalling the agent right at the open elevator threshold
            float horizDistToCar = Vector2.Distance(
                new Vector2(transform.position.x, transform.position.z),
                new Vector2(insidePos.x, insidePos.z));

            if (horizDistToCar <= 3.6f && Masked.agent != null && Masked.agent.velocity.sqrMagnitude < 0.08f)
            {
                if (_elevatorThresholdStuckTimer <= 0f)
                {
                    _elevatorThresholdStuckTimer = Time.time;
                }
                else if (Time.time - _elevatorThresholdStuckTimer >= 1.15f)
                {
                    _elevatorThresholdStuckTimer = 0f;
                    PhoneyPlugin.Logger.LogInfo(
                        $"[Elevator] '{Masked.gameObject.name}' stepped across elevator threshold into car at {insidePos}.");
                    NavMeshUtil.SafeWarp(Masked.agent, insidePos);
                    transform.position = insidePos;
                    Masked.serverPosition = insidePos;
                }
            }
            else
            {
                _elevatorThresholdStuckTimer = 0f;
            }

            return true;
        }

        // 2C. Elevator is on the OTHER floor or currently in motion: wait calmly at our floor's call station
        _elevatorThresholdStuckTimer = 0f;
        float distToWait = Vector3.Distance(transform.position, waitPos);
        if (distToWait > 2.1f)
        {
            NavMeshUtil.SafeSetStopped(Masked.agent, false);
            UpdateStaminaAndSpeed(waitPos);
            SetDestinationSafe(waitPos);
        }
        else
        {
            // Stand calmly at waiting spot watching the elevator gate
            NavMeshUtil.SafeSetStopped(Masked.agent, true);
            NavMeshUtil.SafeSetVelocity(Masked.agent, Vector3.zero);
            Masked.LookAtPosition(new Vector3(insidePos.x, transform.position.y + 1.4f, insidePos.z), 0.5f);

            // Only call the elevator ONCE when it is stationary at the opposite floor and not yielded to our partner mimic!
            if (!elevatorAtOurFloor &&
                elevator.elevatorFinishedMoving &&
                elevator.elevatorDoorOpen &&
                !elevator.elevatorCalled &&
                Time.time >= _elevatorCooldownTime &&
                !MimicHiveMind.Instance.ShouldYieldElevatorCall(this, elevator, wantToGoUp, mimicOnUpper))
            {
                _elevatorCooldownTime = Time.time + 16.0f;
                MimicHiveMind.Instance.NotifyElevatorCalled(this, wantToGoUp);
                PhoneyPlugin.Logger.LogInfo(
                    $"[Elevator] '{Masked.gameObject.name}' called Mineshaft elevator to {(mimicOnUpper ? "UPPER" : "BOTTOM")} floor (wantToGoUp={wantToGoUp}). Waiting for arrival.");
                elevator.CallElevatorOnServer(wantToGoUp);
            }
        }

        return true;
    }

    /// <summary>
    /// Checks if the current map is the Mineshaft dungeon flow (dungeon type 4).
    /// </summary>
    public static bool IsMineshaftDungeon()
    {
        return RoundManager.Instance != null && RoundManager.Instance.currentDungeonType == 4;
    }

    /// <summary>
    /// Checks whether it is late in the expedition day (after ~3:30 PM, normalizedTimeOfDay >= 0.55f).
    /// Real crewmates only haul scrap back to the ship late in the day. Early and mid day, they drop loot at the entrance door.
    /// </summary>
    public static bool IsLateInExpeditionDay()
    {
        return TimeOfDay.Instance != null && TimeOfDay.Instance.normalizedTimeOfDay >= 0.55f;
    }

    /// <summary>
    /// Checks whether the moon clock has reached or passed late night (default 10:00 PM / 22:00).
    /// During late night, the mimic permanently abandons its disguise, reveals its blood-soaked demon form,
    /// and hunts crewmates aggressively without ever de-aggroing or returning to friendly mode.
    /// </summary>
    public static bool IsLateNightPermaAggressiveTime()
    {
        if (PhoneyPlugin.EnableLateNightAggression != null && !PhoneyPlugin.EnableLateNightAggression.Value)
            return false;

        if (TimeOfDay.Instance == null)
            return false;

        float targetHour = PhoneyPlugin.LateNightAggressionHour != null ? PhoneyPlugin.LateNightAggressionHour.Value : 22.0f;

        // Calculate 24-hour clock hour matching HUDManager.SetClock
        int numberOfHours = TimeOfDay.Instance.numberOfHours > 0 ? TimeOfDay.Instance.numberOfHours : 18;
        float normalized = TimeOfDay.Instance.normalizedTimeOfDay;
        int totalMinutes = (int)(normalized * 60f * numberOfHours) + 360;
        float currentHour = totalMinutes / 60f;

        return currentHour >= targetHour || normalized >= 0.88f;
    }

    /// <summary>
    /// Gets the active Mineshaft elevator controller for the current map, if any.
    /// </summary>
    public MineshaftElevatorController? GetMineshaftElevator()
    {
        if (Masked != null && Masked.elevatorScript != null)
            return Masked.elevatorScript;

        var elev = RoundManager.Instance != null ? RoundManager.Instance.currentMineshaftElevator : null;
        if (elev == null)
        {
            elev = UnityEngine.Object.FindObjectOfType<MineshaftElevatorController>();
        }

        if (Masked != null && elev != null)
        {
            Masked.elevatorScript = elev;
        }

        return elev;
    }

    /// <summary>
    /// Checks if the mimic is currently on the upper floor (near the main entrance elevator room).
    /// </summary>
    public bool IsOnMineshaftUpperFloor()
    {
        var elevator = GetMineshaftElevator();
        if (elevator != null && elevator.elevatorTopPoint != null && elevator.elevatorBottomPoint != null)
        {
            return Vector3.Distance(transform.position, elevator.elevatorTopPoint.position) < 20f
                   || transform.position.y > (elevator.elevatorBottomPoint.position.y + 25f);
        }
        return transform.position.y > -50f;
    }

    // ─── Initialization ───────────────────────────────────────────────────────

    public void Initialize(MaskedPlayerEnemy maskedEnemy, PhoneyVoiceEmitter emitter)
    {
        Masked        = maskedEnemy;
        _voiceEmitter = emitter;
        _scrapManager = maskedEnemy.GetComponent<MaskedScrapManager>();
        _bloodyReveal = maskedEnemy.GetComponent<PhoneyBloodyReveal>();
        _itemHolder   = maskedEnemy.GetComponent<MaskedHeldItemHolder>();
        _originalAnimatorController = maskedEnemy.creatureAnimator?.runtimeAnimatorController;

        if (maskedEnemy.agent != null)
        {
            maskedEnemy.agent.autoTraverseOffMeshLink = false;
            maskedEnemy.agent.acceleration = 28f;
            maskedEnemy.agent.angularSpeed = 600f;
        }

        _hostilityChance = Mathf.Clamp01(Mathf.Max(0.45f, PhoneyPlugin.InitialHostilityChance.Value));
        _nextParanoiaCheckTime = Time.time + PhoneyPlugin.ParanoiaIntervalSeconds.Value;
        _isHostilePrimed = false;
        _ambientChatterTimer = Time.time + UnityEngine.Random.Range(30f, 45f);

        MimicHiveMind.Instance.Register(this);

        SetSubState(UndercoverSubState.SeekingPlayer, "Initial setup");
        TransitionTo(MimicPhase.UndercoverLooting);

        maskedEnemy.handsOut = false;
        if (maskedEnemy.creatureAnimator != null)
        {
            maskedEnemy.creatureAnimator.SetBool("HandsOut", false);
        }
        if (NetworkManager.Singleton?.IsServer == true || NetworkManager.Singleton?.IsHost == true)
        {
            maskedEnemy.SetHandsOutClientRpc(false);
        }

        // Immediately scan for the closest player to stalk from frame 1!
        var bestPlayer = GetClosestLivingPlayer(out float initDist);
        if (bestPlayer != null)
        {
            TargetPlayer = bestPlayer;
            SetDestinationSafe(bestPlayer.transform.position);
            PhoneyPlugin.Logger.LogInfo(
                $"[DeceptiveAI] '{maskedEnemy.gameObject.name}' locked onto player '{bestPlayer.playerUsername}' (dist: {initDist:F1}m) from spawn! Sprinting to stalk target.");
        }

        maskedEnemy.StopSearch(maskedEnemy.searchForPlayers);
        maskedEnemy.StopSearch(maskedEnemy.currentSearch);

        PhoneyPlugin.Logger.LogInfo(
            $"[DeceptiveAI] '{maskedEnemy.gameObject.name}' initialized. Paranoia timer: {PhoneyPlugin.ParanoiaIntervalSeconds.Value:F0}s (initial chance: {_hostilityChance:P0}). WalkSpeed: {WalkSpeed:F1}, SprintSpeed: {UndercoverSprintSpeed:F1}.");
    }

    // ─── Phase Transitions ────────────────────────────────────────────────────

    public void TransitionTo(MimicPhase next)
    {
        if (next != MimicPhase.AmbushStrike && IsLateNightPermaAggressiveTime())
        {
            PhoneyPlugin.Logger.LogInfo(
                $"[DeceptiveAI] '{Masked?.gameObject.name}': Late-night perma-aggression is active (10:00 PM). Denying transition to {next} — mimic remains in AmbushStrike!");
            return;
        }

        if (CurrentPhase == next && Time.time - _phaseEnteredTime < 1.0f) return;

        MimicPhase previous = CurrentPhase;
        PhoneyPlugin.Logger.LogInfo($"[DeceptiveAI] '{Masked?.gameObject.name}': {CurrentPhase} → {next}");
        CurrentPhase      = next;
        _phaseEnteredTime = Time.time;

        if (Masked == null) return;

        Masked.StopSearch(Masked.searchForPlayers);
        Masked.StopSearch(Masked.currentSearch);

        bool isServer = NetworkManager.Singleton?.IsServer == true || NetworkManager.Singleton?.IsHost == true;

        switch (next)
        {
            case MimicPhase.UndercoverLooting:
                Masked.currentBehaviourStateIndex = 0;
                Masked.stopAndStareTimer = -999f;
                Masked.movingTowardsTargetPlayer = false;

                // Calm down: ensure demonic voice mode is off and natural voice is active
                _voiceEmitter?.SetDemonicMode(false);

                NavMeshUtil.SafeSetStopped(Masked.agent, false);
                NavMeshUtil.SafeSetSpeed(Masked.agent, WalkSpeed);
                Masked.handsOut = false;
                if (Masked.creatureAnimator != null) Masked.creatureAnimator.SetBool("HandsOut", false);
                if (isServer)
                {
                    Masked.SetHandsOutClientRpc(false);
                    if (Masked.running)   { Masked.running   = false; Masked.SetRunningClientRpc(false);  }
                    if (Masked.crouching) { Masked.crouching = false; Masked.SetCrouchingClientRpc(false); }
                }
                _isSprinting = false;
                _lastSyncedRunning = false;
                _networkSyncedRunning = false;
                _stamina = 1.0f;
                SetGlow(false);

                // If returning from pursuit or retreat, take on the appearance and voice of a DIFFERENT player!
                if (previous == MimicPhase.TacticalRetreat || previous == MimicPhase.AmbushStrike)
                {
                    ReDisguiseAsNewPlayer();
                }
                else
                {
                    _bloodyReveal?.ResetDisguise();
                }

                // Reset paranoia timer & hostility back to initial cycle
                _isHostilePrimed = false;
                _hostilityChance = Mathf.Clamp01(Mathf.Max(0.45f, PhoneyPlugin.InitialHostilityChance.Value));
                _nextParanoiaCheckTime = Time.time + PhoneyPlugin.ParanoiaIntervalSeconds.Value;
                _lastParanoiaLogTime = Time.time;

                if (Masked.isOutside)
                {
                    SetSubState(UndercoverSubState.ReturningToFacility, "Outside after reset - heading back inside");
                    var outDoor = MaskedScrapManager.FindDoor(wantEntranceToBuilding: true);
                    if (outDoor != null)
                    {
                        Vector3 doorPos = MaskedScrapManager.GetDoorPosition(outDoor);
                        Masked.SetDestinationToPosition(doorPos);
                        PhoneyPlugin.Logger.LogInfo($"[DeceptiveAI] '{Masked.gameObject.name}' is outside after losing pursuit — running back to facility entrance at {doorPos}!");
                    }
                }
                else
                {
                    SetSubState(UndercoverSubState.SearchingRooms, "Inside facility - searching for rooms/scrap");
                    PickRoomNearPlayer(TargetPlayer);
                    Masked.SetDestinationToPosition(_currentRoomTarget);
                }
                break;

            case MimicPhase.LuringFollower:
                Masked.currentBehaviourStateIndex = 0;
                Masked.stopAndStareTimer = -999f;
                Masked.movingTowardsTargetPlayer = false;
                _voiceEmitter?.SetDemonicMode(false);
                NavMeshUtil.SafeSetStopped(Masked.agent, false);
                NavMeshUtil.SafeSetSpeed(Masked.agent, WalkSpeed);
                SetGlow(false);
                break;

            case MimicPhase.AmbushStrike:
                Masked.currentBehaviourStateIndex = 0;
                Masked.stopAndStareTimer = -999f;

                // Stop any friendly banter immediately and turn on demonic audio distortion!
                _voiceEmitter?.StopSpeaking();
                _voiceEmitter?.SetDemonicMode(true);

                // Drop ALL held and pocketed scrap immediately when revealing true form!
                // Weight must be fully zeroed so pursuit speed is unaffected by loot
                _scrapManager ??= Masked.GetComponent<MaskedScrapManager>();
                if (_scrapManager != null && _scrapManager.CarriedCount > 0)
                {
                    PhoneyPlugin.Logger.LogInfo(
                        $"[Pursuit] '{Masked.gameObject.name}' dropping ALL {_scrapManager.CarriedCount} carried item(s) on aggro! " +
                        $"Weight before drop: {_scrapManager.TotalCarryWeight:F2}x.");
                    _scrapManager.DropHeldScrapImmediately();
                }
                _isPickingUpScrap = false;
                _isUsingDoor = false;
                DoorInteractionTarget = Vector3.zero;
                _isHostilePrimed = false;
                _lastSeenPlayerTime = Time.time;
                _hadLOSLastFrame = true;
                _lastLOSLogTime = Time.time;
                if (TargetPlayer == null || !IsPlayerValidTarget(TargetPlayer, requireSameEnvironment: false))
                {
                    TargetPlayer = GetClosestLivingPlayer(out _);
                }

                if (TargetPlayer != null)
                {
                    Masked.targetPlayer = TargetPlayer;
                    Masked.movingTowardsTargetPlayer = true;
                    Masked.SetMovingTowardsTargetPlayer(TargetPlayer);
                    Masked.SetDestinationToPosition(TargetPlayer.transform.position);

                    float distToPlayer = Vector3.Distance(transform.position, TargetPlayer.transform.position);
                    PhoneyPlugin.Logger.LogInfo(
                        $"[Pursuit] AMBUSH PURSUIT STARTED! Target: '{TargetPlayer.playerUsername}' (dist: {distToPlayer:F1}m, insideFactory: {TargetPlayer.isInsideFactory}, mimicOutside: {Masked.isOutside}, JogSpeed: {AmbushJogSpeed:F2} m/s, SprintSpeed: {AmbushSprintSpeed:F2} m/s).");
                }

                _ambushStamina = 1.0f;
                _isAmbushBurst = false;
                Masked.stunNormalizedTimer = -1f;

                NavMeshUtil.SafeSetStopped(Masked.agent, false);
                NavMeshUtil.SafeSetSpeed(Masked.agent, AmbushJogSpeed);
                if (Masked.agent != null && Masked.agent.isOnNavMesh)
                {
                    Masked.agent.stoppingDistance = 0f;
                }

                // Ambush mode: hide visual props, zero holding layers, trigger zombie arms
                var holder = GetComponent<MaskedHeldItemHolder>();
                if (holder != null)
                {
                    holder.SetHeldToolActive(false);
                    holder.SetWalkieActive(false);
                    holder.UpdateAnimationLayers(hasRealScrap: false, isAggressive: true);
                }
                else
                {
                    Masked.handsOut = true;
                    if (Masked.creatureAnimator != null) Masked.creatureAnimator.SetBool("HandsOut", true);
                }

                if (isServer)
                {
                    Masked.SetHandsOutClientRpc(true);
                    if (Masked.running) { Masked.running = false; Masked.SetRunningClientRpc(false); }
                }
                SetGlow(true);
                TriggerAmbushScream();
                _nextPursuitTauntTime = Time.time + UnityEngine.Random.Range(8.0f, 15.0f);
                _bloodyReveal ??= Masked.GetComponent<PhoneyBloodyReveal>();
                if (PhoneyPlugin.EnableBloodyReveal.Value)
                    _bloodyReveal?.TriggerBloodyReveal();

                MimicHiveMind.Instance.BroadcastAmbushTriggered(this, TargetPlayer, "AmbushStrike initiated");
                break;


            case MimicPhase.TacticalRetreat:
                Masked.currentBehaviourStateIndex = 0;
                Masked.stopAndStareTimer = -999f;
                Masked.movingTowardsTargetPlayer = false;

                // Calm down: restore voice back to normal and stop any ongoing pursuit taunt
                _voiceEmitter?.SetDemonicMode(false);
                _voiceEmitter?.StopSpeaking();

                _scrapManager ??= Masked.GetComponent<MaskedScrapManager>();
                _scrapManager?.DropHeldScrapImmediately();

                NavMeshUtil.SafeSetStopped(Masked.agent, false);
                NavMeshUtil.SafeSetSpeed(Masked.agent, AmbushSprintSpeed);
                Masked.handsOut = false;
                if (Masked.creatureAnimator != null) Masked.creatureAnimator.SetBool("HandsOut", false);
                if (isServer)
                {
                    Masked.SetHandsOutClientRpc(false);
                    if (!Masked.running)  { Masked.running  = true;  Masked.SetRunningClientRpc(true);   }
                }
                SetGlow(false);
                FindFleeDestination();
                break;
        }
    }

    // ─── Frame-by-Frame Update (Paranoia Timer & 3m Proximity Trigger) ─────────

    private void Update()
    {
        if (Masked == null || Masked.isEnemyDead || !PhoneyPlugin.EnableDeceptiveAI.Value) return;

        // When inside Mineshaft elevator, smoothly update position with elevator car
        if (IsMineshaftDungeon() && Masked.IsInsideMineshaftElevator(transform.position))
        {
            Masked.MoveWithMineshaftElevator();
        }

        bool isHostOrServer = NetworkManager.Singleton?.IsServer == true || NetworkManager.Singleton?.IsHost == true;
        if (!isHostOrServer) return;

        // Ensure manual off-mesh link traversal is active so mimic climbs ladders instead of snapping/gliding
        if (Masked.agent != null && Masked.agent.autoTraverseOffMeshLink)
        {
            Masked.agent.autoTraverseOffMeshLink = false;
        }

        // Realistic ladder / link traversal handling
        if (Masked.agent != null && Masked.agent.isOnOffMeshLink && !_isTraversingOffMeshLink)
        {
            StartCoroutine(TraverseOffMeshLinkRoutine());
        }

        // ── Late-Night Perma-Aggression (10:00 PM / 22:00 Moon Clock) ─────────
        if (IsLateNightPermaAggressiveTime())
        {
            if (!_isLateNightPermaAggressive)
            {
                _isLateNightPermaAggressive = true;
                PhoneyPlugin.Logger.LogInfo(
                    $"[DeceptiveAI] '{Masked.gameObject.name}': 10:00 PM LATE NIGHT REACHED! Discarding disguise and entering PERMANENT AGGRESSIVE HUNT mode!");
            }

            if (CurrentPhase != MimicPhase.AmbushStrike)
            {
                PlayerControllerB? target = TargetPlayer != null && IsPlayerValidTarget(TargetPlayer, requireSameEnvironment: false)
                    ? TargetPlayer
                    : GetClosestLivingPlayer(out _);

                TargetPlayer = target;
                TransitionTo(MimicPhase.AmbushStrike);
            }
        }

        // ── Paranoia Escalation Timer (2-Minute Intervals) ────────────────────
        if (!_isLateNightPermaAggressive && CurrentPhase != MimicPhase.AmbushStrike && CurrentPhase != MimicPhase.TacticalRetreat)
        {
            // Periodic countdown heartbeat log (every 30 seconds)
            if (Time.time >= _lastParanoiaLogTime + 30f)
            {
                _lastParanoiaLogTime = Time.time;
                float rem = Mathf.Max(0f, _nextParanoiaCheckTime - Time.time);
                PhoneyPlugin.Logger.LogInfo(
                    $"[DeceptiveAI] '{Masked.gameObject.name}' Paranoia status: {rem:F0}s remaining until next 2-min roll. Hostility chance: {_hostilityChance:P0}, Primed: {_isHostilePrimed}, SubState: {_subState}.");
            }

            if (Time.time >= _nextParanoiaCheckTime)
            {
                if (_isHostilePrimed)
                {
                    // Already primed and stalking target; push next check forward without resetting hostility
                    _nextParanoiaCheckTime = Time.time + PhoneyPlugin.ParanoiaIntervalSeconds.Value;
                    _lastParanoiaLogTime = Time.time;
                }
                else
                {
                    float roll = UnityEngine.Random.value;
                    if (roll < _hostilityChance)
                    {
                        PhoneyPlugin.Logger.LogInfo(
                            $"[DeceptiveAI] '{Masked.gameObject.name}' 2-MINUTE ATTACK ROLL: Rolled {roll:P1} < chance {_hostilityChance:P1} -> HOSTILE! Checking player proximity...");

                        PlayerControllerB? target = TargetPlayer != null && IsPlayerValidTarget(TargetPlayer, requireSameEnvironment: false)
                            ? TargetPlayer
                            : GetClosestLivingPlayer(out _);

                        // If living player is in ambush position/range, launch ambush strike immediately!
                        if (target != null && IsNearPlayerForAmbush(target, out string reason))
                        {
                            PhoneyPlugin.Logger.LogInfo(
                                $"[DeceptiveAI] '{Masked.gameObject.name}' Target player '{target.playerUsername}' is in ambush position ({reason}) — launching AMBUSH STRIKE!");
                            TargetPlayer = target;
                            _isHostilePrimed = false;
                            TransitionTo(MimicPhase.AmbushStrike);
                        }
                        else
                        {
                            // Target is further away or across environment boundary — prime hostility so mimic stalks and strikes as soon as it gets near!
                            _isHostilePrimed = true;
                            _hostilePrimedTime = Time.time;
                            _nextParanoiaCheckTime = Time.time + PhoneyPlugin.ParanoiaIntervalSeconds.Value;
                            _lastParanoiaLogTime = Time.time;
                            if (target != null)
                            {
                                TargetPlayer = target;
                                SetSubState(UndercoverSubState.SeekingPlayer, $"Hostility primed ({_hostilityChance:P0}) — stalking '{target.playerUsername}'");
                                SetDestinationSafe(target.transform.position);
                            }
                            PhoneyPlugin.Logger.LogInfo(
                                $"[DeceptiveAI] '{Masked.gameObject.name}' 2-minute attack roll hostile! Target is not yet in ambush position. Hostility PRIMED to strike when near player. Stalking '{target?.playerUsername ?? "crewmate"}'.");
                        }
                    }
                    else
                    {
                        float oldChance = _hostilityChance;
                        _hostilityChance = Mathf.Clamp01(_hostilityChance + PhoneyPlugin.HostilityChanceIncrement.Value);
                        _nextParanoiaCheckTime = Time.time + PhoneyPlugin.ParanoiaIntervalSeconds.Value;
                        _lastParanoiaLogTime = Time.time;
                        PhoneyPlugin.Logger.LogInfo(
                            $"[DeceptiveAI] '{Masked.gameObject.name}' 2-MINUTE ATTACK ROLL: Rolled {roll:P1} >= {oldChance:P1} -> PEACEFUL. Hostility chance escalated: {oldChance:P1} -> {_hostilityChance:P1} (+{PhoneyPlugin.HostilityChanceIncrement.Value:P1}). Next roll in {PhoneyPlugin.ParanoiaIntervalSeconds.Value:F0}s.");
                    }
                }
            }

            // ── Hostility Primed Check (From 2-Minute Timer Roll) ─────────────────
            // When hostility has been primed by the 2-minute roll, strike as soon as the mimic is in ambush range of a player!
            if (_isHostilePrimed)
            {
                PlayerControllerB? closePlayer = TargetPlayer != null && IsPlayerValidTarget(TargetPlayer, requireSameEnvironment: false)
                    ? TargetPlayer
                    : GetClosestLivingPlayer(out float _);

                if (closePlayer != null)
                {
                    float playerDist = Vector3.Distance(transform.position, closePlayer.transform.position);

                    // Throttled heartbeat log for primed status (every 10s)
                    if (Time.time >= _lastPrimedStatusLogTime + 10f)
                    {
                        _lastPrimedStatusLogTime = Time.time;
                        PhoneyPlugin.Logger.LogInfo(
                            $"[DeceptiveAI] '{Masked.gameObject.name}' Hostility is PRIMED: stalking '{closePlayer.playerUsername}' (dist: {playerDist:F1}m, sameEnv={IsSameEnvironment(closePlayer)}).");
                    }

                    bool isGreetingActive = _subState == UndercoverSubState.Greeting && _performingCrouch;
                    if (!isGreetingActive && IsNearPlayerForAmbush(closePlayer, out string primedReason))
                    {
                        PhoneyPlugin.Logger.LogInfo(
                            $"[DeceptiveAI] '{Masked.gameObject.name}' Primed hostility triggered ({primedReason}) on '{closePlayer.playerUsername}' — launching AMBUSH STRIKE!");
                        TargetPlayer = closePlayer;
                        _isHostilePrimed = false;
                        TransitionTo(MimicPhase.AmbushStrike);
                    }
                }
            }
        }

        // Realistic player behavior during undercover stages:
        // Natural procedural head glances and hotbar inventory cycling!
        if (CurrentPhase == MimicPhase.UndercoverLooting || CurrentPhase == MimicPhase.LuringFollower)
        {
            UpdateHumanHeadGlancing(TargetPlayer);
            UpdateHotbarCycling();
        }
    }

    // ─── Main AI Interval (Called via DoAIInterval HarmonyPrefix) ─────────────

    public bool CustomDoAIInterval()
    {
        if (Masked == null || Masked.isEnemyDead || !PhoneyPlugin.EnableDeceptiveAI.Value)
            return false;

        if (Masked.inKillAnimation) return false;

        // Keep NavMeshAgent actively synchronized with Masked.destination every AI interval
        if (Masked.moveTowardsDestination && Masked.agent != null && Masked.agent.isOnNavMesh)
        {
            NavMeshUtil.SafeSetDestination(Masked.agent, Masked.destination);
        }

        if (IsMineshaftDungeon() && Masked.elevatorScript == null)
        {
            Masked.elevatorScript = GetMineshaftElevator();
        }

        // Share live player sightings with the Mimic Hive-Mind
        ShareVisiblePlayerSightings();

        switch (CurrentPhase)
        {
            case MimicPhase.UndercoverLooting:
            case MimicPhase.LuringFollower:
                UpdateUndercover();
                break;

            case MimicPhase.AmbushStrike:
                UpdateAmbush();
                break;

            case MimicPhase.TacticalRetreat:
                UpdateRetreat();
                break;
        }

        return true;
    }

    /// <summary>
    /// Safely updates destination for both the Masked enemy and its NavMeshAgent,
    /// ensuring navigation stays active even when vanilla DoAIInterval is overridden.
    /// </summary>
    public void SetDestinationSafe(Vector3 pos)
    {
        if (Masked == null) return;
        Masked.SetDestinationToPosition(pos);
        _currentNavDestination = pos;
        _hasNavDestination = true;
        if (Masked.agent != null && Masked.agent.isOnNavMesh)
        {
            if (!_isUsingDoor && !_performingCrouch && !_isPickingUpScrap && !_isTraversingOffMeshLink)
            {
                NavMeshUtil.SafeSetStopped(Masked.agent, false);
            }
            NavMeshUtil.SafeSetDestination(Masked.agent, pos);
        }
    }

    /// <summary>
    /// Scans for the closest living crewmate who is currently inside the facility.
    /// </summary>
    private PlayerControllerB? GetClosestLivingFacilityPlayer()
    {
        var allPlayers = StartOfRound.Instance?.allPlayerScripts;
        if (allPlayers == null || Masked == null) return null;
        PlayerControllerB? best = null;
        float bestDist = float.MaxValue;
        foreach (var p in allPlayers)
        {
            if (p == null || !p.isPlayerControlled || p.isPlayerDead) continue;
            if (!p.isInsideFactory) continue;
            float d = Vector3.Distance(transform.position, p.transform.position);
            if (d < bestDist)
            {
                bestDist = d;
                best = p;
            }
        }
        return best;
    }

    // ─── Phase 1: Realistic Undercover Scrap Looting & Room Searching ─────────

    private void UpdateUndercover()
    {
        if (Masked == null) return;
        if (_isUsingDoor) return;

        PlayerControllerB? player;
        if (!Masked.isOutside)
        {
            // Inside facility: prioritize crewmate who is also inside the facility!
            player = (TargetPlayer != null && IsPlayerValidTarget(TargetPlayer, requireSameEnvironment: true))
                ? TargetPlayer
                : GetClosestLivingFacilityPlayer();

            // If no living crewmate is inside the facility, fall back to tracking crewmates outside
            // so the mimic knows where the crew went and can follow them through the exit door!
            if (player == null)
            {
                player = (TargetPlayer != null && IsPlayerValidTarget(TargetPlayer, requireSameEnvironment: false))
                    ? TargetPlayer
                    : GetClosestLivingPlayer(out _, requireSameEnvironment: false);
            }
        }
        else
        {
            // Outside: prioritize crewmates outside, or follow inside if no one outside
            player = (TargetPlayer != null && IsPlayerValidTarget(TargetPlayer, requireSameEnvironment: true))
                ? TargetPlayer
                : GetClosestLivingPlayer(out _, requireSameEnvironment: false);
        }

        if (player != null)
        {
            TargetPlayer = player;
            // Never set Masked.targetPlayer during undercover mode!
            // When targetPlayer is set, vanilla Update forces model rotation towards targetPlayer,
            // making the mimic walk backwards and stare upwards!
            Masked.targetPlayer = null;
            Masked.movingTowardsTargetPlayer = false;
        }

        if (_isHostilePrimed && player != null)
        {
            // Hostility primed from 2-minute roll: actively stalk player to strike!
            UpdateSeekingPlayer(player);
            return;
        }

        if (UpdateAttendPlayer(player)) return;

        switch (_subState)
        {
            case UndercoverSubState.SeekingPlayer:
                UpdateSeekingPlayer(player);
                break;

            case UndercoverSubState.Greeting:
                UpdateGreeting(player);
                break;

            case UndercoverSubState.SearchingRooms:
                UpdateSearchingRooms(player);
                break;

            case UndercoverSubState.InspectingRoom:
                UpdateInspectingRoom(player);
                break;

            case UndercoverSubState.ApproachingScrap:
                UpdateApproachingScrap(player);
                break;

            case UndercoverSubState.HaulingScrapToEntrance:
                UpdateHaulingScrapToEntrance(player);
                break;

            case UndercoverSubState.ReturningToFacility:
                UpdateReturningToFacility(player);
                break;
        }

        // Cooperative mimic-to-mimic banter: if two undercover mimics pass near each other within earshot of a player,
        // they can hold a brief 2-part conversation using their impersonated voices!
        MimicHiveMind.Instance.TryTriggerMimicToMimicBanter(this);

        // Ambient proactive banter: mimic occasionally speaks unfiltered comments while exploring near player
        if (Time.time >= _ambientChatterTimer)
        {
            _ambientChatterTimer = Time.time + UnityEngine.Random.Range(35f, 50f);
            if (player != null && Vector3.Distance(transform.position, player.transform.position) <= 16f &&
                _voiceEmitter != null && _voiceEmitter.CanSpeak && UnityEngine.Random.value < 0.40f)
            {
                var clip = ClipVault.Instance.FindProactiveClip(_voiceEmitter.ImpersonatedSteamId);
                if (clip != null)
                {
                    PhoneyPlugin.Logger.LogInfo($"[DeceptiveAI] Ambient exploration chatter near player: \"{clip.Transcript}\"");
                    ClipVault.Instance.RecordClipPlayed(clip);
                    PhoneyNetworkManager.Instance.SyncAndPlayClip(Masked, _voiceEmitter, clip, 0.2f);
                }
            }
        }
    }

    // ── Player-like Stamina & Weight System ───────────────────────────────────

    private void UpdateStaminaAndSpeed(Vector3 targetDestination)
    {
        _currentNavDestination = targetDestination;
        _hasNavDestination = true;
    }

    /// <summary>
    /// Enforces human-like speeds, stamina pacing, carry-weight penalties, and running animations every single frame.
    /// Called from MaskedEnemyPatch.UpdatePostfix to prevent vanilla MaskedPlayerEnemy.Update() from wiping out speed modifiers and running flags.
    /// </summary>
    public void EnforceHumanSpeedAndMovement()
    {
        if (Masked == null || Masked.isEnemyDead || Masked.agent == null || !Masked.agent.isOnNavMesh) return;

        if (_isTraversingOffMeshLink)
        {
            // TraverseOffMeshLinkRoutine directly controls movement, speed, and facing
            return;
        }

        if (_isUsingDoor)
        {
            NavMeshUtil.SafeSetStopped(Masked.agent, true);
            NavMeshUtil.SafeSetVelocity(Masked.agent, Vector3.zero);
            NavMeshUtil.SafeSetSpeed(Masked.agent, 0f);
            return;
        }

        // Maintain snappy player-like acceleration and turning every frame
        Masked.agent.acceleration = 28f;
        if (!_isUsingDoor && !_isTraversingOffMeshLink)
        {
            Masked.agent.angularSpeed = 600f;
        }

        bool isServer = NetworkManager.Singleton?.IsServer == true || NetworkManager.Singleton?.IsHost == true;

        _scrapManager ??= GetComponent<MaskedScrapManager>();
        float totalWeight = _scrapManager != null ? _scrapManager.TotalCarryWeight : 1.0f;
        float extraWeight = Mathf.Max(0f, totalWeight - 1.0f);

        // During AmbushStrike: weight penalty is COMPLETELY IGNORED!
        // The mimic drops all items on aggro, but even if something remained, pursuit speed must be full.
        float weightFactor;
        if (CurrentPhase == MimicPhase.AmbushStrike || CurrentPhase == MimicPhase.TacticalRetreat)
        {
            weightFactor = 1.0f;
        }
        else
        {
            // Vanilla Lethal Company player weight divisor: movementSpeed / carryWeight
            weightFactor = Mathf.Clamp(1.0f / totalWeight, 0.10f, 1.0f);
        }

        float targetSpeed;

        if (CurrentPhase == MimicPhase.AmbushStrike)
        {
            var reveal = _bloodyReveal ?? GetComponent<PhoneyBloodyReveal>();
            if (reveal != null && reveal.IsTransforming)
            {
                NavMeshUtil.SafeSetStopped(Masked.agent, true);
                NavMeshUtil.SafeSetVelocity(Masked.agent, Vector3.zero);
                return;
            }

            float elapsed = Time.time - _phaseEnteredTime;
            float sprintBase = AmbushSprintSpeed;
            float jogBase = AmbushJogSpeed;

            if (elapsed < 1.6f || IsDoorEmergenceGraceActive)
            {
                // Reaction window (first 0.5s after 1.1s transform or post-door emergence grace): recovery jog, hands lunging out, full stamina
                _ambushStamina = 1.0f;
                _isAmbushBurst = false;
                targetSpeed = jogBase * weightFactor;
            }
            else
            {
                if (isServer)
                {
                    float sprintDur = Mathf.Max(1.5f, PhoneyPlugin.AmbushSprintDuration != null ? PhoneyPlugin.AmbushSprintDuration.Value : 3.8f);
                    float breatherDur = Mathf.Max(1.5f, PhoneyPlugin.AmbushBreatherDuration != null ? PhoneyPlugin.AmbushBreatherDuration.Value : 3.2f);

                    float drainRate = 1.0f / sprintDur;
                    float recoverRate = 1.0f / breatherDur;

                    bool isMoving = Masked.agent != null && Masked.agent.velocity.sqrMagnitude > 0.15f && !Masked.agent.isStopped;

                    if (_isAmbushBurst)
                    {
                        // Active sprint burst: drains stamina while moving
                        if (isMoving)
                        {
                            _ambushStamina = Mathf.Clamp01(_ambushStamina - Time.deltaTime * drainRate);
                        }

                        // Stamina depleted: drop to recovery jog to catch breath!
                        if (_ambushStamina <= 0.05f)
                        {
                            _isAmbushBurst = false;
                            PhoneyPlugin.Logger.LogInfo(
                                $"[Pursuit] '{Masked.gameObject.name}' sprint stamina DEPLETED ({_ambushStamina:P0})! Catching breath in recovery jog ({jogBase:F1} m/s for {breatherDur:F1}s).");
                        }
                    }
                    else
                    {
                        // Recovery breather: catch breath
                        _ambushStamina = Mathf.Clamp01(_ambushStamina + Time.deltaTime * recoverRate);

                        // Fully caught breath: surge into next sprint burst!
                        if (_ambushStamina >= 0.95f)
                        {
                            _isAmbushBurst = true;
                            PhoneyPlugin.Logger.LogInfo(
                                $"[Pursuit] '{Masked.gameObject.name}' stamina RECHARGED ({_ambushStamina:P0})! Burst sprinting after target ({sprintBase:F1} m/s for {sprintDur:F1}s)!");
                        }
                    }
                }

                targetSpeed = (_isAmbushBurst ? sprintBase : jogBase) * weightFactor;
            }
        }
        else
        {
            bool isBlocked = Masked.agent.isStopped || _performingCrouch || _isPickingUpScrap;

            if (isBlocked)
            {
                _isSprinting = false;
                // Fast recovery while paused, crouching, or picking up loot
                _stamina = Mathf.Clamp01(_stamina + Time.deltaTime * 0.14f);
                targetSpeed = 0f;
            }
            else
            {
                // Dynamic distance check:
                float distToDest = _hasNavDestination
                    ? Vector3.Distance(transform.position, _currentNavDestination)
                    : (Masked.agent.hasPath && !Masked.agent.pathPending ? Masked.agent.remainingDistance : Vector3.Distance(transform.position, Masked.destination));

                bool isHeavy = extraWeight > 1.6f;
                bool isMoving = Masked.agent.velocity.sqrMagnitude > 0.15f;

                if (isServer)
                {
                    if (!_isSprinting)
                    {
                        // Start sprinting if target is far enough away (> 2.5m), has stamina (> 0.25), not heavily burdened, not on breather, moving, and has valid path!
                        bool hasValidPath = Masked.agent.hasPath && !Masked.agent.pathPending && Masked.agent.pathStatus == NavMeshPathStatus.PathComplete;
                        if (distToDest > 2.5f && _stamina > 0.25f && !isHeavy && Time.time >= _sprintBreatherUntil && isMoving && hasValidPath)
                        {
                            _isSprinting = true;
                            // Sprint burst duration scales inversely with weight: heavy loads produce shorter bursts
                            float maxBurst = Mathf.Clamp(6.0f / totalWeight, 1.5f, 6.0f);
                            float minBurst = Mathf.Clamp(3.0f / totalWeight, 1.0f, 3.5f);
                            _sprintBurstEndTime = Time.time + UnityEngine.Random.Range(minBurst, maxBurst);
                        }
                    }
                    else
                    {
                        // Stop sprinting if low stamina (<= 0.05), arrived near target (< 1.2m), heavy scrap, or burst timer expired
                        if (_stamina <= 0.05f || distToDest < 1.2f || isHeavy || Time.time >= _sprintBurstEndTime)
                        {
                            _isSprinting = false;
                            // If burst ended naturally and still traveling to a distant destination, take a short breather walk
                            if (distToDest > 3.0f && _stamina > 0.15f)
                            {
                                _sprintBreatherUntil = Time.time + UnityEngine.Random.Range(1.0f, 2.0f) * Mathf.Sqrt(totalWeight);
                            }
                        }
                    }

                    // Smooth frame-by-frame stamina simulation matching vanilla player physics:
                    // Vanilla: sprintMeter -= (Time.deltaTime / 11f) * carryWeight
                    if (_isSprinting)
                    {
                        _stamina = Mathf.Clamp01(_stamina - (Time.deltaTime / 11.0f) * totalWeight);
                    }
                    else
                    {
                        float baseRecovery = isMoving ? 0.075f : 0.14f;
                        float recoverRate = baseRecovery / Mathf.Sqrt(totalWeight);
                        _stamina = Mathf.Clamp01(_stamina + Time.deltaTime * recoverRate);
                    }
                }

                if (_isSprinting)
                {
                    targetSpeed = UndercoverSprintSpeed * weightFactor;
                }
                else
                {
                    targetSpeed = WalkSpeed * weightFactor;
                }
            }
        }

        NavMeshUtil.SafeSetSpeed(Masked.agent, targetSpeed);

        // Enforce Running animation flag and client RPC synchronization
        if (CurrentPhase != MimicPhase.AmbushStrike)
        {
            // Use hysteresis to prevent rapid animation / RPC toggling:
            // SqrMagnitude > 0.25f to start running, SqrMagnitude > 0.08f to maintain running
            bool moving = Masked.agent != null && !Masked.agent.isStopped &&
                (_lastSyncedRunning
                    ? Masked.agent.velocity.sqrMagnitude > 0.08f
                    : Masked.agent.velocity.sqrMagnitude > 0.25f);

            bool shouldRun = (isServer ? _isSprinting : _networkSyncedRunning) && moving && !_performingCrouch && !_isPickingUpScrap;

            Masked.running = shouldRun;
            if (Masked.creatureAnimator != null)
            {
                Masked.creatureAnimator.SetBool("Running", shouldRun);
            }

            if (isServer && _lastSyncedRunning != shouldRun)
            {
                _lastSyncedRunning = shouldRun;
                Masked.SetRunningClientRpc(shouldRun);
            }
        }
        else
        {
            bool moving = Masked.agent != null && !Masked.agent.isStopped && Masked.agent.velocity.sqrMagnitude > 0.20f;
            bool shouldRun = (isServer ? _isAmbushBurst : _networkSyncedRunning) && moving;

            Masked.running = shouldRun;
            if (Masked.creatureAnimator != null)
            {
                Masked.creatureAnimator.SetBool("Running", shouldRun);
            }

            if (isServer && _lastSyncedRunning != shouldRun)
            {
                _lastSyncedRunning = shouldRun;
                Masked.SetRunningClientRpc(shouldRun);
            }
        }

        // Synchronize authentic player holding animation layers & eliminate zombie arms
        _itemHolder ??= GetComponent<MaskedHeldItemHolder>();
        bool hasRealScrap = _scrapManager != null && _scrapManager.HasHeldScrap;
        bool isAggressive = CurrentPhase == MimicPhase.AmbushStrike;

        if (_itemHolder != null)
        {
            if (hasRealScrap)
            {
                _itemHolder.SetHeldToolActive(false);
            }
            else if (!isAggressive)
            {
                // Only restore held tool if not in an active transition that requested it hidden (ladder or door)
                if (!_isTraversingOffMeshLink && !_isUsingDoor)
                {
                    _itemHolder.SetHeldToolActive(true);
                }
            }
            _itemHolder.UpdateAnimationLayers(hasRealScrap, isAggressive);
        }
        else if (!isAggressive)
        {
            Masked.handsOut = false;
            if (Masked.creatureAnimator != null)
            {
                Masked.creatureAnimator.SetBool("HandsOut", false);
            }
        }


        // Smoothly align body and head facing with actual NavMesh velocity to eliminate awkward side-walking
        if (Masked.agent != null && Masked.agent.velocity.sqrMagnitude > 0.15f)
        {
            Vector3 moveDir = Masked.agent.velocity;
            moveDir.y = 0;
            if (moveDir != Vector3.zero)
            {
                transform.rotation = Quaternion.Slerp(transform.rotation, Quaternion.LookRotation(moveDir), Time.deltaTime * 14f);
            }

            // In non-aggressive phases, keep head gaze strictly forward along velocity vector
            if (CurrentPhase != MimicPhase.AmbushStrike)
            {
                Masked.stareAtTransform = null;
                Masked.lookAtPositionTimer = 0f;
                if (Masked.headTiltTarget != null)
                {
                    Vector3 forwardHead = transform.position + transform.forward * 8f + Vector3.up * 1.4f;
                    Masked.headTiltTarget.LookAt(forwardHead);
                    Masked.headTiltTarget.localEulerAngles = new Vector3(Masked.headTiltTarget.localEulerAngles.x, 0f, 0f);
                }
            }
        }
    }

    // ── Sub-state 1: Seeking Player ───────────────────────────────────────────

    private void UpdateSeekingPlayer(PlayerControllerB? player)
    {
        // On spawn / re-entry: scan ALL living players and pick the best target to stalk ASAP
        // Hive-mind de-confliction: prefer a player not already being stalked by another undercover mimic!
        var allPlayers = StartOfRound.Instance?.allPlayerScripts;
        if (allPlayers != null && Masked != null)
        {
            PlayerControllerB? bestUnclaimedSameEnv = null;
            float bestUnclaimedSameEnvDist = float.MaxValue;
            PlayerControllerB? bestSameEnv = null;
            float bestSameEnvDist = float.MaxValue;
            PlayerControllerB? bestUnclaimedAny = null;
            float bestUnclaimedAnyDist = float.MaxValue;
            PlayerControllerB? bestAny = null;
            float bestAnyDist = float.MaxValue;

            foreach (var p in allPlayers)
            {
                if (p == null || !p.isPlayerControlled || p.isPlayerDead) continue;
                float d = Vector3.Distance(transform.position, p.transform.position);
                bool claimedByOther = MimicHiveMind.Instance.IsPlayerStalkedByOtherMimic(this, p);

                // Track absolute closest (unclaimed first)
                if (!claimedByOther && d < bestUnclaimedAnyDist) { bestUnclaimedAnyDist = d; bestUnclaimedAny = p; }
                if (d < bestAnyDist) { bestAnyDist = d; bestAny = p; }

                // Track closest in same environment (inside/outside)
                bool sameEnv = p.isInsideFactory == !Masked.isOutside;
                if (sameEnv)
                {
                    if (!claimedByOther && d < bestUnclaimedSameEnvDist) { bestUnclaimedSameEnvDist = d; bestUnclaimedSameEnv = p; }
                    if (d < bestSameEnvDist) { bestSameEnvDist = d; bestSameEnv = p; }
                }
            }

            // Prefer unclaimed same-environment player -> any same-environment player -> unclaimed any -> absolute closest
            var chosen = bestUnclaimedSameEnv ?? bestSameEnv ?? bestUnclaimedAny ?? bestAny;
            if (chosen != null && chosen != TargetPlayer)
            {
                TargetPlayer = chosen;
                player = chosen;
                PhoneyPlugin.Logger.LogInfo(
                    $"[DeceptiveAI] '{Masked.gameObject.name}' scanned all players on spawn. " +
                    $"Stalking '{chosen.playerUsername}' (dist: {Vector3.Distance(transform.position, chosen.transform.position):F1}m, " +
                    $"sameEnv: {(bestSameEnv != null ? "yes" : "no — cross-environment fallback")}, " +
                    $"deconflicted: {(bestUnclaimedSameEnv != null || bestUnclaimedAny != null ? "yes" : "shared")}).");
            }
        }

        if (player == null)
        {
            WanderToRandomNode();
            return;
        }

        // In Mineshaft: if player is on the other floor, take the elevator!
        if (IsMineshaftDungeon() && player.isInsideFactory && !Masked!.isOutside)
        {
            var elevator = GetMineshaftElevator();
            if (elevator != null && elevator.elevatorBottomPoint != null)
            {
                bool targetOnUpper = player.transform.position.y > (elevator.elevatorBottomPoint.position.y + 25f);
                bool mimicOnUpper = IsOnMineshaftUpperFloor();

                if (targetOnUpper != mimicOnUpper || (IsInsideElevatorCar(elevator) && !elevator.elevatorFinishedMoving))
                {
                    if (RideMineshaftElevator(targetOnUpper))
                        return;
                }
            }
        }

        // If player is in a different environment (e.g. inside while mimic is outside, or vice versa):
        if (Masked != null && player.isInsideFactory != !Masked.isOutside)
        {
            // In Mineshaft: if mimic is at the bottom of the mine and wants to go outside, the exit door is on the upper floor!
            if (IsMineshaftDungeon() && !Masked.isOutside && !IsOnMineshaftUpperFloor())
            {
                if (RideMineshaftElevator(wantToGoUp: true))
                    return;
            }

            var door = MaskedScrapManager.FindClosestDoor(transform.position, wantEntranceToBuilding: Masked.isOutside);
            if (door != null)
            {
                Vector3 doorNavPos = MaskedScrapManager.GetDoorNavPosition(door);
                Vector3 doorInteractPos = MaskedScrapManager.GetDoorInteractPosition(door);
                float distToDoor = Vector3.Distance(transform.position, doorNavPos);
                bool arrived = distToDoor <= 1.75f || (Masked.agent != null && Masked.agent.isOnNavMesh && !Masked.agent.pathPending && Masked.agent.remainingDistance <= 1.0f);

                if (distToDoor <= 4.0f)
                {
                    Masked.stareAtTransform = null;
                    Masked.LookAtPosition(doorInteractPos, 0.6f);
                }

                if (arrived && !_isUsingDoor && Time.time - _lastDoorTransitionTime > 4.5f)
                {
                    StartCoroutine(DoorTransitionRoutine(door, toOutside: !Masked.isOutside, onComplete: () =>
                    {
                        SetSubState(UndercoverSubState.SeekingPlayer, "Crossed door into player's area");
                    }));
                    return;
                }
                else
                {
                    SetDestinationSafe(doorNavPos);
                    UpdateStaminaAndSpeed(doorNavPos);
                    return;
                }
            }
        }

        // Head toward the player until we are back inside their companion band.
        bool playerInShip = MaskedScrapManager.IsPlayerInShip(player);
        bool mimicInShip = MaskedScrapManager.IsEnemyInShip(Masked);
        bool mimicAtEntrance = MaskedScrapManager.IsEnemyAtShipEntrance(Masked);
        bool mimicUnderShip = MaskedScrapManager.IsPositionUnderShip(transform.position);

        Vector3 targetNavPos = player.transform.position;
        if (playerInShip && !mimicInShip && !mimicAtEntrance)
        {
            Vector3 entrance = MaskedScrapManager.GetShipEntrancePosition();
            if (entrance != Vector3.zero)
            {
                targetNavPos = entrance;
            }

            if (mimicUnderShip)
            {
                if (_underShipStuckTimer == 0f)
                {
                    _underShipStuckTimer = Time.time;
                }
                else if (Time.time - _underShipStuckTimer > 1.5f && entrance != Vector3.zero)
                {
                    PhoneyPlugin.Logger.LogInfo(
                        $"[DeceptiveAI] '{Masked!.gameObject.name}' stuck under ship geometry while seeking player. Emergency warp onto ship catwalk ramp!");
                    NavMeshUtil.SafeWarp(Masked.agent, entrance);
                    _underShipStuckTimer = 0f;
                }
            }
            else
            {
                _underShipStuckTimer = 0f;
            }
        }
        else
        {
            _underShipStuckTimer = 0f;
        }

        SetDestinationSafe(targetNavPos);
        UpdateStaminaAndSpeed(targetNavPos);

        if (playerInShip && !mimicInShip && !mimicAtEntrance)
        {
            // Still heading up the ramp to the ship entrance door; don't trigger greeting or stop yet!
            return;
        }

        if (_isHostilePrimed)
        {
            // Hostility primed: maintain pursuit towards the player until ambush strike triggers!
            return;
        }

        float dist = LeashDistance(player);
        GetLeashBand(player, out _, out float comfortMax, out _, out _);

        if (dist <= comfortMax && HasLineOfSight(player))
        {
            bool shouldGreet = !_hasGreetedPlayer;
            if (!shouldGreet)
            {
                // Already said hi recently — just slot back in and keep looting nearby.
                SetSubState(UndercoverSubState.SearchingRooms, $"Rejoined '{player.playerUsername}' ({dist:F1}m)");
                PickRoomNearPlayer(player);
                SetDestinationSafe(_currentRoomTarget);
                return;
            }

            SetSubState(UndercoverSubState.Greeting, $"Spotted player '{player.playerUsername}' with LOS (dist: {dist:F1}m)");
            _subStateTimer = Time.time + UnityEngine.Random.Range(1.2f, 2.0f);

            NavMeshUtil.SafeSetStopped(Masked?.agent, true);
            NavMeshUtil.SafeSetVelocity(Masked?.agent, Vector3.zero);

            if (!_hasGreetedPlayer)
            {
                _hasGreetedPlayer = true;
                _greetingResetTime = Time.time + 60f;

                _voiceEmitter?.TryPlayEncounterGreeting();
                StartCoroutine(FriendlyCrouchGreeting());
            }
        }
    }

    // ── Sub-state 2: Greeting ─────────────────────────────────────────────────

    private void UpdateGreeting(PlayerControllerB? player)
    {
        // Stand completely still facing the player during the greeting
        NavMeshUtil.SafeSetStopped(Masked!.agent, true);
        NavMeshUtil.SafeSetVelocity(Masked.agent, Vector3.zero);

        if (player != null)
        {
            Vector3 lookDir = (player.transform.position - transform.position).normalized;
            lookDir.y = 0;
            if (lookDir != Vector3.zero)
                transform.rotation = Quaternion.Slerp(transform.rotation, Quaternion.LookRotation(lookDir), Time.deltaTime * 6f);
        }

        // Wait until both timer and crouch animation finish (with safety timeout) before going off to work
        if ((Time.time >= _subStateTimer && !_performingCrouch) || Time.time >= _subStateTimer + 1.5f)
        {
            _performingCrouch = false;
            NavMeshUtil.SafeSetStopped(Masked.agent, false);
            SetSubState(UndercoverSubState.SearchingRooms, "Greeting complete");
            PickRoomNearPlayer(player);
            SetDestinationSafe(_currentRoomTarget);
        }
    }

    // ── Sub-state 3: Searching Rooms for Scrap ────────────────────────────────

    private void UpdateSearchingRooms(PlayerControllerB? player)
    {
        if (_isHostilePrimed && player != null)
        {
            SetSubState(UndercoverSubState.SeekingPlayer, "Hostility primed — stalking crewmate to strike");
            SetDestinationSafe(player.transform.position);
            UpdateStaminaAndSpeed(player.transform.position);
            return;
        }

        if (_scrapManager == null) _scrapManager = GetComponent<MaskedScrapManager>();

        // In Mineshaft: if on upper floor and player is down in the mine, or if currently riding a moving elevator, handle elevator!
        if (IsMineshaftDungeon() && !Masked!.isOutside)
        {
            var elevator = GetMineshaftElevator();
            if (elevator != null && elevator.elevatorBottomPoint != null)
            {
                if (IsInsideElevatorCar(elevator) && !elevator.elevatorFinishedMoving)
                {
                    if (RideMineshaftElevator(!IsOnMineshaftUpperFloor()))
                        return;
                }

                if (IsOnMineshaftUpperFloor() && Time.time >= _minFloorStayUntil)
                {
                    bool playerIsDown = player != null && player.isInsideFactory && player.transform.position.y < (elevator.elevatorBottomPoint.position.y + 25f);
                    if (playerIsDown)
                    {
                        if (RideMineshaftElevator(wantToGoUp: false))
                            return;
                    }
                }
            }
        }

        // Check if there is real reachable scrap lying nearby
        if (PhoneyPlugin.EnableScrapLooting.Value && _scrapManager != null && _scrapManager.CanPickUpMoreScrap())
        {
            var scrap = _scrapManager.FindNearbyReachableScrap(20f, false, GetScrapLeashCenter(player, out float scrapLeashRadius), scrapLeashRadius);
            if (scrap != null)
            {
                _targetScrap = scrap;
                SetSubState(UndercoverSubState.ApproachingScrap, $"Spotted scrap '{scrap.itemProperties?.itemName ?? "Item"}' ({_scrapManager.CarriedCount + 1}/{PhoneyPlugin.MaxCarriedScrapCount.Value})");
                SetDestinationSafe(scrap.transform.position);
                PhoneyPlugin.Logger.LogInfo($"[DeceptiveAI] '{Masked!.gameObject.name}' spotted scrap '{scrap.itemProperties?.itemName ?? "Item"}' ({_scrapManager.CarriedCount + 1}/{PhoneyPlugin.MaxCarriedScrapCount.Value}) — pathing to pick it up!");
                return;
            }
            else if (IsMineshaftDungeon() && !Masked!.isOutside && IsOnMineshaftUpperFloor() && Time.time >= _minFloorStayUntil)
            {
                // No scrap on upper floor! Take elevator down into the mines to search for scrap (unless our companion player is still up here with us)!
                var elevator = GetMineshaftElevator();
                if (elevator != null && elevator.elevatorBottomPoint != null)
                {
                    bool playerOnUpper = player != null && player.isInsideFactory && player.transform.position.y > (elevator.elevatorBottomPoint.position.y + 25f);
                    if (!playerOnUpper)
                    {
                        if (RideMineshaftElevator(wantToGoUp: false))
                            return;
                    }
                }
            }
        }

        // Anti-ship camping/getting stuck: if outside and near or inside the ship (and not actively hauling loot to the ship),
        // real crewmates NEVER loiter in the ship next to the terminal; they return into the facility to loot!
        // NOTE: Only return to facility if our companion player is NOT currently in the ship!
        if (Masked != null && Masked.isOutside && MaskedScrapManager.IsNearShip(transform.position, 7.5f)
            && _deliveryPlan != ScrapDeliveryPlan.HaulToShip
            && (player == null || !MaskedScrapManager.IsPlayerInShip(player)))
        {
            SetSubState(UndercoverSubState.ReturningToFacility, "Near ship outside, heading back to facility entrance");
            var outDoor = MaskedScrapManager.FindDoor(wantEntranceToBuilding: true);
            if (outDoor != null) SetDestinationSafe(MaskedScrapManager.GetDoorPosition(outDoor));
            return;
        }

        // If companion player is inside the ship and mimic is outside/not in ship, seek them in the ship!
        if (player != null && MaskedScrapManager.IsPlayerInShip(player) && !MaskedScrapManager.IsEnemyInShip(Masked) && !MaskedScrapManager.IsEnemyAtShipEntrance(Masked))
        {
            SetSubState(UndercoverSubState.SeekingPlayer, "Companion player is inside ship, joining them in ship");
            SetDestinationSafe(MaskedScrapManager.GetShipEntrancePosition());
            return;
        }

        // If outside with no held scrap and our crewmate is inside the facility:
        // Always head back inside through the door to stick together!
        if (Masked != null && Masked.isOutside && player != null && player.isInsideFactory && (_scrapManager == null || !_scrapManager.HasHeldScrap))
        {
            SetSubState(UndercoverSubState.ReturningToFacility, "Crewmate is inside facility, returning through door to rejoin them");
            var outDoor = MaskedScrapManager.FindDoor(wantEntranceToBuilding: true);
            if (outDoor != null) SetDestinationSafe(MaskedScrapManager.GetDoorPosition(outDoor));
            return;
        }

        // Companion leash: roam and loot freely inside the player's band, drift back when outside it.
        if (player != null && IsSameEnvironment(player))
        {
            float leash = LeashDistance(player);
            GetLeashBand(player, out _, out _, out float softLimit, out float hardLimit);

            if (leash > hardLimit)
            {
                SetSubState(UndercoverSubState.SeekingPlayer, $"Player beyond hard leash ({leash:F1}m > {hardLimit:F0}m), catching up");
                SetDestinationSafe(player!.transform.position);
                UpdateStaminaAndSpeed(player.transform.position);
                return;
            }

            // Current room target has drifted out of the player's band (they walked off) or we're past the soft
            // limit: commit to a NEW room inside the band. Throttled so the target isn't re-rolled every AI tick.
            bool roomOutOfBand = Vector3.Distance(_currentRoomTarget, player!.transform.position) > softLimit;
            if ((leash > softLimit || roomOutOfBand) && Time.time >= _nextLeashRepickTime)
            {
                _nextLeashRepickTime = Time.time + 2.0f;
                PickRoomNearPlayer(player);
            }

            // Too close and not being addressed: wander off to another spot in the band rather than hovering.
            if (leash < LeashPersonalSpace && Time.time >= _nextPersonalSpaceTime)
            {
                _nextPersonalSpaceTime = Time.time + 4.0f;
                PickRoomNearPlayer(player);
            }
        }
        else if (player != null && !IsSameEnvironment(player))
        {
            // Companion is in a DIFFERENT environment (e.g. crewmate went outside, or mimic is outside while crewmate inside):
            // Real crewmates don't wander empty rooms indefinitely while their companion is elsewhere!
            // If the mimic has collected loot, head through the door to deliver; otherwise seek companion!
            if (_scrapManager != null && _scrapManager.HasHeldScrap)
            {
                SetSubState(UndercoverSubState.HaulingScrapToEntrance, "Crewmate is in different environment and mimic has loot — heading to door");
                var door = MaskedScrapManager.FindClosestDoor(transform.position, wantEntranceToBuilding: Masked!.isOutside);
                if (door != null) SetDestinationSafe(MaskedScrapManager.GetDoorNavPosition(door));
                return;
            }
            else
            {
                SetSubState(UndercoverSubState.SeekingPlayer, "Crewmate is in different environment — moving to door to rejoin them");
                var door = MaskedScrapManager.FindClosestDoor(transform.position, wantEntranceToBuilding: Masked!.isOutside);
                if (door != null) SetDestinationSafe(MaskedScrapManager.GetDoorNavPosition(door));
                return;
            }
        }

        // Room navigation: check if arrived at the chosen room
        float distToRoom = Vector3.Distance(transform.position, _currentRoomTarget);
        if (distToRoom <= 2.2f)
        {
            SetSubState(UndercoverSubState.InspectingRoom, $"Arrived at target room ({distToRoom:F1}m)");
            _subStateTimer = Time.time + UnityEngine.Random.Range(2.8f, 5.0f);
            _inspectNextTurnTime = Time.time + UnityEngine.Random.Range(1.0f, 1.8f);
            _inspectTargetRotation = transform.rotation;
            NavMeshUtil.SafeSetStopped(Masked!.agent, true);

            // 35% chance to crouch inspect lower shelves/counters
            if (UnityEngine.Random.value < 0.35f && !_performingCrouch)
            {
                StartFriendlyCrouch();
            }
        }
        else
        {
            SetDestinationSafe(_currentRoomTarget);
            UpdateStaminaAndSpeed(_currentRoomTarget);
        }
    }

    // ── Sub-state 4: Inspecting Room ──────────────────────────────────────────

    private void UpdateInspectingRoom(PlayerControllerB? player)
    {
        // If inside facility and player moves away (> 13m), break inspection early to stick with them!
        if (!Masked!.isOutside && player != null && player.isInsideFactory && !_performingCrouch)
        {
            float pDist = Vector3.Distance(transform.position, player.transform.position);
            if (pDist > 13.0f)
            {
                NavMeshUtil.SafeSetStopped(Masked.agent, false);
                SetSubState(UndercoverSubState.SearchingRooms, $"Player moving away ({pDist:F1}m), breaking inspection to follow");
                PickRoomNearPlayer(player);
                SetDestinationSafe(_currentRoomTarget);
                return;
            }
        }

        // Human-like inspection: pause and look at points of interest instead of continuous oscillating rotation
        if (Time.time >= _inspectNextTurnTime)
        {
            _inspectNextTurnTime = Time.time + UnityEngine.Random.Range(1.3f, 2.5f);
            float turnAngle = UnityEngine.Random.Range(30f, 65f) * (UnityEngine.Random.value < 0.5f ? -1f : 1f);
            _inspectTargetRotation = transform.rotation * Quaternion.Euler(0f, turnAngle, 0f);
        }
        transform.rotation = Quaternion.RotateTowards(transform.rotation, _inspectTargetRotation, 75f * Time.deltaTime);

        // Disruptive behavior: 25% chance while inspecting a room corner inside facility to drop/stash carried scrap
        if (!Masked.isOutside && _scrapManager != null && _scrapManager.HasHeldScrap && UnityEngine.Random.value < 0.25f && !_performingCrouch)
        {
            Vector3 stashPos = MaskedScrapManager.GetSafeDropPosition(transform.position, transform.forward, 1.2f);
            _scrapManager.DropRealScrap(stashPos);
            StartFriendlyCrouch();
            PhoneyPlugin.Logger.LogInfo($"[DeceptiveAI] '{Masked.gameObject.name}' disruptively stashed carried scrap inside room corner at {stashPos}.");
        }

        // While inspecting shelves/corners, keep eyes open for scrap
        if (PhoneyPlugin.EnableScrapLooting.Value && _scrapManager != null && _scrapManager.CanPickUpMoreScrap())
        {
            var scrap = _scrapManager.FindNearbyReachableScrap(16f);
            if (scrap != null)
            {
                NavMeshUtil.SafeSetStopped(Masked!.agent, false);
                _targetScrap = scrap;
                SetSubState(UndercoverSubState.ApproachingScrap, $"Spotted scrap '{scrap.itemProperties?.itemName ?? "Item"}' while inspecting room");
                SetDestinationSafe(scrap.transform.position);
                return;
            }
        }

        if (Time.time >= _subStateTimer && !_performingCrouch)
        {
            NavMeshUtil.SafeSetStopped(Masked!.agent, false);
            SetSubState(UndercoverSubState.SearchingRooms, "Inspection finished, picking next room");
            PickRoomNearPlayer(player);
            SetDestinationSafe(_currentRoomTarget);
        }
    }

    // ── Sub-state 5: Approaching Scrap ────────────────────────────────────────

    private void UpdateApproachingScrap(PlayerControllerB? player)
    {
        if (_isPickingUpScrap) return;

        if (_targetScrap == null || _targetScrap.isHeld || _targetScrap.isPocketed || _targetScrap.deactivated ||
            MaskedScrapManager.IsKeyItem(_targetScrap) ||
            (_targetScrap.NetworkObject != null && MaskedScrapManager.GloballyProcessedScrapIds.Contains(_targetScrap.NetworkObject.NetworkObjectId)) ||
            MaskedScrapManager.IsNearEntranceOrShip(_targetScrap.transform.position))
        {
            NavMeshUtil.SafeSetStopped(Masked!.agent, false);
            SetSubState(UndercoverSubState.SearchingRooms, "Target scrap invalid or already taken");
            PickRoomNearPlayer(player);
            SetDestinationSafe(_currentRoomTarget);
            return;
        }

        UpdateStaminaAndSpeed(_targetScrap.transform.position);

        float dist = Vector3.Distance(transform.position, _targetScrap.transform.position);
        if (dist <= 1.6f)
        {
            StartCoroutine(HumanPickUpScrapRoutine(_targetScrap));
        }
        else
        {
            SetDestinationSafe(_targetScrap.transform.position);
        }
    }

    // ── Sub-state 6: Hauling Scrap (Door Transition, Ship, or Disrupt Drop) ──

    private void UpdateHaulingScrapToEntrance(PlayerControllerB? player)
    {
        if (Masked == null) return;

        if (_scrapManager == null || !_scrapManager.HasHeldScrap)
        {
            SetSubState(UndercoverSubState.SearchingRooms, "No scrap held, returning to search");
            PickRoomNearPlayer(player);
            SetDestinationSafe(_currentRoomTarget);
            return;
        }

        // 1. If inside facility, walk to the interior exit door to take the scrap outside!
        //    In Mineshaft: ONLY stage scrap inside the elevator when on the BOTTOM mine floor (!IsOnMineshaftUpperFloor()).
        //    When on the UPPER floor, walk directly to the Main Entrance door (interiorDoor) just like a real player!
        if (!Masked.isOutside)
        {
            if (IsMineshaftDungeon() && !IsOnMineshaftUpperFloor())
            {
                var elevator = GetMineshaftElevator();
                if (elevator != null)
                {
                    if (Masked.elevatorScript == null) Masked.elevatorScript = elevator;
                    MimicHiveMind.Instance.UpdateElevatorObservation(elevator);

                    // 1. Are we already inside the elevator car?
                    bool isInsideElevator = IsInsideElevatorCar(elevator);

                    if (isInsideElevator)
                    {
                        // Mimic is inside the elevator car! Drop held scrap right here on the elevator floor!
                        Vector3 dropPos = elevator.elevatorInsidePoint != null
                            ? elevator.elevatorInsidePoint.position
                            : (transform.position + transform.forward * 0.4f);

                        _scrapManager?.DropRealScrapInMineshaftElevator(dropPos, elevator);
                        if (!_performingCrouch) StartFriendlyCrouch();

                        _minFloorStayUntil = Time.time + 15.0f;
                        MimicHiveMind.Instance.ClearElevatorIntent(this);

                        PhoneyPlugin.Logger.LogInfo(
                            $"[DeceptiveAI] '{Masked.gameObject.name}' dropped loot INSIDE the Mineshaft elevator car at bottom floor! Heading back into mine tunnels to search for more.");

                        SetSubState(UndercoverSubState.SearchingRooms, "Dropped loot inside Mineshaft elevator");
                        PickRoomNearPlayer(player);
                        SetDestinationSafe(_currentRoomTarget);
                        return;
                    }

                    // 2. We are outside the elevator car on the bottom floor. Let's head to it!
                    bool elevatorAtBottomFloor = !MimicHiveMind.IsElevatorAtUpperFloor(elevator);

                    if (elevatorAtBottomFloor && elevator.elevatorFinishedMoving && elevator.elevatorDoorOpen)
                    {
                        // Elevator is at bottom floor with doors open! Walk directly into the elevator car!
                        Vector3 carTargetPos = elevator.elevatorInsidePoint != null
                            ? elevator.elevatorInsidePoint.position
                            : (elevator.elevatorPoint != null ? elevator.elevatorPoint.position : transform.position);

                        if (Masked.agent != null && Masked.agent.isOnNavMesh)
                        {
                            Masked.agent.stoppingDistance = 0f;
                        }
                        NavMeshUtil.SafeSetStopped(Masked.agent, false);
                        UpdateStaminaAndSpeed(carTargetPos);
                        SetDestinationSafe(carTargetPos);

                        float distToCar = Vector3.Distance(transform.position, carTargetPos);
                        if (distToCar <= 1.65f)
                        {
                            // Inside car - drop loot!
                            Vector3 dropPos = carTargetPos;
                            _scrapManager?.DropRealScrapInMineshaftElevator(dropPos, elevator);
                            if (!_performingCrouch) StartFriendlyCrouch();

                            _minFloorStayUntil = Time.time + 15.0f;
                            MimicHiveMind.Instance.ClearElevatorIntent(this);

                            PhoneyPlugin.Logger.LogInfo(
                                $"[DeceptiveAI] '{Masked.gameObject.name}' reached inside of Mineshaft elevator! Dropped loot inside. Heading back to search for more.");

                            SetSubState(UndercoverSubState.SearchingRooms, "Dropped loot inside Mineshaft elevator");
                            PickRoomNearPlayer(player);
                            SetDestinationSafe(_currentRoomTarget);
                            return;
                        }

                        return;
                    }
                    else
                    {
                        // Elevator is on the upper floor or still moving!
                        // Walk to the bottom floor call station / waiting point.
                        Vector3 waitingPos = elevator.elevatorBottomPoint != null
                            ? elevator.elevatorBottomPoint.position
                            : elevator.transform.position;

                        UpdateStaminaAndSpeed(waitingPos);
                        SetDestinationSafe(waitingPos);

                        float distToWaitPoint = Vector3.Distance(transform.position, waitingPos);
                        bool atWaitStation = distToWaitPoint <= 4.2f || (Masked.agent != null && Masked.agent.isOnNavMesh && !Masked.agent.pathPending && Masked.agent.remainingDistance <= 1.6f);
                        if (atWaitStation)
                        {
                            MimicHiveMind.Instance.ReportElevatorIntent(this, wantToGoUp: true, isOnUpperFloor: false, isInsideCar: false);

                            if (!elevatorAtBottomFloor && elevator.elevatorFinishedMoving && !elevator.elevatorCalled && Time.time >= _elevatorCooldownTime)
                            {
                                if (!MimicHiveMind.Instance.ShouldYieldElevatorCall(this, elevator, wantToGoUp: true, selfOnUpperFloor: false))
                                {
                                    PhoneyPlugin.Logger.LogInfo(
                                        $"[Elevator] '{Masked.gameObject.name}' calling elevator DOWN to bottom floor to stage scrap inside.");
                                    elevator.CallElevatorOnServer(true);
                                    MimicHiveMind.Instance.NotifyElevatorCalled(this, wantToGoUp: true);
                                    _elevatorCooldownTime = Time.time + 16.0f;
                                }
                            }
                        }

                        return;
                    }
                }
            }

            var interiorDoor = MaskedScrapManager.FindDoor(wantEntranceToBuilding: false);
            Vector3 doorNavPos = interiorDoor != null ? MaskedScrapManager.GetDoorNavPosition(interiorDoor) : _scrapDropTarget;

            UpdateStaminaAndSpeed(doorNavPos);
            float distToDoor = Vector3.Distance(transform.position, doorNavPos);

            bool arrivedAtDoor = distToDoor <= 2.2f || (Masked.agent != null && Masked.agent.isOnNavMesh && !Masked.agent.pathPending && Masked.agent.remainingDistance <= 1.2f);
            if (arrivedAtDoor)
            {
                // Real player behavior: stash and pile loot inside the facility directly beside the main entrance door!
                Vector3 fwd = transform.forward;
                if (interiorDoor != null)
                {
                    Transform t = interiorDoor.entrancePoint ?? interiorDoor.transform;
                    Vector3 doorFwd = t.forward;
                    doorFwd.y = 0;
                    if (doorFwd != Vector3.zero) fwd = doorFwd.normalized;
                }
                Vector3 dropPos = MaskedScrapManager.GetSafeDropPosition(doorNavPos, fwd, 1.2f);

                _scrapManager?.DropRealScrap(dropPos);
                if (!_performingCrouch) StartFriendlyCrouch();

                PhoneyPlugin.Logger.LogInfo(
                    $"[DeceptiveAI] '{Masked.gameObject.name}' dropped hauled scrap INSIDE at facility door at {dropPos}! Returning to explore facility.");

                SetSubState(UndercoverSubState.SearchingRooms, "Dropped loot inside entrance door, resuming search");
                PickRoomNearPlayer(player);
                SetDestinationSafe(_currentRoomTarget);
                return;
            }
            else
            {
                SetDestinationSafe(doorNavPos);
            }
            return;
        }

        // 2. Currently outside carrying scrap: navigate to our chosen drop target!
        UpdateStaminaAndSpeed(_scrapDropTarget);

        float distToTarget = Vector3.Distance(transform.position, _scrapDropTarget);
        float dropThreshold = (_deliveryPlan == ScrapDeliveryPlan.HaulToShip) ? 3.5f : 2.5f;

        if (distToTarget <= dropThreshold || (Masked.agent != null && Masked.agent.isOnNavMesh && !Masked.agent.pathPending && Masked.agent.remainingDistance <= 0.8f))
        {
            _scrapManager.DropRealScrap(_scrapDropTarget);

            if (_deliveryPlan == ScrapDeliveryPlan.HaulToShip)
            {
                // CRITICAL ANTI-STUCK: NEVER crouch inside or near the ship!
                // Clear any crouch state, unstop agent, sprint, and immediately run back to the entrance door.
                _performingCrouch = false;
                Masked.crouching = false;
                if (NetworkManager.Singleton?.IsServer == true || NetworkManager.Singleton?.IsHost == true)
                {
                    Masked.SetCrouchingClientRpc(false);
                }
                NavMeshUtil.SafeSetStopped(Masked.agent, false);
                NavMeshUtil.SafeSetSpeed(Masked.agent, UndercoverSprintSpeed);
                _isSprinting = true;

                PhoneyPlugin.Logger.LogInfo($"[DeceptiveAI] '{Masked.gameObject.name}' dropped scrap at ship! Immediately returning to facility entrance.");
                SetSubState(UndercoverSubState.ReturningToFacility, "Delivered scrap to ship, returning to facility to loot more");
                var outDoor = MaskedScrapManager.FindDoor(wantEntranceToBuilding: true);
                if (outDoor != null)
                {
                    SetDestinationSafe(MaskedScrapManager.GetDoorPosition(outDoor));
                }
                return;
            }

            if (!_performingCrouch) StartFriendlyCrouch();

            PhoneyPlugin.Logger.LogInfo($"[DeceptiveAI] '{Masked.gameObject.name}' successfully dropped scrap outside via {_deliveryPlan}!");

            if (_deliveryPlan == ScrapDeliveryPlan.DropAtOutsideDoor)
            {
                // 65% chance to immediately go back inside the facility to find more loot
                if (UnityEngine.Random.value < 0.65f)
                {
                    SetSubState(UndercoverSubState.ReturningToFacility, "Dropped scrap at outside door, returning inside to loot more");
                    var outDoor = MaskedScrapManager.FindDoor(wantEntranceToBuilding: true);
                    if (outDoor != null) SetDestinationSafe(MaskedScrapManager.GetDoorPosition(outDoor));
                    return;
                }
            }
            else
            {
                // After random drop: 50% chance to return inside to loot more
                if (UnityEngine.Random.value < 0.50f)
                {
                    SetSubState(UndercoverSubState.ReturningToFacility, "Disrupt drop complete, returning inside facility to loot more");
                    var outDoor = MaskedScrapManager.FindDoor(wantEntranceToBuilding: true);
                    if (outDoor != null) SetDestinationSafe(MaskedScrapManager.GetDoorPosition(outDoor));
                    return;
                }
            }

            // Otherwise, remain outside to scout/loot/stalk
            SetSubState(UndercoverSubState.SearchingRooms, "Remaining outside to scout/loot");
            PickRoomNearPlayer(player);
            SetDestinationSafe(_currentRoomTarget);
        }
        else
        {
            SetDestinationSafe(_scrapDropTarget);
        }
    }

    // ── Sub-state 7: Returning to Facility Through Door ───────────────────────

    private void UpdateReturningToFacility(PlayerControllerB? player)
    {
        if (Masked == null) return;
        if (_isUsingDoor) return;

        // Anti-ship stuck safeguard: if inside or near the ship, force unstopped, clear crouching, sprint out!
        bool inShip = (StartOfRound.Instance?.shipBounds != null && StartOfRound.Instance.shipBounds.bounds.Contains(transform.position))
                      || MaskedScrapManager.IsNearShip(transform.position, 7.5f);
        if (inShip)
        {
            _performingCrouch = false;
            Masked.crouching = false;
            if (NetworkManager.Singleton?.IsServer == true || NetworkManager.Singleton?.IsHost == true)
            {
                Masked.SetCrouchingClientRpc(false);
            }
            NavMeshUtil.SafeSetStopped(Masked.agent, false);
            NavMeshUtil.SafeSetSpeed(Masked.agent, UndercoverSprintSpeed);
            _isSprinting = true;
        }

        var outsideDoor = MaskedScrapManager.FindDoor(wantEntranceToBuilding: true);
        if (outsideDoor == null)
        {
            SetSubState(UndercoverSubState.SearchingRooms, "Outside entrance door not found");
            PickRoomNearPlayer(player);
            SetDestinationSafe(_currentRoomTarget);
            return;
        }

        Vector3 doorNavPos = MaskedScrapManager.GetDoorNavPosition(outsideDoor);
        Vector3 doorInteractPos = MaskedScrapManager.GetDoorInteractPosition(outsideDoor);
        UpdateStaminaAndSpeed(doorNavPos);

        float dist = Vector3.Distance(transform.position, doorNavPos);
        if (dist <= 4.0f && outsideDoor != null)
        {
            Masked.stareAtTransform = null;
            Masked.LookAtPosition(doorInteractPos, 0.6f);
        }

        bool arrivedAtDoor = dist <= 1.75f || (Masked.agent != null && Masked.agent.isOnNavMesh && !Masked.agent.pathPending && Masked.agent.remainingDistance <= 1.0f);
        if (arrivedAtDoor && outsideDoor != null && !_isUsingDoor && Time.time - _lastDoorTransitionTime > 4.5f)
        {
            StartCoroutine(DoorTransitionRoutine(outsideDoor, toOutside: false, onComplete: () =>
            {
                SetSubState(UndercoverSubState.SearchingRooms, "Returned through door into facility");
                TargetPlayer = GetClosestLivingPlayer(out _, requireSameEnvironment: true) ?? GetClosestLivingPlayer(out _);
                PickRoomNearPlayer(TargetPlayer);
                SetDestinationSafe(_currentRoomTarget);
                if (Masked?.agent != null)
                {
                    NavMeshUtil.SafeSetStopped(Masked.agent, false);
                    NavMeshUtil.SafeSetSpeed(Masked.agent, WalkSpeed);
                }
                PhoneyPlugin.Logger.LogInfo($"[DeceptiveAI] '{Masked?.gameObject.name}' returned through door into facility! Roaming near '{(TargetPlayer != null ? TargetPlayer.playerUsername : "interior")}': {_currentRoomTarget}");

                // In Mineshaft, give a brief pause in the upper foyer before riding the elevator down via SearchingRooms/SeekingPlayer
                if (IsMineshaftDungeon() && IsOnMineshaftUpperFloor())
                {
                    _minFloorStayUntil = Time.time + 5.0f;
                }
            }));
        }
        else
        {
            SetDestinationSafe(doorNavPos);
        }
    }

    // ── Human-like Behavior Helpers: Head Glancing & Hotbar Cycling ───────────

    /// <summary>
    /// Mimics real player neck movement: occasionally casts glances at doorways, loot,
    /// room corners, or nearby teammates while the body walks along the NavMesh.
    /// </summary>
    private void UpdateHumanHeadGlancing(PlayerControllerB? player)
    {
        if (Masked == null || _isUsingDoor || _isTraversingOffMeshLink) return;
        if (DoorInteractionTarget != Vector3.zero) return;
        if (MaskedScrapManager.IsNearEntranceDoor(transform.position, 4.0f)) return;

        // Real players look where they are walking/running! Never glance sideways while actively moving!
        if (Masked.agent != null && Masked.agent.velocity.sqrMagnitude > 0.15f) return;

        if (Time.time >= _nextHeadGlanceTime)
        {
            _nextHeadGlanceTime = Time.time + UnityEngine.Random.Range(3.5f, 7.0f);

            // Real player glancing behavior:
            // 35% chance: glance towards nearby teammate (if within 16m)
            // 45% chance: glance towards room interest (shelf, corner, floor, door)
            // 20% chance: look forward along path
            float roll = UnityEngine.Random.value;
            Vector3 glancePos;

            if (roll < 0.35f && player != null && Vector3.Distance(transform.position, player.transform.position) <= 16f)
            {
                // Glance at teammate's upper body / head
                glancePos = player.transform.position + Vector3.up * 1.5f;
            }
            else if (roll < 0.80f)
            {
                // Glance to left or right side of movement direction (+/- 35 to 65 degrees)
                float angle = UnityEngine.Random.Range(35f, 65f) * (UnityEngine.Random.value < 0.5f ? -1f : 1f);
                Vector3 glanceDir = Quaternion.Euler(0f, angle, 0f) * transform.forward;
                float glanceDist = UnityEngine.Random.Range(4f, 10f);
                float glanceHeight = UnityEngine.Random.Range(0.4f, 1.8f); // table height to eye level
                glancePos = transform.position + glanceDir * glanceDist + Vector3.up * glanceHeight;
            }
            else
            {
                // Look straight ahead along movement direction
                glancePos = transform.position + transform.forward * 12f + Vector3.up * 1.4f;
            }

            try
            {
                Masked.LookAtPosition(glancePos);
            }
            catch { }
        }
    }

    /// <summary>
    /// Mimics real player hotbar swapping: periodically cycles through carried 1-handed items.
    /// Does NOT cycle if holding a two-handed item (in vanilla, two-handed items lock hotbar cycling).
    /// </summary>
    private void UpdateHotbarCycling()
    {
        if (Masked == null) return;
        _scrapManager ??= GetComponent<MaskedScrapManager>();
        if (_scrapManager == null) return;
        if (_isUsingDoor || _isTraversingOffMeshLink || _isPickingUpScrap) return;

        if (Time.time >= _nextHotbarCycleTime)
        {
            _nextHotbarCycleTime = Time.time + UnityEngine.Random.Range(14f, 28f);

            // Strict two-handed rules: if holding a two-handed item, NEVER cycle away from it!
            // Only cycle if carrying multiple one-handed items.
            if (_scrapManager.CarriedCount > 1 && (_scrapManager.HeldScrap?.itemProperties?.twoHanded != true))
            {
                _scrapManager.CycleInventory();
            }
        }
    }

    private void TeleportThroughDoor(EntranceTeleport? door, bool toOutside)
    {
        if (Masked == null) return;
        door ??= MaskedScrapManager.FindDoor(!toOutside);
        if (door == null) return;

        if (door.exitScript == null) door.FindExitPoint();

        var exitDoor = (door.isEntranceToBuilding == toOutside)
            ? door
            : (door.exitScript ?? MaskedScrapManager.FindDoor(toOutside) ?? door);
        Vector3 safeExitPos = MaskedScrapManager.GetSafeDoorExitPosition(door, toOutside);

        Transform targetPoint = exitDoor != null && exitDoor.entrancePoint != null
            ? exitDoor.entrancePoint
            : (exitDoor != null ? exitDoor.transform : door.transform);

        // Face mimic in the landing orientation away from door threshold
        Vector3 forwardDir = targetPoint.forward;
        forwardDir.y = 0;
        if (forwardDir != Vector3.zero)
        {
            transform.rotation = Quaternion.LookRotation(forwardDir.normalized);
        }

        // Cleanly unbind agent from current NavMesh surface before switching environments
        if (Masked.agent != null)
        {
            Masked.agent.enabled = false;
        }
        transform.position = safeExitPos;
        Masked.serverPosition = safeExitPos;

        // Synchronize teleportation across network
        try
        {
            if (Masked.IsOwner)
            {
                Masked.TeleportMaskedEnemyAndSync(safeExitPos, setOutside: toOutside);
            }
            else
            {
                Masked.TeleportMaskedEnemy(safeExitPos, setOutside: toOutside);
                Masked.TeleportMaskedEnemyServerRpc(safeExitPos, setOutside: toOutside);
            }
        }
        catch (Exception ex)
        {
            PhoneyPlugin.Logger.LogDebug($"[Door] TeleportMaskedEnemy caught: {ex.Message}");
        }

        // Re-enable NavMeshAgent on destination NavMesh and warp to position
        if (Masked.agent != null)
        {
            Masked.agent.enabled = true;
            NavMeshUtil.SafeWarp(Masked.agent, safeExitPos);
            Masked.agent.ResetPath();
        }

        Masked.SetEnemyOutside(toOutside);

        Masked.StopSearch(Masked.searchForPlayers);
        Masked.StopSearch(Masked.currentSearch);

        // Update held scrap status if carrying any
        if (_scrapManager != null)
        {
            foreach (var item in _scrapManager.CarriedItems)
            {
                if (item != null)
                {
                    item.isInFactory = !toOutside;
                    item.isInElevator = false;
                }
            }
        }

        OnTeleportedThroughDoor(safeExitPos, toOutside);

        PhoneyPlugin.Logger.LogInfo($"[Door] '{Masked.gameObject.name}' stepped through door → toOutside={toOutside} at {safeExitPos} (facing: {forwardDir}, isOnNavMesh={Masked.agent?.isOnNavMesh})");
    }

    /// <summary>
    /// Cleanly resets navigation destination, sprint state, and stamina when teleporting across environments.
    /// Prevents stutter-sprinting caused by stale destinations across different NavMeshes.
    /// </summary>
    public void OnTeleportedThroughDoor(Vector3 safeExitPos, bool toOutside)
    {
        _isUsingDoor = false;
        _isSprinting = false;
        _lastSyncedRunning = false;
        _stamina = 1.0f;
        _sprintBreatherUntil = Time.time + 1.2f; // 1.2s of clean walking before sprint can engage

        if (CurrentPhase == MimicPhase.AmbushStrike)
        {
            float graceDur = PhoneyPlugin.PursuitDoorGraceDuration != null ? PhoneyPlugin.PursuitDoorGraceDuration.Value : 1.8f;
            _doorEmergenceGraceUntil = Time.time + graceDur;
            _ambushStamina = 1.0f;
            _isAmbushBurst = false;
            PhoneyPlugin.Logger.LogInfo(
                $"[Pursuit] '{Masked?.gameObject.name}' emerged through door in pursuit! Attack grace active for {graceDur:F1}s.");
        }

        _hasNavDestination = false;
        _currentNavDestination = safeExitPos;

        if (Masked != null)
        {
            Masked.destination = safeExitPos;
            Masked.running = false;
            if (Masked.creatureAnimator != null)
            {
                Masked.creatureAnimator.SetBool("Running", false);
            }
            if (NetworkManager.Singleton?.IsServer == true || NetworkManager.Singleton?.IsHost == true)
            {
                Masked.SetRunningClientRpc(false);
            }

            if (Masked.agent != null && Masked.agent.isOnNavMesh)
            {
                Masked.agent.ResetPath();
                NavMeshUtil.SafeSetStopped(Masked.agent, false);
                NavMeshUtil.SafeSetSpeed(Masked.agent, WalkSpeed);
            }
        }

        PhoneyPlugin.Logger.LogInfo($"[DeceptiveAI] '{Masked?.gameObject.name}' OnTeleportedThroughDoor: cleared stale nav destination and reset sprint state.");
    }

    private IEnumerator DoorTransitionRoutine(EntranceTeleport door, bool toOutside, Action onComplete)
    {
        if (Masked == null) yield break;

        Vector3 doorNavPos = MaskedScrapManager.GetDoorNavPosition(door);
        Vector3 doorInteractPos = MaskedScrapManager.GetDoorInteractPosition(door);
        DoorInteractionTarget = doorInteractPos;
        PhoneyNetworkManager.Instance.SyncDoorInteraction(Masked, doorInteractPos, true);

        float distToNav = Vector3.Distance(transform.position, doorNavPos);
        bool isAggressive = CurrentPhase == MimicPhase.AmbushStrike;
        PhoneyPlugin.Logger.LogInfo(
            $"[Door] '{Masked.gameObject.name}' approaching door '{door.gameObject.name}' (distance: {distToNav:F2}m, toOutside: {toOutside}, aggressive={isAggressive}). Initiating interaction.");

        // Walk directly towards doorNavPos until within reach (<= 1.6m) or path completed
        if (distToNav > 1.6f && Masked.agent != null && Masked.agent.isOnNavMesh)
        {
            SetDestinationSafe(doorNavPos);
            NavMeshUtil.SafeSetStopped(Masked.agent, false);
            NavMeshUtil.SafeSetSpeed(Masked.agent, isAggressive ? AmbushSprintSpeed : WalkSpeed);
            float approachTimeout = isAggressive ? 1.5f : 3.0f;
            float elapsedApproach = 0f;
            while (Vector3.Distance(transform.position, doorNavPos) > 1.6f && elapsedApproach < approachTimeout)
            {
                if (Masked == null || Masked.isEnemyDead)
                {
                    _lastDoorTransitionTime = Time.time;
                    _isUsingDoor = false;
                    DoorInteractionTarget = Vector3.zero;
                    PhoneyNetworkManager.Instance.SyncDoorInteraction(Masked, Vector3.zero, false);
                    yield break;
                }
                if (Masked.agent != null && !Masked.agent.pathPending && Masked.agent.remainingDistance <= 0.6f)
                {
                    break;
                }
                elapsedApproach += Time.deltaTime;
                Masked.stareAtTransform = null;
                Masked.LookAtPosition(doorInteractPos, 0.5f);
                yield return null;
            }
        }

        _isUsingDoor = true;
        if (Masked.agent != null)
        {
            NavMeshUtil.SafeSetStopped(Masked.agent, true);
            NavMeshUtil.SafeSetVelocity(Masked.agent, Vector3.zero);
            NavMeshUtil.SafeSetSpeed(Masked.agent, 0f);
        }

        // Door opening interaction:
        // In pursuit, the mimic takes realistic human-like door interaction time (~2.6s),
        // allowing fleeing players a fair head start to escape!
        // In friendly mode, opening starts immediately with minimal delay (0.05s) for smooth looting.
        try
        {
            door.StartOpeningEntrance();
        }
        catch (Exception ex)
        {
            PhoneyPlugin.Logger.LogDebug($"[Door] StartOpeningEntrance caught: {ex.Message}");
        }

        float doorOpenDelay = isAggressive
            ? (PhoneyPlugin.PursuitDoorDelay != null ? PhoneyPlugin.PursuitDoorDelay.Value : 2.6f)
            : 0.05f;

        if (isAggressive)
        {
            PhoneyPlugin.Logger.LogInfo(
                $"[Door] '{Masked.gameObject.name}' opening door in pursuit... Waiting {doorOpenDelay:F1}s transition delay (player head start).");
        }

        yield return new WaitForSeconds(doorOpenDelay);

        if (Masked == null || Masked.isEnemyDead)
        {
            try { door.FinishOpeningEntrance(); } catch { }
            _lastDoorTransitionTime = Time.time;
            _isUsingDoor = false;
            DoorInteractionTarget = Vector3.zero;
            PhoneyNetworkManager.Instance.SyncDoorInteraction(Masked, Vector3.zero, false);
            yield break;
        }

        // Complete door opening animation & sound
        PhoneyPlugin.Logger.LogInfo($"[Door] '{Masked.gameObject.name}' finishing door opening transition.");
        try
        {
            door.FinishOpeningEntrance(true);
        }
        catch (Exception ex)
        {
            PhoneyPlugin.Logger.LogDebug($"[Door] FinishOpeningEntrance caught: {ex.Message}");
            if (door.exitScript == null) door.FindExitPoint();
            try { door.PlayAudioAtTeleportPositions(); } catch { }
        }

        // Perform the teleport through the door
        DoorInteractionTarget = Vector3.zero;
        TeleportThroughDoor(door, toOutside);

        // Immediate post-door resume
        yield return new WaitForSeconds(0.05f);

        _lastDoorTransitionTime = Time.time;
        _isUsingDoor = false;
        DoorInteractionTarget = Vector3.zero;
        PhoneyNetworkManager.Instance.SyncDoorInteraction(Masked, Vector3.zero, false);
        PhoneyPlugin.Logger.LogInfo($"[Door] '{Masked?.gameObject.name}' door transition complete. Resuming navigation.");

        onComplete?.Invoke();
    }

    private static InteractTrigger? FindNearbyLadderTrigger(Vector3 pos, float radius = 3.5f)
    {
        try
        {
            // First: Fast local search using OverlapSphere to avoid scanning entire scene
            var colliders = Physics.OverlapSphere(pos, radius);
            if (colliders != null && colliders.Length > 0)
            {
                InteractTrigger? bestLocal = null;
                float bestDist = radius;
                for (int i = 0; i < colliders.Length; i++)
                {
                    var col = colliders[i];
                    if (col == null) continue;
                    var trigger = col.GetComponent<InteractTrigger>() ?? col.GetComponentInParent<InteractTrigger>();
                    if (trigger != null && trigger.isLadder)
                    {
                        float d = Vector3.Distance(trigger.transform.position, pos);
                        if (d < bestDist)
                        {
                            bestDist = d;
                            bestLocal = trigger;
                        }
                    }
                }
                if (bestLocal != null) return bestLocal;
            }

            // Fallback: full scene scan if no trigger found in local colliders
            var triggers = UnityEngine.Object.FindObjectsOfType<InteractTrigger>();
            if (triggers != null)
            {
                InteractTrigger? best = null;
                float bestDist = radius;
                for (int i = 0; i < triggers.Length; i++)
                {
                    var t = triggers[i];
                    if (t == null || !t.isLadder) continue;
                    float d = Vector3.Distance(t.transform.position, pos);
                    if (d < bestDist)
                    {
                        bestDist = d;
                        best = t;
                    }
                }
                return best;
            }
        }
        catch { }
        return null;
    }

    private IEnumerator TraverseOffMeshLinkRoutine()
    {
        if (Masked?.agent == null) yield break;
        _isTraversingOffMeshLink = true;

        OffMeshLinkData linkData = Masked.agent.currentOffMeshLinkData;
        if (!linkData.valid)
        {
            try
            {
                if (Masked.agent.isOnOffMeshLink) Masked.agent.CompleteOffMeshLink();
            }
            catch { }
            _isTraversingOffMeshLink = false;
            yield break;
        }

        Vector3 startPos = transform.position;
        Vector3 endPos = linkData.endPos + Vector3.up * Masked.agent.baseOffset;

        float deltaY = endPos.y - startPos.y;
        float absDeltaY = Mathf.Abs(deltaY);
        bool isVerticalClimb = absDeltaY > 1.2f;

        PhoneyPlugin.Logger.LogInfo(
            $"[Ladder] '{Masked.gameObject.name}' off-mesh link detected! Start: {startPos}, End: {endPos}, DeltaY: {deltaY:F2}m (vertical climb: {isVerticalClimb}).");

        _scrapManager ??= GetComponent<MaskedScrapManager>();
        bool isHoldingTwoHanded = _scrapManager != null && _scrapManager.IsHoldingTwoHanded;
        bool isCarryingTwoHanded = _scrapManager != null && _scrapManager.IsCarryingTwoHanded;
        var toolHolder = GetComponent<MaskedHeldItemHolder>();
        bool isHoldingVisualTwoHanded = toolHolder != null && toolHolder.IsTwoHanded && toolHolder.HasHeldTool && toolHolder.HeldToolProp != null && toolHolder.HeldToolProp.activeSelf;
        bool hasTwoHanded = isHoldingTwoHanded || isCarryingTwoHanded || isHoldingVisualTwoHanded;

        GrabbableObject? droppedLadderScrap = null;
        GrabbableObject? heldOneHanded = (!hasTwoHanded && _scrapManager != null) ? _scrapManager.HeldScrap : null;

        // Disable NavMeshAgent's internal position and rotation updates during off-mesh link traversal.
        Masked.agent.updatePosition = false;
        Masked.agent.updateRotation = false;
        NavMeshUtil.SafeSetVelocity(Masked.agent, Vector3.zero);

        try
        {
            if (isVerticalClimb)
            {
                InteractTrigger? ladderTrigger = FindNearbyLadderTrigger(linkData.startPos, 3.5f) ?? FindNearbyLadderTrigger(linkData.endPos, 3.5f);

                // Determine facing direction towards the ladder rungs
                Vector3 ladderFaceDir = Vector3.zero;
                if (ladderTrigger?.ladderPlayerPositionNode != null)
                {
                    ladderFaceDir = ladderTrigger.ladderPlayerPositionNode.forward;
                }
                else if (ladderTrigger != null)
                {
                    ladderFaceDir = -ladderTrigger.transform.forward;
                }
                else
                {
                    // Check horizontal rays around linkData.startPos to find ladder wall surface
                    int layerMask = StartOfRound.Instance != null ? StartOfRound.Instance.collidersAndRoomMaskAndDefault : ~0;
                    Vector3[] directions = new Vector3[] { transform.forward, -transform.forward, transform.right, -transform.right };
                    foreach (var dir in directions)
                    {
                        if (Physics.Raycast(linkData.startPos + Vector3.up * 0.5f, dir, out RaycastHit wallHit, 1.2f, layerMask, QueryTriggerInteraction.Ignore))
                        {
                            ladderFaceDir = -wallHit.normal;
                            break;
                        }
                    }

                    if (ladderFaceDir == Vector3.zero)
                    {
                        ladderFaceDir = (deltaY > 0 ? (linkData.endPos - linkData.startPos) : (linkData.startPos - linkData.endPos));
                        ladderFaceDir.y = 0;
                        if (ladderFaceDir.sqrMagnitude > 0.01f) ladderFaceDir.Normalize();
                        else ladderFaceDir = transform.forward;
                    }
                }

                // Ladder rung climb endpoints
                Vector3 climbStart = linkData.startPos;
                Vector3 climbEnd = linkData.endPos + Vector3.up * Masked.agent.baseOffset;
                if (ladderTrigger != null)
                {
                    if (deltaY < 0)
                    {
                        climbStart = ladderTrigger.topOfLadderPosition != null ? ladderTrigger.topOfLadderPosition.position : linkData.startPos;
                        climbEnd = ladderTrigger.bottomOfLadderPosition != null ? ladderTrigger.bottomOfLadderPosition.position : linkData.endPos;
                    }
                    else
                    {
                        climbStart = ladderTrigger.bottomOfLadderPosition != null ? ladderTrigger.bottomOfLadderPosition.position : linkData.startPos;
                        climbEnd = ladderTrigger.topOfLadderPosition != null ? ladderTrigger.topOfLadderPosition.position : linkData.endPos;
                    }
                }

                // ── Two-Handed Restriction ────────────────────────────────────────
                // Real players CANNOT climb or go down ladders while holding a REAL two-handed scrap item!
                // (Visual tools like shovels/flashlights are simply pocketed during the climb so the mimic never gets stuck in an abort loop.)
                bool hasRealTwoHanded = isHoldingTwoHanded || isCarryingTwoHanded;
                if (hasRealTwoHanded)
                {
                    PhoneyPlugin.Logger.LogInfo(
                        $"[Ladder] '{Masked.gameObject.name}' reached ladder with real two-handed scrap '{_scrapManager?.HeldScrap?.itemProperties?.itemName ?? "Item"}' (DeltaY={deltaY:F2}m). Dropping two-handed item before climbing.");

                    droppedLadderScrap = _scrapManager?.HeldScrap;
                    if (_scrapManager != null && _scrapManager.HasHeldScrap)
                    {
                        float turnTime = 0.18f;
                        float elapsedTurn = 0f;
                        Quaternion startRot = transform.rotation;
                        Quaternion dropRot = Quaternion.LookRotation(ladderFaceDir);
                        while (elapsedTurn < turnTime)
                        {
                            if (Masked == null || Masked.isEnemyDead) yield break;
                            elapsedTurn += Time.deltaTime;
                            transform.rotation = Quaternion.Slerp(startRot, dropRot, elapsedTurn / turnTime);
                            yield return null;
                        }

                        _scrapManager.DropRealScrap(startPos, isElevatorStaged: false, isLadderStaged: true);
                        PhoneyPlugin.Logger.LogInfo(
                            $"[Ladder] '{Masked.gameObject.name}' dropped two-handed scrap at ladder approach {startPos} before traversing ladder (DeltaY={deltaY:F2}m)!");
                        yield return new WaitForSeconds(0.28f);
                    }
                }
                else if (heldOneHanded != null)
                {
                    // For one-handed items, hide item mesh while on ladder so hands are realistically gripping rungs
                    heldOneHanded.EnableItemMeshes(false);
                }

                // Hide visual tool while climbing ladder so hands realistically grip rungs
                var ladderHolder = GetComponent<MaskedHeldItemHolder>();
                ladderHolder?.SetHeldToolActive(false);


                // Traversal along ladder shaft
                bool isAggressive = CurrentPhase == MimicPhase.AmbushStrike;
                float totalWeight = _scrapManager != null ? _scrapManager.TotalCarryWeight : 1.0f;
                float extraWeight = Mathf.Max(0f, totalWeight - 1.0f);
                float weightFactor = Mathf.Clamp(1.0f / totalWeight, 0.10f, 1.0f);
                float baseClimb = isAggressive ? 3.8f : 4.0f;
                float climbSpeed = baseClimb * weightFactor;
                float climbDuration = Mathf.Max(0.20f, absDeltaY / climbSpeed);

                // Step smoothly onto ladder rungs (no instant snap!)
                float alignDuration = 0.10f;
                float elapsedAlign = 0f;
                Vector3 initPos = transform.position;
                Quaternion initRot = transform.rotation;
                Quaternion targetRot = Quaternion.LookRotation(ladderFaceDir);

                // Activate authentic player ladder climbing animation
                StartClimbingLadder(deltaY, weightFactor);
                if (Masked.NetworkObject != null)
                {
                    PhoneyNetworkManager.Instance.BroadcastLadderSync(Masked.NetworkObject.NetworkObjectId, true, deltaY, weightFactor);
                }

                while (elapsedAlign < alignDuration)
                {
                    if (Masked == null || Masked.isEnemyDead) yield break;
                    elapsedAlign += Time.deltaTime;
                    float tAlign = Mathf.Clamp01(elapsedAlign / alignDuration);
                    float smoothT = Mathf.SmoothStep(0f, 1f, tAlign);

                    Vector3 p = Vector3.Lerp(initPos, climbStart, smoothT);
                    transform.position = p;
                    Masked.serverPosition = p;
                    transform.rotation = Quaternion.Slerp(initRot, targetRot, smoothT);
                    UpdateClimbingLadder(deltaY, weightFactor);
                    yield return null;
                }

                transform.position = climbStart;
                Masked.serverPosition = climbStart;
                transform.rotation = targetRot;

                PhoneyPlugin.Logger.LogInfo(
                    $"[Ladder] '{Masked.gameObject.name}' climbing {(deltaY > 0 ? "UP" : "DOWN")} ladder: speed={climbSpeed:F2} m/s, duration={climbDuration:F2}s, weightFactor={weightFactor:F2}, items={_scrapManager?.CarriedCount ?? 0}.");

                float elapsed = 0f;
                while (elapsed < climbDuration)
                {
                    if (Masked == null || Masked.isEnemyDead) yield break;
                    elapsed += Time.deltaTime;
                    float t = Mathf.Clamp01(elapsed / climbDuration);

                    Vector3 curPos = Vector3.Lerp(climbStart, climbEnd, t);
                    transform.position = curPos;
                    Masked.serverPosition = curPos;
                    transform.rotation = targetRot;
                    UpdateClimbingLadder(deltaY, weightFactor);
                    yield return null;
                }

                transform.position = climbEnd;
                Masked.serverPosition = climbEnd;

                // Exit ladder climbing state
                StopClimbingLadder();
                if (Masked.NetworkObject != null)
                {
                    PhoneyNetworkManager.Instance.BroadcastLadderSync(Masked.NetworkObject.NetworkObjectId, false, 0f, 0f);
                }

                // Smooth step off ladder onto destination landing (no instant snap!)
                float stepOffDuration = 0.10f;
                float elapsedStepOff = 0f;
                Vector3 stepOffStart = transform.position;
                Quaternion stepOffRot = transform.rotation;
                Vector3 exitDir = endPos - climbEnd;
                exitDir.y = 0;
                Quaternion exitRot = exitDir.sqrMagnitude > 0.05f ? Quaternion.LookRotation(exitDir.normalized) : targetRot;

                while (elapsedStepOff < stepOffDuration)
                {
                    if (Masked == null || Masked.isEnemyDead) yield break;
                    elapsedStepOff += Time.deltaTime;
                    float tStep = Mathf.Clamp01(elapsedStepOff / stepOffDuration);
                    float smoothStep = Mathf.SmoothStep(0f, 1f, tStep);

                    Vector3 p = Vector3.Lerp(stepOffStart, endPos, smoothStep);
                    transform.position = p;
                    Masked.serverPosition = p;
                    transform.rotation = Quaternion.Slerp(stepOffRot, exitRot, smoothStep);
                    yield return null;
                }

                transform.position = endPos;
                Masked.serverPosition = endPos;
                PhoneyPlugin.Logger.LogInfo($"[Ladder] '{Masked.gameObject.name}' finished vertical ladder climb at {endPos}.");
            }
            else
            {
                // Horizontal hop / small drop across gap
                bool isAggressive = CurrentPhase == MimicPhase.AmbushStrike;
                float speed = isAggressive ? AmbushSprintSpeed : UndercoverSprintSpeed;
                float duration = Mathf.Max(0.18f, Vector3.Distance(startPos, endPos) / speed);
                PhoneyPlugin.Logger.LogInfo(
                    $"[Ladder] '{Masked?.gameObject.name ?? "Mimic"}' traversing horizontal link: dist={Vector3.Distance(startPos, endPos):F2}m, duration={duration:F2}s.");
                float elapsed = 0f;

                Vector3 moveDir = (endPos - startPos).normalized;
                moveDir.y = 0;
                if (moveDir != Vector3.zero)
                {
                    transform.rotation = Quaternion.LookRotation(moveDir);
                }

                if (Masked != null && Masked.creatureAnimator != null)
                {
                    Masked.creatureAnimator.SetBool("IsMoving", true);
                    Masked.creatureAnimator.SetFloat("VelocityZ", 1.0f);
                }

                while (elapsed < duration)
                {
                    if (Masked == null || Masked.isEnemyDead) yield break;
                    elapsed += Time.deltaTime;
                    float t = Mathf.Clamp01(elapsed / duration);

                    Vector3 curPos = Vector3.Lerp(startPos, endPos, t);
                    transform.position = curPos;
                    Masked.serverPosition = curPos;

                    yield return null;
                }

                PhoneyPlugin.Logger.LogInfo($"[Ladder] '{Masked?.gameObject.name}' finished horizontal link at {endPos}.");
            }

            // Restore held one-handed item mesh if hidden
            if (heldOneHanded != null && heldOneHanded.isHeld)
            {
                heldOneHanded.EnableItemMeshes(true);
            }

            // Safely complete OffMeshLink and warp
            if (Masked != null && !Masked.isEnemyDead)
            {
                transform.position = endPos;
                Masked.serverPosition = endPos;

                try
                {
                    if (Masked.agent != null)
                    {
                        if (Masked.agent.isOnOffMeshLink)
                        {
                            Masked.agent.CompleteOffMeshLink();
                        }
                        NavMeshUtil.SafeWarp(Masked.agent, endPos);
                        Masked.agent.updatePosition = true;
                        Masked.agent.updateRotation = true;
                    }
                }
                catch (Exception ex)
                {
                    PhoneyPlugin.Logger.LogDebug($"[Ladder] CompleteOffMeshLink error: {ex.Message}");
                }

                if (Masked.creatureAnimator != null)
                {
                    Masked.creatureAnimator.SetBool("IsMoving", false);
                    Masked.creatureAnimator.SetFloat("VelocityZ", 0f);
                }
            }
        }
        finally
        {
            StopClimbingLadder();
            if (heldOneHanded != null && heldOneHanded.isHeld)
            {
                heldOneHanded.EnableItemMeshes(true);
            }
            var ladderHolder = GetComponent<MaskedHeldItemHolder>();
            if (ladderHolder != null)
            {
                ladderHolder.RebindLayers();
                bool hasScrap = _scrapManager != null && _scrapManager.HasHeldScrap;
                ladderHolder.SetHeldToolActive(!hasScrap);
                ladderHolder.UpdateAnimationLayers(hasScrap, isAggressive: CurrentPhase == MimicPhase.AmbushStrike);
            }

            if (Masked?.agent != null)
            {
                Masked.agent.updatePosition = true;
                Masked.agent.updateRotation = true;
            }

            _isTraversingOffMeshLink = false;
            PhoneyPlugin.Logger.LogInfo($"[Ladder] '{Masked?.gameObject.name}' off-mesh link completed. Resumed standard NavMesh pathing.");
        }
    }

    /// <summary>
    /// Swaps the mimic's animator controller to StartOfRound.Instance.otherClientsAnimatorController
    /// and activates the authentic player SpecialAnimations ladder climbing state and parameters.
    /// </summary>
    public void StartClimbingLadder(float deltaY, float speedMultiplier = 1f)
    {
        if (Masked?.creatureAnimator == null) return;

        if (_originalAnimatorController == null)
        {
            _originalAnimatorController = Masked.creatureAnimator.runtimeAnimatorController;
        }

        if (StartOfRound.Instance?.otherClientsAnimatorController != null &&
            Masked.creatureAnimator.runtimeAnimatorController != StartOfRound.Instance.otherClientsAnimatorController)
        {
            Masked.creatureAnimator.runtimeAnimatorController = StartOfRound.Instance.otherClientsAnimatorController;
        }

        IsClimbingLadder = true;

        if (Masked.lookRig1 != null) Masked.lookRig1.weight = 0f;
        if (Masked.lookRig2 != null) Masked.lookRig2.weight = 0f;

        int specialLayer = Masked.creatureAnimator.GetLayerIndex("SpecialAnimations");
        if (specialLayer >= 0)
        {
            Masked.creatureAnimator.SetLayerWeight(specialLayer, 1.0f);
        }

        Masked.creatureAnimator.SetBool("crouching", false);
        Masked.creatureAnimator.SetBool("ClimbingLadder", true);
        Masked.creatureAnimator.SetTrigger("EnterLadder");
        Masked.creatureAnimator.SetBool("Walking", true);

        float animSpeed = (deltaY >= 0 ? 1.45f : -1.45f) * Mathf.Clamp(speedMultiplier, 0.6f, 2.0f);
        Masked.creatureAnimator.SetFloat("animationSpeed", animSpeed);

        if (specialLayer >= 0)
        {
            Masked.creatureAnimator.CrossFadeInFixedTime("ClimbLadder", 0.08f, specialLayer);
        }
        Masked.creatureAnimator.CrossFadeInFixedTime("ClimbLadder", 0.08f, 0);
    }

    /// <summary>
    /// Maintains the active climbing pose, speeds, and layer weights every frame of ladder traversal.
    /// </summary>
    public void UpdateClimbingLadder(float deltaY, float speedMultiplier = 1f)
    {
        if (!IsClimbingLadder || Masked?.creatureAnimator == null) return;

        if (Masked.lookRig1 != null) Masked.lookRig1.weight = 0f;
        if (Masked.lookRig2 != null) Masked.lookRig2.weight = 0f;

        int specialLayer = Masked.creatureAnimator.GetLayerIndex("SpecialAnimations");
        if (specialLayer >= 0)
        {
            Masked.creatureAnimator.SetLayerWeight(specialLayer, 1.0f);
        }

        Masked.creatureAnimator.SetBool("ClimbingLadder", true);
        Masked.creatureAnimator.SetBool("Walking", true);
        float animSpeed = (deltaY >= 0 ? 1.45f : -1.45f) * Mathf.Clamp(speedMultiplier, 0.6f, 2.0f);
        Masked.creatureAnimator.SetFloat("animationSpeed", animSpeed);
    }

    /// <summary>
    /// Cleanly exits the ladder climbing state and restores the mimic's original animator controller.
    /// </summary>
    public void StopClimbingLadder()
    {
        if (!IsClimbingLadder) return;
        IsClimbingLadder = false;

        if (Masked?.creatureAnimator != null)
        {
            Masked.creatureAnimator.SetBool("ClimbingLadder", false);
            Masked.creatureAnimator.SetBool("Walking", false);
            Masked.creatureAnimator.SetFloat("animationSpeed", 0f);

            int specialLayer = Masked.creatureAnimator.GetLayerIndex("SpecialAnimations");
            if (specialLayer >= 0)
            {
                Masked.creatureAnimator.SetTrigger("SA_stopAnimation");
                Masked.creatureAnimator.SetLayerWeight(specialLayer, 0f);
            }

            if (_originalAnimatorController != null &&
                Masked.creatureAnimator.runtimeAnimatorController != _originalAnimatorController)
            {
                Masked.creatureAnimator.runtimeAnimatorController = _originalAnimatorController;
            }
        }

        if (Masked?.lookRig1 != null) Masked.lookRig1.weight = 0.452f;
        if (Masked?.lookRig2 != null) Masked.lookRig2.weight = 1f;

        var holder = GetComponent<MaskedHeldItemHolder>();
        holder?.RebindLayers();
    }

    private Vector3 PickRandomDisruptNode()
    {
        var nodes = RoundManager.Instance?.outsideAINodes;
        if (nodes != null && nodes.Length > 0)
        {
            // Pick a node 20m - 50m away from the entrance / ship to hide loot
            Vector3 center = transform.position;
            var candidates = nodes
                .Where(n => {
                    float d = Vector3.Distance(n.transform.position, center);
                    return d >= 20f && d <= 55f;
                })
                .ToList();

            if (candidates.Count > 0)
            {
                return candidates[UnityEngine.Random.Range(0, candidates.Count)].transform.position;
            }
            return nodes[UnityEngine.Random.Range(0, nodes.Length)].transform.position;
        }
        return transform.position + UnityEngine.Random.insideUnitSphere * 25f;
    }

    // ─── Phase 3: Ambush Strike (Relentless Pursuit) ──────────────────────────

    private void UpdateAmbush()
    {
        if (Masked == null) return;

        if (TargetPlayer == null || TargetPlayer.isPlayerDead || !TargetPlayer.isPlayerControlled)
        {
            TargetPlayer = GetClosestLivingPlayer(out _);
            if (TargetPlayer == null)
            {
                if (IsLateNightPermaAggressiveTime())
                {
                    // Late night: remain in aggressive hunt! Patrol towards ship entrance where survivors extract
                    Vector3 shipPos = MaskedScrapManager.GetShipEntrancePosition();
                    if (shipPos != Vector3.zero)
                    {
                        SetDestinationSafe(shipPos);
                    }
                    return;
                }

                TransitionTo(MimicPhase.UndercoverLooting);
                return;
            }
        }

        // In Mineshaft: if target player is on the other floor, take the elevator!
        if (IsMineshaftDungeon() && TargetPlayer.isInsideFactory && !Masked.isOutside)
        {
            var elevator = GetMineshaftElevator();
            if (elevator != null && elevator.elevatorBottomPoint != null)
            {
                bool targetOnUpper = TargetPlayer.transform.position.y > (elevator.elevatorBottomPoint.position.y + 25f);
                bool mimicOnUpper = IsOnMineshaftUpperFloor();

                if (targetOnUpper != mimicOnUpper || (IsInsideElevatorCar(elevator) && !elevator.elevatorFinishedMoving))
                {
                    if (RideMineshaftElevator(targetOnUpper))
                        return;
                }
            }
        }

        // ── Cross-Environment Door Pursuit ───────────────────────────────────
        // When the player flees to the outside (or inside), CHASE THEM THROUGH THE DOOR!
        bool differentSide = TargetPlayer.isInsideFactory != (!Masked.isOutside);
        if (differentSide)
        {
            if (_isUsingDoor) return;

            // In Mineshaft: if mimic is at the bottom of the mine and target player fled outside,
            // the exit door is on the upper floor — ride the elevator up first!
            if (IsMineshaftDungeon() && !Masked.isOutside && !IsOnMineshaftUpperFloor())
            {
                if (RideMineshaftElevator(wantToGoUp: true))
                    return;
            }

            bool mimicIsInside = !Masked.isOutside;
            var chaseDoor = MaskedScrapManager.FindClosestDoor(transform.position, wantEntranceToBuilding: !mimicIsInside);
            if (chaseDoor != null)
            {
                Vector3 doorNavPos = MaskedScrapManager.GetDoorNavPosition(chaseDoor);
                Vector3 doorInteractPos = MaskedScrapManager.GetDoorInteractPosition(chaseDoor);
                float distToDoor = Vector3.Distance(transform.position, doorNavPos);
                bool arrived = distToDoor <= 1.85f || (Masked.agent != null && Masked.agent.isOnNavMesh && !Masked.agent.pathPending && Masked.agent.remainingDistance <= 1.2f);

                if (arrived && Time.time - _lastDoorTransitionTime > 2.5f)
                {
                    // At the door — burst through it to chase the player!
                    PhoneyPlugin.Logger.LogInfo(
                        $"[Pursuit] '{Masked.gameObject.name}' CHASING player '{TargetPlayer.playerUsername}' through door to {(mimicIsInside ? "outside" : "inside")}!");
                    StartCoroutine(DoorTransitionRoutine(chaseDoor, toOutside: mimicIsInside, onComplete: () =>
                    {
                        // Resumed chase on the other side!
                        _lastSeenPlayerTime = Time.time;
                        _hadLOSLastFrame = true;
                        if (TargetPlayer != null)
                        {
                            Masked.targetPlayer = TargetPlayer;
                            Masked.movingTowardsTargetPlayer = true;
                            Masked.SetMovingTowardsTargetPlayer(TargetPlayer);
                            Masked.SetDestinationToPosition(TargetPlayer.transform.position);
                            PhoneyPlugin.Logger.LogInfo(
                                $"[Pursuit] '{Masked.gameObject.name}' emerged through door! Resuming pursuit of '{TargetPlayer.playerUsername}'.");
                        }
                    }));
                    return;
                }
                else
                {
                    // Sprint to the door
                    Masked.targetPlayer = null;
                    Masked.movingTowardsTargetPlayer = false;
                    SetDestinationSafe(doorNavPos);
                    NavMeshUtil.SafeSetStopped(Masked.agent, false);
                    NavMeshUtil.SafeSetSpeed(Masked.agent, AmbushSprintSpeed);
                    if (distToDoor <= 4.0f)
                    {
                        Masked.stareAtTransform = null;
                        Masked.LookAtPosition(doorInteractPos, 0.6f);
                    }
                }
            }

            // Only give up if the player has been on the other side for 35+ seconds
            float crossTime = Time.time - _lastSeenPlayerTime;
            if (crossTime >= 35.0f)
            {
                if (IsLateNightPermaAggressiveTime())
                {
                    // In late night, don't give up and re-disguise! Switch to any player on current side
                    var sameEnvPlayer = GetClosestLivingPlayer(out _, requireSameEnvironment: true);
                    if (sameEnvPlayer != null)
                    {
                        TargetPlayer = sameEnvPlayer;
                        _lastSeenPlayerTime = Time.time;
                        return;
                    }
                    // Otherwise keep door pursuit active
                    _lastSeenPlayerTime = Time.time;
                    return;
                }

                PhoneyPlugin.Logger.LogInfo(
                    $"[Pursuit] '{Masked.gameObject.name}': Player '{TargetPlayer.playerUsername}' escaped through door and mimic couldn't follow in time ({crossTime:F1}s >= 35s). Giving up.");
                Masked.targetPlayer = null;
                Masked.movingTowardsTargetPlayer = false;
                TargetPlayer = null;
                TransitionTo(MimicPhase.UndercoverLooting);
                return;
            }
            return; // Don't run same-side pursuit while navigating to door
        }

        // ── Same-Side Pursuit & Ship Ingress ──────────────────────────────────
        Masked.currentBehaviourStateIndex = 0;
        Masked.stopAndStareTimer = -999f;

        bool targetInShip = MaskedScrapManager.IsPlayerInShip(TargetPlayer);
        bool mimicInShip = MaskedScrapManager.IsEnemyInShip(Masked);
        bool mimicAtEntrance = MaskedScrapManager.IsEnemyAtShipEntrance(Masked);
        bool mimicUnderShip = MaskedScrapManager.IsPositionUnderShip(transform.position);

        Vector3 pursuitDest = TargetPlayer.transform.position;
        float dist;

        if (targetInShip && !mimicInShip && !mimicAtEntrance)
        {
            // Target is inside the ship, but mimic is outside on the ground or under the hull!
            // Route through the ship entrance ramp / doorway.
            Vector3 entrancePos = MaskedScrapManager.GetShipEntrancePosition();
            if (entrancePos != Vector3.zero)
            {
                pursuitDest = entrancePos;
            }

            // Anti-under-ship geometry stuck escape:
            if (mimicUnderShip)
            {
                if (_underShipStuckTimer == 0f)
                {
                    _underShipStuckTimer = Time.time;
                }
                else if (Time.time - _underShipStuckTimer > 1.25f && entrancePos != Vector3.zero)
                {
                    PhoneyPlugin.Logger.LogInfo(
                        $"[Pursuit] '{Masked.gameObject.name}' trapped under ship geometry ({Time.time - _underShipStuckTimer:F1}s). Emergency warp onto ship catwalk ramp!");
                    NavMeshUtil.SafeWarp(Masked.agent, entrancePos);
                    _underShipStuckTimer = 0f;
                }
            }
            else
            {
                _underShipStuckTimer = 0f;
            }

            Masked.targetPlayer = null;
            Masked.movingTowardsTargetPlayer = false;
            SetDestinationSafe(pursuitDest);

            // True path distance for pursuit stamina/ranges (avoid 2m under-ship false distance)
            dist = Vector3.Distance(transform.position, pursuitDest) + (entrancePos != Vector3.zero ? Vector3.Distance(entrancePos, TargetPlayer.transform.position) : 0f);

            // If arrived at entrance doorway, log transition
            if (entrancePos != Vector3.zero && Vector3.Distance(transform.position, entrancePos) <= 2.2f)
            {
                PhoneyPlugin.Logger.LogInfo(
                    $"[Pursuit] '{Masked.gameObject.name}' reached ship entrance threshold! Charging into ship cabin after '{TargetPlayer.playerUsername}'.");
            }
        }
        else
        {
            _underShipStuckTimer = 0f;
            Masked.targetPlayer = TargetPlayer;
            Masked.movingTowardsTargetPlayer = false; // Phoney controls destination; avoid vanilla overwriting to ground
            SetDestinationSafe(pursuitDest);
            dist = Vector3.Distance(transform.position, TargetPlayer.transform.position);
        }
        float elapsed = Time.time - _phaseEnteredTime;
        bool isServer = NetworkManager.Singleton?.IsServer == true || NetworkManager.Singleton?.IsHost == true;

        // Phase 1: Standstill during violent transformation freeze (1.1s handled by PhoneyBloodyReveal)
        if (_bloodyReveal != null && _bloodyReveal.IsTransforming)
        {
            NavMeshUtil.SafeSetStopped(Masked.agent, true);
            NavMeshUtil.SafeSetVelocity(Masked.agent, Vector3.zero);
            return;
        }

        NavMeshUtil.SafeSetStopped(Masked.agent, false);
        if (Masked.agent != null && Masked.agent.isOnNavMesh)
        {
            Masked.agent.stoppingDistance = 0f;
        }

        // Always maintain hands outstretched in pursuit
        if (!Masked.handsOut)
        {
            Masked.handsOut = true;
            if (Masked.creatureAnimator != null) Masked.creatureAnimator.SetBool("HandsOut", true);
            if (isServer) Masked.SetHandsOutClientRpc(true);
        }

        // Body facing direction: smoothly face movement velocity to prevent looking sideways/backwards
        if (Masked.agent != null && Masked.agent.velocity.sqrMagnitude > 0.15f)
        {
            Vector3 moveDir = Masked.agent.velocity;
            moveDir.y = 0;
            if (moveDir != Vector3.zero)
            {
                transform.rotation = Quaternion.Slerp(transform.rotation, Quaternion.LookRotation(moveDir), Time.deltaTime * 10f);
            }
        }

        float timeout = PhoneyPlugin.LostLineOfSightTimeout != null
            ? PhoneyPlugin.LostLineOfSightTimeout.Value
            : 18.0f;

        float maxRange = PhoneyPlugin.MaxChaseRange != null
            ? PhoneyPlugin.MaxChaseRange.Value
            : 85.0f;
        if (Masked.isOutside)
        {
            maxRange = Mathf.Max(maxRange, 140.0f);
        }

        // Track line-of-sight: when line of sight is broken, timeWithoutLOS counts up
        bool hasLOS = HasLineOfSight(TargetPlayer);
        if (hasLOS)
        {
            if (!_hadLOSLastFrame)
            {
                float brokenDuration = Time.time - _lastSeenPlayerTime;
                PhoneyPlugin.Logger.LogInfo(
                    $"[Pursuit] '{Masked.gameObject.name}' REGAINED line of sight to '{TargetPlayer.playerUsername}'! (Was broken for {brokenDuration:F1}s, distance: {dist:F1}m).");
                _hadLOSLastFrame = true;
            }
            _lastSeenPlayerTime = Time.time;
        }
        else
        {
            // Hive-mind telepathic relay: if another mimic currently has fresh eyes on our target (< 3.0s old),
            // relay their live coordinates and extend pursuit!
            if (MimicHiveMind.Instance.TryGetFreshSighting(TargetPlayer, this, 3.0f, out Vector3 sharedPos, out var spotter))
            {
                _lastSeenPlayerTime = Time.time;
                SetDestinationSafe(sharedPos);
                if (Time.time >= _lastLOSLogTime + 3.0f)
                {
                    _lastLOSLogTime = Time.time;
                    PhoneyPlugin.Logger.LogInfo(
                        $"[HiveMind] '{Masked.gameObject.name}' receiving live target sighting of '{TargetPlayer.playerUsername}' from ally mimic '{spotter?.Masked?.gameObject.name}' at {sharedPos}!");
                }
            }
            else if (_hadLOSLastFrame)
            {
                PhoneyPlugin.Logger.LogInfo(
                    $"[Pursuit] '{Masked.gameObject.name}' LOST line of sight to '{TargetPlayer.playerUsername}'! (Distance: {dist:F1}m, break timeout: {timeout:F1}s, max range: {maxRange:F1}m). Searching last known trajectory.");
                _hadLOSLastFrame = false;
                _lastLOSLogTime = Time.time;
            }
            else if (Time.time >= _lastLOSLogTime + 2.5f)
            {
                _lastLOSLogTime = Time.time;
                float currentBroken = Time.time - _lastSeenPlayerTime;
                PhoneyPlugin.Logger.LogInfo(
                    $"[Pursuit] '{Masked.gameObject.name}': Hunting '{TargetPlayer.playerUsername}' without LOS ({currentBroken:F1}s / {timeout:F1}s, dist: {dist:F1}m / {maxRange:F1}m).");
            }
        }

        float timeWithoutLOS = Time.time - _lastSeenPlayerTime;

        // Dynamic re-targeting: If primary target has broken line of sight for >= 3.0s,
        // but another living crewmate is closer or in clear line of sight, switch pursuit to them!
        if (!hasLOS && timeWithoutLOS >= 3.0f)
        {
            var altTarget = GetClosestLivingPlayer(out float altDist, requireSameEnvironment: true);
            if (altTarget != null && altTarget != TargetPlayer && (altDist <= 16.0f || HasLineOfSight(altTarget)))
            {
                PhoneyPlugin.Logger.LogInfo(
                    $"[Pursuit] '{Masked.gameObject.name}' lost sight of '{TargetPlayer.playerUsername}' for {timeWithoutLOS:F1}s, but acquired nearby target '{altTarget.playerUsername}' (dist: {altDist:F1}m, hasLOS: {HasLineOfSight(altTarget)})! Retargeting.");
                TargetPlayer = altTarget;
                Masked.targetPlayer = altTarget;
                Masked.SetMovingTowardsTargetPlayer(altTarget);
                Masked.SetDestinationToPosition(altTarget.transform.position);
                _lastSeenPlayerTime = Time.time;
                _hadLOSLastFrame = true;
                timeWithoutLOS = 0f;
                hasLOS = true;
            }
        }

        // Escape conditions:
        // 1. If mimic HAS line of sight: it will NEVER give up pursuit based on distance alone,
        //    unless at extreme planetary limits (> 160m outside).
        // 2. If line of sight is BROKEN:
        //    a. Full grace period elapsed (default >= 18.0s continuous broken LOS).
        //    b. OR player managed to get beyond maxRange (85m inside / 140m outside) AND stayed hidden for >= 10.0s.
        bool lostLOSLongEnough = !hasLOS && timeWithoutLOS >= timeout;
        bool brokenAway = !hasLOS && dist > maxRange && timeWithoutLOS >= 10.0f;
        bool extremeDistance = dist > (Masked.isOutside ? 160.0f : 100.0f);

        if (lostLOSLongEnough || brokenAway || extremeDistance)
        {
            if (IsLateNightPermaAggressiveTime())
            {
                // Late night perma-aggression: NEVER give up pursuit, NEVER re-disguise!
                // Attempt to acquire any other living crewmate:
                var anyOther = GetClosestLivingPlayer(out float anyDist, requireSameEnvironment: false);
                if (anyOther != null && anyOther != TargetPlayer)
                {
                    PhoneyPlugin.Logger.LogInfo(
                        $"[Pursuit] '{Masked.gameObject.name}': Primary target lost in late night ({timeWithoutLOS:F1}s), retargeting living crewmate '{anyOther.playerUsername}' (dist: {anyDist:F1}m)!");
                    TargetPlayer = anyOther;
                    _lastSeenPlayerTime = Time.time;
                    _hadLOSLastFrame = true;
                    return;
                }
                // No alternative target: continue hunting toward last known player location or the ship entrance
                Vector3 shipPos = MaskedScrapManager.GetShipEntrancePosition();
                if (shipPos != Vector3.zero)
                {
                    SetDestinationSafe(shipPos);
                }
                return;
            }

            string escapeReason = lostLOSLongEnough ? $"LOS broken continuously for {timeWithoutLOS:F1}s >= {timeout:F1}s" :
                                 (brokenAway ? $"Player escaped beyond pursuit range ({dist:F1}m > {maxRange:F1}m) and hidden for {timeWithoutLOS:F1}s >= 10.0s" :
                                 $"Extreme distance ({dist:F1}m > {(Masked.isOutside ? 160 : 100)}m)");

            PhoneyPlugin.Logger.LogInfo(
                $"[Pursuit] '{Masked.gameObject.name}': Player '{TargetPlayer.playerUsername}' ESCAPED! Reason: {escapeReason}. Ending pursuit, re-disguising, and returning to normal!");

            Masked.targetPlayer = null;
            Masked.movingTowardsTargetPlayer = false;
            TargetPlayer = null;

            TransitionTo(MimicPhase.UndercoverLooting);
            return;
        }

        // Periodic demonic pursuit taunt / distorted shouts while chasing! Spaced out to not be overly spammy!
        if (isServer && Time.time >= _nextPursuitTauntTime && _voiceEmitter != null && !_voiceEmitter.IsSpeaking)
        {
            float interval = PhoneyPlugin.DemonicTauntInterval != null ? PhoneyPlugin.DemonicTauntInterval.Value : 22.0f;
            _nextPursuitTauntTime = Time.time + UnityEngine.Random.Range(interval * 0.85f, interval * 1.25f);
            TriggerPursuitTaunt();
        }
    }

    // ─── Phase 4: Tactical Retreat ────────────────────────────────────────────

    private void UpdateRetreat()
    {
        if (Masked == null) return;

        if (IsLateNightPermaAggressiveTime())
        {
            TransitionTo(MimicPhase.AmbushStrike);
            return;
        }

        if (Masked.isOutside)
        {
            var outDoor = MaskedScrapManager.FindDoor(wantEntranceToBuilding: true);
            if (outDoor != null)
            {
                Vector3 doorNavPos = MaskedScrapManager.GetDoorNavPosition(outDoor);
                Masked.SetDestinationToPosition(doorNavPos);
                if (Vector3.Distance(transform.position, doorNavPos) <= 2.5f && !_isUsingDoor && Time.time - _lastDoorTransitionTime > 4.5f)
                {
                    PhoneyPlugin.Logger.LogInfo($"[DeceptiveAI] '{Masked.gameObject.name}': Reached entrance door during retreat — entering facility and returning to normal.");
                    StartCoroutine(DoorTransitionRoutine(outDoor, toOutside: false, onComplete: () =>
                    {
                        TransitionTo(MimicPhase.UndercoverLooting);
                    }));
                    return;
                }
            }
        }
        else
        {
            FindFleeDestination();
        }

        if (Time.time - _phaseEnteredTime > 8f)
        {
            PhoneyPlugin.Logger.LogInfo($"[DeceptiveAI] '{Masked.gameObject.name}': Retreat complete — returning to deceptive undercover mode.");
            TransitionTo(MimicPhase.UndercoverLooting);
        }
    }

    // ─── External Damage & Bumping ────────────────────────────────────────────

    /// <summary>
    /// Instantly blows the mimic's cover and launches an aggressive ambush against the specified player.
    /// Triggered by taking damage from a player or hearing callouts like "he's a mimic" / "are you a mimic?".
    /// </summary>
    public void TriggerInstantAmbush(PlayerControllerB? targetPlayer = null)
    {
        if (Masked == null || Masked.isEnemyDead) return;

        if (targetPlayer != null && !targetPlayer.isPlayerDead)
        {
            TargetPlayer = targetPlayer;
        }
        else if (TargetPlayer == null || TargetPlayer.isPlayerDead)
        {
            TargetPlayer = GetClosestLivingPlayer(out _);
        }

        if (CurrentPhase != MimicPhase.AmbushStrike)
        {
            PhoneyPlugin.Logger.LogInfo(
                $"[Combat] '{Masked.gameObject.name}' triggered INSTANT AMBUSH against '{(TargetPlayer != null ? TargetPlayer.playerUsername : "closest player")}'!");
            TransitionTo(MimicPhase.AmbushStrike);
        }
        else if (targetPlayer != null)
        {
            // Already aggressive: switch pursuit target to this player
            Masked.targetPlayer = targetPlayer;
            Masked.SetMovingTowardsTargetPlayer(targetPlayer);
        }
    }

    /// <summary>
    /// Triggered when the mimic takes damage from any player (shovel, stop sign, shotgun, etc.).
    /// Instantly becomes aggressive and targets the attacker!
    /// </summary>
    public void OnDamagedByPlayer(PlayerControllerB? playerWhoHit = null)
    {
        if (Masked == null || Masked.isEnemyDead) return;

        PhoneyPlugin.Logger.LogInfo(
            $"[Combat] '{Masked.gameObject.name}' struck by {(playerWhoHit != null ? $"'{playerWhoHit.playerUsername}'" : "a player")} — cover blown, launching instant ambush!");

        TriggerInstantAmbush(playerWhoHit);
    }

    public void OnPlayerBumpedInto(PlayerControllerB bumpingPlayer)
    {
        if (bumpingPlayer == null || bumpingPlayer.isPlayerDead) return;

        // If hostility was already primed and the player physically walks into the mimic: STRIKE!
        if (_isHostilePrimed)
        {
            PhoneyPlugin.Logger.LogInfo($"[DeceptiveAI] '{Masked?.gameObject.name}' bumped by '{bumpingPlayer.playerUsername}' while primed — AMBUSH STRIKE!");
            TargetPlayer = bumpingPlayer;
            TransitionTo(MimicPhase.AmbushStrike);
            return;
        }

        if (Time.time - _lastBumpTime < 3f) return;
        _lastBumpTime = Time.time;

        PhoneyPlugin.Logger.LogInfo($"[DeceptiveAI] '{Masked?.gameObject.name}' bumped by '{bumpingPlayer.playerUsername}' — polite crouch greeting.");
        StartFriendlyCrouch();

        if (Masked?.agent != null)
        {
            Vector3 awayDir = (transform.position - bumpingPlayer.transform.position).normalized;
            Masked.agent.Move(awayDir * 0.7f);
        }
    }

    // ─── Helpers ─────────────────────────────────────────────────────────────

    private void PickRoomNearPlayer(PlayerControllerB? player)
    {
        if (Masked == null) return;

        var nodes = Masked.isOutside
            ? RoundManager.Instance?.outsideAINodes
            : RoundManager.Instance?.insideAINodes;

        if (nodes == null || nodes.Length == 0)
        {
            _currentRoomTarget = transform.position + UnityEngine.Random.insideUnitSphere * 15f;
            return;
        }

        Vector3 center = (player != null && IsSameEnvironment(player)) ? player.transform.position : transform.position;

        // When inside facility and accompanying a crewmate, roam in a realistic squadmate band (6m - 20m)
        // so the mimic explores ahead/behind/nearby without crowding (personal space >= 1.8m).
        bool isInside = !Masked.isOutside;
        float minDist = isInside ? 6.0f : 8.0f;
        float maxDist = isInside ? 20.0f : 28.0f;

        // Discard candidate nodes that are too close to recent targets or already claimed by another mimic
        var candidates = new List<Vector3>(16);
        for (int i = 0; i < nodes.Length; i++)
        {
            var n = nodes[i];
            if (n == null) continue;
            Vector3 pos = n.transform.position;
            float d = Vector3.Distance(pos, center);
            if (d < minDist || d > maxDist) continue;

            // Hive-mind room de-confliction: avoid picking the exact same room node as another mimic
            if (MimicHiveMind.Instance.IsRoomTargetClaimedByOther(this, pos, 8.0f))
                continue;

            bool tooClose = false;
            foreach (var recent in _recentRoomTargets)
            {
                if (Vector3.Distance(pos, recent) < 5.0f)
                {
                    tooClose = true;
                    break;
                }
            }
            if (!tooClose)
            {
                candidates.Add(pos);
            }
        }

        if (candidates.Count == 0)
        {
            // If all filtered out by history, relax the history check
            for (int i = 0; i < nodes.Length; i++)
            {
                var n = nodes[i];
                if (n == null) continue;
                Vector3 pos = n.transform.position;
                float d = Vector3.Distance(pos, center);
                if (d >= minDist && d <= maxDist)
                {
                    candidates.Add(pos);
                }
            }
        }

        Vector3 chosen;
        if (candidates.Count > 0)
        {
            chosen = candidates[UnityEngine.Random.Range(0, candidates.Count)];
        }
        else
        {
            // Fallback: sample NavMesh in the band around center
            Vector2 circle = UnityEngine.Random.insideUnitCircle.normalized * UnityEngine.Random.Range(minDist, maxDist);
            Vector3 samplePos = center + new Vector3(circle.x, 0, circle.y);
            if (NavMesh.SamplePosition(samplePos, out var hit, 6.0f, NavMesh.AllAreas))
            {
                chosen = hit.position;
            }
            else
            {
                var fallback = nodes.Where(n => Vector3.Distance(n.transform.position, center) < 32f).ToList();
                chosen = (fallback.Count > 0 ? fallback[UnityEngine.Random.Range(0, fallback.Count)] : nodes[0]).transform.position;
            }
        }

        _currentRoomTarget = chosen;
        _recentRoomTargets.Enqueue(chosen);
        while (_recentRoomTargets.Count > 4)
        {
            _recentRoomTargets.Dequeue();
        }
    }

    private void PickAlternativeUpperFloorTarget()
    {
        _targetScrap = null;
        SetSubState(UndercoverSubState.SearchingRooms, "Aborted ladder traversal with two-handed item");
        PlayerControllerB? player = TargetPlayer ?? GetClosestLivingPlayer(out _);
        PickRoomNearPlayer(player);
        SetDestinationSafe(_currentRoomTarget);
    }

    public bool IsSameEnvironment(PlayerControllerB? player)
    {
        if (player == null || Masked == null) return false;
        return player.isInsideFactory == !Masked.isOutside;
    }

    public float LeashDistance(PlayerControllerB? player)
    {
        if (player == null || Masked == null) return float.MaxValue;
        if (MaskedScrapManager.IsPlayerInShip(player) && !MaskedScrapManager.IsEnemyInShip(Masked) && !MaskedScrapManager.IsEnemyAtShipEntrance(Masked))
        {
            Vector3 entrance = MaskedScrapManager.GetShipEntrancePosition();
            if (entrance != Vector3.zero)
            {
                return Vector3.Distance(transform.position, entrance) + Vector3.Distance(entrance, player.transform.position);
            }
        }
        return Vector3.Distance(transform.position, player.transform.position);
    }

    public void GetLeashBand(PlayerControllerB? player, out float minFollow, out float comfortMax, out float softLimit, out float hardLimit)
    {
        if (Masked != null && !Masked.isOutside)
        {
            minFollow = 5.0f;
            comfortMax = 15.0f;
            softLimit = 22.0f;
            hardLimit = 32.0f;
        }
        else
        {
            minFollow = 7.0f;
            comfortMax = 20.0f;
            softLimit = 30.0f;
            hardLimit = 42.0f;
        }
    }

    public Vector3 GetScrapLeashCenter(PlayerControllerB? player, out float scrapLeashRadius)
    {
        if (player != null && IsSameEnvironment(player))
        {
            scrapLeashRadius = 22.0f;
            return player.transform.position;
        }
        scrapLeashRadius = 20.0f;
        return transform.position;
    }

    public bool UpdateAttendPlayer(PlayerControllerB? player)
    {
        if (player == null || Masked == null || _isUsingDoor || _isTraversingOffMeshLink || _isPickingUpScrap)
            return false;

        // If player is close, occasionally glance at them naturally without stopping or locking movement
        if (Time.time < _attendPlayerUntil)
        {
            Masked.stareAtTransform = null;
            Masked.LookAtPosition(player.gameplayCamera != null ? player.gameplayCamera.transform.position : (player.transform.position + Vector3.up * 1.5f), 0.4f);
            return false; // Don't block state machine updates! Let mimic keep moving and looting!
        }

        // Trigger brief head glance if player is close (< 3.8m), has LOS, and is looking at the mimic
        if (IsSameEnvironment(player) && Vector3.Distance(transform.position, player.transform.position) <= 3.8f && HasLineOfSight(player))
        {
            Vector3 toMimic = (transform.position - player.transform.position).normalized;
            Vector3 playerLook = player.gameplayCamera != null ? player.gameplayCamera.transform.forward : player.transform.forward;
            bool playerLookingAtMimic = Vector3.Dot(playerLook, toMimic) > 0.65f;

            if (playerLookingAtMimic && Time.time >= _attendPlayerCooldown)
            {
                _attendPlayerCooldown = Time.time + UnityEngine.Random.Range(8.0f, 15.0f);
                _attendPlayerUntil = Time.time + UnityEngine.Random.Range(1.0f, 2.0f);
                Masked.stareAtTransform = null;
                Masked.LookAtPosition(player.gameplayCamera != null ? player.gameplayCamera.transform.position : (player.transform.position + Vector3.up * 1.5f), 0.4f);
            }
        }

        return false;
    }

    public void SetDoorInteraction(Vector3 doorPos, bool isUsingDoor)
    {
        _isUsingDoor = isUsingDoor;
        DoorInteractionTarget = doorPos;
        if (Masked != null && isUsingDoor)
        {
            Masked.stareAtTransform = null;
            Masked.targetPlayer = null;
        }
    }

    /// <summary>
    /// Checks whether a target player is in ambush position / range.
    /// Evaluates proximity (<= aggroRange), line of sight (<= 14m), back turned (<= 12m),
    /// physical collision (<= 2.2m), and stalking patience timeout.
    /// </summary>
    public bool IsNearPlayerForAmbush(PlayerControllerB? target, out string reason)
    {
        reason = string.Empty;
        if (target == null || target.isPlayerDead || Masked == null) return false;
        if (!IsSameEnvironment(target)) return false;

        // Ship separation guard: if target is in ship but mimic is outside and not at entrance doorway,
        // they are separated by ship elevation / hull — not in proximity for ambush!
        bool targetInShip = MaskedScrapManager.IsPlayerInShip(target);
        bool mimicInShip = MaskedScrapManager.IsEnemyInShip(Masked);
        bool mimicAtEntrance = MaskedScrapManager.IsEnemyAtShipEntrance(Masked);
        if (targetInShip && !mimicInShip && !mimicAtEntrance)
        {
            return false;
        }

        // Mimic is underneath the ship belly: strictly cannot ambush
        if (MaskedScrapManager.IsPositionUnderShip(transform.position))
        {
            return false;
        }

        float dist = Vector3.Distance(transform.position, target.transform.position);
        float aggroRange = PhoneyPlugin.AmbushDistanceThreshold != null 
            ? Mathf.Max(12.0f, PhoneyPlugin.AmbushDistanceThreshold.Value) 
            : 16.0f;

        // 1. Direct physical collision / close contact (< 2.4m)
        if (dist <= 2.4f)
        {
            reason = $"Physical contact ({dist:F1}m <= 2.4m)";
            return true;
        }

        // 2. Proximity threshold (within room / corridor range <= aggroRange)
        if (dist <= aggroRange)
        {
            reason = $"Within proximity range ({dist:F1}m <= {aggroRange:F1}m)";
            return true;
        }

        // 3. Clear line of sight visual contact (24m inside, 38m outside)
        float losVisualRange = Masked.isOutside ? 38.0f : 24.0f;
        if (dist <= losVisualRange && HasLineOfSight(target))
        {
            reason = $"Line of sight visual contact ({dist:F1}m <= {losVisualRange:F0}m)";
            return true;
        }

        // 4. Backstab: Player has back turned to mimic (16m inside, 26m outside)
        float backstabRange = Masked.isOutside ? 26.0f : 16.0f;
        if (dist <= backstabRange)
        {
            Vector3 toMimic = (transform.position - target.transform.position).normalized;
            Vector3 playerFacing = target.gameplayCamera != null ? target.gameplayCamera.transform.forward : target.transform.forward;
            float facingDot = Vector3.Dot(playerFacing, toMimic);

            if (facingDot < -0.1f)
            {
                reason = $"Back turned on mimic ({dist:F1}m, dot={facingDot:F2})";
                return true;
            }
        }

        // 5. Stalking patience timeout: Mimic has stalked in primed state for > 12s within 24m (or 35m outside)
        float stalkRange = Masked.isOutside ? 35.0f : 24.0f;
        if (_isHostilePrimed && (Time.time - _hostilePrimedTime > 12f) && dist <= stalkRange)
        {
            reason = $"Stalking patience elapsed ({Time.time - _hostilePrimedTime:F0}s > 12s, dist={dist:F1}m)";
            return true;
        }

        return false;
    }

    private void TriggerAmbushScream()
    {
        if (_voiceEmitter == null || _voiceEmitter.ImpersonatedSteamId == 0 || Masked == null) return;
        var nm = NetworkManager.Singleton;
        if (nm == null || (!nm.IsServer && !nm.IsHost)) return;

        var clip = ClipVault.Instance.FindAttackVocalizationClip(_voiceEmitter.ImpersonatedSteamId);
        if (clip != null)
        {
            PhoneyPlugin.Logger.LogInfo(
                $"[DeceptiveAI] Mimic '{Masked.gameObject.name}' emitting demonic ambush reveal shout: \"{clip.Transcript}\"");
            ClipVault.Instance.RecordClipPlayed(clip);
            PhoneyNetworkManager.Instance.SyncAndPlayClip(Masked, _voiceEmitter, clip, 0f);
        }
    }

    private void TriggerPursuitTaunt()
    {
        if (_voiceEmitter == null || _voiceEmitter.ImpersonatedSteamId == 0 || Masked == null) return;
        var nm = NetworkManager.Singleton;
        if (nm == null || (!nm.IsServer && !nm.IsHost)) return;

        var clip = ClipVault.Instance.FindAttackVocalizationClip(_voiceEmitter.ImpersonatedSteamId);
        if (clip != null)
        {
            PhoneyPlugin.Logger.LogInfo(
                $"[DeceptiveAI] Mimic '{Masked.gameObject.name}' emitting demonic pursuit taunt: \"{clip.Transcript}\"");
            ClipVault.Instance.RecordClipPlayed(clip);
            PhoneyNetworkManager.Instance.SyncAndPlayClip(Masked, _voiceEmitter, clip, 0f);
        }
    }

    /// <summary>
    /// Checks whether a player is a valid, living, controllable human player.
    /// Can optionally restrict to the same interior/exterior environment.
    /// Avoids vanilla Mineshaft elevator/start tile lockout bugs where PlayerIsTargetable returns false for valid players.
    /// </summary>
    public bool IsPlayerValidTarget(PlayerControllerB? player, bool requireSameEnvironment = false)
    {
        if (player == null || !player.isPlayerControlled || player.isPlayerDead) return false;
        if (Masked == null) return false;

        if (requireSameEnvironment)
        {
            bool playerInside = player.isInsideFactory;
            bool mimicInside  = !Masked.isOutside;
            return playerInside == mimicInside;
        }

        return true;
    }

    private bool HasLineOfSight(PlayerControllerB player)
    {
        if (player == null || Masked == null) return false;
        if (MaskedScrapManager.IsPositionUnderShip(transform.position)) return false;
        Vector3 eyePos = transform.position + Vector3.up * 1.5f;
        Vector3 playerPos = player.transform.position + Vector3.up * 1.5f;
        return !Physics.Linecast(eyePos, playerPos, StartOfRound.Instance.collidersAndRoomMaskAndDefault);
    }

    /// <summary>
    /// Gets the closest living controllable player.
    /// Prefers players in the same environment (interior vs exterior),
    /// but seamlessly falls back to players in the other environment so mimics
    /// track crewmates and follow them through facility doors.
    /// </summary>
    private PlayerControllerB? GetClosestLivingPlayer(out float closestDistance, bool requireSameEnvironment = false)
    {
        closestDistance = float.MaxValue;
        PlayerControllerB? closest = null;
        float unclaimedDist = float.MaxValue;
        PlayerControllerB? closestUnclaimed = null;

        var players = StartOfRound.Instance?.allPlayerScripts;
        if (players == null || Masked == null) return null;

        bool deconflictStalking = CurrentPhase != MimicPhase.AmbushStrike;

        // Pass 1: Try finding closest player in the same environment first (preferring one not already stalked by another mimic)
        foreach (var p in players)
        {
            if (!IsPlayerValidTarget(p, requireSameEnvironment: true)) continue;

            float d = Vector3.Distance(transform.position, p.transform.position);
            if (d < closestDistance) { closestDistance = d; closest = p; }
            if (deconflictStalking && !MimicHiveMind.Instance.IsPlayerStalkedByOtherMimic(this, p) && d < unclaimedDist)
            {
                unclaimedDist = d;
                closestUnclaimed = p;
            }
        }

        if (closestUnclaimed != null)
        {
            closestDistance = unclaimedDist;
            return closestUnclaimed;
        }
        if (closest != null || requireSameEnvironment) return closest;

        // Pass 2: If no living players in same environment, find closest living player anywhere on moon
        closestDistance = float.MaxValue;
        unclaimedDist = float.MaxValue;
        foreach (var p in players)
        {
            if (!IsPlayerValidTarget(p, requireSameEnvironment: false)) continue;

            float d = Vector3.Distance(transform.position, p.transform.position);
            if (d < closestDistance) { closestDistance = d; closest = p; }
            if (deconflictStalking && !MimicHiveMind.Instance.IsPlayerStalkedByOtherMimic(this, p) && d < unclaimedDist)
            {
                unclaimedDist = d;
                closestUnclaimed = p;
            }
        }

        if (closestUnclaimed != null)
        {
            closestDistance = unclaimedDist;
            return closestUnclaimed;
        }
        return closest;
    }

    private void WanderToRandomNode()
    {
        if (Masked == null) return;
        var nodes = Masked.isOutside
            ? RoundManager.Instance?.outsideAINodes
            : RoundManager.Instance?.insideAINodes;

        if (nodes != null && nodes.Length > 0)
        {
            var nearby = nodes.Where(n => Vector3.Distance(n.transform.position, transform.position) < 35f).ToList();
            var target = (nearby.Count > 0 ? nearby[UnityEngine.Random.Range(0, nearby.Count)] : nodes[UnityEngine.Random.Range(0, nodes.Length)]).transform.position;
            Masked.SetDestinationToPosition(target);
        }
    }

    private void FindFleeDestination()
    {
        if (Masked == null) return;

        if (Masked.isOutside)
        {
            var outDoor = MaskedScrapManager.FindDoor(wantEntranceToBuilding: true);
            if (outDoor != null)
            {
                Masked.SetDestinationToPosition(MaskedScrapManager.GetDoorPosition(outDoor));
                return;
            }
        }

        var nodes = Masked.isOutside
            ? RoundManager.Instance?.outsideAINodes
            : RoundManager.Instance?.insideAINodes;

        if (nodes == null || nodes.Length == 0) return;

        Vector3 playerPos = TargetPlayer != null ? TargetPlayer.transform.position : transform.position;
        Vector3 fleeNode = nodes
            .OrderByDescending(n => Vector3.Distance(n.transform.position, playerPos))
            .First().transform.position;

        Masked.SetDestinationToPosition(fleeNode);
    }

    /// <summary>
    /// Shifts the mimic's identity to a different player in the lobby when returning to undercover mode.
    /// Clones the new player's MoreCompany cosmetics, changes suit, updates voice emitter, and cleans disguise.
    /// </summary>
    public void ReDisguiseAsNewPlayer()
    {
        if (Masked == null) return;

        var allPlayers = StartOfRound.Instance?.allPlayerScripts;
        if (allPlayers == null || allPlayers.Length == 0) return;

        // Include both living and dead teammates
        var candidates = allPlayers
            .Where(p => p != null && (p.isPlayerControlled || p.isPlayerDead || p == StartOfRound.Instance?.localPlayerController) && p.playerSteamId != 0)
            .ToList();

        if (candidates.Count == 0) return;

        ulong currentId = _voiceEmitter != null ? _voiceEmitter.ImpersonatedSteamId : 0;
        var takenByOthers = MimicHiveMind.Instance.GetCurrentlyImpersonatedSteamIds(this);

        // Prefer players not currently impersonated by another mimic AND different from our previous disguise
        var untakenDifferent = candidates.Where(p => p.playerSteamId != currentId && !takenByOthers.Contains(p.playerSteamId)).ToList();
        var untakenAny = candidates.Where(p => !takenByOthers.Contains(p.playerSteamId)).ToList();
        var differentPlayers = candidates.Where(p => p.playerSteamId != currentId).ToList();

        var pool = untakenDifferent.Count > 0
            ? untakenDifferent
            : (untakenAny.Count > 0 ? untakenAny : (differentPlayers.Count > 0 ? differentPlayers : candidates));
        var withClips = pool.Where(p => ClipVault.Instance.GetClipCountForPlayer(p.playerSteamId) > 0).ToList();

        PlayerControllerB chosenPlayer = withClips.Count > 0
            ? withClips[UnityEngine.Random.Range(0, withClips.Count)]
            : pool[UnityEngine.Random.Range(0, pool.Count)];

        PhoneyPlugin.Logger.LogInfo(
            $"[Disguise] '{Masked.gameObject.name}' shifting disguise to player: '{chosenPlayer.playerUsername}' (SteamID {chosenPlayer.playerSteamId}, Dead={chosenPlayer.isPlayerDead}, Suit {chosenPlayer.currentSuitID}, Clips={ClipVault.Instance.GetClipCountForPlayer(chosenPlayer.playerSteamId)})!");

        // 1. Update mimickingPlayer reference & suit
        Masked.mimickingPlayer = chosenPlayer;
        Masked.SetSuit(chosenPlayer.currentSuitID);

        // 2. Clone new MoreCompany cosmetics
        MoreCompanyCompat.CopyCosmetics(chosenPlayer, Masked);

        // 3. Shift voice emitter identity to new player
        _voiceEmitter?.SetImpersonatedPlayer(chosenPlayer);

        // 4. Reset bloody transformation & disguise state
        _bloodyReveal?.ResetDisguise();

        // 5. Reset greeting state so the mimic introduces its new identity
        _hasGreetedPlayer = false;
        _greetingResetTime = 0f;

        // 6. Refresh equipment to mirror the newly mimicked player (or dead teammate)
        MaskedHeldItemManager.RefreshPlayerEquipment(Masked, chosenPlayer);

        // 7. Sync new disguise to all clients
        Phoney.Network.PhoneyNetworkManager.Instance.BroadcastImpersonation(Masked, chosenPlayer.playerSteamId);
    }

    public void StartFriendlyCrouch()
    {
        if (!_performingCrouch && Time.time > _crouchCooldownTime)
        {
            StartCoroutine(FriendlyCrouchGreeting());
        }
    }

    private IEnumerator FriendlyCrouchGreeting()
    {
        _performingCrouch = true;
        _crouchCooldownTime = Time.time + 15f;

        bool isServer = NetworkManager.Singleton?.IsServer == true || NetworkManager.Singleton?.IsHost == true;

        for (int i = 0; i < 2; i++)
        {
            if (Masked == null) break;
            if (isServer) { Masked.crouching = true; Masked.SetCrouchingClientRpc(true); }
            yield return new WaitForSeconds(0.28f);
            if (Masked == null) break;
            if (isServer) { Masked.crouching = false; Masked.SetCrouchingClientRpc(false); }
            yield return new WaitForSeconds(0.28f);
        }

        _performingCrouch = false;
    }

    private IEnumerator HumanPickUpScrapRoutine(GrabbableObject scrap)
    {
        _isPickingUpScrap = true;
        NavMeshUtil.SafeSetStopped(Masked?.agent, true);
        NavMeshUtil.SafeSetVelocity(Masked?.agent, Vector3.zero);

        // Hide held tool before bending down to pick up scrap
        var scrapHolder = GetComponent<MaskedHeldItemHolder>();
        scrapHolder?.SetHeldToolActive(false);

        // Smoothly face scrap directly
        Vector3 dir = (scrap.transform.position - transform.position).normalized;
        dir.y = 0;
        if (dir != Vector3.zero)
            transform.rotation = Quaternion.LookRotation(dir);


        bool isServer = NetworkManager.Singleton?.IsServer == true || NetworkManager.Singleton?.IsHost == true;
        if (isServer && Masked != null)
        {
            Masked.crouching = true;
            Masked.SetCrouchingClientRpc(true);
        }

        // Bend down to reach item on the floor
        yield return new WaitForSeconds(0.42f);

        bool pickedUp = _scrapManager != null && _scrapManager.PickUpRealScrap(scrap);

        // Brief pause to grasp and secure the item
        yield return new WaitForSeconds(0.18f);

        if (isServer && Masked != null)
        {
            Masked.crouching = false;
            Masked.SetCrouchingClientRpc(false);
        }
        NavMeshUtil.SafeSetStopped(Masked?.agent, false);

        // 35% chance to drop ambient chatter upon discovering and picking up scrap
        if (UnityEngine.Random.value < 0.35f && _voiceEmitter != null && _voiceEmitter.CanSpeak)
        {
            var clip = ClipVault.Instance.FindProactiveClip(_voiceEmitter.ImpersonatedSteamId);
            if (clip != null)
            {
                ClipVault.Instance.RecordClipPlayed(clip);
                PhoneyNetworkManager.Instance.SyncAndPlayClip(Masked!, _voiceEmitter, clip, 0.2f);
            }
        }

        if (pickedUp)
        {
            // If the mimic has inventory room to carry more items, check if another piece of scrap is nearby!
            if (_scrapManager != null && _scrapManager.CanPickUpMoreScrap())
            {
                var nextScrap = _scrapManager.FindNearbyReachableScrap(14f, forceScan: true);
                if (nextScrap != null)
                {
                    PhoneyPlugin.Logger.LogInfo(
                        $"[DeceptiveAI] '{Masked!.gameObject.name}' has inventory room ({_scrapManager.CarriedCount}/{PhoneyPlugin.MaxCarriedScrapCount.Value}) and spotted nearby scrap '{nextScrap.itemProperties?.itemName}' — picking it up too!");
                    _targetScrap = nextScrap;
                    SetSubState(UndercoverSubState.ApproachingScrap, $"Spotted next nearby scrap '{nextScrap.itemProperties?.itemName}' for multi-carry ({_scrapManager.CarriedCount}/{PhoneyPlugin.MaxCarriedScrapCount.Value})");
                    SetDestinationSafe(nextScrap.transform.position);
                    _isPickingUpScrap = false;
                    yield break;
                }
            }

            if (Masked!.isOutside)
            {
                // Already outside when picking up scrap!
                // Real players only haul to ship late in the day (after 3:30 PM, normalizedTimeOfDay >= 0.55f)
                bool isLateInDay = IsLateInExpeditionDay();
                float shipChance = isLateInDay ? Mathf.Clamp(PhoneyPlugin.HaulToShipChance.Value, 0.05f, 0.18f) : 0f;
                float outRoll = UnityEngine.Random.value;
                if (isLateInDay && outRoll < shipChance)
                {
                    _deliveryPlan = ScrapDeliveryPlan.HaulToShip;
                    _scrapDropTarget = StartOfRound.Instance?.shipDoorAudioSource != null
                        ? StartOfRound.Instance.shipDoorAudioSource.transform.position
                        : transform.position;
                }
                else if (outRoll < shipChance + 0.55f)
                {
                    _deliveryPlan = ScrapDeliveryPlan.DropAtOutsideDoor;
                    var outDoor = MaskedScrapManager.FindDoor(wantEntranceToBuilding: true);
                    _scrapDropTarget = MaskedScrapManager.GetOutsideDoorDropPosition(outDoor);
                    if (_scrapDropTarget == Vector3.zero)
                    {
                        _scrapDropTarget = transform.position + transform.forward * 1.2f;
                    }
                }
                else
                {
                    _deliveryPlan = ScrapDeliveryPlan.DisruptRandomDrop;
                    _scrapDropTarget = PickRandomDisruptNode();
                }

                SetSubState(UndercoverSubState.HaulingScrapToEntrance, $"Picked up scrap outside, hauling via {_deliveryPlan}");
                SetDestinationSafe(_scrapDropTarget);
                PhoneyPlugin.Logger.LogInfo($"[DeceptiveAI] '{Masked.gameObject.name}' picked up scrap outside! Hauling via {_deliveryPlan}.");
            }
            else
            {
                // Inside facility:
                // If inventory is full (can't carry more) or holding a two-handed item, real players haul outside!
                // Otherwise roll HaulLootOutsideChance (~15% default).
                bool inventoryFull = _scrapManager != null && !_scrapManager.CanPickUpMoreScrap();
                bool twoHanded = _scrapManager != null && _scrapManager.IsHoldingTwoHanded;
                float haulChance = (inventoryFull || twoHanded) ? 1.0f : Mathf.Clamp01(PhoneyPlugin.HaulLootOutsideChance.Value);

                if (UnityEngine.Random.value < haulChance)
                {
                    if (IsMineshaftDungeon() && !IsOnMineshaftUpperFloor())
                    {
                        var elev = GetMineshaftElevator();
                        if (elev != null)
                        {
                            _scrapDropTarget = elev.elevatorBottomPoint != null ? elev.elevatorBottomPoint.position : elev.transform.position;
                        }
                        else
                        {
                            var interiorDoor = MaskedScrapManager.FindDoor(wantEntranceToBuilding: false);
                            _scrapDropTarget = interiorDoor != null 
                                ? MaskedScrapManager.GetDoorNavPosition(interiorDoor) 
                                : _scrapManager!.GetEntranceDropPosition();
                        }

                        SetSubState(UndercoverSubState.HaulingScrapToEntrance, $"Picked up scrap in bottom Mineshaft (full={inventoryFull}, twoHanded={twoHanded}), hauling to elevator");
                        SetDestinationSafe(_scrapDropTarget);
                        PhoneyPlugin.Logger.LogInfo($"[DeceptiveAI] '{Masked.gameObject.name}' hauling scrap to Mineshaft elevator! (invFull={inventoryFull}, twoHanded={twoHanded}, rollChance={haulChance:P0})");
                    }
                    else
                    {
                        var interiorDoor = MaskedScrapManager.FindDoor(wantEntranceToBuilding: false);
                        _scrapDropTarget = interiorDoor != null 
                            ? MaskedScrapManager.GetDoorNavPosition(interiorDoor) 
                            : _scrapManager!.GetEntranceDropPosition();

                        SetSubState(UndercoverSubState.HaulingScrapToEntrance, $"Picked up scrap inside (full={inventoryFull}, twoHanded={twoHanded}), hauling to exit door");
                        SetDestinationSafe(_scrapDropTarget);
                        PhoneyPlugin.Logger.LogInfo($"[DeceptiveAI] '{Masked.gameObject.name}' hauling scrap to entrance door! (invFull={inventoryFull}, twoHanded={twoHanded}, rollChance={haulChance:P0})");
                    }
                }
                else
                {
                    SetSubState(UndercoverSubState.SearchingRooms, "Picked up scrap inside, continuing to search/hang around crewmate");
                    PickRoomNearPlayer(TargetPlayer);
                    SetDestinationSafe(_currentRoomTarget);
                    PhoneyPlugin.Logger.LogInfo($"[DeceptiveAI] '{Masked.gameObject.name}' picked up scrap inside — keeping it in inventory and sticking with crewmate!");
                }
            }
        }
        else
        {
            SetSubState(UndercoverSubState.SearchingRooms, "Scrap pickup failed");
            PickRoomNearPlayer(TargetPlayer);
            SetDestinationSafe(_currentRoomTarget);
        }

        _isPickingUpScrap = false;
    }

    private void SetGlow(bool on)
    {
        if (Masked?.maskEyesGlowLight != null)
            Masked.maskEyesGlowLight.enabled = on;

        if (Masked?.maskEyesGlow != null)
            foreach (var r in Masked.maskEyesGlow)
                if (r != null) r.enabled = on;
    }

    // ─── Multi-Mimic Hive-Mind Cooperation ────────────────────────────────────

    /// <summary>
    /// Broadcasts any living crewmates currently in direct line-of-sight to the MimicHiveMind
    /// so partner mimics can track player positions and coordinate pursuits.
    /// </summary>
    private void ShareVisiblePlayerSightings()
    {
        if (Masked == null || Masked.isEnemyDead) return;
        var allPlayers = StartOfRound.Instance?.allPlayerScripts;
        if (allPlayers == null) return;

        bool mimicOnUpper = IsMineshaftDungeon() && !Masked.isOutside && IsOnMineshaftUpperFloor();
        foreach (var p in allPlayers)
        {
            if (p == null || !p.isPlayerControlled || p.isPlayerDead) continue;
            if (!IsSameEnvironment(p)) continue;

            float d = Vector3.Distance(transform.position, p.transform.position);
            if (d <= 28.0f && HasLineOfSight(p))
            {
                bool playerOnUpper = IsMineshaftDungeon() && p.isInsideFactory ? mimicOnUpper : false;
                var elev = GetMineshaftElevator();
                if (IsMineshaftDungeon() && p.isInsideFactory && elev != null && elev.elevatorBottomPoint != null)
                {
                    playerOnUpper = p.transform.position.y > (elev.elevatorBottomPoint.position.y + 25f);
                }
                MimicHiveMind.Instance.ReportPlayerSighting(this, p, playerOnUpper);
            }
        }
    }

    /// <summary>
    /// Invoked by MimicHiveMind when another mimic on the map initiates an AmbushStrike or is exposed.
    /// Nearby mimics launch a coordinated pincer ambush; distant mimics heighten their paranoia hostility.
    /// </summary>
    public void OnAllyMimicLaunchedAmbush(PhoneyDeceptiveAI initiator, PlayerControllerB? primaryTarget, string reason)
    {
        if (Masked == null || Masked.isEnemyDead) return;
        if (CurrentPhase == MimicPhase.AmbushStrike) return;

        bool sameEnvAsInitiator = initiator.Masked != null && initiator.Masked.isOutside == Masked.isOutside;
        float distToInitiator = Vector3.Distance(transform.position, initiator.transform.position);
        float distToTarget = primaryTarget != null ? Vector3.Distance(transform.position, primaryTarget.transform.position) : float.MaxValue;

        if (sameEnvAsInitiator && (distToInitiator <= 24.0f || distToTarget <= 24.0f))
        {
            var localTarget = GetClosestLivingPlayer(out float localDist, requireSameEnvironment: true) ?? primaryTarget;
            if (localTarget != null && (_isHostilePrimed || localDist <= 18.0f))
            {
                PhoneyPlugin.Logger.LogInfo(
                    $"[HiveMind] '{Masked.gameObject.name}' joining COORDINATED PINCER AMBUSH with '{initiator.Masked?.gameObject.name}' against '{localTarget.playerUsername}' (dist={localDist:F1}m, trigger='{reason}')!");
                TriggerInstantAmbush(localTarget);
                return;
            }
        }

        // Distant ally mimic: escalate paranoia hostility and pull next paranoia check closer
        float oldChance = _hostilityChance;
        _hostilityChance = Mathf.Clamp01(_hostilityChance + 0.20f);
        if (_nextParanoiaCheckTime > Time.time + 10.0f)
        {
            _nextParanoiaCheckTime = Time.time + UnityEngine.Random.Range(6.0f, 12.0f);
        }
        PhoneyPlugin.Logger.LogInfo(
            $"[HiveMind] '{Masked.gameObject.name}' sensed ally '{initiator.Masked?.gameObject.name}' attack ({reason}). Hostility paranoia escalated {oldChance:P0} -> {_hostilityChance:P0}!");
    }

    private void OnDestroy()
    {
        MimicHiveMind.Instance.Unregister(this);
        try
        {
            if (Masked?.agent != null && Masked.agent.isOnOffMeshLink)
            {
                Masked.agent.CompleteOffMeshLink();
            }
        }
        catch { }
    }
}
