using System;
using System.Collections.Generic;
using Lumina.Excel.Sheets;

namespace HousingFrenzy.Services;

public sealed record CatalogItemInfo(
    uint ItemId,
    string Name,
    bool IsMarketable,
    bool IsSoldByGilNpc,
    int NpcGilPrice,
    string NpcHint);

/// <summary>
/// Fast Lumina-backed item lookup by exact/normalized name + NPC GilShop vendor detection.
/// Built lazily once per session with zero runtime allocations during lookups.
/// </summary>
public sealed class LuminaItemCatalog
{
    private readonly Dictionary<string, CatalogItemInfo> byNormalizedName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<uint, CatalogItemInfo> byId = new();
    private bool initialized;

    public void EnsureInitialized()
    {
        if (initialized) return;
        initialized = true;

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
            var npcHint = soldByNpc
                ? (item.ItemUICategory.RowId is >= 57 and <= 82 ? "Housing Merchant / Material Supplier" : "Gil Shop NPC")
                : string.Empty;

            var info = new CatalogItemInfo(item.RowId, name, isMarketable, soldByNpc, npcPrice, npcHint);
            byId[item.RowId] = info;

            var norm = NormalizeName(name);
            if (!byNormalizedName.ContainsKey(norm))
                byNormalizedName[norm] = info;
        }

        Plugin.Log.Information($"[HousingFrenzy] Indexed {byId.Count} items ({gilShopItemIds.Count} GilShop NPC items).");
    }

    public bool TryResolveByName(string rawName, out CatalogItemInfo info)
    {
        EnsureInitialized();
        var norm = NormalizeName(rawName);
        if (byNormalizedName.TryGetValue(norm, out info!))
            return true;

        // Try stripping trailing "(HQ)" or dye annotations like "(Pure White)"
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
