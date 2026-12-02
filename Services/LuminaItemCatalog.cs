using System;
using System.Collections.Generic;
using System.Numerics;
using Lumina.Excel.Sheets;

namespace HousingFrenzy.Services;

public sealed record CatalogItemInfo(
    uint ItemId,
    string Name,
    bool IsMarketable,
    bool IsSoldByGilNpc,
    int NpcGilPrice,
    int MaxStackSize,
    string NpcHint);

public sealed record ResidentialNpcPos(uint TerritoryId, string NpcName, Vector3 Position);

/// <summary>
/// Fast Lumina-backed item lookup by exact/normalized name + NPC GilShop vendor detection
/// + exact residential Housing Merchant NPC positions from Lumina's Level sheet
/// + exact MainCommand ID for Housing.
/// </summary>
public sealed class LuminaItemCatalog
{
    private static readonly HashSet<uint> ResidentialWardTerritories = [339, 340, 341, 641, 979];

    private readonly Dictionary<string, CatalogItemInfo> byNormalizedName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<uint, CatalogItemInfo> byId = new();
    private readonly Dictionary<uint, List<ResidentialNpcPos>> residentialMerchants = new();
    private bool initialized;

    public uint HousingMainCommandId { get; private set; } = 86;

    public void EnsureInitialized()
    {
        if (initialized) return;
        initialized = true;

        // 1. Resolve exact MainCommand RowId for "Housing" (patch-proof!)
        try
        {
            var mainCmds = Plugin.DataManager.GetExcelSheet<MainCommand>();
            if (mainCmds != null)
            {
                foreach (var cmd in mainCmds)
                {
                    var name = cmd.Name.ExtractText();
                    if (string.Equals(name, "Housing", StringComparison.OrdinalIgnoreCase))
                    {
                        HousingMainCommandId = cmd.RowId;
                        break;
                    }
                }
            }
        }
        catch { }

        // 2. Index exact in-game positions of Housing Merchant / Material Supplier NPCs in every residential ward!
        try
        {
            var residentSheet = Plugin.DataManager.GetExcelSheet<ENpcResident>();
            var levelSheet = Plugin.DataManager.GetExcelSheet<Level>();
            if (residentSheet != null && levelSheet != null)
            {
                var merchantNpcIds = new Dictionary<uint, string>();
                foreach (var r in residentSheet)
                {
                    var name = r.Singular.ExtractText();
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    if (name.Contains("Housing Merchant", StringComparison.OrdinalIgnoreCase)
                        || name.Contains("Material Supplier", StringComparison.OrdinalIgnoreCase))
                    {
                        merchantNpcIds[r.RowId] = name;
                    }
                }

                foreach (var lvl in levelSheet)
                {
                    var terrId = lvl.Territory.RowId;
                    if (!ResidentialWardTerritories.Contains(terrId)) continue;
                    if (lvl.Type != 8) continue; // Type 8 = EventNpc
                    if (!merchantNpcIds.TryGetValue(lvl.Object.RowId, out var npcName)) continue;

                    if (!residentialMerchants.TryGetValue(terrId, out var list))
                    {
                        list = [];
                        residentialMerchants[terrId] = list;
                    }
                    list.Add(new ResidentialNpcPos(terrId, npcName, new Vector3(lvl.X, lvl.Y, lvl.Z)));
                }
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "[HousingFrenzy] Could not index residential merchant coordinates from Level sheet.");
        }

        // 3. Index GilShop items
        var gilShopItemIds = new HashSet<uint>();
        try
        {
            var gilShopSheet = Plugin.DataManager.GetSubrowExcelSheet<GilShopItem>();
            if (gilShopSheet != null)
            {
                foreach (var group in gilShopSheet)
                {
                    foreach (var row in group)
                    {
                        var id = row.Item.RowId;
                        if (id != 0) gilShopItemIds.Add(id);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "[HousingFrenzy] Could not scan GilShopItem sheet.");
        }

        var itemSheet = Plugin.DataManager.GetExcelSheet<Item>();
        if (itemSheet == null) return;

        foreach (var item in itemSheet)
        {
            if (item.RowId == 0) continue;
            var name = item.Name.ExtractText().Trim();
            if (string.IsNullOrEmpty(name)) continue;

            var isMarketable = item.ItemSearchCategory.RowId != 0 && !item.IsUntradable;
            var soldByNpc = gilShopItemIds.Contains(item.RowId) && item.PriceMid > 0;
            var npcPrice = soldByNpc ? (int)item.PriceMid : 0;
            var maxStack = Math.Max(1, (int)item.StackSize);
            var npcHint = soldByNpc
                ? (item.ItemUICategory.RowId is >= 57 and <= 82 ? "Housing Merchant / Material Supplier" : "Gil Shop NPC")
                : string.Empty;

            var info = new CatalogItemInfo(item.RowId, name, isMarketable, soldByNpc, npcPrice, maxStack, npcHint);
            byId[item.RowId] = info;

            var norm = NormalizeName(name);
            if (!byNormalizedName.ContainsKey(norm))
                byNormalizedName[norm] = info;
        }

        Plugin.Log.Information($"[HousingFrenzy] Indexed {byId.Count} items, {gilShopItemIds.Count} GilShop items, Housing MainCommand={HousingMainCommandId}.");
    }

    public bool TryGetNearestResidentialMerchant(uint territoryId, Vector3 playerPos, out ResidentialNpcPos merchant)
    {
        EnsureInitialized();
        merchant = null!;
        if (!residentialMerchants.TryGetValue(territoryId, out var list) || list.Count == 0)
            return false;

        // Prefer "Housing Merchant" specifically first, then closest
        var best = list[0];
        var bestScore = float.MaxValue;
        foreach (var m in list)
        {
            var d = Vector3.Distance(playerPos, m.Position);
            var priorityBias = m.NpcName.Contains("Housing Merchant", StringComparison.OrdinalIgnoreCase) ? 0f : 500f;
            if (d + priorityBias < bestScore)
            {
                bestScore = d + priorityBias;
                best = m;
            }
        }
        merchant = best;
        return true;
    }

    public bool TryResolveByName(string rawName, out CatalogItemInfo info, bool preferDye = false)
    {
        EnsureInitialized();
        var norm = NormalizeName(rawName);

        if (preferDye)
        {
            if (byNormalizedName.TryGetValue(norm + " Dye", out info!)) return true;
            if (byNormalizedName.TryGetValue("General-purpose " + norm + " Dye", out info!)) return true;
        }

        if (byNormalizedName.TryGetValue(norm, out info!))
            return true;

        // Fallback for dye color names even without a "Dyes" section header (e.g. "Soot Black" -> "Soot Black Dye")
        if (byNormalizedName.TryGetValue(norm + " Dye", out info!))
            return true;
        if (byNormalizedName.TryGetValue("General-purpose " + norm + " Dye", out info!))
            return true;

        // Try stripping trailing "(HQ)" or dye annotations like "(Soot Black)"
        var parenIdx = norm.IndexOf('(');
        if (parenIdx > 2)
        {
            var stripped = norm[..parenIdx].Trim();
            if (byNormalizedName.TryGetValue(stripped, out info!))
                return true;
        }

        info = null!;
        return false;
    }

    public bool TryResolveById(uint itemId, out CatalogItemInfo info)
    {
        EnsureInitialized();
        return byId.TryGetValue(itemId, out info!);
    }

    private static string NormalizeName(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return string.Empty;
        return s.Trim()
            .Replace('\u2019', '\'')
            .Replace('\u2018', '\'')
            .Replace('\u201C', '"')
            .Replace('\u201D', '"')
            .Replace("  ", " ");
    }
}
