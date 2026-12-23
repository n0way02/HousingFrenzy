using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.Game;
using HousingFrenzy.Models;
using Lumina.Excel.Sheets;

namespace HousingFrenzy.Services;

public sealed record CatalogItemInfo(
    uint ItemId,
    string Name,
    bool IsMarketable,
    bool IsDye,
    bool IsExpensiveDye,
    bool IsSoldByGilNpc,
    int NpcGilPrice,
    int MaxStackSize,
    string NpcHint,
    List<NpcVendorSource> VendorSources);

public sealed record ResidentialNpcPos(uint TerritoryId, string NpcName, Vector3 Position);

/// <summary>
/// Full auto-updating Lumina-backed item &amp; NPC vendor database (always reflects the latest FFXIV patch!):
///  - Resolves EVERY GilShop (Gil) and SpecialShop (MGP, Bicolor Gemstones, GC Seals, Scrips, Allied Society currencies, etc.)
///  - Maps every shop through ENpcBase -> TopicSelect / PreHandler -> ENpcResident -> Level (exact TerritoryId + X/Y/Z)
///  - Maps nearest Aetheryte per TerritoryType, Residential Wards, and Apartment Lobbies
///  - Extracts Quest prerequisites (e.g. Doman Enclave, Allied Societies) and checks live QuestManager.IsQuestComplete()
///  - Checks live currency balances (Gil, MGP, Bicolor Gemstones, etc.) via InventoryManager!
/// </summary>
public sealed unsafe class LuminaItemCatalog
{
    public static readonly HashSet<uint> ResidentialWardTerritories = [339, 340, 341, 641, 979];
    public static readonly HashSet<uint> ApartmentLobbyTerritories  = [573, 574, 575, 654, 999];

    private sealed record NpcLocation(uint NpcBaseId, string NpcName, uint TerritoryId, string TerritoryName, Vector3 Position, uint AetheryteId, string AetheryteName, bool IsResidential, bool IsApartmentLobby);

    private readonly Dictionary<string, CatalogItemInfo> byNormalizedName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<uint, CatalogItemInfo> byId = new();
    private readonly Dictionary<uint, List<ResidentialNpcPos>> residentialMerchants = new();
    private CatalogItemInfo? standardSpectrumDye;
    private CatalogItemInfo? wideSpectrum1Dye;
    private CatalogItemInfo? wideSpectrum2Dye;
    private bool initialized;

    private static readonly HashSet<string> WideSpectrum1Colors = new(StringComparer.OrdinalIgnoreCase)
    {
        "Ruby Red", "Cherry Pink", "Canary Yellow", "Vanilla Yellow",
        "Dragoon Blue", "Turquoise Blue", "Gunmetal Black", "Pearl White", "Metallic Brass"
    };

    private static readonly HashSet<string> WideSpectrum2Colors = new(StringComparer.OrdinalIgnoreCase)
    {
        "Carmine Red", "Neon Pink", "Bright Orange", "Neon Yellow",
        "Neon Green", "Azure Blue", "Violet Purple", "Metallic Ruby Red",
        "Metallic Cobalt Green", "Metallic Dark Blue", "Metallic Pink"
    };

    public uint HousingMainCommandId { get; private set; } = 86;

    public static bool IsQuestCompleted(uint questId)
    {
        if (questId == 0) return true;
        try
        {
            return QuestManager.IsQuestComplete(questId);
        }
        catch
        {
            return true;
        }
    }

    public static long GetCurrencyBalance(uint currencyItemId)
    {
        if (currencyItemId == 1)
            return InventoryScannerService.GetCurrentGil();

        try
        {
            var im = InventoryManager.Instance();
            if (im == null) return 0;
            return im->GetInventoryItemCount(currencyItemId);
        }
        catch
        {
            return 0;
        }
    }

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
                    if (string.Equals(cmd.Name.ExtractText(), "Housing", StringComparison.OrdinalIgnoreCase))
                    {
                        HousingMainCommandId = cmd.RowId;
                        break;
                    }
                }
            }
        }
        catch { }

        // 2. Build Territory -> Name & primary Aetheryte lookup
        var territoryNames = new Dictionary<uint, string>();
        var territoryAetherytes = new Dictionary<uint, (uint AetheryteId, string Name)>();
        try
        {
            var terrSheet = Plugin.DataManager.GetExcelSheet<TerritoryType>();
            if (terrSheet != null)
            {
                foreach (var t in terrSheet)
                {
                    var pname = t.PlaceName.ValueNullable?.Name.ExtractText();
                    if (!string.IsNullOrWhiteSpace(pname))
                        territoryNames[t.RowId] = pname;
                }
            }

            var aethSheet = Plugin.DataManager.GetExcelSheet<Aetheryte>();
            if (aethSheet != null)
            {
                foreach (var a in aethSheet)
                {
                    if (!a.IsAetheryte) continue;
                    var tid = a.Territory.RowId;
                    if (tid == 0 || territoryAetherytes.ContainsKey(tid)) continue;
                    var aname = a.PlaceName.ValueNullable?.Name.ExtractText() ?? $"Aetheryte #{a.RowId}";
                    territoryAetherytes[tid] = (a.RowId, aname);
                }
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "[HousingFrenzy] Could not index TerritoryType / Aetheryte sheets.");
        }

        // 3. Build Quest RowId -> Name lookup
        var questNames = new Dictionary<uint, string>();
        try
        {
            var qSheet = Plugin.DataManager.GetExcelSheet<Quest>();
            if (qSheet != null)
            {
                foreach (var q in qSheet)
                {
                    if (q.RowId == 0) continue;
                    var qn = q.Name.ExtractText();
                    if (!string.IsNullOrWhiteSpace(qn))
                        questNames[q.RowId] = qn;
                }
            }
        }
        catch { }

        // 4. Build ENpcResident names + exact Level coordinates (Type 8 = EventNpc)
        var npcNames = new Dictionary<uint, string>();
        var npcLocations = new Dictionary<uint, List<NpcLocation>>();
        try
        {
            var residentSheet = Plugin.DataManager.GetExcelSheet<ENpcResident>();
            if (residentSheet != null)
            {
                foreach (var r in residentSheet)
                {
                    var name = r.Singular.ExtractText();
                    if (!string.IsNullOrWhiteSpace(name))
                        npcNames[r.RowId] = name;
                }
            }

            var levelSheet = Plugin.DataManager.GetExcelSheet<Level>();
            if (levelSheet != null)
            {
                foreach (var lvl in levelSheet)
                {
                    if (lvl.Type != 8) continue; // EventNpc
                    var npcId = lvl.Object.RowId;
                    var terrId = lvl.Territory.RowId;
                    if (npcId == 0 || terrId == 0) continue;
                    if (!npcNames.TryGetValue(npcId, out var npcName)) continue;

                    var isRes = ResidentialWardTerritories.Contains(terrId);
                    var isApt = ApartmentLobbyTerritories.Contains(terrId);
                    var terrName = territoryNames.TryGetValue(terrId, out var tn) ? tn : $"Zone #{terrId}";
                    var (aethId, aethName) = territoryAetherytes.TryGetValue(terrId, out var ae) ? ae : (0u, string.Empty);

                    // Only keep reachable vendors (has aetheryte, is residential ward, or is apartment lobby)
                    if (!isRes && !isApt && aethId == 0) continue;

                    var pos = new Vector3(lvl.X, lvl.Y, lvl.Z);
                    if (!npcLocations.TryGetValue(npcId, out var locs))
                    {
                        locs = [];
                        npcLocations[npcId] = locs;
                    }
                    // Deduplicate multiple spawns in same territory
                    if (!locs.Any(l => l.TerritoryId == terrId))
                        locs.Add(new NpcLocation(npcId, npcName, terrId, terrName, pos, aethId, aethName, isRes, isApt));

                    if (isRes && (npcName.Contains("Housing Merchant", StringComparison.OrdinalIgnoreCase)
                                  || npcName.Contains("Material Supplier", StringComparison.OrdinalIgnoreCase)))
                    {
                        if (!residentialMerchants.TryGetValue(terrId, out var rlist))
                        {
                            rlist = [];
                            residentialMerchants[terrId] = rlist;
                        }
                        rlist.Add(new ResidentialNpcPos(terrId, npcName, pos));
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "[HousingFrenzy] Could not index ENpc coordinates from Level sheet.");
        }

        // 5. Map every GilShop & SpecialShop RowId -> ENpcBase RowIds via ENpcBase, TopicSelect, PreHandler
        var shopToNpcs = new Dictionary<uint, HashSet<uint>>();
        try
        {
            var topicShops = new Dictionary<uint, List<uint>>();
            var topicSheet = Plugin.DataManager.GetExcelSheet<TopicSelect>();
            if (topicSheet != null)
            {
                foreach (var ts in topicSheet)
                {
                    if (ts.RowId == 0) continue;
                    var list = new List<uint>();
                    foreach (var s in ts.Shop)
                    {
                        if (s.RowId != 0) list.Add(s.RowId);
                    }
                    if (list.Count > 0) topicShops[ts.RowId] = list;
                }
            }

            var preTargets = new Dictionary<uint, uint>();
            var preSheet = Plugin.DataManager.GetExcelSheet<PreHandler>();
            if (preSheet != null)
            {
                foreach (var ph in preSheet)
                {
                    if (ph.RowId != 0 && ph.Target.RowId != 0)
                        preTargets[ph.RowId] = ph.Target.RowId;
                }
            }

            static void LinkShop(Dictionary<uint, HashSet<uint>> map, uint shopId, uint npcId)
            {
                if (shopId == 0) return;
                if (!map.TryGetValue(shopId, out var set))
                {
                    set = [];
                    map[shopId] = set;
                }
                set.Add(npcId);
            }

            var enpcSheet = Plugin.DataManager.GetExcelSheet<ENpcBase>();
            if (enpcSheet != null)
            {
                foreach (var npc in enpcSheet)
                {
                    if (npc.RowId == 0 || !npcLocations.ContainsKey(npc.RowId)) continue;
                    foreach (var dataRef in npc.ENpcData)
                    {
                        var val = dataRef.RowId;
                        if (val == 0) continue;

                        if (topicShops.TryGetValue(val, out var children))
                        {
                            foreach (var child in children)
                            {
                                var resolved = preTargets.TryGetValue(child, out var t) ? t : child;
                                LinkShop(shopToNpcs, resolved, npc.RowId);
                            }
                        }
                        else if (preTargets.TryGetValue(val, out var target))
                        {
                            if (topicShops.TryGetValue(target, out var subChildren))
                            {
                                foreach (var sc in subChildren)
                                    LinkShop(shopToNpcs, preTargets.TryGetValue(sc, out var t2) ? t2 : sc, npc.RowId);
                            }
                            else
                            {
                                LinkShop(shopToNpcs, target, npc.RowId);
                            }
                        }
                        else
                        {
                            LinkShop(shopToNpcs, val, npc.RowId);
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "[HousingFrenzy] Could not map ENpcBase -> Shops.");
        }

        // 6. Build Item name lookup for currency labels
        var itemSheet = Plugin.DataManager.GetExcelSheet<Item>();
        if (itemSheet == null) return;

        var currencyNameCache = new Dictionary<uint, string>
        {
            [1] = "Gil",
            [29] = "MGP",
            [20] = "Storm Seals",
            [21] = "Serpent Seals",
            [22] = "Flame Seals",
            [26807] = "Bicolor Gemstones",
        };
        string GetCurrencyName(uint cid)
        {
            if (currencyNameCache.TryGetValue(cid, out var cn)) return cn;
            var row = itemSheet.GetRowOrDefault(cid);
            var n = row?.Name.ExtractText();
            cn = string.IsNullOrWhiteSpace(n) ? $"Currency #{cid}" : n;
            currencyNameCache[cid] = cn;
            return cn;
        }

        // 7. Index ALL GilShopItem listings (Item -> Vendors + Quest prerequisites)
        var vendorsByItem = new Dictionary<uint, List<NpcVendorSource>>();
        var gilShopItemIds = new HashSet<uint>();
        try
        {
            var gilShopSheet = Plugin.DataManager.GetSubrowExcelSheet<GilShopItem>();
            if (gilShopSheet != null)
            {
                foreach (var group in gilShopSheet)
                {
                    var shopId = group.RowId;
                    shopToNpcs.TryGetValue(shopId, out var npcsForShop);

                    foreach (var row in group)
                    {
                        var itemId = row.Item.RowId;
                        if (itemId == 0) continue;
                        gilShopItemIds.Add(itemId);

                        var itemRow = itemSheet.GetRowOrDefault(itemId);
                        var price = itemRow != null ? (int)itemRow.Value.PriceMid : 0;
                        if (price <= 0) continue;

                        uint reqQuest = 0;
                        foreach (var q in row.QuestRequired)
                        {
                            if (q.RowId != 0) { reqQuest = q.RowId; break; }
                        }
                        var reqQuestName = reqQuest != 0 && questNames.TryGetValue(reqQuest, out var qn) ? qn : string.Empty;

                        if (npcsForShop == null || npcsForShop.Count == 0) continue;
                        foreach (var npcId in npcsForShop)
                        {
                            if (!npcLocations.TryGetValue(npcId, out var locs)) continue;
                            foreach (var loc in locs)
                            {
                                AddVendorSource(vendorsByItem, itemId, new NpcVendorSource(
                                    loc.NpcBaseId, loc.NpcName, loc.TerritoryId, loc.TerritoryName, loc.Position,
                                    loc.AetheryteId, loc.AetheryteName, loc.IsResidential, loc.IsApartmentLobby,
                                    NpcShopKind.GilShop, 1u, "Gil", price, reqQuest, reqQuestName));
                            }
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "[HousingFrenzy] Could not scan GilShopItem sheet.");
        }

        // 8. Index ALL SpecialShop listings (MGP, Bicolor Gemstones, Scrips, Allied Societies, Doman, etc.!)
        var specialShopItemsIndexed = 0;
        try
        {
            var specialShopSheet = Plugin.DataManager.GetExcelSheet<SpecialShop>();
            if (specialShopSheet != null)
            {
                foreach (var shop in specialShopSheet)
                {
                    if (shop.RowId == 0) continue;
                    if (!shopToNpcs.TryGetValue(shop.RowId, out var npcsForShop) || npcsForShop.Count == 0)
                        continue;

                    var shopQuest = shop.Quest.RowId;

                    foreach (var entry in shop.Item)
                    {
                        var receive0 = entry.ReceiveItems[0];
                        var itemId = receive0.Item.RowId;
                        if (itemId == 0) continue;

                        var cost0 = entry.ItemCosts[0];
                        var rawCurrencyId = cost0.ItemCost.RowId;
                        var costCount = (int)cost0.CurrencyCost;
                        if (costCount <= 0) continue;

                        // Skip multi-item barter trades (only single-currency shops like MGP, Bicolor, Scrips, etc.)
                        if (entry.ItemCosts.Count > 1 && entry.ItemCosts[1].ItemCost.RowId != 0 && entry.ItemCosts[1].CurrencyCost > 0)
                            continue;

                        // Resolve real currency from SpecialShop.UseCurrencyType!
                        // In FFXIV Lumina: UseCurrencyType == 4 is MGP (29), 6 is GC Seals (20), 2 is Tomestones.
                        // Without this check, Gold Saucer MGP shops have rawCurrencyId == 1/4 and get mistaken for Gil!
                        uint currencyId = shop.UseCurrencyType switch
                        {
                            4 => 29u, // MGP (Manderville Gold Saucer Points)
                            6 => 20u, // Grand Company Seals
                            _ => rawCurrencyId,
                        };

                        var reqQuest = entry.Quest.RowId != 0 ? entry.Quest.RowId : shopQuest;
                        var reqQuestName = reqQuest != 0 && questNames.TryGetValue(reqQuest, out var qn) ? qn : string.Empty;

                        foreach (var npcId in npcsForShop)
                        {
                            if (!npcLocations.TryGetValue(npcId, out var locs)) continue;
                            foreach (var loc in locs)
                            {
                                var finalCurrencyId = currencyId;
                                // Extra safety: any SpecialShop vendor inside The Gold Saucer (Territory 144) uses MGP (29), never Gil!
                                if (loc.TerritoryId == 144 && (finalCurrencyId == 0 || finalCurrencyId == 1 || finalCurrencyId == 4))
                                    finalCurrencyId = 29u;
                                if (finalCurrencyId == 0) continue;

                                var curName = GetCurrencyName(finalCurrencyId);
                                AddVendorSource(vendorsByItem, itemId, new NpcVendorSource(
                                    loc.NpcBaseId, loc.NpcName, loc.TerritoryId, loc.TerritoryName, loc.Position,
                                    loc.AetheryteId, loc.AetheryteName, loc.IsResidential, loc.IsApartmentLobby,
                                    NpcShopKind.SpecialShop, finalCurrencyId, curName, costCount, reqQuest, reqQuestName));
                                specialShopItemsIndexed++;
                            }
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "[HousingFrenzy] Could not scan SpecialShop sheet.");
        }

        // 9. Build final catalog with sorted vendor preferences per item
        foreach (var item in itemSheet)
        {
            if (item.RowId == 0) continue;
            var name = item.Name.ExtractText().Trim();
            if (string.IsNullOrEmpty(name)) continue;

            var isMarketable = item.ItemSearchCategory.RowId != 0 && !item.IsUntradable;
            var isDye = item.ItemUICategory.RowId == 55 || name.EndsWith(" Dye", StringComparison.OrdinalIgnoreCase);
            var isExpensiveDye = isDye && (name.Contains("Jet Black", StringComparison.OrdinalIgnoreCase)
                                           || name.Contains("Pure White", StringComparison.OrdinalIgnoreCase));
            var maxStack = Math.Max(1, (int)item.StackSize);

            vendorsByItem.TryGetValue(item.RowId, out var vlist);
            vlist ??= [];
            if (vlist.Count > 1)
                vlist.Sort(CompareVendorPriority);

            var gilVendor = vlist.FirstOrDefault(v => v.IsGil);
            var soldByGilNpc = (gilVendor != null || gilShopItemIds.Contains(item.RowId)) && item.PriceMid > 0;
            var npcPrice = gilVendor?.UnitCost ?? (soldByGilNpc ? (int)item.PriceMid : 0);

            string npcHint;
            if (vlist.Count > 0)
            {
                var top = vlist[0];
                npcHint = top.IsGil
                    ? top.DisplayLocation
                    : $"{top.DisplayLocation} ({top.UnitCost:N0} {top.CurrencyName})";
            }
            else if (soldByGilNpc)
            {
                npcHint = item.ItemUICategory.RowId is >= 57 and <= 82
                    ? "Housing Merchant / Material Supplier"
                    : "Gil Shop NPC";
            }
            else
            {
                npcHint = string.Empty;
            }

            var info = new CatalogItemInfo(item.RowId, name, isMarketable, isDye, isExpensiveDye, soldByGilNpc, npcPrice, maxStack, npcHint, vlist);
            byId[item.RowId] = info;

            var norm = NormalizeName(name);
            if (!byNormalizedName.ContainsKey(norm))
                byNormalizedName[norm] = info;

            if (isDye)
            {
                if (norm.Equals("Standard Spectrum Dye", StringComparison.OrdinalIgnoreCase)) standardSpectrumDye = info;
                else if (norm.Equals("Wide Spectrum #1 Dye", StringComparison.OrdinalIgnoreCase)) wideSpectrum1Dye = info;
                else if (norm.Equals("Wide Spectrum #2 Dye", StringComparison.OrdinalIgnoreCase)) wideSpectrum2Dye = info;
            }
        }

        Plugin.Log.Information($"[HousingFrenzy] Auto-indexed {byId.Count} items, {gilShopItemIds.Count} GilShop items, {specialShopItemsIndexed} SpecialShop vendor listings (MGP/Currency/Quests) directly from Lumina.");
    }

    private static void AddVendorSource(Dictionary<uint, List<NpcVendorSource>> map, uint itemId, NpcVendorSource src)
    {
        if (!map.TryGetValue(itemId, out var list))
        {
            list = [];
            map[itemId] = list;
        }
        // Deduplicate by StopKey + Currency + Cost
        if (!list.Any(x => x.StopKey == src.StopKey && x.CurrencyItemId == src.CurrencyItemId && x.UnitCost == src.UnitCost))
            list.Add(src);
    }

    private static int CompareVendorPriority(NpcVendorSource a, NpcVendorSource b)
    {
        static int Score(NpcVendorSource v)
        {
            var s = 0;
            if (v.RequiredQuestId != 0) s += 1000;
            if (!v.IsGil) s += 500;
            if (v.IsResidentialWard)
                s += v.NpcName.Contains("Housing Merchant", StringComparison.OrdinalIgnoreCase) ? 0 : 10;
            else if (v.IsApartmentLobby)
                s += 30;
            else if (v.AetheryteId != 0)
                s += 60;
            else
                s += 200;
            return s;
        }
        var cmp = Score(a).CompareTo(Score(b));
        return cmp != 0 ? cmp : a.UnitCost.CompareTo(b.UnitCost);
    }

    public bool TryGetNearestResidentialMerchant(uint territoryId, Vector3 playerPos, out ResidentialNpcPos merchant)
    {
        EnsureInitialized();
        merchant = null!;
        if (!residentialMerchants.TryGetValue(territoryId, out var list) || list.Count == 0)
            return false;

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

        // Smart Dye Resolver:
        //  1) If it's a Mog Station untradable dye name (e.g. "Jet Black Dye", "Pure White Dye"),
        //     always prefer the tradable in-game "General-purpose <Color> Dye" version!
        //  2) On Patch 7.5+ clients where Consolidated Dyes exist (Standard Spectrum / Wide Spectrum #1 / #2),
        //     map consolidated colors automatically when the legacy individual dye is no longer sold by NPCs!
        if (preferDye || norm.EndsWith(" Dye", StringComparison.OrdinalIgnoreCase))
        {
            var baseColor = norm.EndsWith(" Dye", StringComparison.OrdinalIgnoreCase)
                ? norm[..^4].Trim()
                : norm;
            if (baseColor.StartsWith("General-purpose ", StringComparison.OrdinalIgnoreCase))
                baseColor = baseColor["General-purpose ".Length..].Trim();

            if (TryResolveSmartDye(baseColor, out info!))
                return true;
        }

        if (byNormalizedName.TryGetValue(norm, out info!))
        {
            if (info.IsDye && !info.IsMarketable && !info.IsSoldByGilNpc)
            {
                var baseColor = norm.EndsWith(" Dye", StringComparison.OrdinalIgnoreCase) ? norm[..^4].Trim() : norm;
                if (TryResolveSmartDye(baseColor, out var betterDye))
                {
                    info = betterDye;
                    return true;
                }
            }
            return true;
        }

        if (TryResolveSmartDye(norm, out info!))
            return true;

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

    private bool TryResolveSmartDye(string baseColor, out CatalogItemInfo? info)
    {
        info = null;
        if (string.IsNullOrWhiteSpace(baseColor)) return false;

        // 1. Check "General-purpose <Color> Dye" first when standard "<Color> Dye" is Mog Station untradable!
        var hasRegular = byNormalizedName.TryGetValue(baseColor + " Dye", out var regularDye);
        var hasGeneral = byNormalizedName.TryGetValue("General-purpose " + baseColor + " Dye", out var generalDye);

        if (hasRegular && regularDye!.IsDye)
        {
            // If regular dye is untradable cash-shop version and General-purpose tradable exists -> pick General-purpose!
            if (!regularDye.IsMarketable && !regularDye.IsSoldByGilNpc && hasGeneral && generalDye!.IsMarketable)
            {
                info = generalDye;
                return true;
            }

            // On Patch 7.5+ clients with Consolidated Dyes, remap legacy cheap dyes to Spectrum Dye if legacy is no longer sold!
            if (!regularDye.IsExpensiveDye && !regularDye.IsSoldByGilNpc && regularDye.VendorSources.Count == 0)
            {
                if (WideSpectrum2Colors.Contains(baseColor) && wideSpectrum2Dye != null) { info = wideSpectrum2Dye; return true; }
                if (WideSpectrum1Colors.Contains(baseColor) && wideSpectrum1Dye != null) { info = wideSpectrum1Dye; return true; }
                if (standardSpectrumDye != null && !baseColor.StartsWith("Metallic ", StringComparison.OrdinalIgnoreCase)
                    && !baseColor.StartsWith("Pastel ", StringComparison.OrdinalIgnoreCase)
                    && !baseColor.StartsWith("Dark ", StringComparison.OrdinalIgnoreCase))
                {
                    info = standardSpectrumDye;
                    return true;
                }
            }

            info = regularDye;
            return true;
        }

        if (hasGeneral && generalDye!.IsDye)
        {
            info = generalDye;
            return true;
        }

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
