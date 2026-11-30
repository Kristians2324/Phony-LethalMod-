using GameNetcodeStuff;
using HarmonyLib;
using Phoney.Audio;

namespace Phoney.Patches;

[HarmonyPatch(typeof(PlayerControllerB))]
public class VoiceChatPatch
{
    [HarmonyPatch("Update")]
    [HarmonyPostfix]
    private static void UpdatePostfix(PlayerControllerB __instance)
    {
        if (__instance == null || !__instance.isPlayerControlled) return;

        // Try subscribing to Dissonance local mic capture if not already subscribed
        AudioCaptureManager.Instance.TrySubscribeToDissonance();

        // Ensure voice audio listener is bound once currentVoiceChatAudioSource is ready (for remote players)
        if (__instance.currentVoiceChatAudioSource != null)
        {
            AudioCaptureManager.Instance.BindPlayerVoice(__instance);
        }

        // Hide floating username billboards above players' heads so players cannot meta-check mimics by hovering their crosshair
        if (PhoneyPlugin.EnableMimicAI.Value && PhoneyPlugin.HidePlayerNameBillboards.Value)
        {
            if (__instance.usernameAlpha != null && __instance.usernameAlpha.alpha > 0f)
            {
                __instance.usernameAlpha.alpha = 0f;
            }
            if (__instance.usernameCanvas != null && __instance.usernameCanvas.gameObject.activeSelf)
            {
                __instance.usernameCanvas.gameObject.SetActive(false);
            }
            if (__instance.usernameBillboardText != null && __instance.usernameBillboardText.enabled)
            {
                __instance.usernameBillboardText.enabled = false;
            }
        }
    }

    [HarmonyPatch("ShowNameBillboard")]
    [HarmonyPrefix]
    private static bool ShowNameBillboardPrefix(PlayerControllerB __instance)
    {
        if (!PhoneyPlugin.EnableMimicAI.Value || !PhoneyPlugin.HidePlayerNameBillboards.Value)
        {
            return true;
        }

        if (__instance != null)
        {
            if (__instance.usernameAlpha != null)
            {
                __instance.usernameAlpha.alpha = 0f;
            }
            if (__instance.usernameCanvas != null && __instance.usernameCanvas.gameObject.activeSelf)
            {
                __instance.usernameCanvas.gameObject.SetActive(false);
            }
            if (__instance.usernameBillboardText != null && __instance.usernameBillboardText.enabled)
            {
                __instance.usernameBillboardText.enabled = false;
            }
        }

        return false;
    }
}
