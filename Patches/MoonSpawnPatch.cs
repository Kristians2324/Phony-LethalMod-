using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Unity.Netcode;
using UnityEngine;

namespace Phoney.Patches;

[HarmonyPatch(typeof(RoundManager))]
public class MoonSpawnPatch
{
    private static EnemyType? _cachedMaskedEnemyType;

    private sealed class LevelModState
    {
        public readonly List<SpawnableEnemyWithRarity> InjectedInside = new();
        public readonly List<SpawnableEnemyWithRarity> InjectedOutside = new();
        public readonly List<(SpawnableEnemyWithRarity Entry, int OriginalRarity)> ModifiedRarities = new();
        public readonly List<SpawnableEnemyWithRarity> StrippedInside = new();
        public readonly List<SpawnableEnemyWithRarity> StrippedOutside = new();
        public readonly List<SpawnableEnemyWithRarity> StrippedDaytime = new();
    }

    private static readonly Dictionary<int, LevelModState> _levelStates = new();

    private static LevelModState GetOrCreateState(SelectableLevel level)
    {
        int id = level.GetInstanceID();
        if (!_levelStates.TryGetValue(id, out var state))
        {
            state = new LevelModState();
            _levelStates[id] = state;
        }
        return state;
    }

    private static void RestorePriorChanges(SelectableLevel level, LevelModState state)
    {
        if (state.StrippedInside.Count > 0 && level.Enemies != null)
        {
            foreach (var entry in state.StrippedInside)
            {
                if (!level.Enemies.Contains(entry)) level.Enemies.Add(entry);
            }
            state.StrippedInside.Clear();
        }

        if (state.StrippedOutside.Count > 0 && level.OutsideEnemies != null)
        {
            foreach (var entry in state.StrippedOutside)
            {
                if (!level.OutsideEnemies.Contains(entry)) level.OutsideEnemies.Add(entry);
            }
            state.StrippedOutside.Clear();
        }

        if (state.StrippedDaytime.Count > 0 && level.DaytimeEnemies != null)
        {
            foreach (var entry in state.StrippedDaytime)
            {
                if (!level.DaytimeEnemies.Contains(entry)) level.DaytimeEnemies.Add(entry);
            }
            state.StrippedDaytime.Clear();
        }

        if (state.InjectedInside.Count > 0 && level.Enemies != null)
        {
            level.Enemies.RemoveAll(e => state.InjectedInside.Contains(e));
            state.InjectedInside.Clear();
        }

        if (state.InjectedOutside.Count > 0 && level.OutsideEnemies != null)
        {
            level.OutsideEnemies.RemoveAll(e => state.InjectedOutside.Contains(e));
            state.InjectedOutside.Clear();
        }

        if (state.ModifiedRarities.Count > 0)
        {
            foreach (var (entry, origRarity) in state.ModifiedRarities)
            {
                if (entry != null) entry.rarity = origRarity;
            }
            state.ModifiedRarities.Clear();
        }
    }

    [HarmonyPatch("LoadNewLevel")]
    [HarmonyPrefix]
    private static void LoadNewLevelPrefix(int randomSeed, SelectableLevel newLevel)
    {
        PhoneyPlugin.Logger.LogInfo("━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━");
        PhoneyPlugin.Logger.LogInfo($"[MoonSpawn] LoadNewLevel FIRED — moon: '{newLevel?.PlanetName ?? "NULL"}'");
        PhoneyPlugin.Logger.LogInfo($"[MoonSpawn] EnableCrossMoonSpawning = {PhoneyPlugin.EnableCrossMoonSpawning.Value}");
        PhoneyPlugin.Logger.LogInfo($"[MoonSpawn] MaskedOnlySpawns        = {PhoneyPlugin.MaskedOnlySpawns.Value}");
        PhoneyPlugin.Logger.LogInfo($"[MoonSpawn] MoonSpawnChance         = {PhoneyPlugin.MoonSpawnChance.Value}%");
        PhoneyPlugin.Logger.LogInfo($"[MoonSpawn] MoonSpawnRarity         = {PhoneyPlugin.MoonSpawnRarity.Value}");
        PhoneyPlugin.Logger.LogInfo($"[MoonSpawn] EnableOutsideSpawning   = {PhoneyPlugin.EnableOutsideSpawning.Value} (Rarity={PhoneyPlugin.OutsideSpawnRarity.Value})");

        if (newLevel == null)
        {
            PhoneyPlugin.Logger.LogError("[MoonSpawn] newLevel is NULL — aborting.");
            return;
        }

        if (!newLevel.spawnEnemiesAndScrap)
        {
            PhoneyPlugin.Logger.LogInfo($"[MoonSpawn] '{newLevel.PlanetName}' has spawnEnemiesAndScrap=false (Company/safe moon) — skipping spawn changes.");
            PhoneyPlugin.Logger.LogInfo("━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━");
            return;
        }

        var state = GetOrCreateState(newLevel);
        RestorePriorChanges(newLevel, state);

        // ── Step 1: Strip non-Masked enemies from ALL spawn pools (inside, outside, daytime) ──
        if (PhoneyPlugin.MaskedOnlySpawns.Value)
        {
            PhoneyPlugin.Logger.LogInfo("[MoonSpawn] MaskedOnlySpawns = true → clearing all non-Masked enemies from inside, outside, and daytime tables...");
            ClearNonMaskedEnemies(newLevel, state);
        }
        else
        {
            PhoneyPlugin.Logger.LogInfo("[MoonSpawn] MaskedOnlySpawns = false → leaving all normal monsters intact.");
        }

        // ── Step 2: Inject/balance Masked into inside & outside pools based on MoonSpawnChance ──
        if (PhoneyPlugin.EnableCrossMoonSpawning.Value)
        {
            float chance = Mathf.Clamp(PhoneyPlugin.MoonSpawnChance.Value, 0f, 100f);
            bool passesRoll = chance >= 100f
                || (chance > 0f && (new System.Random(unchecked(randomSeed + 4242)).NextDouble() * 100.0) < chance);

            if (passesRoll)
            {
                PhoneyPlugin.Logger.LogInfo("[MoonSpawn] EnableCrossMoonSpawning = true (roll passed) → injecting/balancing Masked in spawn tables...");
                InjectOrBoostMaskedEnemy(newLevel);
            }
            else
            {
                PhoneyPlugin.Logger.LogInfo($"[MoonSpawn] EnableCrossMoonSpawning = true (roll skipped at {chance:F0}% chance) → leaving moon Masked spawn vanilla.");
            }
        }
        else
        {
            PhoneyPlugin.Logger.LogInfo("[MoonSpawn] EnableCrossMoonSpawning = false → skipping inject/boost.");
        }

        PhoneyPlugin.Logger.LogInfo("━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━");
    }

    [HarmonyPatch("SpawnEnemyGameObject")]
    [HarmonyPrefix]
    private static bool SpawnEnemyGameObjectPrefix(
        RoundManager __instance,
        Vector3 spawnPosition,
        float yRot,
        int enemyNumber,
        EnemyType enemyType,
        ref NetworkObjectReference __result)
    {
        if (__instance == null || !__instance.IsServer) return true;

        bool isMasked = false;
        if (enemyType != null && enemyType.enemyName != null &&
            enemyType.enemyName.IndexOf("Masked", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            isMasked = true;
        }
        else if (enemyNumber >= 0 && __instance.currentLevel?.Enemies != null && enemyNumber < __instance.currentLevel.Enemies.Count)
        {
            var target = __instance.currentLevel.Enemies[enemyNumber]?.enemyType;
            if (target?.enemyName != null && target.enemyName.IndexOf("Masked", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                isMasked = true;
            }
        }
        else if (enemyNumber == -1 && __instance.currentLevel?.Enemies != null && __instance.currentLevel.Enemies.Count > 0)
        {
            if (PhoneyPlugin.MaskedOnlySpawns.Value)
            {
                isMasked = true;
            }
        }
        else if (enemyNumber == -3 && __instance.currentLevel?.OutsideEnemies != null && __instance.currentLevel.OutsideEnemies.Count > 0)
        {
            if (PhoneyPlugin.MaskedOnlySpawns.Value)
            {
                isMasked = true;
            }
        }

        if (isMasked)
        {
            int currentCount = UnityEngine.Object.FindObjectsOfType<MaskedPlayerEnemy>()
                .Count(m => m != null && !m.isEnemyDead);

            if (currentCount >= PhoneyPlugin.MaxMimicCount.Value)
            {
                PhoneyPlugin.Logger.LogInfo(
                    $"[MoonSpawn] Mimic spawn BLOCKED: already at limit ({currentCount}/{PhoneyPlugin.MaxMimicCount.Value}).");
                __result = default;
                return false;
            }
        }

        return true;
    }

    private static void ClearNonMaskedEnemies(SelectableLevel level, LevelModState state)
    {
        if (level == null) return;
        ClearList(level.Enemies, state.StrippedInside, "Inside");
        ClearList(level.OutsideEnemies, state.StrippedOutside, "Outside");
        ClearList(level.DaytimeEnemies, state.StrippedDaytime, "Daytime");
    }

    private static void ClearList(List<SpawnableEnemyWithRarity>? list, List<SpawnableEnemyWithRarity> strippedStore, string label)
    {
        if (list == null) return;
        int before = list.Count;
        foreach (var entry in list)
        {
            if (entry != null &&
                (entry.enemyType?.enemyName == null ||
                 entry.enemyType.enemyName.IndexOf("Masked", StringComparison.OrdinalIgnoreCase) < 0))
            {
                strippedStore.Add(entry);
            }
        }
        list.RemoveAll(e =>
            e?.enemyType == null ||
            e.enemyType.enemyName == null ||
            e.enemyType.enemyName.IndexOf("Masked", StringComparison.OrdinalIgnoreCase) < 0);
        int after = list.Count;
        PhoneyPlugin.Logger.LogInfo($"[MoonSpawn] Cleared {before - after} {label} non-Masked enemies. {after} remain.");
    }

    public static void InjectOrBoostMaskedEnemy(SelectableLevel level)
    {
        if (level == null)
        {
            PhoneyPlugin.Logger.LogError("[MoonSpawn] InjectOrBoostMaskedEnemy: level is NULL!");
            return;
        }

        var maskedType = GetOrFindMaskedEnemyType();
        if (maskedType == null)
        {
            PhoneyPlugin.Logger.LogError("[MoonSpawn] CRITICAL: Could not find Masked EnemyType anywhere! Masked will NOT spawn.");
            return;
        }

        var state = GetOrCreateState(level);
        int targetInsideRarity = Math.Max(1, PhoneyPlugin.MoonSpawnRarity.Value);
        maskedType.MaxCount = Math.Max(1, PhoneyPlugin.MaxMimicCount.Value);

        // Inside Masked spawn chance
        InjectIntoList(level.Enemies, maskedType, targetInsideRarity, level.PlanetName, "Inside", state.InjectedInside, state.ModifiedRarities);

        // Outside Masked spawn chance (all spawns across moons, or boosted when MaskedOnlySpawns is true)
        if (PhoneyPlugin.MaskedOnlySpawns.Value || PhoneyPlugin.EnableOutsideSpawning.Value)
        {
            int targetOutsideRarity = PhoneyPlugin.MaskedOnlySpawns.Value
                ? targetInsideRarity
                : Math.Max(1, PhoneyPlugin.OutsideSpawnRarity.Value);
            InjectIntoList(level.OutsideEnemies, maskedType, targetOutsideRarity, level.PlanetName, "Outside", state.InjectedOutside, state.ModifiedRarities);
        }
    }

    private static void InjectIntoList(
        List<SpawnableEnemyWithRarity>? list,
        EnemyType maskedType,
        int targetRarity,
        string planet,
        string label,
        List<SpawnableEnemyWithRarity> injectedStore,
        List<(SpawnableEnemyWithRarity Entry, int OriginalRarity)> modifiedStore)
    {
        if (list == null) return;

        var existing = list.FirstOrDefault(e =>
            e?.enemyType != null &&
            e.enemyType.enemyName != null &&
            e.enemyType.enemyName.IndexOf("Masked", StringComparison.OrdinalIgnoreCase) >= 0);

        if (existing != null)
        {
            modifiedStore.Add((existing, existing.rarity));
            existing.rarity = targetRarity;
            PhoneyPlugin.Logger.LogInfo($"[MoonSpawn] '{planet}' {label}: Masked already present — set rarity to {targetRarity}.");
        }
        else
        {
            var added = new SpawnableEnemyWithRarity(maskedType, targetRarity);
            list.Add(added);
            injectedStore.Add(added);
            PhoneyPlugin.Logger.LogInfo($"[MoonSpawn] '{planet}' {label}: Injected Masked at rarity {targetRarity}.");
        }
    }

    private static EnemyType? GetOrFindMaskedEnemyType()
    {
        if (_cachedMaskedEnemyType != null)
        {
            return _cachedMaskedEnemyType;
        }

        var all = Resources.FindObjectsOfTypeAll<EnemyType>();
        _cachedMaskedEnemyType = all.FirstOrDefault(e =>
            e != null && e.enemyName != null &&
            e.enemyName.IndexOf("Masked", StringComparison.OrdinalIgnoreCase) >= 0);

        if (_cachedMaskedEnemyType != null)
        {
            PhoneyPlugin.Logger.LogInfo($"[MoonSpawn] Found via Resources: '{_cachedMaskedEnemyType.enemyName}'.");
            return _cachedMaskedEnemyType;
        }

        if (StartOfRound.Instance?.levels == null) return null;

        foreach (var lvl in StartOfRound.Instance.levels)
        {
            if (lvl?.Enemies == null) continue;
            foreach (var entry in lvl.Enemies)
            {
                if (entry?.enemyType != null &&
                    entry.enemyType.enemyName != null &&
                    entry.enemyType.enemyName.IndexOf("Masked", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    _cachedMaskedEnemyType = entry.enemyType;
                    PhoneyPlugin.Logger.LogInfo($"[MoonSpawn] Found in moon '{lvl.PlanetName}' table: '{_cachedMaskedEnemyType.enemyName}'.");
                    return _cachedMaskedEnemyType;
                }
            }
        }

        return null;
    }
}
