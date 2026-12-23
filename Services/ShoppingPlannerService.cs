using System;
using System.Collections.Generic;
using System.Linq;
using HousingFrenzy.Models;

namespace HousingFrenzy.Services;

/// <summary>
/// Builds the optimal shopping plan comparing:
///   1) Already owned items (respecting IncludePlacedFurniture toggle!)
///   2) NPC Vendors (Residential Housing Merchant, Apartment Lobby Merchant, Gold Saucer MGP,
///      Doman Enclave, Allied Societies &amp; SpecialShop currency vendors) with live Quest unlock
///      and MGP/Currency balance validation!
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
        var npcStopsByKey = new Dictionary<string, (NpcVendorSource? Vendor, string Label, List<ShoppingListItem> Items)>(StringComparer.OrdinalIgnoreCase);
        var mbByWorld = new Dictionary<string, List<ShoppingListItem>>(StringComparer.OrdinalIgnoreCase);

        // Track cumulative currency reservations across items in the plan (e.g. multiple MGP items!)
        var reservedCurrency = new Dictionary<uint, long>();

        foreach (var item in items)
        {
            item.TargetWorld = string.Empty;
            item.CurrencyName = "Gil";
            item.EstimatedUnitPrice = 0;
            item.EstimatedTotalCost = 0;
            item.HomeWorldUnitPrice = 0;
            item.SelectedVendor = null;
            item.RunNote = string.Empty;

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

            // Respect Dye purchasing toggles (both OFF by default!)
            if (item.IsDye)
            {
                if (!cfg.BuyDyes)
                {
                    item.PlannedSource = AcquisitionSource.UntradableOrManual;
                    item.RunNote = "Dye skipped (enable 'Buy Dyes' in Settings)";
                    continue;
                }
                if (item.IsExpensiveDye && !cfg.BuyExpensiveDyes)
                {
                    item.PlannedSource = AcquisitionSource.UntradableOrManual;
                    item.RunNote = "Expensive Dye skipped (enable 'Buy Pure White / Jet Black' in Settings)";
                    continue;
                }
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

            // 1. Evaluate NPC Vendors (GilShop + SpecialShop MGP/Currency) with live Quest & Balance checks!
            var bestMbPrice = bestDc?.PricePerUnit ?? int.MaxValue;
            if (TrySelectNpcVendor(item, bestMbPrice, cfg, reservedCurrency, out var chosenVendor, out var blockReason))
            {
                item.PlannedSource = AcquisitionSource.NpcVendor;
                item.SelectedVendor = chosenVendor;
                item.NpcUnitPrice = chosenVendor != null ? chosenVendor.UnitCost : item.NpcUnitPrice;
                item.EstimatedUnitPrice = item.NpcUnitPrice;
                item.EstimatedTotalCost = (long)item.NpcUnitPrice * item.MissingQty;

                if (chosenVendor != null)
                {
                    item.TargetWorld = chosenVendor.DisplayLocation;
                    item.CurrencyName = chosenVendor.CurrencyName;
                    item.NpcVendorHint = chosenVendor.IsGil
                        ? chosenVendor.DisplayLocation
                        : $"{chosenVendor.DisplayLocation} ({chosenVendor.UnitCost:N0} {chosenVendor.CurrencyName})";

                    if (!chosenVendor.IsGil)
                    {
                        reservedCurrency.TryGetValue(chosenVendor.CurrencyItemId, out var prevRes);
                        reservedCurrency[chosenVendor.CurrencyItemId] = prevRes + item.EstimatedTotalCost;
                    }

                    AddNpcStopItem(npcStopsByKey, chosenVendor.StopKey, chosenVendor, chosenVendor.DisplayLocation, item);
                }
                else
                {
                    var label = string.IsNullOrWhiteSpace(homeWorldName) ? "NPC Vendor" : $"{homeWorldName} (Housing Merchant)";
                    item.TargetWorld = label;
                    AddNpcStopItem(npcStopsByKey, "RESIDENTIAL_MERCHANT", null, label, item);
                }
                continue;
            }

            // 2. Non-marketable / manual item (surface exact Quest Lock or insufficient MGP/Currency warning!)
            if (!item.IsMarketable)
            {
                item.PlannedSource = AcquisitionSource.UntradableOrManual;
                if (!string.IsNullOrEmpty(blockReason))
                    item.RunNote = blockReason;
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

        // Build grouped NPC stops (Residential first, Apartment Lobby second, then Gold Saucer / Doman / Cities)
        var npcStops = npcStopsByKey.Values
            .OrderBy(x => x.Vendor == null || x.Vendor.IsResidentialWard ? 0 : x.Vendor.IsApartmentLobby ? 1 : 2)
            .Select(x => new WorldShoppingStop
            {
                WorldName = x.Label,
                IsNpcStop = true,
                TargetNpcVendor = x.Vendor,
                Items = x.Items,
                EstimatedCost = x.Items.Sum(i => i.EstimatedTotalCost),
            })
            .ToList();

        if (!cfg.BuyMarketBoardFirst)
            stops.AddRange(npcStops);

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

        // Remaining DC Worlds ordered by most items first
        foreach (var (world, wItems) in mbByWorld.OrderByDescending(kv => kv.Value.Count))
        {
            stops.Add(new WorldShoppingStop
            {
                WorldName = world,
                IsNpcStop = false,
                Items = wItems,
                EstimatedCost = wItems.Sum(i => i.EstimatedTotalCost),
            });
        }

        if (cfg.BuyMarketBoardFirst)
            stops.AddRange(npcStops);

        return stops;
    }

    private static bool TrySelectNpcVendor(
        ShoppingListItem item,
        int bestMbPrice,
        Configuration cfg,
        Dictionary<uint, long> reservedCurrency,
        out NpcVendorSource? selected,
        out string blockReason)
    {
        selected = null;
        blockReason = string.Empty;

        // Evaluate all Lumina-indexed VendorSources (already sorted by accessibility priority!)
        if (item.VendorSources.Count > 0)
        {
            string? firstQuestLock = null;
            string? firstCurrencyShort = null;

            foreach (var v in item.VendorSources)
            {
                // For marketable items, only pick Gil NPC vendors when PreferNpcWhenCheaper & cheaper than MB.
                // Non-marketable items can use BOTH Gil and SpecialShop (MGP, Bicolor, Scrips, etc.)!
                if (item.IsMarketable)
                {
                    if (!v.IsGil) continue;
                    if (!cfg.PreferNpcWhenCheaper || v.UnitCost > bestMbPrice) continue;
                }

                // 1. Check Quest unlock!
                if (v.RequiredQuestId != 0 && !LuminaItemCatalog.IsQuestCompleted(v.RequiredQuestId))
                {
                    firstQuestLock ??= string.IsNullOrWhiteSpace(v.RequiredQuestName)
                        ? $"Locked (Quest #{v.RequiredQuestId})"
                        : $"Locked: requires quest '{v.RequiredQuestName}'";
                    continue;
                }

                // 2. Check MGP / Special Currency balance BEFORE scheduling a trip!
                if (!v.IsGil)
                {
                    var totalNeeded = (long)v.UnitCost * item.MissingQty;
                    var balance = LuminaItemCatalog.GetCurrencyBalance(v.CurrencyItemId);
                    reservedCurrency.TryGetValue(v.CurrencyItemId, out var alreadyReserved);
                    var available = Math.Max(0L, balance - alreadyReserved);
                    if (available < totalNeeded)
                    {
                        firstCurrencyShort ??= $"Not enough {v.CurrencyName} (need {totalNeeded:N0}, have {available:N0})";
                        continue;
                    }
                }

                selected = v;
                return true;
            }

            blockReason = firstCurrencyShort ?? firstQuestLock ?? string.Empty;
            return false;
        }

        // Legacy fallback for GilShop items with no mapped ENpcBase coordinate
        if (item.IsNpcVendorItem && item.NpcUnitPrice > 0)
        {
            if (!item.IsMarketable || (cfg.PreferNpcWhenCheaper && item.NpcUnitPrice <= bestMbPrice))
                return true;
        }

        return false;
    }

    private static void AddNpcStopItem(
        Dictionary<string, (NpcVendorSource? Vendor, string Label, List<ShoppingListItem> Items)> map,
        string key,
        NpcVendorSource? vendor,
        string label,
        ShoppingListItem item)
    {
        if (!map.TryGetValue(key, out var entry))
        {
            entry = (vendor, label, []);
            map[key] = entry;
        }
        entry.Items.Add(item);
    }
}
