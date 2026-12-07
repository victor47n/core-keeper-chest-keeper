using System.Collections.Generic;
using System.Globalization;
using Inventory;
using PugMod;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;
using Unity.Physics;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.LowLevel;
using ChestKeeperOptions;
using Object = UnityEngine.Object;

// Chest Keeper 1.2 (formerly Crafting Range) - works with Core Keeper 1.3.1.
// Crafting stations take materials from chests further away (vanilla: 10 tiles, 20 chests), and
// the quick stack key (Q) reaches further too.
//
// How it works (no Harmony, Burst stays on):
// - The vanilla range is hardcoded in InventoryUtility.GetNearbyChestsForCraftingByDistance
//   (Burst). It has two callers: the crafting menus on the client (CraftingHandler.GetNearbyChests,
//   managed code) and ProcessCraftingJob (Burst job scheduled by InventoryUpdateSystem) that does
//   the actual craft/upgrade/repair, on the server and in the client's prediction.
// - Craft: CraftingRangeSystem runs right before InventoryUpdateSystem, in the same system group.
//   It takes the queued actions out of the CraftBuffer and runs them exactly like
//   ProcessCraftingJob.Execute does (same checks, same calls, same order), only with the chest
//   list built by ChestSelector: every chest in the radius (public
//   InventoryUtility.GetNearbyChestsByDistance), chests holding a material of the station's recipes
//   first, then the rest, nearest first, up to maxChests.
//   The vanilla job then finds an empty queue. Action types this mod does not know (a future game
//   update) are left in the queue for the vanilla job.
// - Menus: CraftingHandler.GetNearbyChests caches its list for the current frame and returns
//   that same List object to every caller. At the start of every frame (before any MonoBehaviour
//   Update), while an inventory UI is open, the mod asks for that list and replaces its contents
//   with the extended chest list, so every menu reads the extended list for the rest of the frame.
//   The selection is recomputed at most twice a second (or when the station moves or settings change),
//   and the chests in use get a small marker above them while the station's menu is open.
//
// This file intentionally uses plain EntityQuery/EntityManager code (no Entities.ForEach or
// SystemAPI), so it does not depend on Unity source-generated files.

public class CraftingRangeMod : IMod
{
    // Also the config folder name: <game config>/mods/ChestKeeper/.
    public const string MOD_NAME = "ChestKeeper";
    public const string MOD_VERSION = "1.2";

    private const double ConfigRefreshInterval = 5.0;

    private World _serverWorld;
    private World _clientWorld;
    private bool _serverPending;
    private bool _clientPending;
    private double _nextConfigRefresh;

    public void EarlyInit()
    {
        Debug.Log($"[{MOD_NAME}] Loading v{MOD_VERSION}");
        API.Server.OnWorldCreated += OnServerWorldCreated;
        API.Server.OnWorldDestroyed += OnServerWorldDestroyed;
        API.Client.OnWorldCreated += OnClientWorldCreated;
        API.Client.OnWorldDestroyed += OnClientWorldDestroyed;
    }

    public void Init()
    {
        CraftingRangeConfig.Reload();
        Debug.Log($"[{MOD_NAME}] Loaded v{MOD_VERSION} ({CraftingRangeConfig.Describe()})");
        // Options > Interface > Chest Keeper. Crafting and Q run on the host: its settings are the ones used.
        float[] radii = { 10f, 15f, 20f, 25f, 30f, 40f, 50f, 75f, 100f };
        ModOptionsMenu.Register("Chest Keeper", "Chest Keeper", new[]
        {
            ModMenuOption.Choice("Crafting range", "Alcance da criação", radii, "{0} tiles", "{0} blocos",
                () => CraftingRangeConfig.Radius, CraftingRangeConfig.SetRadius),
            ModMenuOption.Choice("Crafting chests", "Baús na criação",
                new[] { 20f, 30f, 50f, 75f, 100f, 150f, 200f }, "{0}", "{0}",
                () => CraftingRangeConfig.MaxChests, v => CraftingRangeConfig.SetMaxChests((int)v)),
            ModMenuOption.Toggle("Mark chests in use", "Marcar baús em uso",
                () => CraftingRangeConfig.HighlightChests, CraftingRangeConfig.SetHighlightChests),
            ModMenuOption.Choice("Quick stack range (Q)", "Alcance do guardar rápido (Q)", radii, "{0} tiles", "{0} blocos",
                () => CraftingRangeConfig.QuickStackRadius, CraftingRangeConfig.SetQuickStackRadius),
            ModMenuOption.Choice("Quick stack chests (Q)", "Baús no guardar rápido (Q)",
                new[] { 20f, 50f, 100f, 150f, 200f }, "{0}", "{0}",
                () => CraftingRangeConfig.QuickStackMaxChests, v => CraftingRangeConfig.SetQuickStackMaxChests((int)v)),
        });
        CraftingMenuRange.Install();
        // In case the mod is (re)loaded while the worlds already exist.
        _serverPending = true;
        _clientPending = true;
        TryRegisterAll();
    }

    public void Shutdown()
    {
        API.Server.OnWorldCreated -= OnServerWorldCreated;
        API.Server.OnWorldDestroyed -= OnServerWorldDestroyed;
        API.Client.OnWorldCreated -= OnClientWorldCreated;
        API.Client.OnWorldDestroyed -= OnClientWorldDestroyed;
        CraftingMenuRange.Uninstall();
        ChestMarkers.Hide();
        _serverWorld = null;
        _clientWorld = null;
    }

    public void ModObjectLoaded(Object obj)
    {
    }

    public void Update()
    {
        double now = Time.realtimeSinceStartupAsDouble;
        if (now >= _nextConfigRefresh)
        {
            _nextConfigRefresh = now + ConfigRefreshInterval;
            CraftingRangeConfig.Reload();
        }
        ModOptionsMenu.Update();
        // Fallback in case another mod or the game rebuilt the player loop without our entry.
        CraftingMenuRange.RefreshIfNeeded();
        TryRegisterAll();
    }

    private void OnServerWorldCreated()
    {
        _serverPending = true;
        TryRegisterAll();
    }

    private void OnServerWorldDestroyed()
    {
        _serverWorld = null;
        _serverPending = false;
    }

    private void OnClientWorldCreated()
    {
        _clientPending = true;
        TryRegisterAll();
    }

    private void OnClientWorldDestroyed()
    {
        _clientWorld = null;
        _clientPending = false;
    }

    // The game's systems may not all exist yet when the world-created event fires, so
    // registration is retried every frame until InventoryUpdateSystem can be found.
    private void TryRegisterAll()
    {
        if (_serverPending)
        {
            World world = GetWorld(true);
            if (world != null && world != _serverWorld && CraftingRangeSystem.TryRegister(world, "server", true))
            {
                _serverWorld = world;
                _serverPending = false;
            }
            else if (world != null && world == _serverWorld)
            {
                _serverPending = false;
            }
        }
        if (_clientPending)
        {
            World world = GetWorld(false);
            if (world != null && world != _clientWorld && CraftingRangeSystem.TryRegister(world, "client", false))
            {
                _clientWorld = world;
                _clientPending = false;
            }
            else if (world != null && world == _clientWorld)
            {
                _clientPending = false;
            }
        }
    }

    private static World GetWorld(bool server)
    {
        try
        {
            World world = server ? API.Server.World : API.Client.World;
            return world != null && world.IsCreated ? world : null;
        }
        catch (System.Exception)
        {
            return null; // ECS manager not ready yet.
        }
    }
}

// One file per setting: <game config>/mods/ChestKeeper/cfg-<name>.json, edit its "value".
// (The game's config API cannot store a whole settings object from a mod: it writes the file
// without "value" and reads nothing back. Plain numbers and true/false work.)
// The files are re-read every few seconds, so changes apply without restarting the game.
// A missing or invalid setting falls back to its default.
public class CraftingRangeSettings
{
    // How far (in tiles) from a crafting station chests are used. Vanilla: 10.
    public float radiusInTiles = 25f;
    // How many chests inside that radius are used: chests holding a material of the station's
    // recipes first, then the closest others. Vanilla: 20 closest.
    public int maxChests = 100;
    // Small marker above each chest a station uses, while its menu is open.
    public bool highlightChests = true;
    // Same for the "quick stack to nearby chests" key (Q), measured from the player. Vanilla: 10 / 20.
    // Values below the game's own 10 tiles / 20 chests have no effect (the game still runs its own pass).
    public float quickStackRadiusInTiles = 25f;
    public int quickStackMaxChests = 200;
    // Writes what the mod does (each craft, chests found) to Player.log.
    public bool debugLogging = false;
}

public static class CraftingRangeConfig
{
    private const string Section = "cfg";

    public const float DefaultRadius = 25f;
    public const int DefaultMaxChests = 100;
    // Q sends items only to chests that already hold them, so it can look at many more chests:
    // with 50, a big storage room fills the list with the closest chests and farther ones never get a turn.
    public const int DefaultQuickStackMaxChests = 200;
    public const float MinRadius = 1f;
    public const float MaxRadius = 100f;
    public const int MinChests = 1;
    public const int MaxChestLimit = 200;

    // The game's own values (used in debug logs for comparison).
    public const float VanillaRadius = 10f;
    public const int VanillaMaxChests = 20;

    private static IConfigEntry<float> _radiusEntry;
    private static IConfigEntry<int> _maxChestsEntry;
    private static IConfigEntry<float> _quickStackRadiusEntry;
    private static IConfigEntry<int> _quickStackMaxChestsEntry;
    private static IConfigEntry<bool> _debugLoggingEntry;
    private static IConfigEntry<bool> _highlightChestsEntry;
    private static string _lastDescription;

    public static float Radius { get; private set; } = DefaultRadius;
    public static int MaxChests { get; private set; } = DefaultMaxChests;
    public static bool DebugLogging { get; private set; }
    public static bool HighlightChests { get; private set; } = true;
    public static float QuickStackRadius { get; private set; } = DefaultRadius;
    public static int QuickStackMaxChests { get; private set; } = DefaultQuickStackMaxChests;
    // False when the quick stack settings are at (or below) the game's own values: nothing to do then.
    public static bool QuickStackExtended => QuickStackRadius > VanillaRadius || QuickStackMaxChests > VanillaMaxChests;

    public static void Reload()
    {
        var defaults = new CraftingRangeSettings();
        var settings = new CraftingRangeSettings
        {
            radiusInTiles = Read(ref _radiusEntry, "radiusInTiles", defaults.radiusInTiles,
                "How far from a crafting station chests are used, in tiles (default 25, game default 10, allowed 1 to 100)."),
            maxChests = Read(ref _maxChestsEntry, "maxChests", defaults.maxChests,
                "How many chests in that radius are used: chests holding materials of the station's recipes first, " +
                "then the closest others (default 100, game default 20 closest, allowed 1 to 200)."),
            highlightChests = Read(ref _highlightChestsEntry, "highlightChests", defaults.highlightChests,
                "true = small marker above the chests a crafting station uses while its menu is open (default true)."),
            quickStackRadiusInTiles = Read(ref _quickStackRadiusEntry, "quickStackRadiusInTiles", defaults.quickStackRadiusInTiles,
                "How far from the player the quick stack to nearby chests key (Q) reaches, in tiles " +
                "(default 25, game default 10, allowed 10 to 100)."),
            quickStackMaxChests = Read(ref _quickStackMaxChestsEntry, "quickStackMaxChests", defaults.quickStackMaxChests,
                "How many of the closest chests the Q key uses (default 200, game default 20, allowed 20 to 200)."),
            debugLogging = Read(ref _debugLoggingEntry, "debugLogging", defaults.debugLogging,
                "true = write what the mod does to Player.log (default false)."),
        };
        Apply(settings);

        string description = Describe();
        if (_lastDescription != null && description != _lastDescription)
        {
            Debug.Log($"[{CraftingRangeMod.MOD_NAME}] Settings changed: {description}");
        }
        _lastDescription = description;
    }

    // Registers the setting's file the first time (writing the default), then reads its "value".
    // An unreadable file gives 0 / false, which Apply turns back into the default.
    private static T Read<T>(ref IConfigEntry<T> entry, string key, T defaultValue, string description)
    {
        try
        {
            if (entry == null)
            {
                entry = API.Config.Register(CraftingRangeMod.MOD_NAME, Section, description, key, defaultValue);
            }
            return entry.Value;
        }
        catch (System.Exception e)
        {
            Debug.LogWarning($"[{CraftingRangeMod.MOD_NAME}] Could not read cfg-{key}.json, using the default: {e.Message}");
            return defaultValue;
        }
    }

    private static void Apply(CraftingRangeSettings settings)
    {
        Radius = settings.radiusInTiles > 0f && !float.IsNaN(settings.radiusInTiles) && !float.IsInfinity(settings.radiusInTiles)
            ? math.clamp(settings.radiusInTiles, MinRadius, MaxRadius)
            : DefaultRadius;
        MaxChests = settings.maxChests > 0
            ? math.clamp(settings.maxChests, MinChests, MaxChestLimit)
            : DefaultMaxChests;
        DebugLogging = settings.debugLogging;
        HighlightChests = settings.highlightChests;
        QuickStackRadius = settings.quickStackRadiusInTiles > 0f && !float.IsNaN(settings.quickStackRadiusInTiles) &&
                           !float.IsInfinity(settings.quickStackRadiusInTiles)
            ? math.clamp(settings.quickStackRadiusInTiles, VanillaRadius, MaxRadius)
            : DefaultRadius;
        QuickStackMaxChests = settings.quickStackMaxChests > 0
            ? math.clamp(settings.quickStackMaxChests, VanillaMaxChests, MaxChestLimit)
            : DefaultQuickStackMaxChests;
    }

    // Used by the in-game menu: write the setting's file, then apply it right away.
    public static void SetRadius(float value) => Write(_radiusEntry, value);
    public static void SetMaxChests(int value) => Write(_maxChestsEntry, value);
    public static void SetQuickStackRadius(float value) => Write(_quickStackRadiusEntry, value);
    public static void SetQuickStackMaxChests(int value) => Write(_quickStackMaxChestsEntry, value);
    public static void SetHighlightChests(bool value) => Write(_highlightChestsEntry, value);

    private static void Write<T>(IConfigEntry<T> entry, T value)
    {
        if (entry == null)
        {
            return;
        }
        entry.Value = value;
        Reload();
    }

    public static string Describe()
    {
        return string.Format(CultureInfo.InvariantCulture,
            "radiusInTiles={0} maxChests={1} quickStackRadiusInTiles={2} quickStackMaxChests={3} highlightChests={4} debugLogging={5}",
            Radius, MaxChests, QuickStackRadius, QuickStackMaxChests, HighlightChests, DebugLogging);
    }
}

// What both mod systems need to call the game's inventory code from the main thread: the same
// singletons and InventoryHandlerShared that the game's InventoryUpdateSystem uses.
public abstract class CraftingRangeSystemBase : SystemBase
{
    protected EntityQuery _networkTimeQuery;
    protected EntityQuery _ecbQuery;
    protected EntityQuery _worldInfoQuery;
    protected EntityQuery _physicsQuery;
    protected EntityQuery _databaseQuery;
    protected EntityQuery _skillTalentsQuery;
    protected EntityQuery _upgradeCostsQuery;
    protected EntityQuery _auxDataQuery;

    protected string _worldLabel = "?";

    protected override void OnCreate()
    {
        base.OnCreate();
        _networkTimeQuery = Singleton<NetworkTime>();
        _ecbQuery = Singleton<BeginSimulationEntityCommandBufferSystem.Singleton>();
        _worldInfoQuery = Singleton<WorldInfoCD>();
        _physicsQuery = Singleton<PhysicsWorldSingleton>();
        _databaseQuery = Singleton<PugDatabase.DatabaseBankCD>();
        _skillTalentsQuery = Singleton<SkillTalentsTableCD>();
        _upgradeCostsQuery = Singleton<UpgradeCostsTableCD>();
        _auxDataQuery = Singleton<InventoryAuxDataSystemDataCD>();
    }

    // Same query options the game uses for these singletons (some live on system entities).
    protected EntityQuery Singleton<T>()
    {
        return GetEntityQuery(new EntityQueryDesc
        {
            All = new[] { ComponentType.ReadOnly<T>() },
            Options = EntityQueryOptions.IncludeSystems,
        });
    }

    // InventoryUpdateSystem does not run either without these.
    protected bool HasInventorySingletons()
    {
        return !(_ecbQuery.IsEmptyIgnoreFilter || _worldInfoQuery.IsEmptyIgnoreFilter || _physicsQuery.IsEmptyIgnoreFilter ||
                 _databaseQuery.IsEmptyIgnoreFilter || _skillTalentsQuery.IsEmptyIgnoreFilter ||
                 _upgradeCostsQuery.IsEmptyIgnoreFilter || _auxDataQuery.IsEmptyIgnoreFilter);
    }

    // Same InventoryHandlerShared the game's InventoryUpdateSystem builds and updates every tick.
    protected InventoryHandlerShared CreateHandler(NetworkTime networkTime)
    {
        EntityCommandBuffer ecb = _ecbQuery.GetSingleton<BeginSimulationEntityCommandBufferSystem.Singleton>()
            .CreateCommandBuffer(World.Unmanaged);

        var handler = new InventoryHandlerShared(ref CheckedStateRef,
            _databaseQuery.GetSingleton<PugDatabase.DatabaseBankCD>(),
            _skillTalentsQuery.GetSingleton<SkillTalentsTableCD>(),
            _upgradeCostsQuery.GetSingleton<UpgradeCostsTableCD>(),
            _auxDataQuery.GetSingleton<InventoryAuxDataSystemDataCD>());
        handler.Update(ref CheckedStateRef, ecb, networkTime);
        return handler;
    }

    // Same validity checks the game makes on inventory1 before any inventory change.
    protected static bool IsUsableInventory(InventoryHandlerShared handler, Entity inventory)
    {
        if (inventory == Entity.Null)
        {
            return false;
        }
        if (!handler.vendingMachineLookup.HasComponent(inventory) &&
            !(handler.inventoryLookup.HasBuffer(inventory) && handler.containedObjectsBufferLookup.HasBuffer(inventory)))
        {
            return false;
        }
        ComponentLookup<EntityDestroyedCD> destroyed = handler.entityDestroyedLookup;
        return !(destroyed.HasComponent(inventory) && destroyed.IsComponentEnabled(inventory));
    }

    // Guest mode: only admins may change inventories or craft (same check as the game).
    protected static bool BlockedByGuestMode(InventoryHandlerShared handler, bool worldIsReadOnly, Entity player)
    {
        return worldIsReadOnly && handler.playerGhostLookup.TryGetComponent(player, out PlayerGhost playerGhost) &&
               playerGhost.adminPrivileges <= 0;
    }

    public static ComponentSystemGroup FindGroupContaining(World world, SystemHandle target)
    {
        foreach (ComponentSystemBase system in world.Systems)
        {
            if (!(system is ComponentSystemGroup group))
            {
                continue;
            }
            using (NativeList<SystemHandle> children = group.GetAllSystems(Allocator.Temp))
            {
                for (int i = 0; i < children.Length; i++)
                {
                    if (children[i] == target)
                    {
                        return group;
                    }
                }
            }
        }
        return null;
    }

    // Logs (once) whether the system group really runs this system on the expected side of InventoryUpdateSystem.
    protected void CheckUpdateOrder(bool mustRunBefore)
    {
        try
        {
            SystemHandle self = SystemHandle;
            SystemHandle inventorySystem = World.GetExistingSystem<InventoryUpdateSystem>();
            ComponentSystemGroup group = FindGroupContaining(World, self);
            if (group == null || inventorySystem == SystemHandle.Null)
            {
                return;
            }
            int selfIndex = -1;
            int inventoryIndex = -1;
            using (NativeList<SystemHandle> children = group.GetAllSystems(Allocator.Temp))
            {
                for (int i = 0; i < children.Length; i++)
                {
                    if (children[i] == self) selfIndex = i;
                    if (children[i] == inventorySystem) inventoryIndex = i;
                }
            }
            bool ok = mustRunBefore ? selfIndex < inventoryIndex : selfIndex > inventoryIndex;
            string what = mustRunBefore ? "crafting" : "quick stack (Q)";
            if (inventoryIndex >= 0 && !ok)
            {
                Debug.LogWarning($"[{CraftingRangeMod.MOD_NAME}] {_worldLabel}: wrong update order for {what} " +
                                 $"({selfIndex} vs InventoryUpdateSystem {inventoryIndex}); it will use the game's range.");
            }
            else if (CraftingRangeConfig.DebugLogging)
            {
                Debug.Log($"[{CraftingRangeMod.MOD_NAME}] {_worldLabel}: update order OK for {what} " +
                          $"({selfIndex} vs InventoryUpdateSystem {inventoryIndex}).");
            }
        }
        catch (System.Exception e)
        {
            Debug.LogWarning($"[{CraftingRangeMod.MOD_NAME}] Could not check update order: {e.Message}");
        }
    }
}

// Runs the queued crafting actions with the extended chest list, right before the game's
// InventoryUpdateSystem (which would otherwise run them with 10 tiles / 20 chests).
// Also notes the "quick stack to nearby chests" (Q) requests for CraftingRangeQuickStackSystem.
// Created explicitly by CraftingRangeMod in the server world and in the client world
// (client-side prediction of the local player's crafts).
[DisableAutoCreation]
[UpdateBefore(typeof(InventoryUpdateSystem))]
public class CraftingRangeSystem : CraftingRangeSystemBase
{
    private EntityQuery _craftBufferQuery;
    private EntityQuery _changeBufferQuery;

    private CraftingRangeQuickStackSystem _quickStackSystem;
    private bool _orderChecked;
    private bool _failed;

    // Adds the system to the group that runs InventoryUpdateSystem, ordered before it.
    // On the server it also adds CraftingRangeQuickStackSystem, ordered after it.
    public static bool TryRegister(World world, string label, bool isServer)
    {
        CraftingRangeSystem existing = world.GetExistingSystemManaged<CraftingRangeSystem>();
        if (existing != null)
        {
            return true;
        }
        SystemHandle inventorySystem = world.GetExistingSystem<InventoryUpdateSystem>();
        if (inventorySystem == SystemHandle.Null)
        {
            return false; // Not created yet; retried next frame.
        }
        ComponentSystemGroup group = FindGroupContaining(world, inventorySystem);
        if (group == null)
        {
            return false;
        }

        CraftingRangeSystem system = world.CreateSystemManaged<CraftingRangeSystem>();
        system._worldLabel = label;
        group.AddSystemToUpdateList(system);

        // Q only on the server: the items for the far chests are sent from there, and the client
        // just receives the flying items and the inventory change.
        if (isServer)
        {
            CraftingRangeQuickStackSystem quickStack = world.CreateSystemManaged<CraftingRangeQuickStackSystem>();
            quickStack.SetLabel(label);
            group.AddSystemToUpdateList(quickStack);
            system._quickStackSystem = quickStack;
        }
        group.SortSystems();
        // Note: no GetType().Name here - the mod loader forbids System.Reflection (MemberInfo).
        Debug.Log($"[{CraftingRangeMod.MOD_NAME}] Extended crafting range active in the {label} world " +
                  "(same group as InventoryUpdateSystem, ordered before it)" +
                  (isServer ? "; extended quick stack (Q) active, ordered after it." : "."));
        return true;
    }

    protected override void OnCreate()
    {
        base.OnCreate();
        _craftBufferQuery = Singleton<CraftBuffer>();
        _changeBufferQuery = Singleton<InventoryChangeBuffer>();
        RequireForUpdate(_craftBufferQuery);
    }

    protected override void OnUpdate()
    {
        if (!_orderChecked)
        {
            _orderChecked = true;
            CheckUpdateOrder(true);
        }
        if (_quickStackSystem != null)
        {
            CollectQuickStacks();
        }
        if (_failed)
        {
            return;
        }

        if (_craftBufferQuery.CalculateEntityCount() != 1)
        {
            return;
        }
        Entity craftBufferEntity = _craftBufferQuery.GetSingletonEntity();
        if (EntityManager.GetBuffer<CraftBuffer>(craftBufferEntity, true).Length == 0)
        {
            return; // Nothing queued: the common case, costs one buffer lookup.
        }
        if (!_networkTimeQuery.TryGetSingleton(out NetworkTime networkTime) || networkTime.IsPartialTick)
        {
            return; // The game only processes crafts on full ticks.
        }
        if (!HasInventorySingletons())
        {
            return;
        }

        // Crafts are rare (a click), so a full sync point here is cheap and keeps every
        // component the crafting code touches safe to use on the main thread.
        EntityManager.CompleteAllTrackedJobs();

        NativeArray<CraftBuffer> queued;
        {
            DynamicBuffer<CraftBuffer> buffer = EntityManager.GetBuffer<CraftBuffer>(craftBufferEntity);
            queued = buffer.ToNativeArray(Allocator.Temp);
            buffer.Clear();
        }

        var leftForGame = new NativeList<CraftBuffer>(Allocator.Temp);
        // Index of the entry being processed; -1 until the loop starts.
        int next = -1;
        try
        {
            ProcessQueue(queued, ref next, leftForGame, networkTime);
        }
        catch (System.Exception e)
        {
            // Never break crafting over this: hand everything not done yet back to the game
            // (vanilla range) and stop interfering.
            _failed = true;
            for (int i = next + 1; i < queued.Length; i++)
            {
                leftForGame.Add(queued[i]);
            }
            Debug.LogError($"[{CraftingRangeMod.MOD_NAME}] Extended crafting range stopped in the {_worldLabel} world, " +
                           $"crafting falls back to the game's range: {e}");
        }
        finally
        {
            if (leftForGame.Length > 0)
            {
                DynamicBuffer<CraftBuffer> buffer = EntityManager.GetBuffer<CraftBuffer>(craftBufferEntity);
                for (int i = 0; i < leftForGame.Length; i++)
                {
                    buffer.Add(leftForGame[i]);
                }
            }
            leftForGame.Dispose();
            queued.Dispose();
        }
    }

    // Notes every "quick stack to nearby chests" (Q) queued this tick, for CraftingRangeQuickStackSystem,
    // which runs right after the game has done its own (vanilla range) quick stack.
    // Read only: the queue and the game's handling of it are left untouched.
    private void CollectQuickStacks()
    {
        if (!CraftingRangeConfig.QuickStackExtended || _changeBufferQuery.CalculateEntityCount() != 1)
        {
            return;
        }
        if (_networkTimeQuery.TryGetSingleton(out NetworkTime networkTime) && networkTime.IsPartialTick)
        {
            return; // The game drops inventory changes queued on partial ticks.
        }
        Entity changeBufferEntity = _changeBufferQuery.GetSingletonEntity();
        DynamicBuffer<InventoryChangeBuffer> changes = EntityManager.GetBuffer<InventoryChangeBuffer>(changeBufferEntity, true);
        for (int i = 0; i < changes.Length; i++)
        {
            InventoryChangeBuffer change = changes[i];
            if (change.inventoryChangeData.inventoryAction == InventoryAction.QuickStackToNearbyChests)
            {
                _quickStackSystem.Enqueue(change.playerEntity, change.inventoryChangeData.inventory1);
            }
        }
    }

    // Mirrors ProcessCraftingJob.Execute (Core Keeper 1.3.1) with the extended chest list.
    private void ProcessQueue(NativeArray<CraftBuffer> queued, ref int next, NativeList<CraftBuffer> leftForGame, NetworkTime networkTime)
    {
        InventoryHandlerShared handler = CreateHandler(networkTime);

        bool worldIsReadOnly = _worldInfoQuery.GetSingleton<WorldInfoCD>().guestMode;
        CollisionWorld collisionWorld = _physicsQuery.GetSingleton<PhysicsWorldSingleton>().CollisionWorld;
        ComponentLookup<ObjectDataCD> objectDataLookup = GetComponentLookup<ObjectDataCD>(true);
        ComponentLookup<LocalTransform> localTransformLookup = GetComponentLookup<LocalTransform>(true);
        ComponentLookup<InventoryAutoTransferEnabledCD> autoTransferLookup = GetComponentLookup<InventoryAutoTransferEnabledCD>(true);

        float radius = CraftingRangeConfig.Radius;
        int maxChests = CraftingRangeConfig.MaxChests;

        for (next = 0; next < queued.Length; next++)
        {
            CraftBuffer entry = queued[next];
            CraftActionData data = entry.craftActionData;

            if (!IsKnownAction(data.craftAction))
            {
                leftForGame.Add(entry); // Unknown to this mod: let the game handle it.
                continue;
            }

            // Guest mode: only admins may craft (same check as the game).
            if (worldIsReadOnly && handler.playerGhostLookup.TryGetComponent(entry.playerEntity, out PlayerGhost playerGhost) &&
                playerGhost.adminPrivileges <= 0)
            {
                continue;
            }

            objectDataLookup.TryGetComponent(data.mainInventoryEntity, out ObjectDataCD mainObjectData);
            localTransformLookup.TryGetComponent(data.mainInventoryEntity, out LocalTransform mainTransform);
            float3 mainPosition = mainTransform.Position;

            var inventories = new NativeList<Entity>(Allocator.Temp);
            try
            {
                if (data.mainInventoryEntity != Entity.Null)
                {
                    inventories.Add(data.mainInventoryEntity);
                }
                int vanillaChestCount = -1;
                if (localTransformLookup.TryGetComponent(data.craftingEntity, out LocalTransform craftingTransform))
                {
                    float3 position = craftingTransform.Position;
                    // Same selection as the menus (CraftingMenuRange), so what the menu offers is what gets crafted.
                    ChestSelector.Select(EntityManager, data.craftingEntity, position, in collisionWorld, in autoTransferLookup,
                        in localTransformLookup, radius, maxChests, ref inventories, null);
                    if (CraftingRangeConfig.DebugLogging)
                    {
                        vanillaChestCount = CountChests(position, ref collisionWorld, ref autoTransferLookup, ref localTransformLookup,
                            CraftingRangeConfig.VanillaRadius, CraftingRangeConfig.VanillaMaxChests);
                    }
                }

                if (inventories.Length == 0 || inventories[0] == Entity.Null)
                {
                    Debug.LogError("Craft got null inventory, are you sure it has a GhostComponent?");
                    continue;
                }

                if (CraftingRangeConfig.DebugLogging)
                {
                    int chests = data.mainInventoryEntity != Entity.Null ? inventories.Length - 1 : inventories.Length;
                    Debug.Log($"[{CraftingRangeMod.MOD_NAME}] {_worldLabel}: {data.craftAction} objectId={data.objectId} " +
                              $"amount={data.amount} chests={chests} (game would use {vanillaChestCount}) " +
                              $"radius={radius.ToString(CultureInfo.InvariantCulture)} maxChests={maxChests}");
                }

                RunAction(ref handler, data, mainObjectData, mainPosition, inventories);

                if (!handler.isServer)
                {
                    MarkInventoriesInteracted(handler, entry, inventories);
                }
            }
            finally
            {
                inventories.Dispose();
            }
        }
    }

    // Same calls and arguments as the switch in ProcessCraftingJob.Execute.
    private static void RunAction(ref InventoryHandlerShared handler, CraftActionData data, ObjectDataCD mainObjectData,
        float3 mainPosition, NativeList<Entity> inventories)
    {
        switch (data.craftAction)
        {
            case CraftAction.Craft:
                InventoryUtility.Craft(in handler, inventories[0], mainObjectData, inventories,
                    new CanCraftObjectsBuffer { objectID = data.objectId, amount = data.amount },
                    data.additionalFreeAmount, mainPosition, true, data.playerEntity, data.craftingEntity);
                break;
            case CraftAction.CraftParchmentRecipe:
                InventoryUtility.CraftParchmentRecipe(in handler, inventories[0], data.objectId, data.int0, data.int1);
                break;
            case CraftAction.Upgrade:
                InventoryUtility.Upgrade(in handler, data.targetInventoryEntity, data.int0, data.objectId, inventories,
                    data.int1, data.bool0);
                break;
            case CraftAction.RepairOrReinforce:
                InventoryUtility.RepairOrReinforce(in handler, data.targetInventoryEntity, data.int0, data.objectId, inventories,
                    data.int1, data.craftingEntity, data.playerEntity, data.bool0, data.bool1);
                break;
            case CraftAction.SetupCookBookRecipe:
                InventoryUtility.SetupCookBookRecipe(in handler, data.craftingEntity, data.playerEntity,
                    data.targetInventoryEntity, data.bool0, inventories, data.objectId, data.int0);
                break;
            case CraftAction.ActivateRecipeSlot:
                InventoryUtility.ActivateRecipeSlot(in handler, data.craftingEntity, data.playerEntity, inventories,
                    data.int0, data.bool0, data.int1);
                break;
            case CraftAction.RepairOrReinforceAllItems:
                InventoryUtility.RepairAllItems(in handler, data.targetInventoryEntity, inventories, data.craftingEntity,
                    data.playerEntity, data.bool0);
                break;
        }
    }

    private static bool IsKnownAction(CraftAction action)
    {
        switch (action)
        {
            case CraftAction.Craft:
            case CraftAction.CraftParchmentRecipe:
            case CraftAction.Upgrade:
            case CraftAction.RepairOrReinforce:
            case CraftAction.SetupCookBookRecipe:
            case CraftAction.ActivateRecipeSlot:
            case CraftAction.RepairOrReinforceAllItems:
                return true;
            default:
                return false;
        }
    }

    // Client prediction: the game marks every inventory a predicted craft touched, so the client
    // keeps them predicted and applies the server's result right away (InventoryUpdateSystem.MarkInventoriesInteracted).
    private static void MarkInventoriesInteracted(InventoryHandlerShared handler, CraftBuffer entry, NativeList<Entity> inventories)
    {
        ComponentLookup<MoveToPredictedByCombatOrInventoryInteractionCD> lookup = handler.moveToPredictedByCombatInteractionLookup;
        NetworkTick tick = handler.currentTick;
        TryMarkInteracted(ref lookup, entry.craftActionData.targetInventoryEntity, tick);
        TryMarkInteracted(ref lookup, entry.craftActionData.craftingEntity, tick);
        for (int i = 0; i < inventories.Length; i++)
        {
            TryMarkInteracted(ref lookup, inventories[i], tick);
        }
    }

    private static void TryMarkInteracted(ref ComponentLookup<MoveToPredictedByCombatOrInventoryInteractionCD> lookup, Entity entity, NetworkTick tick)
    {
        if (lookup.HasComponent(entity))
        {
            lookup.GetRefRW(entity).ValueRW.SetLastInteractionTick(tick);
        }
    }

    public static int CountChests(float3 position, ref CollisionWorld collisionWorld,
        ref ComponentLookup<InventoryAutoTransferEnabledCD> autoTransferLookup, ref ComponentLookup<LocalTransform> localTransformLookup,
        float radius, int maxChests)
    {
        var list = new NativeList<Entity>(Allocator.Temp);
        try
        {
            InventoryUtility.GetNearbyChestsByDistance(in position, in collisionWorld, in autoTransferLookup,
                in localTransformLookup, ref list, radius, maxChests);
            return list.Length;
        }
        finally
        {
            list.Dispose();
        }
    }
}

// Extended quick stack (Q), server only, right AFTER the game's InventoryUpdateSystem.
//
// How the game's Q works: it does not put items into chests directly. It drops each item at the
// player (InventoryUtility.DropItem) with PickUpItemCD { state = BlockPickupUntilReEnterStart,
// targetEntity = chest }, and the pickup system pulls it to the chest, which takes it on arrival.
// In that state StartPickUpJob.CheckIfCanPickup cancels the pull when the chest is further from the
// item than the chest's AutoPickUpItemCD.pickupDistance: the item then lies at the player's feet and
// the player picks it back up. That is why running the game's Q with a bigger chest list (mod v1.0)
// made items fly out and come back.
// So the game keeps doing its own Q with its own range. Then this system sends what is left to the
// chests the game did not use (further than 10 tiles / past the 20 closest), closest first, with the
// same flying item, created by EntityUtility.DropNewEntity(pullTowards = chest, ignoreRayChecks).
// That gives PickUpItemCD { state = ForcePickUp }, which has no distance check. Same rules as the
// game's Q: only item types the chest already holds, locked slots skipped, only what fits.
// Server only: clients see the flying items and the inventory change through the normal sync.
// If an item cannot reach its chest after all, the game drops it on the ground (nothing is lost).
[DisableAutoCreation]
[UpdateAfter(typeof(InventoryUpdateSystem))]
public class CraftingRangeQuickStackSystem : CraftingRangeSystemBase
{
    private struct PendingQuickStack
    {
        public Entity Player;
        public Entity Inventory;
    }

    private readonly List<PendingQuickStack> _pending = new List<PendingQuickStack>();
    private bool _orderChecked;
    private bool _failed;

    public void SetLabel(string label)
    {
        _worldLabel = label;
    }

    public void Enqueue(Entity player, Entity inventory)
    {
        if (_failed || _pending.Count >= 64)
        {
            return;
        }
        _pending.Add(new PendingQuickStack { Player = player, Inventory = inventory });
    }

    protected override void OnUpdate()
    {
        if (!_orderChecked)
        {
            _orderChecked = true;
            CheckUpdateOrder(false);
        }
        if (_pending.Count == 0)
        {
            return;
        }
        try
        {
            if (_failed || !_networkTimeQuery.TryGetSingleton(out NetworkTime networkTime) || !HasInventorySingletons())
            {
                return;
            }

            // The game's inventory jobs for this tick (its own quick stack included) must be done first.
            EntityManager.CompleteAllTrackedJobs();

            InventoryHandlerShared handler = CreateHandler(networkTime);
            EntityCommandBuffer ecb = _ecbQuery.GetSingleton<BeginSimulationEntityCommandBufferSystem.Singleton>()
                .CreateCommandBuffer(World.Unmanaged);
            BlobAssetReference<PugDatabase.PugDatabaseBank> database =
                _databaseQuery.GetSingleton<PugDatabase.DatabaseBankCD>().databaseBankBlob;
            bool worldIsReadOnly = _worldInfoQuery.GetSingleton<WorldInfoCD>().guestMode;
            CollisionWorld collisionWorld = _physicsQuery.GetSingleton<PhysicsWorldSingleton>().CollisionWorld;
            ComponentLookup<LocalTransform> localTransformLookup = GetComponentLookup<LocalTransform>(true);
            ComponentLookup<InventoryAutoTransferEnabledCD> autoTransferLookup = GetComponentLookup<InventoryAutoTransferEnabledCD>(true);
            float radius = CraftingRangeConfig.QuickStackRadius;
            int maxChests = CraftingRangeConfig.QuickStackMaxChests;

            foreach (PendingQuickStack request in _pending)
            {
                if (BlockedByGuestMode(handler, worldIsReadOnly, request.Player))
                {
                    continue;
                }
                Entity from = request.Inventory;
                if (!IsUsableInventory(handler, from) || !localTransformLookup.TryGetComponent(from, out LocalTransform fromTransform))
                {
                    continue;
                }
                float3 position = fromTransform.Position;

                var chests = new NativeList<Entity>(Allocator.Temp);
                var vanillaChests = new NativeList<Entity>(Allocator.Temp);
                try
                {
                    InventoryUtility.GetNearbyChestsByDistance(in position, in collisionWorld, in autoTransferLookup,
                        in localTransformLookup, ref chests, radius, maxChests);
                    // The chests the game itself just used (same call the game makes for Q).
                    InventoryUtility.GetNearbyChestsByDistance(in position, in collisionWorld, in autoTransferLookup,
                        in localTransformLookup, ref vanillaChests, CraftingRangeConfig.VanillaRadius, CraftingRangeConfig.VanillaMaxChests);

                    int slotsBefore = CountFilledSlots(handler, from);
                    int extraChests = 0;
                    int chestsReached = 0;
                    int itemsSent = 0;
                    for (int i = 0; i < chests.Length; i++)
                    {
                        Entity chest = chests[i];
                        // Skip the game's chests: items flying to them are still on their way, and
                        // their free space is already promised to those items.
                        if (chest == from || vanillaChests.Contains(chest) || !IsUsableInventory(handler, chest) ||
                            !EntityManager.HasBuffer<ContainedObjectsBuffer>(chest))
                        {
                            continue;
                        }
                        extraChests++;
                        int sent = SendMatchingItems(ecb, database, from, chest, position);
                        itemsSent += sent;
                        if (sent > 0)
                        {
                            chestsReached++;
                        }
                    }

                    if (CraftingRangeConfig.DebugLogging)
                    {
                        int slotsAfter = CountFilledSlots(handler, from);
                        float farthest = 0f;
                        for (int i = 0; i < chests.Length; i++)
                        {
                            if (localTransformLookup.TryGetComponent(chests[i], out LocalTransform chestTransform))
                            {
                                farthest = math.max(farthest, math.distance(position.xz, chestTransform.Position.xz));
                            }
                        }
                        string limit = chests.Length >= maxChests
                            ? " LIMIT REACHED: chests farther than that were not checked (raise quickStackMaxChests)"
                            : "";
                        Debug.Log($"[{CraftingRangeMod.MOD_NAME}] {_worldLabel}: quick stack (Q): game used {vanillaChests.Length} chests, " +
                                  $"mod checked {extraChests} more (radius={radius.ToString(CultureInfo.InvariantCulture)} maxChests={maxChests}, " +
                                  $"farthest chest {farthest.ToString("0.#", CultureInfo.InvariantCulture)} tiles){limit} " +
                                  $"and sent {itemsSent} items flying to {chestsReached} of them; filled inventory slots {slotsBefore} -> {slotsAfter}");
                    }
                }
                finally
                {
                    chests.Dispose();
                    vanillaChests.Dispose();
                }
            }
        }
        catch (System.Exception e)
        {
            // The game's own quick stack already ran this tick; only the extra range is lost.
            _failed = true;
            Debug.LogError($"[{CraftingRangeMod.MOD_NAME}] Extended quick stack stopped in the {_worldLabel} world, " +
                           $"Q keeps the game's range: {e}");
        }
        finally
        {
            _pending.Clear();
        }
    }

    // The game's stack size for quick stack (InventoryUtility.TryQuickStackItemIntoChest).
    private const int MaxStack = 9999;

    // Sends every item of `from` that `chest` already holds (same object and variation) flying to the
    // chest, as much as fits. Same rules as the game's Q. Returns how many items (slots) were sent.
    private int SendMatchingItems(EntityCommandBuffer ecb, BlobAssetReference<PugDatabase.PugDatabaseBank> database,
        Entity from, Entity chest, float3 position)
    {
        // Free space in the chest: room left on each item type's stacks, and empty slots.
        var room = new Dictionary<long, int>();
        int emptySlots = 0;
        DynamicBuffer<ContainedObjectsBuffer> chestItems = EntityManager.GetBuffer<ContainedObjectsBuffer>(chest, true);
        for (int i = 0; i < chestItems.Length; i++)
        {
            ContainedObjectsBuffer item = chestItems[i];
            if (item.objectID == ObjectID.None)
            {
                emptySlots++;
                continue;
            }
            long key = Key(item);
            room.TryGetValue(key, out int left);
            room[key] = left + math.max(0, MaxStack - item.amount);
        }
        if (room.Count == 0)
        {
            return 0;
        }

        DynamicBuffer<InventoryBuffer> ranges = EntityManager.GetBuffer<InventoryBuffer>(from, true);
        bool hasLocks = EntityManager.HasBuffer<LockedObjectsBuffer>(from);
        DynamicBuffer<LockedObjectsBuffer> locks = hasLocks ? EntityManager.GetBuffer<LockedObjectsBuffer>(from, true) : default;
        DynamicBuffer<ContainedObjectsBuffer> items = EntityManager.GetBuffer<ContainedObjectsBuffer>(from);

        int sent = 0;
        for (int r = 0; r < ranges.Length; r++)
        {
            int start = ranges[r].startIndex;
            int end = math.min(start + ranges[r].size, items.Length);
            for (int i = start; i < end; i++)
            {
                ContainedObjectsBuffer item = items[i];
                if (item.objectID == ObjectID.None || (hasLocks && i < locks.Length && locks[i].Value))
                {
                    continue;
                }
                long key = Key(item);
                if (!room.TryGetValue(key, out int stackRoom))
                {
                    continue; // The chest does not hold this item type.
                }

                int amount;
                bool stackable = PugDatabase.GetEntityObjectInfo(item.objectID, database, 0).isStackable;
                if (!stackable)
                {
                    // One per slot; for these items "amount" can be durability, so the whole entry moves.
                    if (emptySlots <= 0)
                    {
                        continue;
                    }
                    emptySlots--;
                    amount = item.amount;
                }
                else
                {
                    int onStacks = math.min(item.amount, stackRoom);
                    int rest = item.amount - onStacks;
                    int newStacks = math.min(emptySlots, (rest + MaxStack - 1) / MaxStack);
                    int onNewStacks = math.min(rest, newStacks * MaxStack);
                    amount = onStacks + onNewStacks;
                    if (amount <= 0)
                    {
                        continue;
                    }
                    emptySlots -= newStacks;
                    room[key] = stackRoom - onStacks + (newStacks * MaxStack - onNewStacks);
                }

                // Same item entity the game drops for its own Q, pulled to the chest (ForcePickUp).
                var flying = new ContainedObjectsBuffer
                {
                    objectData = new ObjectDataCD { objectID = item.objectID, amount = amount, variation = item.variation },
                    auxDataIndex = item.auxDataIndex,
                };
                EntityUtility.DropNewEntity(ecb, flying, position, database, chest, false, true);

                if (amount >= item.amount)
                {
                    items[i] = default;
                }
                else
                {
                    item.objectData.amount -= amount;
                    items[i] = item;
                }
                sent++;
            }
        }
        return sent;
    }

    private static long Key(ContainedObjectsBuffer item)
    {
        return ((long)(int)item.objectID << 32) | (uint)item.variation;
    }

    private static int CountFilledSlots(InventoryHandlerShared handler, Entity inventory)
    {
        if (!handler.containedObjectsBufferLookup.TryGetBuffer(inventory, out DynamicBuffer<ContainedObjectsBuffer> contents))
        {
            return -1;
        }
        int filled = 0;
        for (int i = 0; i < contents.Length; i++)
        {
            if (contents[i].objectID != ObjectID.None)
            {
                filled++;
            }
        }
        return filled;
    }
}

// Makes the crafting menus (recipe availability, material counts, cookbook, upgrade forge...)
// see the extended chest list.
public static class CraftingMenuRange
{
    private static bool _installed;
    private static int _lastRefreshFrame = -1;
    private static bool _failed;
    // The chest selection is recomputed at most this often while a menu stays open in the same place.
    private const float RecheckSeconds = 0.5f;

    private class MenuSelection
    {
        public Entity Station;
        public float3 Position;
        public float Radius;
        public int MaxChests;
        public float NextCheck = -1f;
        public int LoggedCount = -1;
        public readonly List<Entity> Chests = new List<Entity>();
        public readonly HashSet<Entity> Relevant = new HashSet<Entity>();
    }

    private static readonly Dictionary<CraftingHandler, MenuSelection> _selections = new Dictionary<CraftingHandler, MenuSelection>();

    private struct CraftingRangeMenuUpdate
    {
    }

    // Adds a step at the very start of the frame's Update phase, before every MonoBehaviour.Update
    // and LateUpdate that reads the chest list.
    public static void Install()
    {
        if (_installed)
        {
            return;
        }
        try
        {
            PlayerLoopSystem root = PlayerLoop.GetCurrentPlayerLoop();
            if (root.subSystemList == null)
            {
                return;
            }
            for (int i = 0; i < root.subSystemList.Length; i++)
            {
                if (root.subSystemList[i].type != typeof(UnityEngine.PlayerLoop.Update))
                {
                    continue;
                }
                PlayerLoopSystem update = root.subSystemList[i];
                var children = new List<PlayerLoopSystem>(update.subSystemList ?? new PlayerLoopSystem[0]);
                children.RemoveAll(s => s.type == typeof(CraftingRangeMenuUpdate));
                children.Insert(0, new PlayerLoopSystem
                {
                    type = typeof(CraftingRangeMenuUpdate),
                    updateDelegate = RefreshIfNeeded,
                });
                update.subSystemList = children.ToArray();
                root.subSystemList[i] = update;
                PlayerLoop.SetPlayerLoop(root);
                _installed = true;
                return;
            }
        }
        catch (System.Exception e)
        {
            Debug.LogWarning($"[{CraftingRangeMod.MOD_NAME}] Could not hook the frame start, menus are refreshed later in the frame: {e.Message}");
        }
    }

    public static void Uninstall()
    {
        if (!_installed)
        {
            return;
        }
        _installed = false;
        try
        {
            PlayerLoopSystem root = PlayerLoop.GetCurrentPlayerLoop();
            if (root.subSystemList == null)
            {
                return;
            }
            for (int i = 0; i < root.subSystemList.Length; i++)
            {
                PlayerLoopSystem phase = root.subSystemList[i];
                if (phase.subSystemList == null)
                {
                    continue;
                }
                var children = new List<PlayerLoopSystem>(phase.subSystemList);
                if (children.RemoveAll(s => s.type == typeof(CraftingRangeMenuUpdate)) > 0)
                {
                    phase.subSystemList = children.ToArray();
                    root.subSystemList[i] = phase;
                }
            }
            PlayerLoop.SetPlayerLoop(root);
        }
        catch (System.Exception)
        {
        }
    }

    public static void RefreshIfNeeded()
    {
        if (_failed)
        {
            return;
        }
        int frame = Time.frameCount;
        if (frame == _lastRefreshFrame)
        {
            return;
        }
        _lastRefreshFrame = frame;

        try
        {
            bool markersShown = false;
            Manager main = Manager.main;
            if (main != null && main.player != null && Manager.ui != null && Manager.ui.isAnyInventoryShowing)
            {
                PlayerController player = main.player;
                PugQuerySystem querySystem = player.querySystem;
                if (querySystem != null && querySystem.World != null && querySystem.World.IsCreated)
                {
                    CraftingHandler active = player.activeCraftingHandler;
                    CraftingHandler own = player.playerCraftingHandler;
                    if (active != null)
                    {
                        MenuSelection selection = Refresh(active, querySystem);
                        // Markers only for a crafting station's menu: not for the player's own inventory,
                        // and not for an opened chest (chests also get an active crafting handler).
                        if (selection != null && active != own && IsStationMenuOpen() && IsStation(active, querySystem.EntityManager))
                        {
                            ChestMarkers.Show(selection.Chests, selection.Relevant);
                            markersShown = true;
                        }
                    }
                    if (own != null && own != active)
                    {
                        Refresh(own, querySystem);
                    }
                }
            }
            if (!markersShown)
            {
                ChestMarkers.Hide();
            }
        }
        catch (System.Exception e)
        {
            // Never break the UI over this: menus fall back to the game's range.
            _failed = true;
            ChestMarkers.Hide();
            Debug.LogError($"[{CraftingRangeMod.MOD_NAME}] Crafting menus stopped using the extended range: {e}");
        }
    }

    // activeCraftingHandler keeps pointing at the last station after its menu closes, so opening a chest
    // afterwards would still "see" that station: check which UI is actually on screen.
    private static bool IsStationMenuOpen()
    {
        UIManager ui = Manager.ui;
        return ui != null && !ui.isChestInventoryUIShowing &&
               (ui.isCraftingUIShowing || ui.isUpgradeForgeUIShowing || ui.isSalvageAndRepairUIShowing);
    }

    // A chest is an inventory that items can be auto-transferred into; a crafting station is not.
    private static bool IsStation(CraftingHandler handler, EntityManager entityManager)
    {
        Entity entity = handler.craftingEntity;
        return entity != Entity.Null && entityManager.Exists(entity) &&
               !entityManager.HasComponent<InventoryAutoTransferEnabledCD>(entity);
    }

    private static MenuSelection Refresh(CraftingHandler handler, PugQuerySystem querySystem)
    {
        Entity craftingEntity = handler.craftingEntity;
        EntityManager entityManager = querySystem.EntityManager;
        if (craftingEntity == Entity.Null || !entityManager.Exists(craftingEntity) ||
            !entityManager.HasComponent<LocalTransform>(craftingEntity))
        {
            return null;
        }

        // Same frame and position as the menus: returns the list object they will all read.
        List<Entity> cached = handler.GetNearbyChests();
        if (cached == null)
        {
            return null;
        }
        int vanillaCount = cached.Count;

        float3 position = entityManager.GetComponentData<LocalTransform>(craftingEntity).Position;
        if (!_selections.TryGetValue(handler, out MenuSelection selection))
        {
            selection = new MenuSelection();
            _selections[handler] = selection;
        }
        float now = Time.realtimeSinceStartup;
        bool stale = now >= selection.NextCheck || selection.Station != craftingEntity ||
                     math.distancesq(selection.Position, position) > 0.0001f ||
                     selection.Radius != CraftingRangeConfig.Radius || selection.MaxChests != CraftingRangeConfig.MaxChests;
        if (stale)
        {
            Select(selection, craftingEntity, position, querySystem);
            selection.NextCheck = now + RecheckSeconds;
        }

        // A chest picked up or destroyed since the last selection must not reach the menus.
        cached.Clear();
        for (int i = 0; i < selection.Chests.Count; i++)
        {
            Entity chest = selection.Chests[i];
            if (entityManager.Exists(chest))
            {
                cached.Add(chest);
            }
        }

        if (CraftingRangeConfig.DebugLogging && selection.LoggedCount != cached.Count)
        {
            selection.LoggedCount = cached.Count;
            Debug.Log($"[{CraftingRangeMod.MOD_NAME}] menu ({handler.craftingType}): {cached.Count} chests, " +
                      $"{selection.Relevant.Count} with materials for this station (game would show {vanillaCount}) at " +
                      $"{position.x.ToString("0.#", CultureInfo.InvariantCulture)},{position.z.ToString("0.#", CultureInfo.InvariantCulture)}");
        }
        return selection;
    }

    private static void Select(MenuSelection selection, Entity craftingEntity, float3 position, PugQuerySystem querySystem)
    {
        selection.Station = craftingEntity;
        selection.Position = position;
        selection.Radius = CraftingRangeConfig.Radius;
        selection.MaxChests = CraftingRangeConfig.MaxChests;
        selection.Chests.Clear();
        selection.Relevant.Clear();

        // Same physics world the game's CraftingHandler.GetNearbyChests uses.
#pragma warning disable CS0618
        CollisionWorld collisionWorld = querySystem.GetSingleton<PhysicsWorldSingleton>().CollisionWorld;
#pragma warning restore CS0618
        ComponentLookup<InventoryAutoTransferEnabledCD> autoTransferLookup = querySystem.GetComponentLookup<InventoryAutoTransferEnabledCD>(true);
        ComponentLookup<LocalTransform> localTransformLookup = querySystem.GetComponentLookup<LocalTransform>(true);

        var chests = new NativeList<Entity>(Allocator.Temp);
        try
        {
            ChestSelector.Select(querySystem.EntityManager, craftingEntity, position, in collisionWorld, in autoTransferLookup,
                in localTransformLookup, selection.Radius, selection.MaxChests, ref chests, selection.Relevant);
            for (int i = 0; i < chests.Length; i++)
            {
                selection.Chests.Add(chests[i]);
            }
        }
        finally
        {
            chests.Dispose();
        }
    }
}

// Picks the chests a crafting station uses. Shared by the menus (client) and the craft itself
// (server and client prediction), so both always agree.
// The game takes the 20 closest chests, whatever they hold: in a big storage room a chest with the
// missing material can be in range and still be ignored. Here every chest in the radius is looked at;
// chests holding a material of one of the station's recipes come first, then the others, nearest first
// in each group, up to maxChests. Stations without a recipe list (upgrade forge, cooking pot...) get the
// closest chests, as in the game.
public static class ChestSelector
{
    // Upper bound for the chests looked at in one search.
    private const int ScanLimit = 1000;

    private static readonly Dictionary<ObjectID, ObjectID[]> _recipeMaterials = new Dictionary<ObjectID, ObjectID[]>();
    private static readonly HashSet<ObjectID> _materials = new HashSet<ObjectID>();

    // Appends the chosen chests to result. relevant (optional) receives the chests holding materials.
    public static void Select(EntityManager entityManager, Entity craftingEntity, float3 position, in CollisionWorld collisionWorld,
        in ComponentLookup<InventoryAutoTransferEnabledCD> autoTransferLookup, in ComponentLookup<LocalTransform> localTransformLookup,
        float radius, int maxChests, ref NativeList<Entity> result, HashSet<Entity> relevant)
    {
        var candidates = new NativeList<Entity>(Allocator.Temp);
        var others = new NativeList<Entity>(Allocator.Temp);
        try
        {
            InventoryUtility.GetNearbyChestsByDistance(in position, in collisionWorld, in autoTransferLookup,
                in localTransformLookup, ref candidates, radius, ScanLimit);
            CollectMaterials(entityManager, craftingEntity);

            int added = 0;
            for (int i = 0; i < candidates.Length; i++)
            {
                Entity chest = candidates[i];
                if (_materials.Count > 0 && HoldsMaterial(entityManager, chest))
                {
                    if (added < maxChests)
                    {
                        result.Add(chest);
                        relevant?.Add(chest);
                        added++;
                    }
                }
                else
                {
                    others.Add(chest);
                }
            }
            for (int i = 0; i < others.Length && added < maxChests; i++)
            {
                result.Add(others[i]);
                added++;
            }
        }
        finally
        {
            candidates.Dispose();
            others.Dispose();
        }
    }

    // Every material of every recipe the station can craft.
    private static void CollectMaterials(EntityManager entityManager, Entity craftingEntity)
    {
        _materials.Clear();
        if (craftingEntity == Entity.Null || !entityManager.Exists(craftingEntity) ||
            !entityManager.HasBuffer<CanCraftObjectsBuffer>(craftingEntity))
        {
            return;
        }
        DynamicBuffer<CanCraftObjectsBuffer> recipes = entityManager.GetBuffer<CanCraftObjectsBuffer>(craftingEntity, true);
        for (int i = 0; i < recipes.Length; i++)
        {
            ObjectID recipe = recipes[i].objectID;
            if ((int)recipe == 0)
            {
                continue;
            }
            foreach (ObjectID material in MaterialsOf(recipe))
            {
                _materials.Add(material);
            }
        }
    }

    private static ObjectID[] MaterialsOf(ObjectID recipe)
    {
        if (_recipeMaterials.TryGetValue(recipe, out ObjectID[] materials))
        {
            return materials;
        }
        var list = new List<ObjectID>();
        try
        {
            ObjectInfo info = PugDatabase.GetObjectInfo(recipe, 0);
            if (info != null && info.requiredObjectsToCraft != null)
            {
                foreach (CraftingObject material in info.requiredObjectsToCraft)
                {
                    if ((int)material.objectID != 0)
                    {
                        list.Add(material.objectID);
                    }
                }
            }
        }
        catch (System.Exception)
        {
            // Unknown recipe: no materials, the chests are then ordered by distance only.
        }
        materials = list.ToArray();
        _recipeMaterials[recipe] = materials;
        return materials;
    }

    private static bool HoldsMaterial(EntityManager entityManager, Entity chest)
    {
        if (!entityManager.HasBuffer<ContainedObjectsBuffer>(chest))
        {
            return false;
        }
        DynamicBuffer<ContainedObjectsBuffer> items = entityManager.GetBuffer<ContainedObjectsBuffer>(chest, true);
        for (int i = 0; i < items.Length; i++)
        {
            ObjectID id = items[i].objectID;
            if ((int)id != 0 && _materials.Contains(id))
            {
                return true;
            }
        }
        return false;
    }
}

// Small pixel-art gem (like the map markers) above each chest a crafting station uses, while the
// station's menu is open: gold = holds a material for the station's recipes, blue-gray = in range
// but nothing useful. The gem is a 7x7 texture built at runtime. Plain sprites parented to the chest's graphical object (as Health Keeper does with its bars),
// so they follow the game's camera and render origin.
public static class ChestMarkers
{
    // On-screen size in tiles: one texture pixel = one game pixel (16 per tile).
    private const float PixelsPerTile = 16f;
    // Height above the chest along the camera's "up", in tiles.
    private const float Lift = 0.9f;
    // Toward the camera so the marker draws over walls and objects (Enemy Health Bars' over-objects offset).
    private static readonly Vector3 Offset = new Vector3(0f, 0.5f + 1.625f, -2.4375f);
    // Cut gem pointing down, like the map markers. D = outline, H = highlight, C = body, S = shade,
    // . = transparent. Top row first; every row has the same width.
    private static readonly string[] Gem =
    {
        "..DDDDD..",
        ".DHHCCCD.",
        "DHHCCCCCD",
        "DHCCCCCSD",
        ".DCCCCSD.",
        "..DCCSD..",
        "...DSD...",
        "....D....",
    };

    private class Marker
    {
        public GameObject Root;
        public SpriteRenderer Icon;
        public EntityMonoBehaviour Mono;
        public int SeenFrame;
    }

    private static readonly Dictionary<Entity, Marker> _markers = new Dictionary<Entity, Marker>();
    private static readonly Stack<Marker> _pool = new Stack<Marker>();
    private static readonly List<Entity> _stale = new List<Entity>();
    private static Transform _container;
    private static Sprite _goldGem;
    private static Sprite _grayGem;
    private static int _frame;

    public static void Show(List<Entity> chests, HashSet<Entity> relevant)
    {
        Camera camera = Manager.main != null && Manager.camera != null ? Manager.camera.gameCamera : null;
        MemoryManager memory = Manager.main != null ? Manager.memory : null;
        bool hideUI = Manager.prefs != null && Manager.prefs.hideInGameUI;
        if (!CraftingRangeConfig.HighlightChests || camera == null || memory == null || hideUI)
        {
            Hide();
            return;
        }
        EnsureResources();
        _frame++;
        Quaternion facing = camera.transform.rotation;

        foreach (Entity chest in chests)
        {
            // Only chests the game is drawing right now have a graphical object.
            if (!memory.TryGetEntityMono(chest, out EntityMonoBehaviour mono) || mono == null ||
                !mono.entityExist || mono.entity != chest)
            {
                continue;
            }
            if (!_markers.TryGetValue(chest, out Marker marker) || marker.Root == null)
            {
                marker = Rent();
                _markers[chest] = marker;
            }
            marker.SeenFrame = _frame;
            if (marker.Mono != mono || marker.Root.transform.parent != mono.transform)
            {
                marker.Mono = mono;
                marker.Root.transform.SetParent(mono.transform, false);
            }
            if (!marker.Root.activeSelf)
            {
                marker.Root.SetActive(true);
            }

            Transform root = marker.Root.transform;
            root.localPosition = Offset;
            root.rotation = facing;
            root.position += facing * Vector3.up * Lift;
            // Cancel the graphical object's own scale so sizes are in tiles.
            Vector3 parentScale = root.parent != null ? root.parent.lossyScale : Vector3.one;
            root.localScale = new Vector3(SafeInverse(parentScale.x), SafeInverse(parentScale.y), SafeInverse(parentScale.z));
            bool useful = relevant != null && relevant.Contains(chest);
            Sprite sprite = useful ? _goldGem : _grayGem;
            if (marker.Icon.sprite != sprite)
            {
                marker.Icon.sprite = sprite;
                // Chests without materials are the majority in a storage room: keep them faint so the
                // gold ones stand out.
                marker.Icon.color = useful ? Color.white : new Color(1f, 1f, 1f, 0.45f);
            }
        }

        _stale.Clear();
        foreach (KeyValuePair<Entity, Marker> pair in _markers)
        {
            if (pair.Value.SeenFrame != _frame)
            {
                _stale.Add(pair.Key);
            }
        }
        foreach (Entity chest in _stale)
        {
            Return(_markers[chest]);
            _markers.Remove(chest);
        }
    }

    public static void Hide()
    {
        if (_markers.Count == 0)
        {
            return;
        }
        try
        {
            foreach (Marker marker in _markers.Values)
            {
                Return(marker);
            }
        }
        catch (System.Exception)
        {
            // Destroyed together with a chest's graphical object: nothing left to hide.
        }
        _markers.Clear();
    }

    private static float SafeInverse(float value)
    {
        return math.abs(value) > 0.0001f ? 1f / value : 1f;
    }

    private static void EnsureResources()
    {
        if (_container == null)
        {
            var container = new GameObject("ChestKeeperMarkers");
            Object.DontDestroyOnLoad(container);
            _container = container.transform;
        }
        if (_goldGem == null)
        {
            _goldGem = CreateGem(new Color32(90, 61, 10, 255), new Color32(242, 201, 76, 255), new Color32(255, 243, 176, 255),
                new Color32(200, 150, 42, 255));
        }
        if (_grayGem == null)
        {
            _grayGem = CreateGem(new Color32(44, 58, 71, 255), new Color32(159, 180, 199, 255), new Color32(225, 235, 243, 255),
                new Color32(111, 131, 150, 255));
        }
    }

    private static Sprite CreateGem(Color32 outline, Color32 body, Color32 highlight, Color32 shade)
    {
        int width = Gem[0].Length;
        int height = Gem.Length;
        var texture = new Texture2D(width, height, TextureFormat.RGBA32, false);
        texture.filterMode = FilterMode.Point;
        texture.wrapMode = TextureWrapMode.Clamp;
        for (int row = 0; row < height; row++)
        {
            for (int x = 0; x < width; x++)
            {
                char c = Gem[row][x];
                Color32 color = c == 'D' ? outline : c == 'C' ? body : c == 'H' ? highlight : c == 'S' ? shade
                    : new Color32(0, 0, 0, 0);
                // Texture rows go bottom-up.
                texture.SetPixel(x, height - 1 - row, color);
            }
        }
        texture.Apply();
        return Sprite.Create(texture, new Rect(0f, 0f, width, height), new Vector2(0.5f, 0.5f), PixelsPerTile);
    }

    private static Marker Rent()
    {
        while (_pool.Count > 0)
        {
            Marker pooled = _pool.Pop();
            if (pooled.Root != null)
            {
                return pooled;
            }
        }
        var marker = new Marker { Root = new GameObject("ChestKeeperMarker") };
        marker.Root.transform.SetParent(_container, false);
        var icon = new GameObject("Gem");
        icon.transform.SetParent(marker.Root.transform, false);
        marker.Icon = icon.AddComponent<SpriteRenderer>();
        marker.Icon.sprite = _grayGem;
        marker.Icon.color = new Color(1f, 1f, 1f, 0.45f);
        marker.Icon.sortingOrder = 30000;
        return marker;
    }

    // Detaches the marker from the chest's graphical object, which the game reuses for other entities.
    private static void Return(Marker marker)
    {
        if (marker.Root == null)
        {
            return;
        }
        marker.Root.SetActive(false);
        marker.Root.transform.SetParent(_container, false);
        marker.Mono = null;
        _pool.Push(marker);
    }
}
