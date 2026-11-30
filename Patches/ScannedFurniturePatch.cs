using HarmonyLib;
using Phoney.Furniture;
using Unity.Netcode;

namespace Phoney.Patches;

[HarmonyPatch]
internal static class ScannedFurniturePatch
{
    [HarmonyPatch(typeof(GameNetworkManager), "Start")]
    [HarmonyPostfix]
    private static void GameNetworkManagerStartPostfix(GameNetworkManager __instance)
    {
        if (!FurnitureRegistry.IsActive) return;

        NetworkManager? networkManager = __instance.GetComponent<NetworkManager>() ?? NetworkManager.Singleton;
        if (networkManager == null)
        {
            PhoneyPlugin.Logger.LogError("[Furniture] NetworkManager was null in GameNetworkManager.Start!");
            return;
        }

        FurnitureRegistry.RegisterNetworkPrefabs(networkManager);
    }

    [HarmonyPatch(typeof(Terminal), "Awake")]
    [HarmonyPostfix]
    private static void TerminalAwakePostfix(Terminal __instance)
    {
        if (!FurnitureRegistry.IsActive) return;

        FurnitureRegistry.RegisterInTerminalAndShip(__instance);
        FurnitureRegistry.EnsureAlwaysInStockDecor(__instance);
        DeskLampController.EnsureNetworkMessageHandler();
    }

    [HarmonyPatch(typeof(Terminal), "RotateShipDecorSelection")]
    [HarmonyPostfix]
    private static void TerminalRotateShipDecorSelectionPostfix(Terminal __instance)
    {
        if (!FurnitureRegistry.IsActive) return;

        FurnitureRegistry.EnsureAlwaysInStockDecor(__instance);
    }

    [HarmonyPatch(typeof(Terminal), "ParsePlayerSentence")]
    [HarmonyPrefix]
    private static bool TerminalParsePlayerSentencePrefix(Terminal __instance, ref TerminalNode? __result)
    {
        if (!FurnitureRegistry.IsActive) return true;

        if (FurnitureRegistry.TryResolveTerminalInput(__instance, out TerminalNode? resolved) && resolved != null)
        {
            __result = resolved;
            return false;
        }

        return true;
    }
}
