using GameNetcodeStuff;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.Rendering.HighDefinition;

namespace Phoney.Furniture;

/// <summary>
/// Controls a placed scanned lamp's toggleable HDRP lights, emissive bulb/diffuser visuals,
/// switch audio, InteractTrigger tooltip, and multiplayer state sync via CustomMessagingManager.
/// </summary>
internal sealed class DeskLampController : MonoBehaviour
{
    private const string ToggleMessageName = "Phoney.LampToggle";
    private static CustomMessagingManager? _registeredManager;

    public InteractTrigger? interactTrigger;
    public Light? spotLight;
    public HDAdditionalLightData? spotHdData;
    public Light? pointLight;
    public HDAdditionalLightData? pointHdData;
    public MeshRenderer? bulbRenderer;
    public MeshRenderer? diffuserRenderer;
    public Material? emissiveOnMaterial;
    public Material? emissiveOffMaterial;
    public AudioSource? switchAudio;
    public AudioClip? switchOnClip;
    public AudioClip? switchOffClip;

    public bool IsOn { get; private set; } = true;

    private NetworkObject? _networkObject;

    private void Awake()
    {
        _networkObject = GetComponent<NetworkObject>();
        if (interactTrigger != null)
        {
            interactTrigger.onInteract.AddListener(OnPlayerInteract);
        }
        EnsureNetworkMessageHandler();
        ApplyVisualAndLightState(IsOn, playAudio: false);
    }

    private void Start()
    {
        // Re-apply in Start in case HDRP initializes light data after Awake
        ApplyVisualAndLightState(IsOn, playAudio: false);
    }

    private void OnDestroy()
    {
        if (interactTrigger != null)
        {
            interactTrigger.onInteract.RemoveListener(OnPlayerInteract);
        }
    }

    internal static void EnsureNetworkMessageHandler()
    {
        NetworkManager? nm = NetworkManager.Singleton;
        if (nm == null || !nm.IsListening || nm.CustomMessagingManager == null)
        {
            return;
        }

        if (_registeredManager == nm.CustomMessagingManager)
        {
            return;
        }

        _registeredManager = nm.CustomMessagingManager;
        _registeredManager.UnregisterNamedMessageHandler(ToggleMessageName);
        _registeredManager.RegisterNamedMessageHandler(ToggleMessageName, HandleToggleNetworkMessage);
    }

    private void OnPlayerInteract(PlayerControllerB? player)
    {
        bool newState = !IsOn;
        SetLampState(newState, playAudio: true);
        BroadcastToggleState(newState);
    }

    internal void SetLampState(bool on, bool playAudio)
    {
        IsOn = on;
        ApplyVisualAndLightState(on, playAudio);
    }

    private void ApplyVisualAndLightState(bool on, bool playAudio)
    {
        if (spotLight != null)
        {
            spotLight.enabled = on;
        }
        if (pointLight != null)
        {
            pointLight.enabled = on;
        }

        if (on)
        {
            // Keep intensity synced in HDRP lumens when re-enabled
            spotHdData?.SetIntensity(PhoneyPlugin.LampSpotLumens.Value, LightUnit.Lumen);
            pointHdData?.SetIntensity(PhoneyPlugin.LampPointLumens.Value, LightUnit.Lumen);
        }

        if (bulbRenderer != null)
        {
            bulbRenderer.sharedMaterial = on ? emissiveOnMaterial : emissiveOffMaterial;
        }
        if (diffuserRenderer != null)
        {
            diffuserRenderer.sharedMaterial = on ? emissiveOnMaterial : emissiveOffMaterial;
        }

        if (interactTrigger != null)
        {
            interactTrigger.hoverTip = on ? "Turn lamp off : [E]" : "Turn lamp on : [E]";
        }

        if (playAudio && switchAudio != null)
        {
            AudioClip? clip = on ? switchOnClip : (switchOffClip ?? switchOnClip);
            if (clip != null)
            {
                switchAudio.PlayOneShot(clip, 0.85f);
            }
        }
    }

    private void BroadcastToggleState(bool newState)
    {
        NetworkManager? nm = NetworkManager.Singleton;
        if (nm == null || !nm.IsListening || nm.CustomMessagingManager == null || _networkObject == null || !_networkObject.IsSpawned)
        {
            return;
        }

        EnsureNetworkMessageHandler();

        using var writer = new FastBufferWriter(16, Allocator.Temp);
        writer.WriteValueSafe(_networkObject.NetworkObjectId);
        writer.WriteValueSafe(newState);

        if (nm.IsServer)
        {
            foreach (ulong clientId in nm.ConnectedClientsIds)
            {
                if (clientId != nm.LocalClientId)
                {
                    nm.CustomMessagingManager.SendNamedMessage(ToggleMessageName, clientId, writer, NetworkDelivery.Reliable);
                }
            }
        }
        else
        {
            nm.CustomMessagingManager.SendNamedMessage(ToggleMessageName, NetworkManager.ServerClientId, writer, NetworkDelivery.Reliable);
        }
    }

    private static void HandleToggleNetworkMessage(ulong senderClientId, FastBufferReader reader)
    {
        NetworkManager? nm = NetworkManager.Singleton;
        if (nm == null || !nm.IsListening)
        {
            return;
        }

        reader.ReadValueSafe(out ulong netObjId);
        reader.ReadValueSafe(out bool newState);

        if (nm.SpawnManager != null && nm.SpawnManager.SpawnedObjects.TryGetValue(netObjId, out NetworkObject? netObj) && netObj != null)
        {
            DeskLampController? controller = netObj.GetComponent<DeskLampController>();
            if (controller != null)
            {
                controller.SetLampState(newState, playAudio: true);
            }
        }

        // If server received a toggle from a client, relay it to all other clients
        if (nm.IsServer && senderClientId != nm.LocalClientId && nm.CustomMessagingManager != null)
        {
            using var relay = new FastBufferWriter(16, Allocator.Temp);
            relay.WriteValueSafe(netObjId);
            relay.WriteValueSafe(newState);

            foreach (ulong clientId in nm.ConnectedClientsIds)
            {
                if (clientId != nm.LocalClientId && clientId != senderClientId)
                {
                    nm.CustomMessagingManager.SendNamedMessage(ToggleMessageName, clientId, relay, NetworkDelivery.Reliable);
                }
            }
        }
    }
}
