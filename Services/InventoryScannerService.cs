using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Plugin.Ipc;
using FFXIVClientStructs.FFXIV.Client.Game;
using HousingFrenzy.Models;

namespace HousingFrenzy.Services;

/// <summary>
/// Scans owned item counts across:
///  - Player Inventory (live native InventoryManager)
///  - Chocobo Saddlebag &amp; Premium Saddlebag (live native InventoryManager)
///  - Retainers (Allagan Tools IPC if installed + automatic local snapshot whenever you open a Retainer)
///  - Housing Storeroom (live when inside house + Allagan Tools IPC + automatic local snapshot)
///  - Placed Furniture (live when inside house + Allagan Tools IPC + automatic local snapshot, toggleable!)
/// </summary>
public sealed unsafe class InventoryScannerService
{
    private static readonly InventoryType[] PlayerBagTypes =
    [
        InventoryType.Inventory1,
        InventoryType.Inventory2,
        InventoryType.Inventory3,
        InventoryType.Inventory4,
    ];

    private static readonly InventoryType[] SaddlebagTypes =
    [
        InventoryType.SaddleBag1,
        InventoryType.SaddleBag2,
        InventoryType.PremiumSaddleBag1,
        InventoryType.PremiumSaddleBag2,
    ];

    private static readonly InventoryType[] RetainerPageTypes =
    [
        InventoryType.RetainerPage1,
        InventoryType.RetainerPage2,
        InventoryType.RetainerPage3,
        InventoryType.RetainerPage4,
        InventoryType.RetainerPage5,
        InventoryType.RetainerPage6,
        InventoryType.RetainerPage7,
    ];

    private static readonly InventoryType[] StoreroomTypes =
    [
        InventoryType.HousingExteriorStoreroom,
        InventoryType.HousingInteriorStoreroom1,
        InventoryType.HousingInteriorStoreroom2,
        InventoryType.HousingInteriorStoreroom3,
        InventoryType.HousingInteriorStoreroom4,
        InventoryType.HousingInteriorStoreroom5,
        InventoryType.HousingInteriorStoreroom6,
        InventoryType.HousingInteriorStoreroom7,
        InventoryType.HousingInteriorStoreroom8,
    ];

    private static readonly InventoryType[] PlacedFurnitureTypes =
    [
        InventoryType.HousingExteriorPlacedItems,
        InventoryType.HousingInteriorPlacedItems1,
        InventoryType.HousingInteriorPlacedItems2,
        InventoryType.HousingInteriorPlacedItems3,
        InventoryType.HousingInteriorPlacedItems4,
        InventoryType.HousingInteriorPlacedItems5,
        InventoryType.HousingInteriorPlacedItems6,
        InventoryType.HousingInteriorPlacedItems7,
        InventoryType.HousingInteriorPlacedItems8,
    ];

    private readonly ICallGateSubscriber<uint, ulong, int, uint> allaganCountByType;
    private DateTime lastAutoSnapshotUtc = DateTime.MinValue;

    public bool HasAllaganTools => Plugin.PluginInterface.InstalledPlugins.Any(
        p => p.IsLoaded && string.Equals(p.InternalName, "InventoryTools", StringComparison.OrdinalIgnoreCase));

    public int CachedRetainerCount { get; private set; }
    public int SavedHousesCount { get; private set; }
    public bool HasHousingSnapshot => SavedHousesCount > 0;

    public InventoryScannerService()
    {
        // Allagan Tools (InventoryTools) IPC: ItemCount(uint itemId, ulong characterId, int inventoryType)
        allaganCountByType = Plugin.PluginInterface.GetIpcSubscriber<uint, ulong, int, uint>("InventoryTools.ItemCount");
    }

    /// <summary>
    /// Called periodically on Framework.Update (throttled to every 3s) so whenever the player opens a Retainer
    /// or steps inside their house/apartment, we automatically refresh the local fallback snapshot!
    /// </summary>
    public void TickAutoSnapshot()
    {
        if (!Plugin.ClientState.IsLoggedIn) return;
        var now = DateTime.UtcNow;
        if ((now - lastAutoSnapshotUtc).TotalSeconds < 3.0) return;
        lastAutoSnapshotUtc = now;

        var cid = Plugin.PlayerState.ContentId;
        if (cid == 0) return;

        var im = InventoryManager.Instance();
        if (im == null) return;

        var changed = false;

        // 1. Snapshot active retainer if open
        var rm = RetainerManager.Instance();
        if (rm != null && rm->IsReady)
        {
            var active = rm->GetActiveRetainer();
            if (active != null && active->RetainerId != 0)
            {
                var retCounts = ReadContainers(im, RetainerPageTypes);
                if (retCounts.Count > 0)
                {
                    UpsertSnapshot(cid, $"retainer:{active->RetainerId}", retCounts);
                    changed = true;
                }
            }
        }

        // 2. Snapshot Housing Storeroom + Placed Furniture if loaded in memory (player inside house/apt)
        var storeroomCounts = ReadContainers(im, StoreroomTypes);
        if (storeroomCounts.Count > 0)
        {
            UpsertSnapshot(cid, "storeroom", storeroomCounts);
            changed = true;
        }

        var placedCounts = ReadContainers(im, PlacedFurnitureTypes);
        if (placedCounts.Count > 0)
        {
            UpsertSnapshot(cid, "placed", placedCounts);
            changed = true;
        }

        UpdateCacheStats(cid);
        if (changed)
            Plugin.Config.Save();
    }

    /// <summary>
    /// Manually captures the currently loaded House/Apartment Storeroom and Placed Furniture
    /// keyed by unique HouseId so players with multiple houses/apartments accumulate all of them!
    /// </summary>
    public (bool Success, int StoreroomTotal, int PlacedTotal) CaptureCurrentHouseManual()
    {
        if (!Plugin.ClientState.IsLoggedIn) return (false, 0, 0);
        var cid = Plugin.PlayerState.ContentId;
        if (cid == 0) return (false, 0, 0);

        var im = InventoryManager.Instance();
        if (im == null) return (false, 0, 0);

        var hm = HousingManager.Instance();
        var houseId = hm != null ? hm->GetCurrentHouseId().Id : 0UL;
        var keyPrefix = houseId != 0 ? $"house:{houseId}" : $"house:terr:{Plugin.ClientState.TerritoryType}";

        var storeroomCounts = ReadContainers(im, StoreroomTypes);
        var placedCounts = ReadContainers(im, PlacedFurnitureTypes);

        if (storeroomCounts.Count > 0)
            UpsertSnapshot(cid, $"{keyPrefix}:storeroom", storeroomCounts);
        if (placedCounts.Count > 0)
            UpsertSnapshot(cid, $"{keyPrefix}:placed", placedCounts);

        UpdateCacheStats(cid);
        Plugin.Config.Save();

        return (storeroomCounts.Count > 0 || placedCounts.Count > 0,
                storeroomCounts.Values.Sum(),
                placedCounts.Values.Sum());
    }

    public void ClearHouseSnapshots()
    {
        if (!Plugin.ClientState.IsLoggedIn) return;
        var cid = Plugin.PlayerState.ContentId;
        if (cid == 0 || !Plugin.Config.LocalSnapshotCache.TryGetValue(cid, out var charCache)) return;

        var keys = charCache.Keys
            .Where(k => k == "storeroom" || k == "placed" || k.StartsWith("house:", StringComparison.Ordinal))
            .ToList();
        foreach (var k in keys) charCache.Remove(k);

        UpdateCacheStats(cid);
        Plugin.Config.Save();
    }

    public void RefreshOwnership(IReadOnlyList<ShoppingListItem> items)
    {
        var cid = Plugin.ClientState.IsLoggedIn ? Plugin.PlayerState.ContentId : 0UL;
        var im = InventoryManager.Instance();

        var invMap = im != null ? ReadContainers(im, PlayerBagTypes) : new Dictionary<uint, int>();
        var saddleMap = im != null ? ReadContainers(im, SaddlebagTypes) : new Dictionary<uint, int>();
        var liveStoreroom = im != null ? ReadContainers(im, StoreroomTypes) : new Dictionary<uint, int>();
        var livePlaced = im != null ? ReadContainers(im, PlacedFurnitureTypes) : new Dictionary<uint, int>();

        var cachedRetainers = new Dictionary<uint, int>();
        var cachedStoreroom = new Dictionary<uint, int>();
        var cachedPlaced = new Dictionary<uint, int>();

        if (cid != 0 && Plugin.Config.LocalSnapshotCache.TryGetValue(cid, out var charCache))
        {
            foreach (var (key, dict) in charCache)
            {
                if (key.StartsWith("retainer:", StringComparison.Ordinal))
                {
                    foreach (var (id, qty) in dict)
                        cachedRetainers[id] = cachedRetainers.TryGetValue(id, out var prev) ? prev + qty : qty;
                }
                else if (key == "storeroom" || key.EndsWith(":storeroom", StringComparison.Ordinal))
                {
                    foreach (var (id, qty) in dict)
                        cachedStoreroom[id] = cachedStoreroom.TryGetValue(id, out var prev) ? prev + qty : qty;
                }
                else if (key == "placed" || key.EndsWith(":placed", StringComparison.Ordinal))
                {
                    foreach (var (id, qty) in dict)
                        cachedPlaced[id] = cachedPlaced.TryGetValue(id, out var prev) ? prev + qty : qty;
                }
            }
        }

        UpdateCacheStats(cid);

        var useAllagan = HasAllaganTools && cid != 0;
        var cfg = Plugin.Config;

        foreach (var item in items)
        {
            if (item.ItemId == 0)
            {
                item.Owned = new OwnershipBreakdown();
                item.OwnedEffective = 0;
                continue;
            }

            var id = item.ItemId;
            var owned = new OwnershipBreakdown
            {
                Inventory = invMap.GetValueOrDefault(id),
                Saddlebag = saddleMap.GetValueOrDefault(id),
                Retainers = cachedRetainers.GetValueOrDefault(id),
                HousingStoreroom = Math.Max(liveStoreroom.GetValueOrDefault(id), cachedStoreroom.GetValueOrDefault(id)),
                PlacedFurniture = Math.Max(livePlaced.GetValueOrDefault(id), cachedPlaced.GetValueOrDefault(id)),
            };

            // Enhance with Allagan Tools IPC when available (reads ALL retainers + storeroom + placed from any zone!)
            if (useAllagan)
            {
                var atRetainers = QueryAllaganTypes(id, cid, RetainerPageTypes);
                if (atRetainers > owned.Retainers) owned.Retainers = atRetainers;

                var atStoreroom = QueryAllaganTypes(id, cid, StoreroomTypes);
                if (atStoreroom > owned.HousingStoreroom) owned.HousingStoreroom = atStoreroom;

                var atPlaced = QueryAllaganTypes(id, cid, PlacedFurnitureTypes);
                if (atPlaced > owned.PlacedFurniture) owned.PlacedFurniture = atPlaced;

                var atSaddle = QueryAllaganTypes(id, cid, SaddlebagTypes);
                if (atSaddle > owned.Saddlebag) owned.Saddlebag = atSaddle;
            }

            item.Owned = owned;
            item.OwnedEffective = owned.GetEffectiveOwned(cfg);
        }
    }

    private int QueryAllaganTypes(uint itemId, ulong cid, InventoryType[] types)
    {
        var total = 0;
        foreach (var t in types)
        {
            try
            {
                total += (int)allaganCountByType.InvokeFunc(itemId, cid, (int)t);
            }
            catch
            {
                return total;
            }
        }
        return total;
    }

    private static Dictionary<uint, int> ReadContainers(InventoryManager* im, InventoryType[] types)
    {
        var map = new Dictionary<uint, int>();
        foreach (var t in types)
        {
            var container = im->GetInventoryContainer(t);
            if (container == null || !container->IsLoaded) continue;

            for (var i = 0; i < container->Size; i++)
            {
                var slot = container->GetInventorySlot(i);
                if (slot == null || slot->ItemId == 0 || slot->Quantity == 0) continue;
                var baseId = slot->ItemId >= 1_000_000 ? slot->ItemId - 1_000_000 : slot->ItemId;
                map[baseId] = map.TryGetValue(baseId, out var prev) ? prev + slot->Quantity : slot->Quantity;
            }
        }
        return map;
    }

    private static void UpsertSnapshot(ulong cid, string sourceKey, Dictionary<uint, int> counts)
    {
        if (!Plugin.Config.LocalSnapshotCache.TryGetValue(cid, out var charCache))
        {
            charCache = new Dictionary<string, Dictionary<uint, int>>(StringComparer.Ordinal);
            Plugin.Config.LocalSnapshotCache[cid] = charCache;
        }
        charCache[sourceKey] = counts;
    }

    private void UpdateCacheStats(ulong cid)
    {
        if (cid == 0 || !Plugin.Config.LocalSnapshotCache.TryGetValue(cid, out var charCache))
        {
            CachedRetainerCount = 0;
            SavedHousesCount = 0;
            return;
        }

        CachedRetainerCount = charCache.Keys.Count(k => k.StartsWith("retainer:", StringComparison.Ordinal));
        var housePrefixes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var k in charCache.Keys)
        {
            if (k == "storeroom" || k == "placed") housePrefixes.Add("default");
            else if (k.StartsWith("house:", StringComparison.Ordinal))
            {
                var lastColon = k.LastIndexOf(':');
                housePrefixes.Add(lastColon > 0 ? k[..lastColon] : k);
            }
        }
        SavedHousesCount = housePrefixes.Count;
    }

    public static int GetFreeInventorySlots()
    {
        var im = InventoryManager.Instance();
        if (im == null) return 0;
        var free = 0;
        foreach (var t in PlayerBagTypes)
        {
            var c = im->GetInventoryContainer(t);
            if (c == null || !c->IsLoaded) continue;
            for (var i = 0; i < c->Size; i++)
            {
                var slot = c->GetInventorySlot(i);
                if (slot != null && slot->ItemId == 0) free++;
            }
        }
        return free;
    }

    public static int GetCurrentGil()
    {
        var im = InventoryManager.Instance();
        if (im == null) return 0;
        return im->GetInventoryItemCount(1); // ItemId 1 = Gil
    }
}
