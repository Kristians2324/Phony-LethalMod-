using System;
using System.Collections.Generic;
using System.Linq;
using GameNetcodeStuff;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;
using Phoney.Audio;
using Phoney.Compat;
using Phoney.Vault;
using Phoney.AI;

namespace Phoney.Network;

/// <summary>
/// Handles clip-audio streaming and state synchronization across the lobby so all players
/// hear the exact same Masked voice line in sync—even if their local ClipVault doesn't have it.
/// </summary>
public class PhoneyNetworkManager
{
    private static PhoneyNetworkManager? _instance;
    public static PhoneyNetworkManager Instance => _instance ??= new PhoneyNetworkManager();

    private const string MessageName = "Phoney_VoiceSync_v1";
    private const string VoiceChunkMessageName = "Phoney_VoiceChunk_v1";
    private const string VoiceSyncV2MessageName = "Phoney_VoiceSync_v2";
    private const string ImpersonateSyncMessageName = "Phoney_ImpersonateSync_v1";
    private const string ItemGrabMessageName = "Phoney_ItemGrabSync_v1";
    private const string ItemDropMessageName = "Phoney_ItemDropSync_v1";
    private const string ItemValueMessageName = "Phoney_ItemValueSync_v1";
    private const string DemonicSyncMessageName = "Phoney_DemonicSync_v1";
    private const string DoorSyncMessageName = "Phoney_DoorSync_v1";
    private const string ItemCycleMessageName = "Phoney_ItemCycleSync_v1";
    private const string LadderSyncMessageName = "Phoney_LadderSync_v1";

    private const int MaxChunkBytes = 900;
    private const int MaxStreamedAudioBytes = 16000 * 10; // up to 10s @ 16kHz 8-bit mu-law
    private const int MaxCachedHostClips = 60;
    private const int MaxCachedClientClips = 40;

    private CustomMessagingManager? _registeredManager;
    private NetworkManager? _hookedNetworkManager;

    private uint _nextHostClipNetId = 1;
    private readonly Dictionary<string, uint> _hostClipIds = new();
    private readonly Dictionary<uint, byte[]> _encodedHostClips = new();
    private readonly Queue<uint> _encodedHostOrder = new();
    private readonly HashSet<(ulong ClientId, uint ClipNetId)> _clientsWithClip = new();

    private sealed class IncomingAudioBuffer
    {
        public byte[] Data = Array.Empty<byte>();
        public int BytesReceived;
        public ulong SpeakerSteamId;
    }

    private sealed class PendingVoicePlay
    {
        public ulong EnemyNetId;
        public ulong SpeakerSteamId;
        public bool IsDemonic;
        public float HesitationDelay;
        public float ReceivedTime;
        public string Transcript = string.Empty;
    }

    private readonly Dictionary<uint, RecordedClip> _clientClipCache = new();
    private readonly Queue<uint> _clientClipOrder = new();
    private readonly Dictionary<uint, IncomingAudioBuffer> _incomingBuffers = new();
    private readonly Dictionary<uint, PendingVoicePlay> _pendingPlays = new();
    private readonly Dictionary<ulong, ulong> _pendingImpersonations = new();

    // ─── Registration ───────────────────────────────────────────────────────

    public void TryRegisterHandlers()
    {
        var nm = NetworkManager.Singleton;
        if (nm == null || nm.CustomMessagingManager == null) return;
        if (ReferenceEquals(_registeredManager, nm.CustomMessagingManager)) return;

        var cmm = nm.CustomMessagingManager;
        cmm.RegisterNamedMessageHandler(MessageName, OnReceiveSyncMessage);
        cmm.RegisterNamedMessageHandler(VoiceChunkMessageName, OnReceiveVoiceChunk);
        cmm.RegisterNamedMessageHandler(VoiceSyncV2MessageName, OnReceiveSyncMessageV2);
        cmm.RegisterNamedMessageHandler(ImpersonateSyncMessageName, OnReceiveImpersonateSync);
        cmm.RegisterNamedMessageHandler(ItemGrabMessageName, OnReceiveItemGrabMessage);
        cmm.RegisterNamedMessageHandler(ItemDropMessageName, OnReceiveItemDropMessage);
        cmm.RegisterNamedMessageHandler(ItemValueMessageName, OnReceiveItemValueMessage);
        cmm.RegisterNamedMessageHandler(DemonicSyncMessageName, OnReceiveDemonicSyncMessage);
        cmm.RegisterNamedMessageHandler(DoorSyncMessageName, OnReceiveDoorSyncMessage);
        cmm.RegisterNamedMessageHandler(ItemCycleMessageName, OnReceiveItemCycleMessage);
        cmm.RegisterNamedMessageHandler(LadderSyncMessageName, OnReceiveLadderSyncMessage);

        if (!ReferenceEquals(_hookedNetworkManager, nm))
        {
            if (_hookedNetworkManager != null)
                _hookedNetworkManager.OnClientDisconnectCallback -= OnClientDisconnected;
            nm.OnClientDisconnectCallback += OnClientDisconnected;
            _hookedNetworkManager = nm;
        }

        _registeredManager = cmm;
        PhoneyPlugin.Logger.LogInfo("[Network] Registered Phoney network message handlers (audio-stream + impersonation + scrap + demonic + door + ladder sync).");
    }

    private void OnClientDisconnected(ulong clientId)
    {
        _clientsWithClip.RemoveWhere(entry => entry.ClientId == clientId);
    }

    public void ClearPendingTransfers()
    {
        _incomingBuffers.Clear();
        _pendingPlays.Clear();
        _pendingImpersonations.Clear();
    }

    public void ResetOnDisconnect()
    {
        Unregister();
        _hostClipIds.Clear();
        _encodedHostClips.Clear();
        _encodedHostOrder.Clear();
        _clientsWithClip.Clear();
        _nextHostClipNetId = 1;

        foreach (var clip in _clientClipCache.Values)
        {
            clip.DisposeClip();
        }
        _clientClipCache.Clear();
        _clientClipOrder.Clear();
        _incomingBuffers.Clear();
        _pendingPlays.Clear();
        _pendingImpersonations.Clear();
    }

    public void Unregister()
    {
        if (_hookedNetworkManager != null)
        {
            _hookedNetworkManager.OnClientDisconnectCallback -= OnClientDisconnected;
            _hookedNetworkManager = null;
        }

        if (_registeredManager != null)
        {
            try
            {
                _registeredManager.UnregisterNamedMessageHandler(MessageName);
                _registeredManager.UnregisterNamedMessageHandler(VoiceChunkMessageName);
                _registeredManager.UnregisterNamedMessageHandler(VoiceSyncV2MessageName);
                _registeredManager.UnregisterNamedMessageHandler(ImpersonateSyncMessageName);
                _registeredManager.UnregisterNamedMessageHandler(ItemGrabMessageName);
                _registeredManager.UnregisterNamedMessageHandler(ItemDropMessageName);
                _registeredManager.UnregisterNamedMessageHandler(ItemValueMessageName);
                _registeredManager.UnregisterNamedMessageHandler(DemonicSyncMessageName);
                _registeredManager.UnregisterNamedMessageHandler(DoorSyncMessageName);
                _registeredManager.UnregisterNamedMessageHandler(ItemCycleMessageName);
                _registeredManager.UnregisterNamedMessageHandler(LadderSyncMessageName);
            }
            catch { }
        }
        _registeredManager = null;
    }

    // ─── Sending (Host only) ─────────────────────────────────────────────────

    /// <summary>
    /// Called by the host when the AI selects a clip to play on a Masked enemy.
    /// Plays locally on the host AND streams/triggers the exact clip audio to all remote clients.
    /// </summary>
    public void SyncAndPlayClip(MaskedPlayerEnemy enemy, PhoneyVoiceEmitter emitter, RecordedClip clip, float hesitationDelay)
    {
        var nm = NetworkManager.Singleton;
        if (nm == null) return;

        // ── 1. Play locally on host ──────────────────────────────────────────
        emitter.StartCoroutine(emitter.PlayClipRoutine(clip, hesitationDelay, fromNetwork: false));

        // ── 2. Stream/trigger to remote clients only (never loop back to host)
        if ((!nm.IsServer && !nm.IsHost) || nm.CustomMessagingManager == null) return;
        if (enemy.NetworkObject == null) return;

        var remoteClients = new List<ulong>();
        foreach (ulong cid in nm.ConnectedClientsIds)
        {
            if (cid != nm.LocalClientId) remoteClients.Add(cid);
        }
        if (remoteClients.Count == 0) return;

        var cmm = nm.CustomMessagingManager;
        uint clipNetId = GetOrEncodeHostClip(clip, out byte[] encodedAudio);

        ulong enemyNetId = enemy.NetworkObject.NetworkObjectId;
        ulong speakerSteamId = clip.PlayerSteamId;
        float clipTimestamp = clip.RecordedTimestamp;
        byte intentByte = (byte)clip.Intent;
        bool isDemonic = emitter.IsDemonicMode;
        string transcript = clip.Transcript ?? string.Empty;
        if (transcript.Length > 120) transcript = transcript.Substring(0, 120);

        foreach (ulong clientId in remoteClients)
        {
            if (encodedAudio.Length > 0 && !_clientsWithClip.Contains((clientId, clipNetId)))
            {
                SendAudioChunksToClient(cmm, clientId, clipNetId, speakerSteamId, encodedAudio);
                _clientsWithClip.Add((clientId, clipNetId));
            }

            using var writer = new FastBufferWriter(256, Allocator.Temp);
            writer.WriteValueSafe(enemyNetId);
            writer.WriteValueSafe(clipNetId);
            writer.WriteValueSafe(speakerSteamId);
            writer.WriteValueSafe(clipTimestamp);
            writer.WriteValueSafe(intentByte);
            writer.WriteValueSafe(isDemonic);
            writer.WriteValueSafe(hesitationDelay);
            writer.WriteValueSafe(transcript);

            cmm.SendNamedMessage(VoiceSyncV2MessageName, clientId, writer, NetworkDelivery.ReliableSequenced);
        }

        PhoneyPlugin.Logger.LogDebug($"[Network] Broadcasted voice-sync v2 to {remoteClients.Count} client(s): enemy={enemyNetId} clipNetId={clipNetId} bytes={encodedAudio.Length} speaker={speakerSteamId} demonic={isDemonic}");
    }

    private uint GetOrEncodeHostClip(RecordedClip clip, out byte[] encodedAudio)
    {
        if (_hostClipIds.TryGetValue(clip.ClipId, out uint existingId) &&
            _encodedHostClips.TryGetValue(existingId, out var existingBytes))
        {
            encodedAudio = existingBytes;
            return existingId;
        }

        uint newId = _nextHostClipNetId++;
        byte[] muLaw = WavUtility.EncodeMuLaw16k(clip.AudioSamples, clip.SampleRate, clip.Channels);
        if (muLaw.Length > MaxStreamedAudioBytes)
        {
            byte[] trimmed = new byte[MaxStreamedAudioBytes];
            Buffer.BlockCopy(muLaw, 0, trimmed, 0, MaxStreamedAudioBytes);
            muLaw = trimmed;
        }

        _hostClipIds[clip.ClipId] = newId;
        _encodedHostClips[newId] = muLaw;
        _encodedHostOrder.Enqueue(newId);

        while (_encodedHostOrder.Count > MaxCachedHostClips)
        {
            uint oldId = _encodedHostOrder.Dequeue();
            _encodedHostClips.Remove(oldId);
            _clientsWithClip.RemoveWhere(entry => entry.ClipNetId == oldId);
            string? keyToRemove = _hostClipIds.FirstOrDefault(kv => kv.Value == oldId).Key;
            if (keyToRemove != null) _hostClipIds.Remove(keyToRemove);
        }

        encodedAudio = muLaw;
        return newId;
    }

    private static void SendAudioChunksToClient(
        CustomMessagingManager cmm,
        ulong clientId,
        uint clipNetId,
        ulong speakerSteamId,
        byte[] encodedAudio)
    {
        int totalBytes = encodedAudio.Length;
        int offset = 0;

        while (offset < totalBytes)
        {
            int chunkLen = Math.Min(MaxChunkBytes, totalBytes - offset);
            using var writer = new FastBufferWriter(32 + chunkLen, Allocator.Temp);
            writer.WriteValueSafe(clipNetId);
            writer.WriteValueSafe(speakerSteamId);
            writer.WriteValueSafe(totalBytes);
            writer.WriteValueSafe(offset);
            writer.WriteValueSafe((ushort)chunkLen);
            for (int i = 0; i < chunkLen; i++)
            {
                writer.WriteByteSafe(encodedAudio[offset + i]);
            }

            cmm.SendNamedMessage(VoiceChunkMessageName, clientId, writer, NetworkDelivery.ReliableSequenced);
            offset += chunkLen;
        }
    }

    // ─── Receiving (Clients only) ────────────────────────────────────────────

    private void OnReceiveVoiceChunk(ulong senderClientId, FastBufferReader reader)
    {
        var nm = NetworkManager.Singleton;
        if (nm == null || nm.IsHost || nm.IsServer) return;

        const int headerSize = sizeof(uint) + sizeof(ulong) + sizeof(int) + sizeof(int) + sizeof(ushort);
        if (!reader.TryBeginRead(headerSize)) return;

        reader.ReadValueSafe(out uint clipNetId);
        reader.ReadValueSafe(out ulong speakerSteamId);
        reader.ReadValueSafe(out int totalBytes);
        reader.ReadValueSafe(out int offset);
        reader.ReadValueSafe(out ushort chunkLen);

        if (totalBytes <= 0 || totalBytes > MaxStreamedAudioBytes ||
            offset < 0 || chunkLen == 0 || offset + chunkLen > totalBytes)
        {
            return;
        }

        if (!reader.TryBeginRead(chunkLen)) return;

        if (!_incomingBuffers.TryGetValue(clipNetId, out var buf) || buf.Data.Length != totalBytes)
        {
            buf = new IncomingAudioBuffer
            {
                Data = new byte[totalBytes],
                BytesReceived = 0,
                SpeakerSteamId = speakerSteamId
            };
            _incomingBuffers[clipNetId] = buf;
        }

        for (int i = 0; i < chunkLen; i++)
        {
            reader.ReadByteSafe(out byte b);
            buf.Data[offset + i] = b;
        }
        buf.BytesReceived += chunkLen;

        if (buf.BytesReceived >= totalBytes)
        {
            _incomingBuffers.Remove(clipNetId);
            float[] samples = WavUtility.DecodeMuLaw(buf.Data);
            var decodedClip = new RecordedClip(speakerSteamId, "Crewmate", samples, 16000, 1, Time.time);
            CacheClientClip(clipNetId, decodedClip);

            if (_pendingPlays.TryGetValue(clipNetId, out var pending))
            {
                _pendingPlays.Remove(clipNetId);
                if (!string.IsNullOrEmpty(pending.Transcript))
                {
                    decodedClip.Transcript = pending.Transcript;
                }
                float remainingDelay = Mathf.Max(0f, pending.HesitationDelay - (Time.time - pending.ReceivedTime));
                PlayOnClientEmitter(pending.EnemyNetId, decodedClip, pending.IsDemonic, remainingDelay);
            }
        }
    }

    private void CacheClientClip(uint clipNetId, RecordedClip clip)
    {
        if (_clientClipCache.TryGetValue(clipNetId, out var old))
        {
            old.DisposeClip();
        }
        _clientClipCache[clipNetId] = clip;
        _clientClipOrder.Enqueue(clipNetId);

        while (_clientClipOrder.Count > MaxCachedClientClips)
        {
            uint evictId = _clientClipOrder.Dequeue();
            if (_clientClipCache.TryGetValue(evictId, out var evicted))
            {
                evicted.DisposeClip();
                _clientClipCache.Remove(evictId);
            }
        }
    }

    private void OnReceiveSyncMessageV2(ulong senderClientId, FastBufferReader reader)
    {
        var nm = NetworkManager.Singleton;
        if (nm == null || nm.IsHost || nm.IsServer) return;

        const int headerSize = sizeof(ulong) + sizeof(uint) + sizeof(ulong) + sizeof(float) + sizeof(byte) + sizeof(bool) + sizeof(float);
        if (!reader.TryBeginRead(headerSize)) return;

        reader.ReadValueSafe(out ulong enemyNetId);
        reader.ReadValueSafe(out uint clipNetId);
        reader.ReadValueSafe(out ulong speakerSteamId);
        reader.ReadValueSafe(out float clipTimestamp);
        reader.ReadValueSafe(out byte intentByte);
        reader.ReadValueSafe(out bool isDemonic);
        reader.ReadValueSafe(out float hesitationDelay);

        string transcript = string.Empty;
        if (reader.Position < reader.Length)
        {
            reader.ReadValueSafe(out transcript);
        }

        if (_clientClipCache.TryGetValue(clipNetId, out var cachedClip))
        {
            if (!string.IsNullOrEmpty(transcript) && string.IsNullOrEmpty(cachedClip.Transcript))
            {
                cachedClip.Transcript = transcript;
            }
            PlayOnClientEmitter(enemyNetId, cachedClip, isDemonic, hesitationDelay);
            return;
        }

        if (_incomingBuffers.ContainsKey(clipNetId))
        {
            _pendingPlays[clipNetId] = new PendingVoicePlay
            {
                EnemyNetId = enemyNetId,
                SpeakerSteamId = speakerSteamId,
                IsDemonic = isDemonic,
                HesitationDelay = hesitationDelay,
                ReceivedTime = Time.time,
                Transcript = transcript
            };
            return;
        }

        // Fallback if stream didn't precede trigger
        var fallbackClip = ClipVault.Instance.FindByTimestamp(speakerSteamId, clipTimestamp, (SemanticIntent)intentByte);
        if (fallbackClip != null)
        {
            PlayOnClientEmitter(enemyNetId, fallbackClip, isDemonic, hesitationDelay);
        }
        else
        {
            PhoneyPlugin.Logger.LogWarning($"[Network] Client missing streamed clip {clipNetId} and no local fallback for speaker {speakerSteamId}.");
        }
    }

    private static void PlayOnClientEmitter(ulong enemyNetId, RecordedClip clip, bool isDemonic, float delay)
    {
        var nm = NetworkManager.Singleton;
        if (nm == null) return;

        if (!nm.SpawnManager.SpawnedObjects.TryGetValue(enemyNetId, out var netObj) || netObj == null)
        {
            PhoneyPlugin.Logger.LogWarning($"[Network] Could not find NetworkObject {enemyNetId} for voice playback.");
            return;
        }

        var emitter = netObj.GetComponent<PhoneyVoiceEmitter>();
        if (emitter == null)
        {
            PhoneyPlugin.Logger.LogWarning($"[Network] NetworkObject {enemyNetId} has no PhoneyVoiceEmitter.");
            return;
        }

        emitter.StopSpeaking();
        if (isDemonic)
        {
            emitter.SetDemonicMode(true, syncToNetwork: false);
        }

        emitter.StartCoroutine(emitter.PlayClipRoutine(clip, delay, fromNetwork: true));
    }

    private void OnReceiveSyncMessage(ulong senderClientId, FastBufferReader reader)
    {
        var nm = NetworkManager.Singleton;
        if (nm == null || nm.IsHost || nm.IsServer) return;

        const int headerSize = sizeof(ulong) + sizeof(ulong) + sizeof(float) + sizeof(byte);
        if (!reader.TryBeginRead(headerSize)) return;

        reader.ReadValueSafe(out ulong enemyNetId);
        reader.ReadValueSafe(out ulong speakerSteamId);
        reader.ReadValueSafe(out float clipTimestamp);
        reader.ReadValueSafe(out byte intentByte);

        bool isDemonic = false;
        if (reader.TryBeginRead(sizeof(bool)))
        {
            reader.ReadValueSafe(out isDemonic);
        }

        var intent = (SemanticIntent)intentByte;

        if (!nm.SpawnManager.SpawnedObjects.TryGetValue(enemyNetId, out var netObj) || netObj == null)
        {
            PhoneyPlugin.Logger.LogWarning($"[Network] Could not find NetworkObject {enemyNetId} for voice-sync.");
            return;
        }

        var emitter = netObj.GetComponent<PhoneyVoiceEmitter>();
        if (emitter == null) return;

        if (isDemonic)
        {
            emitter.SetDemonicMode(true, syncToNetwork: false);
        }

        var clip = ClipVault.Instance.FindByTimestamp(speakerSteamId, clipTimestamp, intent);
        if (clip == null)
        {
            PhoneyPlugin.Logger.LogWarning($"[Network] Could not find clip for speaker {speakerSteamId} near t={clipTimestamp:F2}. Skipping.");
            return;
        }

        emitter.StopSpeaking();
        emitter.StartCoroutine(emitter.PlayClipRoutine(clip, 0f, fromNetwork: true));
    }

    // ─── Impersonation Target Synchronization ────────────────────────────────

    public void BroadcastImpersonation(MaskedPlayerEnemy? enemy, ulong targetSteamId)
    {
        var nm = NetworkManager.Singleton;
        if (nm == null || nm.CustomMessagingManager == null) return;
        if (!nm.IsServer && !nm.IsHost) return;
        if (enemy == null || enemy.NetworkObject == null || targetSteamId == 0) return;

        ulong enemyNetId = enemy.NetworkObject.NetworkObjectId;
        using var writer = new FastBufferWriter(sizeof(ulong) * 2, Allocator.Temp);
        writer.WriteValueSafe(enemyNetId);
        writer.WriteValueSafe(targetSteamId);

        foreach (ulong cid in nm.ConnectedClientsIds)
        {
            if (cid != nm.LocalClientId)
            {
                nm.CustomMessagingManager.SendNamedMessage(ImpersonateSyncMessageName, cid, writer, NetworkDelivery.ReliableSequenced);
            }
        }
    }

    public bool TryConsumePendingImpersonation(ulong enemyNetId, out ulong targetSteamId)
    {
        if (_pendingImpersonations.TryGetValue(enemyNetId, out targetSteamId))
        {
            _pendingImpersonations.Remove(enemyNetId);
            return true;
        }
        return false;
    }

    private void OnReceiveImpersonateSync(ulong senderClientId, FastBufferReader reader)
    {
        var nm = NetworkManager.Singleton;
        if (nm == null || nm.IsHost || nm.IsServer) return;
        if (!reader.TryBeginRead(sizeof(ulong) * 2)) return;

        reader.ReadValueSafe(out ulong enemyNetId);
        reader.ReadValueSafe(out ulong targetSteamId);

        if (!nm.SpawnManager.SpawnedObjects.TryGetValue(enemyNetId, out var netObj) || netObj == null)
        {
            _pendingImpersonations[enemyNetId] = targetSteamId;
            return;
        }
        var masked = netObj.GetComponent<MaskedPlayerEnemy>();
        if (masked == null) return;

        var emitter = masked.GetComponent<PhoneyVoiceEmitter>();
        if (emitter == null)
        {
            // MaskedEnemyPatch.StartPostfix hasn't run yet — store pending so StartPostfix consumes it
            _pendingImpersonations[enemyNetId] = targetSteamId;
            return;
        }

        var targetPlayer = StartOfRound.Instance?.allPlayerScripts?
            .FirstOrDefault(p => p != null && p.playerSteamId == targetSteamId);
        if (targetPlayer == null) return;

        masked.mimickingPlayer = targetPlayer;
        masked.SetSuit(targetPlayer.currentSuitID);
        MoreCompanyCompat.CopyCosmetics(targetPlayer, masked);
        emitter.SetImpersonatedPlayer(targetPlayer);
        MaskedHeldItemManager.RefreshPlayerEquipment(masked, targetPlayer);

        PhoneyPlugin.Logger.LogInfo($"[Network] Synced disguise on Masked '{masked.gameObject.name}' -> '{targetPlayer.playerUsername}' ({targetSteamId}).");
    }

    // ─── Demonic Voice Synchronization ───────────────────────────────────────

    public void BroadcastDemonicMode(MaskedPlayerEnemy enemy, bool isDemonic)
    {
        var nm = NetworkManager.Singleton;
        if (nm == null || nm.CustomMessagingManager == null) return;
        if (!nm.IsServer && !nm.IsHost) return;
        if (enemy.NetworkObject == null) return;

        ulong enemyNetId = enemy.NetworkObject.NetworkObjectId;
        const int bufferSize = sizeof(ulong) + sizeof(bool);
        using var writer = new FastBufferWriter(bufferSize, Allocator.Temp);
        writer.WriteValueSafe(enemyNetId);
        writer.WriteValueSafe(isDemonic);

        foreach (ulong cid in nm.ConnectedClientsIds)
        {
            if (cid != nm.LocalClientId)
            {
                nm.CustomMessagingManager.SendNamedMessage(DemonicSyncMessageName, cid, writer, NetworkDelivery.ReliableSequenced);
            }
        }
        PhoneyPlugin.Logger.LogDebug($"[Network] Broadcasted demonic-sync: enemy={enemyNetId} demonic={isDemonic}");
    }

    private void OnReceiveDemonicSyncMessage(ulong senderClientId, FastBufferReader reader)
    {
        var nm = NetworkManager.Singleton;
        if (nm == null || nm.IsHost || nm.IsServer) return;

        const int headerSize = sizeof(ulong) + sizeof(bool);
        if (!reader.TryBeginRead(headerSize)) return;

        reader.ReadValueSafe(out ulong enemyNetId);
        reader.ReadValueSafe(out bool isDemonic);

        if (!nm.SpawnManager.SpawnedObjects.TryGetValue(enemyNetId, out var netObj) || netObj == null)
        {
            return;
        }

        var emitter = netObj.GetComponent<PhoneyVoiceEmitter>();
        if (emitter != null)
        {
            emitter.SetDemonicMode(isDemonic, syncToNetwork: false);
            PhoneyPlugin.Logger.LogInfo($"[Network] Received demonic-sync for enemy {enemyNetId}: Demonic={isDemonic}");
        }
    }

    // ─── Item Grab / Drop Synchronization ─────────────────────────────────────

    public void BroadcastItemGrab(ulong enemyNetId, ulong itemNetId)
    {
        var nm = NetworkManager.Singleton;
        if (nm == null || nm.CustomMessagingManager == null) return;
        if (!nm.IsServer && !nm.IsHost) return;

        const int bufferSize = sizeof(ulong) + sizeof(ulong);
        using var writer = new FastBufferWriter(bufferSize, Allocator.Temp);
        writer.WriteValueSafe(enemyNetId);
        writer.WriteValueSafe(itemNetId);

        nm.CustomMessagingManager.SendNamedMessageToAll(ItemGrabMessageName, writer);
        PhoneyPlugin.Logger.LogDebug($"[Network] Broadcasted item-grab: enemy={enemyNetId} item={itemNetId}");
    }

    public void BroadcastItemDrop(ulong enemyNetId, ulong itemNetId, Vector3 dropPos, bool isElevatorStaged = false)
    {
        var nm = NetworkManager.Singleton;
        if (nm == null || nm.CustomMessagingManager == null) return;
        if (!nm.IsServer && !nm.IsHost) return;

        const int bufferSize = sizeof(ulong) + sizeof(ulong) + sizeof(float) * 3 + sizeof(bool);
        using var writer = new FastBufferWriter(bufferSize, Allocator.Temp);
        writer.WriteValueSafe(enemyNetId);
        writer.WriteValueSafe(itemNetId);
        writer.WriteValueSafe(dropPos.x);
        writer.WriteValueSafe(dropPos.y);
        writer.WriteValueSafe(dropPos.z);
        writer.WriteValueSafe(isElevatorStaged);

        nm.CustomMessagingManager.SendNamedMessageToAll(ItemDropMessageName, writer);
        PhoneyPlugin.Logger.LogDebug($"[Network] Broadcasted item-drop: enemy={enemyNetId} item={itemNetId} pos={dropPos} staged={isElevatorStaged}");
    }

    private void OnReceiveItemGrabMessage(ulong senderClientId, FastBufferReader reader)
    {
        const int size = sizeof(ulong) + sizeof(ulong);
        if (!reader.TryBeginRead(size)) return;

        reader.ReadValueSafe(out ulong enemyNetId);
        reader.ReadValueSafe(out ulong itemNetId);

        var nm = NetworkManager.Singleton;
        if (nm == null) return;

        if (nm.SpawnManager.SpawnedObjects.TryGetValue(enemyNetId, out var enemyObj) &&
            nm.SpawnManager.SpawnedObjects.TryGetValue(itemNetId, out var itemObj))
        {
            var scrapManager = enemyObj.GetComponent<MaskedScrapManager>();
            var grabbable = itemObj.GetComponent<GrabbableObject>();
            if (scrapManager != null && grabbable != null)
            {
                scrapManager.ExecuteGrabLocally(grabbable);
            }
        }
    }

    private void OnReceiveItemDropMessage(ulong senderClientId, FastBufferReader reader)
    {
        const int minSize = sizeof(ulong) + sizeof(ulong) + sizeof(float) * 3;
        if (!reader.TryBeginRead(minSize)) return;

        reader.ReadValueSafe(out ulong enemyNetId);
        reader.ReadValueSafe(out ulong itemNetId);
        reader.ReadValueSafe(out float x);
        reader.ReadValueSafe(out float y);
        reader.ReadValueSafe(out float z);

        bool isElevatorStaged = false;
        if (reader.Length > minSize)
        {
            reader.ReadValueSafe(out isElevatorStaged);
        }

        var nm = NetworkManager.Singleton;
        if (nm == null) return;

        if (nm.SpawnManager.SpawnedObjects.TryGetValue(enemyNetId, out var enemyObj) &&
            nm.SpawnManager.SpawnedObjects.TryGetValue(itemNetId, out var itemObj))
        {
            var scrapManager = enemyObj.GetComponent<MaskedScrapManager>();
            var grabbable = itemObj.GetComponent<GrabbableObject>();
            if (scrapManager != null && grabbable != null)
            {
                scrapManager.ExecuteDropLocally(grabbable, new Vector3(x, y, z), isElevatorStaged);
            }
        }
    }

    public void BroadcastItemScrapValue(ulong itemNetId, int newValue)
    {
        BroadcastItemTaint(itemNetId, newValue, string.Empty);
    }

    public void BroadcastItemTaint(ulong itemNetId, int newValue, string distortedName)
    {
        var nm = NetworkManager.Singleton;
        if (nm == null || nm.CustomMessagingManager == null) return;
        if (!nm.IsServer && !nm.IsHost) return;

        const int bufferSize = 256;
        using var writer = new FastBufferWriter(bufferSize, Allocator.Temp);
        writer.WriteValueSafe(itemNetId);
        writer.WriteValueSafe(newValue);
        writer.WriteValueSafe(distortedName ?? string.Empty);

        nm.CustomMessagingManager.SendNamedMessageToAll(ItemValueMessageName, writer);
        PhoneyPlugin.Logger.LogDebug($"[Network] Broadcasted item taint update: item={itemNetId} value={newValue} name='{distortedName}'");
    }

    private void OnReceiveItemValueMessage(ulong senderClientId, FastBufferReader reader)
    {
        const int size = sizeof(ulong) + sizeof(int);
        if (!reader.TryBeginRead(size)) return;

        reader.ReadValueSafe(out ulong itemNetId);
        reader.ReadValueSafe(out int newValue);
        reader.ReadValueSafe(out string distortedName);

        var nm = NetworkManager.Singleton;
        if (nm == null) return;

        if (nm.SpawnManager.SpawnedObjects.TryGetValue(itemNetId, out var itemObj) && itemObj != null)
        {
            var grabbable = itemObj.GetComponent<GrabbableObject>();
            if (grabbable != null)
            {
                MaskedScrapManager.ApplyTaintLocally(grabbable, newValue, distortedName);
                PhoneyPlugin.Logger.LogDebug($"[Network] Received item taint update: item='{distortedName}' ({itemNetId}) -> ${newValue}");
            }
        }
    }

    public void SyncDoorInteraction(MaskedPlayerEnemy? enemy, Vector3 doorPos, bool isUsingDoor)
    {
        var nm = NetworkManager.Singleton;
        if (nm == null || nm.CustomMessagingManager == null) return;
        if (enemy == null || enemy.NetworkObject == null) return;
        if (!nm.IsServer && !nm.IsHost) return;

        ulong enemyNetId = enemy.NetworkObject.NetworkObjectId;
        const int bufferSize = sizeof(ulong) + sizeof(float) * 3 + sizeof(bool);
        using var writer = new FastBufferWriter(bufferSize, Allocator.Temp);
        writer.WriteValueSafe(enemyNetId);
        writer.WriteValueSafe(doorPos.x);
        writer.WriteValueSafe(doorPos.y);
        writer.WriteValueSafe(doorPos.z);
        writer.WriteValueSafe(isUsingDoor);

        nm.CustomMessagingManager.SendNamedMessageToAll(DoorSyncMessageName, writer);
        PhoneyPlugin.Logger.LogDebug($"[Network] Broadcasted door interaction: enemy={enemyNetId} doorPos={doorPos} usingDoor={isUsingDoor}");
    }

    private void OnReceiveDoorSyncMessage(ulong senderClientId, FastBufferReader reader)
    {
        const int size = sizeof(ulong) + sizeof(float) * 3 + sizeof(bool);
        if (!reader.TryBeginRead(size)) return;

        reader.ReadValueSafe(out ulong enemyNetId);
        reader.ReadValueSafe(out float x);
        reader.ReadValueSafe(out float y);
        reader.ReadValueSafe(out float z);
        reader.ReadValueSafe(out bool isUsingDoor);

        var nm = NetworkManager.Singleton;
        if (nm == null) return;

        if (nm.SpawnManager.SpawnedObjects.TryGetValue(enemyNetId, out var enemyObj) && enemyObj != null)
        {
            var ai = enemyObj.GetComponent<PhoneyDeceptiveAI>();
            if (ai != null)
            {
                ai.SetDoorInteraction(new Vector3(x, y, z), isUsingDoor);
            }
        }
    }

    public void BroadcastItemCycle(ulong enemyNetId)
    {
        var nm = NetworkManager.Singleton;
        if (nm == null || nm.CustomMessagingManager == null) return;
        if (!nm.IsServer && !nm.IsHost) return;

        const int bufferSize = sizeof(ulong);
        using var writer = new FastBufferWriter(bufferSize, Allocator.Temp);
        writer.WriteValueSafe(enemyNetId);

        nm.CustomMessagingManager.SendNamedMessageToAll(ItemCycleMessageName, writer);
        PhoneyPlugin.Logger.LogDebug($"[Network] Broadcasted item cycle: enemy={enemyNetId}");
    }

    private void OnReceiveItemCycleMessage(ulong senderClientId, FastBufferReader reader)
    {
        if (!reader.TryBeginRead(sizeof(ulong))) return;
        reader.ReadValueSafe(out ulong enemyNetId);

        var nm = NetworkManager.Singleton;
        if (nm == null) return;

        if (nm.SpawnManager.SpawnedObjects.TryGetValue(enemyNetId, out var enemyObj) && enemyObj != null)
        {
            var sm = enemyObj.GetComponent<MaskedScrapManager>();
            if (sm != null)
            {
                sm.CycleInventoryLocally();
            }
        }
    }

    public void BroadcastLadderSync(ulong enemyNetId, bool isClimbing, float climbDirection, float speedMultiplier)
    {
        var nm = NetworkManager.Singleton;
        if (nm == null || nm.CustomMessagingManager == null) return;
        if (!nm.IsServer && !nm.IsHost) return;

        int bufferSize = sizeof(ulong) + sizeof(bool) + sizeof(float) + sizeof(float);
        using var writer = new FastBufferWriter(bufferSize, Allocator.Temp);
        writer.WriteValueSafe(enemyNetId);
        writer.WriteValueSafe(isClimbing);
        writer.WriteValueSafe(climbDirection);
        writer.WriteValueSafe(speedMultiplier);

        nm.CustomMessagingManager.SendNamedMessageToAll(LadderSyncMessageName, writer);
        PhoneyPlugin.Logger.LogDebug($"[Network] Broadcasted ladder sync: enemy={enemyNetId}, climbing={isClimbing}, dir={climbDirection:F1}");
    }

    private void OnReceiveLadderSyncMessage(ulong senderClientId, FastBufferReader reader)
    {
        int size = sizeof(ulong) + sizeof(bool) + sizeof(float) + sizeof(float);
        if (!reader.TryBeginRead(size)) return;

        reader.ReadValueSafe(out ulong enemyNetId);
        reader.ReadValueSafe(out bool isClimbing);
        reader.ReadValueSafe(out float climbDirection);
        reader.ReadValueSafe(out float speedMultiplier);

        var nm = NetworkManager.Singleton;
        if (nm == null) return;

        if (nm.SpawnManager.SpawnedObjects.TryGetValue(enemyNetId, out var enemyObj) && enemyObj != null)
        {
            var ai = enemyObj.GetComponent<PhoneyDeceptiveAI>();
            if (ai != null)
            {
                if (isClimbing)
                {
                    ai.StartClimbingLadder(climbDirection, speedMultiplier);
                }
                else
                {
                    ai.StopClimbingLadder();
                }
            }
        }
    }
}
