using System;
using System.Collections.Generic;
using System.Linq;
using HousingFrenzy.Models;

namespace HousingFrenzy.Services;

/// <summary>
/// Builds the optimal shopping plan comparing:
///   1) Already owned items (respecting IncludePlacedFurniture toggle!)
///   2) NPC GilShop Vendors (cheaper &amp; instant!)
///   3) Universalis DC-wide Market Board listings grouped by World (respecting MinSavingsToTravelGil &amp; Stack rules).
/// </summary>
public static class ShoppingPlannerService
{
    public static List<WorldShoppingStop> BuildPlan(
        IReadOnlyList<ShoppingListItem> items,
        IReadOnlyDictionary<uint, UniversalisItemQuote> quotes,
        string homeWorldName,
        Configuration cfg)
    {
        var npcItems = new List<ShoppingListItem>();
        var mbByWorld = new Dictionary<string, List<ShoppingListItem>>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in items)
        {
            item.TargetWorld = string.Empty;
            item.EstimatedUnitPrice = 0;
            item.EstimatedTotalCost = 0;
            item.HomeWorldUnitPrice = 0;

            if (item.ItemId == 0)
            {
                item.PlannedSource = AcquisitionSource.Unresolved;
                continue;
            }

            if (item.MissingQty <= 0)
            {
                item.PlannedSource = AcquisitionSource.AlreadyOwned;
                continue;
            }

            // Compute best Home World MB quote and best DC World MB quote
            UniversalisListingInfo? bestHome = null;
            UniversalisListingInfo? bestDc = null;

            if (item.IsMarketable && quotes.TryGetValue(item.ItemId, out var quote))
            {
                var candidates = quote.Listings.Where(l =>
                    (!cfg.OnlyNqsOnMarketBoard || !l.IsHq)
                    && (cfg.AllowOversizedStacks || l.Quantity <= item.MissingQty)
                    && l.PricePerUnit <= cfg.MaxSingleItemGilCap).ToList();

                // If strict stack filter returned nothing, fall back to smallest listing
                if (candidates.Count == 0 && !cfg.AllowOversizedStacks)
                {
                    candidates = quote.Listings.Where(l =>
                        (!cfg.OnlyNqsOnMarketBoard || !l.IsHq)
                        && l.PricePerUnit <= cfg.MaxSingleItemGilCap).ToList();
                }

                bestHome = candidates
                    .Where(l => string.Equals(l.WorldName, homeWorldName, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(l => l.PricePerUnit)
                    .FirstOrDefault();

                bestDc = cfg.AllowWorldTravel
                    ? candidates.OrderBy(l => l.PricePerUnit).FirstOrDefault()
                    : bestHome;
            }

            item.HomeWorldUnitPrice = bestHome?.PricePerUnit ?? 0;

            // 1. Check NPC Vendor option
            if (item.IsNpcVendorItem && item.NpcUnitPrice > 0)
            {
                var bestMbPrice = bestDc?.PricePerUnit ?? int.MaxValue;
                if (!item.IsMarketable || (cfg.PreferNpcWhenCheaper && item.NpcUnitPrice <= bestMbPrice))
                {
                    item.PlannedSource = AcquisitionSource.NpcVendor;
                    item.TargetWorld = homeWorldName;
                    item.EstimatedUnitPrice = item.NpcUnitPrice;
                    item.EstimatedTotalCost = (long)item.NpcUnitPrice * item.MissingQty;
                    npcItems.Add(item);
                    continue;
                }
            }

            // 2. Non-marketable / manual item
            if (!item.IsMarketable)
            {
                item.PlannedSource = AcquisitionSource.UntradableOrManual;
                continue;
            }

            // 3. Market Board (choose Home World vs Cheapest DC World based on MinSavingsToTravelGil)
            if (bestDc != null)
            {
                var chosen = bestDc;
                if (bestHome != null
                    && !string.Equals(bestDc.WorldName, homeWorldName, StringComparison.OrdinalIgnoreCase))
                {
                    var totalSavings = (long)(bestHome.PricePerUnit - bestDc.PricePerUnit) * item.MissingQty;
                    if (totalSavings < cfg.MinSavingsToTravelGil)
                        chosen = bestHome;
                }

                item.PlannedSource = AcquisitionSource.MarketBoard;
                item.TargetWorld = chosen.WorldName;
                item.EstimatedUnitPrice = chosen.PricePerUnit;
                item.EstimatedTotalCost = (long)chosen.PricePerUnit * item.MissingQty;

                if (!mbByWorld.TryGetValue(chosen.WorldName, out var worldList))
                {
                    worldList = [];
                    mbByWorld[chosen.WorldName] = worldList;
                }
                worldList.Add(item);
            }
            else
            {
                // Marketable but no Universalis listing found yet — assign to Home World for live check
                item.PlannedSource = AcquisitionSource.MarketBoard;
                item.TargetWorld = string.IsNullOrWhiteSpace(homeWorldName) ? "Home World" : homeWorldName;
                if (!mbByWorld.TryGetValue(item.TargetWorld, out var worldList))
                {
                    worldList = [];
                    mbByWorld[item.TargetWorld] = worldList;
                }
                worldList.Add(item);
            }
        }

        var stops = new List<WorldShoppingStop>();
        WorldShoppingStop? npcStop = null;

        if (npcItems.Count > 0)
        {
            npcStop = new WorldShoppingStop
            {
                WorldName = string.IsNullOrWhiteSpace(homeWorldName) ? "NPC Vendor" : $"{homeWorldName} (NPC)",
                IsNpcStop = true,
                Items = npcItems,
                EstimatedCost = npcItems.Sum(i => i.EstimatedTotalCost),
            };
        }

        // Order: NPC first (default) OR Market Board first (when cfg.BuyMarketBoardFirst is enabled!)
        if (!cfg.BuyMarketBoardFirst && npcStop != null)
            stops.Add(npcStop);

        // Home World MB stop first (no World Travel needed!)
        if (!string.IsNullOrWhiteSpace(homeWorldName) && mbByWorld.Remove(homeWorldName, out var homeMbItems))
        {
            stops.Add(new WorldShoppingStop
            {
                WorldName = homeWorldName,
                IsNpcStop = false,
                Items = homeMbItems,
                EstimatedCost = homeMbItems.Sum(i => i.EstimatedTotalCost),
            });
        }

        // Other DC Worlds ordered by item count descending
        foreach (var (world, list) in mbByWorld.OrderByDescending(kv => kv.Value.Count))
        {
            stops.Add(new WorldShoppingStop
            {
                WorldName = world,
                IsNpcStop = false,
                Items = list,
                EstimatedCost = list.Sum(i => i.EstimatedTotalCost),
            });
        }

        if (cfg.BuyMarketBoardFirst && npcStop != null)
            stops.Add(npcStop);

        return stops;
    }
}
