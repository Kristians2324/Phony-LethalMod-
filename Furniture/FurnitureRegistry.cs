using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using BepInEx.Bootstrap;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.Rendering.HighDefinition;

namespace Phoney.Furniture;

internal sealed class RegisteredFurnitureEntry
{
    public FurnitureDefinition Definition { get; }
    public GameObject Prefab { get; }
    public Mesh Mesh { get; }
    public Texture2D Texture { get; }
    public MeshRenderer VisualRenderer { get; }
    public PlaceableShipObject Placeable { get; }
    public AutoParentToShip AutoParent { get; }
    public AudioSource PlaceAudioSource { get; }
    public InteractTrigger? InteractTrigger { get; set; }
    public DeskLampController? LampController { get; set; }
    public UnlockableItem? Unlockable { get; set; }
    public TerminalNode? BuyNode1 { get; set; }
    public TerminalNode? BuyNode2 { get; set; }
    public TerminalNode? InfoNode { get; set; }
    public Material? RuntimeMaterial { get; set; }
    public Material? EmissiveOnMaterial { get; set; }
    public Material? EmissiveOffMaterial { get; set; }

    public RegisteredFurnitureEntry(
        FurnitureDefinition definition,
        GameObject prefab,
        Mesh mesh,
        Texture2D texture,
        MeshRenderer visualRenderer,
        PlaceableShipObject placeable,
        AutoParentToShip autoParent,
        AudioSource placeAudioSource)
    {
        Definition = definition;
        Prefab = prefab;
        Mesh = mesh;
        Texture = texture;
        VisualRenderer = visualRenderer;
        Placeable = placeable;
        AutoParent = autoParent;
        PlaceAudioSource = placeAudioSource;
    }
}

internal static class FurnitureRegistry
{
    private const string StandaloneScannedFurnitureGuid = "com.user.scannedfurniture";
    private const int FallbackPlaceableLayer = 26;
    private const int FallbackInteractableLayer = 9;
    private const int PlacementSurfaceMask = 2305;

    private static readonly System.Reflection.FieldInfo? GlobalObjectIdHashField =
        HarmonyLib.AccessTools.Field(typeof(NetworkObject), "GlobalObjectIdHash");

    internal static readonly List<FurnitureDefinition> Definitions = new()
    {
        new FurnitureDefinition
        {
            Id = "DeskLamp",
            DisplayName = "Desk Lamp",
            PrimaryKeyword = "desklamp",
            AliasKeywords = new[] { "lamp", "desk-lamp" },
            DefaultPrice = 10,
            ColliderSize = new Vector3(0.20f, 0.70f, 0.20f),
            YOffset = 0.35f,
            AllowPlacementOnWalls = false,
            AllowPlacementOnCounters = true,
            HasToggleLight = true,
            SpotLightLocalPosition = new Vector3(0f, 0.56f, 0f),
            PointLightLocalPosition = new Vector3(0f, 0.61f, 0f),
            BulbLocalPosition = new Vector3(0f, 0.585f, 0f),
            DiffuserLocalPosition = new Vector3(0f, 0.692f, 0f),
            MeshResource = "Phoney.Assets.desk_lamp.lmesh",
            TextureResource = "Phoney.Assets.desk_lamp.png",
            InfoDescription = "A 3D-scanned real-life desk lamp converted from a Gaussian splat.\nPress [E] to turn the light on/off, [B] to move, [R] to rotate, and [X] to store.\n\n"
        },
        new FurnitureDefinition
        {
            Id = "WoodenMask",
            DisplayName = "Wooden Mask",
            PrimaryKeyword = "woodenmask",
            AliasKeywords = new[] { "mask", "wooden-mask", "tiki-mask", "tikimask" },
            DefaultPrice = 10,
            ColliderSize = new Vector3(0.19f, 0.85f, 0.08f),
            YOffset = 0.425f,
            AllowPlacementOnWalls = true,
            AllowPlacementOnCounters = true,
            OverrideWallOffset = true,
            WallOffset = 0.055f,
            HasToggleLight = false,
            MeshResource = "Phoney.Assets.wooden_mask.lmesh",
            TextureResource = "Phoney.Assets.wooden_mask.png",
            InfoDescription = "A 3D-scanned carved wooden tribal wall mask converted from a Gaussian splat.\nMount on ship walls or place on counters/floors. Press [B] to move, [R] to rotate, and [X] to store.\n\n"
        },
        new FurnitureDefinition
        {
            Id = "FakePlant",
            DisplayName = "Fake Plant",
            PrimaryKeyword = "fakeplant",
            AliasKeywords = new[] { "plant", "fake-plant", "monstera", "pottedplant", "potted-plant" },
            DefaultPrice = 10,
            ColliderSize = new Vector3(0.45f, 2.15f, 0.45f),
            YOffset = 1.075f,
            AllowPlacementOnWalls = false,
            AllowPlacementOnCounters = true,
            HasToggleLight = false,
            MeshResource = "Phoney.Assets.fake_plant.lmesh",
            TextureResource = "Phoney.Assets.fake_plant.png",
            InfoDescription = "A 3D-scanned potted monstera fake plant converted from a Gaussian splat.\nPlace on ship floors, tables, or counters. Press [B] to move, [R] to rotate, and [X] to store.\n\n"
        }
    };

    private static GameObject? _prefabRoot;
    private static readonly List<RegisteredFurnitureEntry> Entries = new();
    private static bool _initialized;
    private static bool _skippedForStandalone;

    internal static bool IsActive =>
        PhoneyPlugin.EnableScannedFurniture.Value &&
        !_skippedForStandalone &&
        !Chainloader.PluginInfos.ContainsKey(StandaloneScannedFurnitureGuid);

    internal static void InitializePrefabs()
    {
        if (!PhoneyPlugin.EnableScannedFurniture.Value) return;
        if (Chainloader.PluginInfos.ContainsKey(StandaloneScannedFurnitureGuid))
        {
            if (!_skippedForStandalone)
            {
                _skippedForStandalone = true;
                PhoneyPlugin.Logger.LogInfo("[Furniture] Standalone 'ScannedFurniture' mod detected; skipping bundled furniture registration.");
            }
            return;
        }
        if (_initialized) return;
        _initialized = true;

        _prefabRoot = new GameObject("PhoneyFurniturePrefabs")
        {
            hideFlags = HideFlags.HideAndDontSave
        };
        UnityEngine.Object.DontDestroyOnLoad(_prefabRoot);
        _prefabRoot.SetActive(false);

        int placeableLayer = LayerMask.NameToLayer("PlaceableShipObject");
        if (placeableLayer < 0) placeableLayer = FallbackPlaceableLayer;

        int interactableLayer = LayerMask.NameToLayer("InteractableObject");
        if (interactableLayer < 0) interactableLayer = FallbackInteractableLayer;

        foreach (FurnitureDefinition def in Definitions)
        {
            Mesh mesh = FurnitureAssetLoader.LoadMesh(def.MeshResource, $"{def.Id}_Mesh");
            Texture2D tex = FurnitureAssetLoader.LoadTexture(def.TextureResource, $"{def.Id}_Tex");

            var prefab = new GameObject(def.Id)
            {
                hideFlags = HideFlags.HideAndDontSave
            };
            prefab.transform.SetParent(_prefabRoot.transform, false);
            prefab.AddComponent<ClearHideFlagsOnSpawn>();

            var netObj = prefab.AddComponent<NetworkObject>();
            netObj.DontDestroyWithOwner = true;
            uint hash = ComputeDeterministicHash($"{PhoneyPlugin.PluginGuid}:{def.Id}");
            GlobalObjectIdHashField?.SetValue(netObj, hash);

            var autoParent = prefab.AddComponent<AutoParentToShip>();
            autoParent.overrideOffset = true;
            autoParent.positionOffset = def.InitialShipLocalOffset;
            autoParent.rotationOffset = Vector3.zero;

            var visualGo = new GameObject("Visual")
            {
                hideFlags = HideFlags.HideAndDontSave
            };
            visualGo.transform.SetParent(prefab.transform, false);
            visualGo.transform.localPosition = Vector3.zero;
            visualGo.transform.localRotation = Quaternion.identity;
            visualGo.transform.localScale = Vector3.one;

            var meshFilter = visualGo.AddComponent<MeshFilter>();
            meshFilter.sharedMesh = mesh;

            var meshRenderer = visualGo.AddComponent<MeshRenderer>();

            var colliderGo = new GameObject("PlaceableCollider")
            {
                hideFlags = HideFlags.HideAndDontSave,
                layer = placeableLayer,
                tag = "PlaceableObject"
            };
            colliderGo.transform.SetParent(prefab.transform, false);
            colliderGo.transform.localPosition = new Vector3(0f, def.YOffset, 0f);
            colliderGo.transform.localRotation = Quaternion.identity;
            colliderGo.transform.localScale = Vector3.one;

            var boxCollider = colliderGo.AddComponent<BoxCollider>();
            boxCollider.center = Vector3.zero;
            boxCollider.size = def.ColliderSize;
            boxCollider.isTrigger = false;

            var placeAudio = colliderGo.AddComponent<AudioSource>();
            placeAudio.playOnAwake = false;
            placeAudio.spatialBlend = 1f;

            var placeable = colliderGo.AddComponent<PlaceableShipObject>();
            placeable.parentObject = autoParent;
            placeable.parentObjectSecondary = null;
            placeable.mainMesh = meshFilter;
            placeable.mainTransform = visualGo.transform;
            placeable.placeObjectCollider = boxCollider;
            placeable.yOffset = def.YOffset;
            placeable.AllowPlacementOnWalls = def.AllowPlacementOnWalls;
            placeable.AllowPlacementOnCounters = def.AllowPlacementOnCounters;
            placeable.overrideWallOffset = def.OverrideWallOffset;
            placeable.wallOffset = def.WallOffset;

            var entry = new RegisteredFurnitureEntry(
                def, prefab, mesh, tex, meshRenderer, placeable, autoParent, placeAudio);

            if (def.HasToggleLight)
            {
                BuildToggleLightRig(prefab, def, interactableLayer, entry);
            }

            Entries.Add(entry);

            PhoneyPlugin.Logger.LogInfo(
                $"[Furniture] Built prefab '{def.Id}' ({mesh.vertexCount} verts, {mesh.triangles.Length / 3} tris, hash=0x{hash:X8}).");
        }
    }

    private static void BuildToggleLightRig(
        GameObject prefab,
        FurnitureDefinition def,
        int interactableLayer,
        RegisteredFurnitureEntry entry)
    {
        var interactGo = new GameObject("InteractCollider")
        {
            hideFlags = HideFlags.HideAndDontSave,
            layer = interactableLayer,
            tag = "InteractTrigger"
        };
        interactGo.transform.SetParent(prefab.transform, false);
        interactGo.transform.localPosition = new Vector3(0f, def.YOffset, 0f);
        interactGo.transform.localRotation = Quaternion.identity;
        interactGo.transform.localScale = Vector3.one;

        var interactCollider = interactGo.AddComponent<BoxCollider>();
        interactCollider.center = Vector3.zero;
        interactCollider.size = def.ColliderSize + new Vector3(0.05f, 0.04f, 0.05f);
        interactCollider.isTrigger = false;

        var trigger = interactGo.AddComponent<InteractTrigger>();
        trigger.hoverTip = "Turn lamp off : [E]";
        trigger.interactable = true;
        trigger.oneHandedItemAllowed = true;
        trigger.twoHandedItemAllowed = true;
        trigger.holdInteraction = false;
        trigger.specialCharacterAnimation = false;
        trigger.interactCooldown = true;
        trigger.cooldownTime = 0.25f;
        trigger.disableTriggerMesh = false;
        trigger.onInteract = new InteractEvent();
        trigger.onInteractEarly = new InteractEvent();
        trigger.onStopInteract = new InteractEvent();
        trigger.onCancelAnimation = new InteractEvent();
        trigger.onInteractEarlyOtherClients = new InteractEvent();
        trigger.holdingInteractEvent = new InteractEventFloat();

        var switchAudio = interactGo.AddComponent<AudioSource>();
        switchAudio.playOnAwake = false;
        switchAudio.spatialBlend = 1f;

        var spotGo = new GameObject("LampSpotLight")
        {
            hideFlags = HideFlags.HideAndDontSave
        };
        spotGo.transform.SetParent(prefab.transform, false);
        spotGo.transform.localPosition = def.SpotLightLocalPosition;
        spotGo.transform.localEulerAngles = new Vector3(90f, 0f, 0f);

        Color warmSpotColor = new Color(1.0f, 0.84f, 0.55f);
        var spotLight = spotGo.AddComponent<Light>();
        spotLight.type = LightType.Spot;
        spotLight.color = warmSpotColor;
        spotLight.range = 7.0f;
        spotLight.spotAngle = 120f;
        spotLight.shadows = LightShadows.None;

        var spotHd = spotGo.AddComponent<HDAdditionalLightData>();
        spotHd.type = HDLightType.Spot;
        spotHd.color = warmSpotColor;
        spotHd.EnableColorTemperature(false);
        spotHd.SetLightUnit(LightUnit.Lumen);
        spotHd.SetIntensity(PhoneyPlugin.LampSpotLumens.Value, LightUnit.Lumen);
        spotHd.SetRange(7.0f);
        spotHd.SetSpotAngle(120f, 25f);
        spotHd.EnableShadows(false);

        var pointGo = new GameObject("LampPointLight")
        {
            hideFlags = HideFlags.HideAndDontSave
        };
        pointGo.transform.SetParent(prefab.transform, false);
        pointGo.transform.localPosition = def.PointLightLocalPosition;
        pointGo.transform.localRotation = Quaternion.identity;

        Color warmPointColor = new Color(1.0f, 0.80f, 0.50f);
        var pointLight = pointGo.AddComponent<Light>();
        pointLight.type = LightType.Point;
        pointLight.color = warmPointColor;
        pointLight.range = 5.0f;
        pointLight.shadows = LightShadows.None;

        var pointHd = pointGo.AddComponent<HDAdditionalLightData>();
        pointHd.type = HDLightType.Point;
        pointHd.color = warmPointColor;
        pointHd.EnableColorTemperature(false);
        pointHd.SetLightUnit(LightUnit.Lumen);
        pointHd.SetIntensity(PhoneyPlugin.LampPointLumens.Value, LightUnit.Lumen);
        pointHd.SetRange(5.0f);
        pointHd.EnableShadows(false);

        GameObject bulbGo = GameObject.CreatePrimitive(PrimitiveType.Sphere);
        bulbGo.name = "LampBulb";
        bulbGo.hideFlags = HideFlags.HideAndDontSave;
        Collider? bulbCol = bulbGo.GetComponent<Collider>();
        if (bulbCol != null) UnityEngine.Object.DestroyImmediate(bulbCol);
        bulbGo.transform.SetParent(prefab.transform, false);
        bulbGo.transform.localPosition = def.BulbLocalPosition;
        bulbGo.transform.localRotation = Quaternion.identity;
        bulbGo.transform.localScale = new Vector3(0.052f, 0.064f, 0.052f);
        var bulbRenderer = bulbGo.GetComponent<MeshRenderer>();

        GameObject diffuserGo = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
        diffuserGo.name = "LampTopDiffuser";
        diffuserGo.hideFlags = HideFlags.HideAndDontSave;
        Collider? diffCol = diffuserGo.GetComponent<Collider>();
        if (diffCol != null) UnityEngine.Object.DestroyImmediate(diffCol);
        diffuserGo.transform.SetParent(prefab.transform, false);
        diffuserGo.transform.localPosition = def.DiffuserLocalPosition;
        diffuserGo.transform.localRotation = Quaternion.identity;
        diffuserGo.transform.localScale = new Vector3(0.088f, 0.004f, 0.088f);
        var diffuserRenderer = diffuserGo.GetComponent<MeshRenderer>();

        var controller = prefab.AddComponent<DeskLampController>();
        controller.interactTrigger = trigger;
        controller.spotLight = spotLight;
        controller.spotHdData = spotHd;
        controller.pointLight = pointLight;
        controller.pointHdData = pointHd;
        controller.bulbRenderer = bulbRenderer;
        controller.diffuserRenderer = diffuserRenderer;
        controller.switchAudio = switchAudio;

        entry.InteractTrigger = trigger;
        entry.LampController = controller;
    }

    internal static void RegisterNetworkPrefabs(NetworkManager networkManager)
    {
        if (!IsActive) return;
        InitializePrefabs();
        foreach (RegisteredFurnitureEntry entry in Entries)
        {
            if (!networkManager.NetworkConfig.Prefabs.Contains(entry.Prefab))
            {
                networkManager.AddNetworkPrefab(entry.Prefab);
                PhoneyPlugin.Logger.LogInfo($"[Furniture] Registered network prefab '{entry.Definition.Id}'.");
            }
        }
    }

    internal static void RegisterInTerminalAndShip(Terminal terminal)
    {
        if (!IsActive) return;
        InitializePrefabs();
        StartOfRound? startOfRound = StartOfRound.Instance ?? UnityEngine.Object.FindObjectOfType<StartOfRound>();
        if (startOfRound == null || startOfRound.unlockablesList == null)
        {
            PhoneyPlugin.Logger.LogWarning("[Furniture] StartOfRound or unlockablesList was null during Terminal.Awake.");
            return;
        }

        List<UnlockableItem> unlockables = startOfRound.unlockablesList.unlockables;
        ExtractVanillaReferences(
            terminal,
            unlockables,
            out Material? templateMat,
            out AudioClip? placeSfx,
            out AudioSource? templateAudio,
            out int vanillaPlaceableLayer,
            out Sprite? vanillaHoverIcon,
            out AudioClip? switchOnClip,
            out AudioClip? switchOffClip);

        TerminalKeyword? buyKeyword = terminal.terminalNodes.allKeywords.FirstOrDefault(k => k.word == "buy");
        TerminalKeyword? infoKeyword = terminal.terminalNodes.allKeywords.FirstOrDefault(k => k.word == "info");
        TerminalKeyword? confirmKeyword = terminal.terminalNodes.allKeywords.FirstOrDefault(k => k.word == "confirm");
        TerminalKeyword? denyKeyword = terminal.terminalNodes.allKeywords.FirstOrDefault(k => k.word == "deny");

        if (buyKeyword == null || infoKeyword == null || confirmKeyword == null || denyKeyword == null)
        {
            PhoneyPlugin.Logger.LogError("[Furniture] Could not locate standard Terminal keywords (buy/info/confirm/deny).");
            return;
        }

        TerminalNode denyNode = FindDenyNode(buyKeyword, denyKeyword);

        for (int i = 0; i < Entries.Count; i++)
        {
            RegisteredFurnitureEntry entry = Entries[i];
            FurnitureDefinition def = entry.Definition;

            entry.Placeable.gameObject.layer = vanillaPlaceableLayer;
            if (placeSfx != null && entry.Placeable.placeObjectSFX == null)
            {
                entry.Placeable.placeObjectSFX = placeSfx;
            }
            if (templateAudio != null)
            {
                CopyAudioSettings(templateAudio, entry.PlaceAudioSource);
            }

            if (entry.RuntimeMaterial == null)
            {
                entry.RuntimeMaterial = CreateLitMaterial(def.Id, entry.Texture, templateMat);
            }
            entry.VisualRenderer.sharedMaterial = entry.RuntimeMaterial;

            if (entry.LampController != null)
            {
                if (entry.EmissiveOnMaterial == null)
                {
                    entry.EmissiveOnMaterial = CreateEmissiveMaterial($"{def.Id}_BulbOn", templateMat, on: true);
                }
                if (entry.EmissiveOffMaterial == null)
                {
                    entry.EmissiveOffMaterial = CreateEmissiveMaterial($"{def.Id}_BulbOff", templateMat, on: false);
                }

                entry.LampController.emissiveOnMaterial = entry.EmissiveOnMaterial;
                entry.LampController.emissiveOffMaterial = entry.EmissiveOffMaterial;
                if (entry.LampController.bulbRenderer != null)
                {
                    entry.LampController.bulbRenderer.sharedMaterial = entry.EmissiveOnMaterial;
                }
                if (entry.LampController.diffuserRenderer != null)
                {
                    entry.LampController.diffuserRenderer.sharedMaterial = entry.EmissiveOnMaterial;
                }
                if (entry.LampController.switchAudio != null && templateAudio != null)
                {
                    CopyAudioSettings(templateAudio, entry.LampController.switchAudio);
                }
                entry.LampController.switchOnClip = switchOnClip ?? placeSfx;
                entry.LampController.switchOffClip = switchOffClip ?? switchOnClip ?? placeSfx;
            }

            if (entry.InteractTrigger != null && vanillaHoverIcon != null)
            {
                entry.InteractTrigger.hoverIcon = vanillaHoverIcon;
            }

            if (def.InitialShipLocalOffset == Vector3.zero)
            {
                entry.AutoParent.overrideOffset = true;
                entry.AutoParent.positionOffset = ComputeDefaultShipFloorOffset(startOfRound, i);
                entry.AutoParent.rotationOffset = Vector3.zero;
            }

            int price = PhoneyPlugin.GetFurniturePrice(def);
            bool alwaysInStock = PhoneyPlugin.FurnitureAlwaysInStock.Value;

            int unlockableId = unlockables.FindIndex(u => u.unlockableName == def.DisplayName);
            UnlockableItem unlockable;
            if (unlockableId >= 0)
            {
                unlockable = unlockables[unlockableId];
                unlockable.prefabObject = entry.Prefab;
            }
            else
            {
                unlockableId = unlockables.Count;
                unlockable = new UnlockableItem
                {
                    unlockableName = def.DisplayName,
                    prefabObject = entry.Prefab,
                    unlockableType = 1,
                    alwaysInStock = alwaysInStock,
                    IsPlaceable = true,
                    canBeStored = true,
                    maxNumber = 1,
                    spawnPrefab = true,
                    alreadyUnlocked = false,
                    unlockedInChallengeFile = false,
                    luckValue = 0f
                };
                unlockables.Add(unlockable);
            }

            unlockable.alwaysInStock = alwaysInStock;
            entry.Unlockable = unlockable;
            entry.Placeable.unlockableID = unlockableId;
            entry.AutoParent.unlockableID = unlockableId;

            if (entry.BuyNode2 == null)
            {
                string controlsHint = def.HasToggleLight
                    ? "Look at it inside the ship and press [E] to toggle light, [B] to move, [R] to rotate, and [X] to store."
                    : "Look at it inside the ship and press [B] to move, [R] to rotate, and [X] to store.";
                entry.BuyNode2 = ScriptableObject.CreateInstance<TerminalNode>();
                entry.BuyNode2.name = $"{def.Id}BuyNode2";
                entry.BuyNode2.hideFlags = HideFlags.HideAndDontSave;
                entry.BuyNode2.displayText =
                    $"Ordered {def.DisplayName}. Your new balance is [playerCredits].\n\n{controlsHint}\r\n\r\n";
                entry.BuyNode2.clearPreviousText = true;
                entry.BuyNode2.maxCharactersToType = 15;
            }
            entry.BuyNode2.buyItemIndex = -1;
            entry.BuyNode2.shipUnlockableID = unlockableId;
            entry.BuyNode2.buyUnlockable = true;
            entry.BuyNode2.creatureName = def.DisplayName;
            entry.BuyNode2.isConfirmationNode = false;
            entry.BuyNode2.itemCost = price;
            entry.BuyNode2.playSyncedClip = 0;

            if (entry.BuyNode1 == null)
            {
                entry.BuyNode1 = ScriptableObject.CreateInstance<TerminalNode>();
                entry.BuyNode1.name = $"{def.Id}BuyNode1";
                entry.BuyNode1.hideFlags = HideFlags.HideAndDontSave;
                entry.BuyNode1.displayText =
                    $"You have requested to order {def.DisplayName}. Amount: [variableAmount].\n" +
                    "Total cost of items: [totalCost].\n\nPlease CONFIRM or DENY.\r\n\r\n";
                entry.BuyNode1.clearPreviousText = true;
                entry.BuyNode1.maxCharactersToType = 35;
            }
            entry.BuyNode1.buyItemIndex = -1;
            entry.BuyNode1.shipUnlockableID = unlockableId;
            entry.BuyNode1.buyUnlockable = false;
            entry.BuyNode1.creatureName = def.DisplayName;
            entry.BuyNode1.isConfirmationNode = true;
            entry.BuyNode1.overrideOptions = true;
            entry.BuyNode1.itemCost = price;
            entry.BuyNode1.terminalOptions = new[]
            {
                new CompatibleNoun(confirmKeyword, entry.BuyNode2),
                new CompatibleNoun(denyKeyword, denyNode)
            };

            unlockable.shopSelectionNode = entry.BuyNode1;

            if (entry.InfoNode == null)
            {
                entry.InfoNode = ScriptableObject.CreateInstance<TerminalNode>();
                entry.InfoNode.name = $"{def.Id}InfoNode";
                entry.InfoNode.hideFlags = HideFlags.HideAndDontSave;
                entry.InfoNode.displayText = def.InfoDescription;
                entry.InfoNode.clearPreviousText = true;
                entry.InfoNode.maxCharactersToType = 25;
            }

            RegisterKeyword(terminal, buyKeyword, infoKeyword, def.PrimaryKeyword, entry.BuyNode1, entry.InfoNode);
            foreach (string alias in def.AliasKeywords)
            {
                RegisterKeyword(terminal, buyKeyword, infoKeyword, alias, entry.BuyNode1, entry.InfoNode);
            }

            PhoneyPlugin.Logger.LogInfo(
                $"[Furniture] Registered store furniture '{def.DisplayName}' (unlockableID={unlockableId}, price=${price}, alwaysInStock={alwaysInStock}).");
        }
    }

    internal static bool TryResolveTerminalInput(Terminal terminal, out TerminalNode? result)
    {
        result = null;
        if (!IsActive) return false;
        if (terminal.currentNode != null && terminal.currentNode.overrideOptions)
        {
            return false;
        }
        if (terminal.screenText == null || terminal.textAdded <= 0)
        {
            return false;
        }

        string raw = terminal.screenText.text;
        if (string.IsNullOrEmpty(raw))
        {
            return false;
        }

        int startIndex = Mathf.Max(0, raw.Length - terminal.textAdded);
        string input = raw.Substring(startIndex).Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(input))
        {
            return false;
        }

        var sb = new StringBuilder(input.Length);
        foreach (char c in input)
        {
            if (c == '-' || char.IsWhiteSpace(c))
            {
                sb.Append(' ');
            }
            else if (!char.IsPunctuation(c))
            {
                sb.Append(c);
            }
        }

        string[] tokens = sb.ToString().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0)
        {
            return false;
        }

        bool isInfo = false;
        var phraseTokens = new List<string>(tokens.Length);
        foreach (string tok in tokens)
        {
            if (tok == "info")
            {
                isInfo = true;
                continue;
            }
            if (tok == "buy" || tok == "order" || tok == "get")
            {
                continue;
            }
            if (int.TryParse(tok, out _))
            {
                continue;
            }
            phraseTokens.Add(tok);
        }

        if (phraseTokens.Count == 0)
        {
            return false;
        }

        string phrase = string.Join(" ", phraseTokens);
        string compactPhrase = string.Concat(phraseTokens);

        foreach (RegisteredFurnitureEntry entry in Entries)
        {
            FurnitureDefinition def = entry.Definition;
            string normDisplay = def.DisplayName.ToLowerInvariant();
            string compactDisplay = normDisplay.Replace(" ", string.Empty);

            bool matched =
                phrase == normDisplay ||
                compactPhrase == compactDisplay ||
                compactPhrase == def.PrimaryKeyword.ToLowerInvariant().Replace("-", string.Empty) ||
                def.AliasKeywords.Any(a =>
                {
                    string normAlias = a.ToLowerInvariant().Replace('-', ' ');
                    string compactAlias = normAlias.Replace(" ", string.Empty);
                    return phrase == normAlias || compactPhrase == compactAlias;
                });

            if (!matched && phrase.Length >= 6 && normDisplay.StartsWith(phrase, StringComparison.Ordinal))
            {
                matched = true;
            }

            if (matched)
            {
                TerminalNode? target = isInfo ? entry.InfoNode : entry.BuyNode1;
                if (target != null)
                {
                    terminal.playerDefinedAmount = 1;
                    result = target;
                    return true;
                }
            }
        }

        return false;
    }

    internal static void EnsureAlwaysInStockDecor(Terminal terminal)
    {
        if (!IsActive || !PhoneyPlugin.FurnitureAlwaysInStock.Value) return;
        if (terminal.ShipDecorSelection == null) return;

        for (int i = Entries.Count - 1; i >= 0; i--)
        {
            RegisteredFurnitureEntry entry = Entries[i];
            if (entry.BuyNode1 != null && !terminal.ShipDecorSelection.Contains(entry.BuyNode1))
            {
                terminal.ShipDecorSelection.Insert(0, entry.BuyNode1);
            }
        }
    }

    private static void RegisterKeyword(
        Terminal terminal,
        TerminalKeyword buyKeyword,
        TerminalKeyword infoKeyword,
        string word,
        TerminalNode buyNode1,
        TerminalNode infoNode)
    {
        TerminalKeyword? existing = terminal.terminalNodes.allKeywords.FirstOrDefault(k => k.word == word);
        if (existing != null)
        {
            bool isOurs = buyKeyword.compatibleNouns.Any(cn => cn.noun == existing && cn.result == buyNode1);
            if (!isOurs)
            {
                PhoneyPlugin.Logger.LogDebug($"[Furniture] Keyword '{word}' already exists in Terminal; skipping alias.");
                return;
            }
            EnsureCompatibleNoun(buyKeyword, existing, buyNode1);
            EnsureCompatibleNoun(infoKeyword, existing, infoNode);
            return;
        }

        TerminalKeyword kw = ScriptableObject.CreateInstance<TerminalKeyword>();
        kw.name = word;
        kw.word = word;
        kw.isVerb = false;
        kw.defaultVerb = buyKeyword;
        kw.hideFlags = HideFlags.HideAndDontSave;

        var allKw = terminal.terminalNodes.allKeywords.ToList();
        allKw.Add(kw);
        terminal.terminalNodes.allKeywords = allKw.ToArray();

        EnsureCompatibleNoun(buyKeyword, kw, buyNode1);
        EnsureCompatibleNoun(infoKeyword, kw, infoNode);
    }

    private static void EnsureCompatibleNoun(TerminalKeyword verb, TerminalKeyword noun, TerminalNode result)
    {
        List<CompatibleNoun> list = verb.compatibleNouns != null ? verb.compatibleNouns.ToList() : new List<CompatibleNoun>();
        if (list.Any(cn => cn.noun == noun)) return;
        list.Add(new CompatibleNoun(noun, result));
        verb.compatibleNouns = list.ToArray();
    }

    private static TerminalNode FindDenyNode(TerminalKeyword buyKeyword, TerminalKeyword denyKeyword)
    {
        if (buyKeyword.compatibleNouns != null)
        {
            foreach (CompatibleNoun cn in buyKeyword.compatibleNouns)
            {
                if (cn.result?.terminalOptions == null) continue;
                foreach (CompatibleNoun opt in cn.result.terminalOptions)
                {
                    if (opt.noun == denyKeyword && opt.result != null)
                    {
                        return opt.result;
                    }
                }
            }
        }

        var fallback = ScriptableObject.CreateInstance<TerminalNode>();
        fallback.displayText = "Order canceled.\n\n";
        fallback.clearPreviousText = true;
        return fallback;
    }

    private static void ExtractVanillaReferences(
        Terminal terminal,
        List<UnlockableItem> unlockables,
        out Material? templateMat,
        out AudioClip? placeSfx,
        out AudioSource? templateAudio,
        out int placeableLayer,
        out Sprite? hoverIcon,
        out AudioClip? switchOnClip,
        out AudioClip? switchOffClip)
    {
        templateMat = null;
        placeSfx = null;
        templateAudio = null;
        placeableLayer = LayerMask.NameToLayer("PlaceableShipObject");
        if (placeableLayer < 0) placeableLayer = FallbackPlaceableLayer;

        hoverIcon = terminal.terminalTrigger != null ? terminal.terminalTrigger.hoverIcon : null;
        switchOnClip = null;
        switchOffClip = null;

        foreach (UnlockableItem item in unlockables)
        {
            if (item.unlockableType != 1 || item.prefabObject == null) continue;

            if (placeSfx == null || templateAudio == null)
            {
                PlaceableShipObject? pso = item.prefabObject.GetComponentInChildren<PlaceableShipObject>(true);
                if (pso != null)
                {
                    if (placeSfx == null && pso.placeObjectSFX != null)
                    {
                        placeSfx = pso.placeObjectSFX;
                        placeableLayer = pso.gameObject.layer;
                    }
                    if (templateAudio == null)
                    {
                        templateAudio = pso.GetComponent<AudioSource>();
                    }
                }
            }

            if (switchOnClip == null)
            {
                TVScript? tv = item.prefabObject.GetComponentInChildren<TVScript>(true);
                if (tv != null)
                {
                    switchOnClip = tv.switchTVOn;
                    switchOffClip = tv.switchTVOff;
                }
            }

            if (hoverIcon == null)
            {
                InteractTrigger? it = item.prefabObject.GetComponentInChildren<InteractTrigger>(true);
                if (it != null && it.hoverIcon != null && !it.holdInteraction)
                {
                    hoverIcon = it.hoverIcon;
                }
            }

            if (templateMat == null)
            {
                foreach (MeshRenderer mr in item.prefabObject.GetComponentsInChildren<MeshRenderer>(true))
                {
                    Material? m = mr.sharedMaterial;
                    if (m == null || m.shader == null) continue;
                    if (m.shader.name.Contains("Lit", StringComparison.OrdinalIgnoreCase) &&
                        !m.shader.name.Contains("Transparent", StringComparison.OrdinalIgnoreCase))
                    {
                        templateMat = m;
                        break;
                    }
                }
            }
        }

        if (switchOnClip == null)
        {
            TVScript? sceneTv = UnityEngine.Object.FindObjectOfType<TVScript>(true);
            if (sceneTv != null)
            {
                switchOnClip = sceneTv.switchTVOn;
                switchOffClip = sceneTv.switchTVOff;
            }
        }

        if (hoverIcon == null)
        {
            foreach (InteractTrigger it in UnityEngine.Object.FindObjectsOfType<InteractTrigger>(true))
            {
                if (it.hoverIcon != null && !it.holdInteraction)
                {
                    hoverIcon = it.hoverIcon;
                    break;
                }
            }
        }
    }

    private static void CopyAudioSettings(AudioSource src, AudioSource dst)
    {
        dst.outputAudioMixerGroup = src.outputAudioMixerGroup;
        dst.spatialBlend = src.spatialBlend;
        dst.minDistance = src.minDistance;
        dst.maxDistance = src.maxDistance;
        dst.rolloffMode = src.rolloffMode;
        dst.volume = src.volume;
    }

    private static Material CreateLitMaterial(string id, Texture2D texture, Material? templateMat)
    {
        Material mat = templateMat != null
            ? new Material(templateMat)
            : new Material(Shader.Find("HDRP/Lit") ?? Shader.Find("Standard"));

        mat.name = $"{id}_Mat";
        mat.hideFlags = HideFlags.HideAndDontSave;

        ClearTemplateMaps(mat);

        if (mat.HasProperty("_BaseColorMap")) mat.SetTexture("_BaseColorMap", texture);
        if (mat.HasProperty("_MainTex")) mat.SetTexture("_MainTex", texture);
        mat.mainTexture = texture;

        if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", Color.white);
        if (mat.HasProperty("_Color")) mat.SetColor("_Color", Color.white);
        if (mat.HasProperty("_EmissiveColor")) mat.SetColor("_EmissiveColor", Color.black);
        if (mat.HasProperty("_Metallic")) mat.SetFloat("_Metallic", 0f);
        if (mat.HasProperty("_Smoothness")) mat.SetFloat("_Smoothness", 0.15f);
        if (mat.HasProperty("_NormalScale")) mat.SetFloat("_NormalScale", 0f);

        return mat;
    }

    private static Material CreateEmissiveMaterial(string name, Material? templateMat, bool on)
    {
        Material mat = templateMat != null
            ? new Material(templateMat)
            : new Material(Shader.Find("HDRP/Lit") ?? Shader.Find("Standard"));

        mat.name = name;
        mat.hideFlags = HideFlags.HideAndDontSave;

        ClearTemplateMaps(mat);
        if (mat.HasProperty("_BaseColorMap")) mat.SetTexture("_BaseColorMap", null);
        if (mat.HasProperty("_MainTex")) mat.SetTexture("_MainTex", null);

        Color baseCol = on ? new Color(1.0f, 0.94f, 0.78f) : new Color(0.28f, 0.28f, 0.28f);
        Color emissiveCol = on ? new Color(1.0f, 0.78f, 0.42f) * 14f : Color.black;

        if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", baseCol);
        if (mat.HasProperty("_Color")) mat.SetColor("_Color", baseCol);
        if (mat.HasProperty("_Metallic")) mat.SetFloat("_Metallic", 0f);
        if (mat.HasProperty("_Smoothness")) mat.SetFloat("_Smoothness", 0.2f);
        if (mat.HasProperty("_EmissiveColor")) mat.SetColor("_EmissiveColor", emissiveCol);
        if (mat.HasProperty("_EmissiveIntensity")) mat.SetFloat("_EmissiveIntensity", on ? 14f : 0f);
        if (mat.HasProperty("_EmissiveExposureWeight")) mat.SetFloat("_EmissiveExposureWeight", 0f);
        if (on)
        {
            mat.EnableKeyword("_EMISSION");
        }
        else
        {
            mat.DisableKeyword("_EMISSION");
        }

        return mat;
    }

    private static void ClearTemplateMaps(Material mat)
    {
        foreach (string clearTex in new[]
        {
            "_NormalMap", "_MaskMap", "_DetailMap", "_EmissiveColorMap",
            "_BumpMap", "_MetallicGlossMap", "_OcclusionMap", "_ParallaxMap"
        })
        {
            if (mat.HasProperty(clearTex))
            {
                mat.SetTexture(clearTex, null);
            }
        }

        foreach (string kw in new[] { "_NORMALMAP", "_MASKMAP", "_EMISSION", "_DETAIL_MAP", "_ALPHATEST_ON" })
        {
            mat.DisableKeyword(kw);
        }
    }

    private static Vector3 ComputeDefaultShipFloorOffset(StartOfRound startOfRound, int slotIndex)
    {
        Transform? ship = startOfRound.elevatorTransform;
        if (ship == null) return Vector3.zero;

        Vector3 probeWorld = startOfRound.playerSpawnPositions != null && startOfRound.playerSpawnPositions.Length > 1
            ? startOfRound.playerSpawnPositions[1].position
            : ship.TransformPoint(new Vector3(0f, 1.5f, -5.5f));

        probeWorld += ship.right * (slotIndex * 0.35f);

        if (Physics.Raycast(probeWorld + Vector3.up * 1.2f, Vector3.down, out RaycastHit hit, 5f, PlacementSurfaceMask, QueryTriggerInteraction.Ignore))
        {
            return ship.InverseTransformPoint(hit.point);
        }

        return ship.InverseTransformPoint(probeWorld);
    }

    private static uint ComputeDeterministicHash(string key)
    {
        using var md5 = MD5.Create();
        byte[] digest = md5.ComputeHash(Encoding.UTF8.GetBytes(key));
        uint h = BitConverter.ToUInt32(digest, 0);
        return h == 0 ? 1u : h;
    }
}

internal sealed class ClearHideFlagsOnSpawn : MonoBehaviour
{
    private void Awake()
    {
        ClearRecursive(transform);
        Destroy(this);
    }

    private static void ClearRecursive(Transform root)
    {
        root.gameObject.hideFlags = HideFlags.None;
        for (int i = 0; i < root.childCount; i++)
        {
            ClearRecursive(root.GetChild(i));
        }
    }
}
