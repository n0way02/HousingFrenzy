using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Ipc;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.UI.Info;
using FFXIVClientStructs.FFXIV.Component.GUI;
using HousingFrenzy.Models;

namespace HousingFrenzy.Services;

public enum AutoBuyPhase
{
    Idle,
    TravelToWorldAndMb,
    WalkToMarketBoard,
    OpenMarketBoard,
    SearchItemOnMb,
    SelectSearchRowOnMb,
    WaitMbResults,
    BuyListingOnMb,
    ConfirmYesno,
    NpcNavigateToVendor,
    NpcBuyFromShop,
    Finished,
}

/// <summary>
/// Real FFXIVClientStructs + ECommons-verified Auto-Buyer for HousingFrenzy:
///  - Market Board: uses Lifestream's real `/li mb` and `/li &lt;World&gt; mb` shortcuts,
///    types exact item name into AddonItemSearch.SearchTextInput + RunSearch(true),
///    matches exact ItemId in AgentItemSearch.ListingPageItems, reads LIVE prices/quantities/HQ
///    from AddonItemSearchResult (nodes 5/6/3), enforces MaxPriceSpikePercent &amp; MaxSingleItemGilCap,
///    and buys the cheapest safe listing!
///  - Residential NPC Vendors: teleports to your residential ward (/li home / /li fc / /li apt),
///    reads exact Housing Merchant coordinates from Lumina's Level sheet, walks there via vnavmesh,
///    cycles SelectIconString shop categories if needed, matches exact ItemId in AddonShop (AtkValues[441 + i]),
///    and automatically buys the exact missing quantity!
/// </summary>
public sealed unsafe class AutoBuyerService : IDisposable
{
    private readonly LuminaItemCatalog catalog;
    private readonly InventoryScannerService scanner;
    private readonly ICallGateSubscriber<bool> lsIsBusy;
    private readonly ICallGateSubscriber<bool> vnavIsReady;
    private readonly ICallGateSubscriber<bool> vnavPathIsRunning;
    private readonly ICallGateSubscriber<bool> vnavPathfindInProgress;
    private readonly ICallGateSubscriber<Vector3, bool, bool> vnavMoveTo;
    private readonly ICallGateSubscriber<object> vnavStop;

    private List<WorldShoppingStop> stops = [];
    private IReadOnlyDictionary<uint, UniversalisItemQuote> marketQuotes = new Dictionary<uint, UniversalisItemQuote>();
    private readonly Dictionary<uint, HashSet<string>> exhaustedWorldsByItem = new();
    private int stopIdx = -1;
    private int itemIdx = -1;
    private DateTime phaseEnteredUtc = DateTime.UtcNow;
    private DateTime nextTickUtc = DateTime.MinValue;
    private bool commandIssuedInPhase;
    private int itemsBoughtInRun;
    private int npcCategoryAttemptIndex;
    private int mbBuyAttempt;

    public AutoBuyPhase Phase { get; private set; } = AutoBuyPhase.Idle;
    public bool IsRunning => Phase is not AutoBuyPhase.Idle and not AutoBuyPhase.Finished;
    public string StatusEn { get; private set; } = "Idle";
    public string StatusPt { get; private set; } = "Parado";
    public WorldShoppingStop? CurrentStop => stopIdx >= 0 && stopIdx < stops.Count ? stops[stopIdx] : null;
    public ShoppingListItem? CurrentItem =>
        CurrentStop != null && itemIdx >= 0 && itemIdx < CurrentStop.Items.Count ? CurrentStop.Items[itemIdx] : null;

    public bool HasLifestream => Plugin.PluginInterface.InstalledPlugins.Any(
        p => p.IsLoaded && string.Equals(p.InternalName, "Lifestream", StringComparison.OrdinalIgnoreCase));
    public bool HasVnavmesh => Plugin.PluginInterface.InstalledPlugins.Any(
        p => p.IsLoaded && string.Equals(p.InternalName, "vnavmesh", StringComparison.OrdinalIgnoreCase));

    public AutoBuyerService(LuminaItemCatalog catalog, InventoryScannerService scanner)
    {
        this.catalog = catalog;
        this.scanner = scanner;
        var pi = Plugin.PluginInterface;
        lsIsBusy = pi.GetIpcSubscriber<bool>("Lifestream.IsBusy");
        vnavIsReady = pi.GetIpcSubscriber<bool>("vnavmesh.Nav.IsReady");
        vnavPathIsRunning = pi.GetIpcSubscriber<bool>("vnavmesh.Path.IsRunning");
        vnavPathfindInProgress = pi.GetIpcSubscriber<bool>("vnavmesh.SimpleMove.PathfindInProgress");
        vnavMoveTo = pi.GetIpcSubscriber<Vector3, bool, bool>("vnavmesh.SimpleMove.PathfindAndMoveTo");
        vnavStop = pi.GetIpcSubscriber<object>("vnavmesh.Path.Stop");
    }

    public void Start(IReadOnlyList<WorldShoppingStop> plan, IReadOnlyDictionary<uint, UniversalisItemQuote>? quotes = null)
    {
        if (!Plugin.ClientState.IsLoggedIn)
        {
            SetStatus("Log in to a character first.", "Entre em um personagem primeiro.");
            return;
        }

        catalog.EnsureInitialized();
        marketQuotes = quotes ?? new Dictionary<uint, UniversalisItemQuote>();
        exhaustedWorldsByItem.Clear();
        stops = plan.Where(s => s.Items.Any(i => i.MissingQty > 0)).ToList();
        if (stops.Count == 0)
        {
            SetStatus("Nothing left to buy!", "Não falta nenhum item para comprar!");
            return;
        }

        if (InventoryScannerService.GetFreeInventorySlots() <= 1)
        {
            SetStatus("Inventory is full! Free up space first.", "Inventário cheio! Libere espaço primeiro.");
            Plugin.ChatGui.PrintError("[HousingFrenzy] Inventory is full — clear at least 2 slots before starting Auto-Buy.");
            return;
        }

        stopIdx = -1;
        itemIdx = -1;
        itemsBoughtInRun = 0;
        AdvanceStop();
    }

    public void Stop(string? en = null, string? pt = null)
    {
        StopVnav();
        Phase = AutoBuyPhase.Idle;
        stopIdx = -1;
        itemIdx = -1;
        SetStatus(en ?? "Stopped.", pt ?? "Parado.");
    }

    public void SkipCurrentItem()
    {
        if (!IsRunning) return;
        if (CurrentItem != null) CurrentItem.RunNote = "Skipped";
        AdvanceItem();
    }

    public void Update()
    {
        if (!IsRunning) return;
        if (!Plugin.ClientState.IsLoggedIn)
        {
            Stop("Paused (logged out).", "Pausado (deslogado).");
            return;
        }

        var now = DateTime.UtcNow;
        if (now < nextTickUtc) return;

        if (InventoryScannerService.GetFreeInventorySlots() == 0)
        {
            Stop("Paused: Inventory is full!", "Pausado: Inventário cheio!");
            Plugin.ChatGui.PrintError("[HousingFrenzy] Inventory became full! Clear space and resume.");
            return;
        }

        switch (Phase)
        {
            case AutoBuyPhase.TravelToWorldAndMb:  TickTravelToWorldAndMb(now); break;
            case AutoBuyPhase.WalkToMarketBoard:   TickWalkToMarketBoard(now); break;
            case AutoBuyPhase.OpenMarketBoard:     TickOpenMarketBoard(now); break;
            case AutoBuyPhase.SearchItemOnMb:      TickSearchItemOnMb(now); break;
            case AutoBuyPhase.SelectSearchRowOnMb: TickSelectSearchRowOnMb(now); break;
            case AutoBuyPhase.WaitMbResults:       TickWaitMbResults(now); break;
            case AutoBuyPhase.BuyListingOnMb:      TickBuyListingOnMb(now); break;
            case AutoBuyPhase.ConfirmYesno:        TickConfirmYesno(now); break;
            case AutoBuyPhase.NpcNavigateToVendor: TickNpcNavigateToVendor(now); break;
            case AutoBuyPhase.NpcBuyFromShop:      TickNpcBuyFromShop(now); break;
        }
    }

    private void AdvanceStop()
    {
        stopIdx++;
        while (stopIdx < stops.Count && !stops[stopIdx].Items.Any(i => i.MissingQty > 0))
            stopIdx++;

        if (stopIdx >= stops.Count)
        {
            StopVnav();
            CloseAllMarketAddonsNow();
            Phase = AutoBuyPhase.Finished;
            SetStatus($"Shopping complete! ({itemsBoughtInRun} purchases)", $"Compras concluídas! ({itemsBoughtInRun} compras)");
            Plugin.ChatGui.Print($"[HousingFrenzy] Shopping run finished ({itemsBoughtInRun} purchases)!");
            return;
        }

        itemIdx = 0;
        npcCategoryAttemptIndex = 0;
        var stop = stops[stopIdx];
        EnterPhase(stop.IsNpcStop ? AutoBuyPhase.NpcNavigateToVendor : AutoBuyPhase.TravelToWorldAndMb);
    }

    private void AdvanceItem()
    {
        var stop = CurrentStop;
        if (stop == null) { AdvanceStop(); return; }

        itemIdx++;
        while (itemIdx < stop.Items.Count && stop.Items[itemIdx].MissingQty <= 0)
            itemIdx++;

        if (itemIdx >= stop.Items.Count)
        {
            AdvanceStop();
            return;
        }

        npcCategoryAttemptIndex = 0;
        mbBuyAttempt = 0;
        if (stop.IsNpcStop)
            EnterPhase(IsAddonReady("Shop") ? AutoBuyPhase.NpcBuyFromShop : AutoBuyPhase.NpcNavigateToVendor);
        else
            EnterPhase(AutoBuyPhase.SearchItemOnMb);
    }

    private void EnterPhase(AutoBuyPhase next)
    {
        Phase = next;
        phaseEnteredUtc = DateTime.UtcNow;
        nextTickUtc = DateTime.UtcNow;
        commandIssuedInPhase = false;
    }

    // =========================================================================
    // MARKET BOARD FLOW (Lifestream `/li <World> mb` + Real AddonItemSearch)
    // =========================================================================

    private void TickTravelToWorldAndMb(DateTime now)
    {
        var stop = CurrentStop;
        if (stop == null) { AdvanceStop(); return; }

        var currentWorld = Plugin.ObjectTable.LocalPlayer?.CurrentWorld.Value.Name.ExtractText() ?? string.Empty;
        var onTargetWorld = string.Equals(currentWorld, stop.WorldName, StringComparison.OrdinalIgnoreCase);

        // Already on target world & near a Market Board (or MB already open)!
        if (onTargetWorld && (IsAddonReady("ItemSearch") || FindNearestMarketBoard(out _)))
        {
            EnterPhase(AutoBuyPhase.WalkToMarketBoard);
            return;
        }

        // CRITICAL: Close open Market Board / Shop windows BEFORE teleporting or visiting another World,
        // otherwise FFXIV blocks Lifestream's `/li <World> mb` while occupied at the Market Board!
        if (TryCloseOneBlockingWindow(includeShop: true))
        {
            SetStatus("Closing Market Board before traveling...", "Fechando Market Board antes de viajar...");
            nextTickUtc = now.AddMilliseconds(400);
            return;
        }

        if (Plugin.Condition[ConditionFlag.BetweenAreas] || Plugin.Condition[ConditionFlag.BetweenAreas51] || IsLifestreamBusy())
        {
            SetStatus($"Traveling to {stop.WorldName} Market Board...", $"Viajando para o Market Board de {stop.WorldName}...");
            nextTickUtc = now.AddMilliseconds(600);
            return;
        }

        if (!HasLifestream)
        {
            SetStatus($"Travel to {stop.WorldName} & open a Market Board (Lifestream not loaded).",
                      $"Viaje para {stop.WorldName} e abra um Market Board (Lifestream não instalado).");
            nextTickUtc = now.AddSeconds(1);
            return;
        }

        if (!commandIssuedInPhase)
        {
            StopVnav();
            // Lifestream's REAL built-in command: `/li mb` (same world) or `/li <World> mb` (cross-world -> MB)!
            var cmd = onTargetWorld ? "/li mb" : $"/li {stop.WorldName} mb";
            ExecuteCommand(cmd);
            commandIssuedInPhase = true;
            SetStatus($"Running {cmd}...", $"Executando {cmd}...");
            nextTickUtc = now.AddSeconds(2);
            return;
        }

        if ((now - phaseEnteredUtc).TotalSeconds > 120)
        {
            SetStatus($"Travel to {stop.WorldName} timed out — skipping stop.", $"Tempo esgotado indo para {stop.WorldName} — pulando.");
            AdvanceStop();
        }
        else
        {
            nextTickUtc = now.AddMilliseconds(600);
        }
    }

    private void TickWalkToMarketBoard(DateTime now)
    {
        if (IsAddonReady("ItemSearch"))
        {
            StopVnav();
            EnterPhase(AutoBuyPhase.SearchItemOnMb);
            return;
        }

        var player = Plugin.ObjectTable.LocalPlayer;
        if (player == null) { nextTickUtc = now.AddMilliseconds(500); return; }

        if (!FindNearestMarketBoard(out var mbObj))
        {
            EnterPhase(AutoBuyPhase.TravelToWorldAndMb);
            return;
        }

        var dist = Vector3.Distance(player.Position, mbObj.Position);
        if (dist <= 3.5f)
        {
            StopVnav();
            EnterPhase(AutoBuyPhase.OpenMarketBoard);
            return;
        }

        if (HasVnavmesh && IsVnavReady() && (!commandIssuedInPhase || !IsVnavMoving()))
        {
            MoveTo(mbObj.Position, fly: false);
            commandIssuedInPhase = true;
        }

        SetStatus($"Walking to Market Board ({dist:F0}m)...", $"Andando até o Market Board ({dist:F0}m)...");
        nextTickUtc = now.AddMilliseconds(400);
    }

    private void TickOpenMarketBoard(DateTime now)
    {
        if (IsAddonReady("ItemSearch"))
        {
            EnterPhase(AutoBuyPhase.SearchItemOnMb);
            return;
        }

        if (FindNearestMarketBoard(out var mbObj))
        {
            var ts = TargetSystem.Instance();
            if (ts != null)
            {
                ts->InteractWithObject((GameObject*)mbObj.Address);
                SetStatus("Opening Market Board...", "Abrindo Market Board...");
                nextTickUtc = now.AddMilliseconds(900);
                return;
            }
        }

        if ((now - phaseEnteredUtc).TotalSeconds > 10)
            EnterPhase(AutoBuyPhase.WalkToMarketBoard);
        else
            nextTickUtc = now.AddMilliseconds(500);
    }

    private void TickSearchItemOnMb(DateTime now)
    {
        var item = CurrentItem;
        if (item == null || item.MissingQty <= 0) { AdvanceItem(); return; }

        // Close any previous ItemSearchResult first so we search cleanly
        if (TryGetReadyAddon("ItemSearchResult", out var oldRes))
        {
            oldRes->Close(true);
            nextTickUtc = now.AddMilliseconds(350);
            return;
        }

        if (!TryGetReadyAddon("ItemSearch", out var rawAddon))
        {
            EnterPhase(AutoBuyPhase.OpenMarketBoard);
            return;
        }

        var searchAddon = (AddonItemSearch*)rawAddon;
        try
        {
            if (searchAddon->SearchTextInput != null)
            {
                searchAddon->SearchTextInput->SetText(item.ResolvedName);
                if (!DispatchItemSearchQuery(rawAddon, item.ResolvedName))
                    searchAddon->RunSearch(false);
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, $"[HousingFrenzy] ItemSearch query failed for {item.ResolvedName}");
        }

        SetStatus($"Searching MB for {item.ResolvedName} (need {item.MissingQty})...",
                  $"Buscando {item.ResolvedName} no MB (faltam {item.MissingQty})...");
        EnterPhase(AutoBuyPhase.SelectSearchRowOnMb);
        nextTickUtc = now.AddMilliseconds(700);
    }

    private static bool DispatchItemSearchQuery(AtkUnitBase* searchAddon, string query)
    {
        if (searchAddon == null || string.IsNullOrWhiteSpace(query)) return false;

        var utf8 = Encoding.UTF8.GetBytes(query + "\0");
        fixed (byte* strPtr = utf8)
        {
            var args = stackalloc AtkValue[8];
            for (var i = 0; i < 8; i++)
                args[i] = default;

            args[0].Type = AtkValueType.Int;
            args[0].Int = 9;
            args[3].SetString(strPtr);
            args[4].SetString(strPtr);
            return searchAddon->FireCallback(8, args, true);
        }
    }

    private static uint NormalizeBaseItemId(uint id) => id >= 1_000_000 ? id - 1_000_000 : id;

    private void TickSelectSearchRowOnMb(DateTime now)
    {
        var item = CurrentItem;
        if (item == null) { AdvanceItem(); return; }

        var proxy = InfoProxyItemSearch.Instance();
        if (IsAddonReady("ItemSearchResult")
            && proxy != null
            && !proxy->WaitingForListings
            && NormalizeBaseItemId(proxy->SearchItemId) == item.ItemId)
        {
            EnterPhase(AutoBuyPhase.BuyListingOnMb);
            return;
        }

        var agent = AgentItemSearch.Instance();
        if (agent != null && agent->ListingPageLoaded && agent->ListingPageItemCount > 0)
        {
            var pageIds = agent->ListingPageItemIds;
            var count = (int)Math.Min(agent->ListingPageItemCount, (uint)pageIds.Length);
            var matchedIndex = -1;
            for (var i = 0; i < count; i++)
            {
                if (NormalizeBaseItemId(pageIds[i]) == item.ItemId)
                {
                    matchedIndex = i;
                    break;
                }
            }

            if (matchedIndex >= 0 && TryGetReadyAddon("ItemSearch", out var searchAddon))
            {
                var vals = stackalloc AtkValue[2];
                vals[0].Type = AtkValueType.Int;
                vals[0].Int = 5; // Select item row in ItemSearch results
                vals[1].Type = AtkValueType.Int;
                vals[1].Int = matchedIndex;
                searchAddon->FireCallback(2, vals, true);

                EnterPhase(AutoBuyPhase.WaitMbResults);
                nextTickUtc = now.AddMilliseconds(600);
                return;
            }
        }

        if ((now - phaseEnteredUtc).TotalSeconds > 8)
        {
            if (!TryRerouteItemToNextCheapestWorld(item, "not listed"))
            {
                item.RunNote = "Not listed on this World's MB — skipped";
                Plugin.ChatGui.Print($"[HousingFrenzy] {item.ResolvedName} not found on this MB — skipping.");
            }
            AdvanceItem();
            return;
        }

        nextTickUtc = now.AddMilliseconds(350);
    }

    private void TickWaitMbResults(DateTime now)
    {
        var item = CurrentItem;
        if (item == null) { AdvanceItem(); return; }

        var proxy = InfoProxyItemSearch.Instance();
        var proxyReady = proxy != null
            && !proxy->WaitingForListings
            && NormalizeBaseItemId(proxy->SearchItemId) == item.ItemId;

        var uiReady = false;
        if (TryGetReadyAddon("ItemSearchResult", out var rawRes))
        {
            var resAddon = (AddonItemSearchResult*)rawRes;
            uiReady = resAddon->Results != null && resAddon->Results->GetItemCount() > 0;
        }

        if (IsAddonReady("ItemSearchResult") && (proxyReady || uiReady))
        {
            mbBuyAttempt = 0;
            EnterPhase(AutoBuyPhase.BuyListingOnMb);
            nextTickUtc = now.AddMilliseconds(250);
            return;
        }

        if ((now - phaseEnteredUtc).TotalSeconds > 8)
        {
            if (!TryRerouteItemToNextCheapestWorld(item, "sold out"))
                item.RunNote = "No listings available — skipped";
            AdvanceItem();
            return;
        }

        nextTickUtc = now.AddMilliseconds(300);
    }

    private void TickBuyListingOnMb(DateTime now)
    {
        var item = CurrentItem;
        if (item == null) { AdvanceItem(); return; }

        scanner.RefreshOwnership([item]);
        if (item.MissingQty <= 0)
        {
            item.PurchasedInRun = true;
            item.RunNote = "Done!";
            mbBuyAttempt = 0;
            AdvanceItem();
            return;
        }

        if (IsAddonReady("SelectYesno"))
        {
            EnterPhase(AutoBuyPhase.ConfirmYesno);
            return;
        }

        if (!TryGetReadyAddon("ItemSearchResult", out var rawRes))
        {
            EnterPhase(AutoBuyPhase.SearchItemOnMb);
            return;
        }

        var resAddon = (AddonItemSearchResult*)rawRes;
        var proxy = InfoProxyItemSearch.Instance();

        // Compute live max allowed unit price
        var maxAllowedUnit = Plugin.Config.MaxSingleItemGilCap;
        if (item.EstimatedUnitPrice > 0)
        {
            var spikeLimit = (int)(item.EstimatedUnitPrice * (1.0 + Plugin.Config.MaxPriceSpikePercent / 100.0));
            maxAllowedUnit = Math.Min(maxAllowedUnit, Math.Max(item.EstimatedUnitPrice + 500, spikeLimit));
        }

        var bestRow = -1;
        var bestUnitPrice = uint.MaxValue;
        ulong bestTotalCost = 0;

        // 1. Primary source: live InfoProxyItemSearch.Listings[]
        var useProxy = proxy != null
            && !proxy->WaitingForListings
            && NormalizeBaseItemId(proxy->SearchItemId) == item.ItemId
            && proxy->ListingCount > 0;

        if (useProxy)
        {
            var count = (int)Math.Min(proxy->ListingCount, (uint)proxy->Listings.Length);
            for (var i = 0; i < count; i++)
            {
                var l = proxy->Listings[i];
                if (l.IsMannequin || l.IsSellingAsSet || l.Quantity == 0 || l.UnitPrice == 0)
                    continue;
                if (NormalizeBaseItemId(l.ItemId) != item.ItemId)
                    continue;
                if (Plugin.Config.OnlyNqsOnMarketBoard && l.IsHqItem)
                    continue;
                if (!Plugin.Config.AllowOversizedStacks && l.Quantity > item.MissingQty)
                    continue;
                if (l.UnitPrice > (uint)maxAllowedUnit)
                    continue;

                if (l.UnitPrice < bestUnitPrice)
                {
                    bestUnitPrice = l.UnitPrice;
                    bestTotalCost = (ulong)l.UnitPrice * l.Quantity + l.TotalTax;
                    bestRow = i;
                }
            }
        }
        // 2. Fallback source: read visible rows directly from AddonItemSearchResult->Results (ECommons node IDs: 3=HQ, 5=Price, 6=Qty, 8=Total)
        else if (resAddon->Results != null)
        {
            var rowCount = resAddon->Results->GetItemCount();
            for (var i = 0; i < rowCount; i++)
            {
                var renderer = resAddon->Results->GetItemRenderer(i);
                if (renderer == null || renderer->AtkComponentButton.AtkComponentBase.OwnerNode == null) continue;
                var comp = renderer->AtkComponentButton.AtkComponentBase.UldManager;
                var priceNode = comp.SearchNodeById(5);
                var qtyNode = comp.SearchNodeById(6);
                var totalNode = comp.SearchNodeById(8);
                var hqNode = comp.SearchNodeById(3);

                var unitPrice = ParseDigitsUInt(priceNode != null ? priceNode->GetAsAtkTextNode() : null);
                var qty = ParseDigitsUInt(qtyNode != null ? qtyNode->GetAsAtkTextNode() : null);
                var total = ParseDigitsUInt(totalNode != null ? totalNode->GetAsAtkTextNode() : null);
                var isHq = hqNode != null && hqNode->IsVisible();

                if (unitPrice == 0 || qty == 0) continue;
                if (Plugin.Config.OnlyNqsOnMarketBoard && isHq) continue;
                if (!Plugin.Config.AllowOversizedStacks && qty > item.MissingQty) continue;
                if (unitPrice > (uint)maxAllowedUnit) continue;

                if (unitPrice < bestUnitPrice)
                {
                    bestUnitPrice = unitPrice;
                    bestTotalCost = total > 0 ? total : (ulong)unitPrice * qty;
                    bestRow = i;
                }
            }
        }
        else if (proxy != null && proxy->WaitingForListings && (now - phaseEnteredUtc).TotalSeconds < 6)
        {
            nextTickUtc = now.AddMilliseconds(300);
            return;
        }

        if (bestRow < 0)
        {
            if (!TryRerouteItemToNextCheapestWorld(item, $"over {maxAllowedUnit:N0}g cap or sold out"))
            {
                item.RunNote = $"Live price > {maxAllowedUnit:N0}g cap or stack too large — skipped";
                Plugin.ChatGui.Print($"[HousingFrenzy] Skipped {item.ResolvedName}: no live listing within {maxAllowedUnit:N0}g/unit cap.");
            }
            AdvanceItem();
            return;
        }

        if ((ulong)InventoryScannerService.GetCurrentGil() < bestTotalCost)
        {
            Stop("Not enough Gil to continue!", "Gil insuficiente para continuar!");
            return;
        }

        if (mbBuyAttempt >= 4)
        {
            Plugin.Log.Warning($"[HousingFrenzy] Failed to trigger purchase dialog for {item.ResolvedName} (row {bestRow}) after 4 attempts.");
            item.RunNote = "Could not open buy prompt — skipped";
            mbBuyAttempt = 0;
            AdvanceItem();
            return;
        }

        Plugin.Log.Information($"[HousingFrenzy] Buying {item.ResolvedName}: row={bestRow}, unit={bestUnitPrice}, total={bestTotalCost}, attempt={mbBuyAttempt}");
        TriggerMbListingPurchase(rawRes, resAddon, bestRow, mbBuyAttempt);
        mbBuyAttempt++;

        SetStatus($"Buying {item.ResolvedName} @ {bestUnitPrice:N0}g/ea (total {bestTotalCost:N0}g)...",
                  $"Comprando {item.ResolvedName} por {bestUnitPrice:N0}g/un (total {bestTotalCost:N0}g)...");
        EnterPhase(AutoBuyPhase.ConfirmYesno);
        nextTickUtc = now.AddMilliseconds(450);
    }

    private static void TriggerMbListingPurchase(AtkUnitBase* rawRes, AddonItemSearchResult* resAddon, int rowIndex, int attempt)
    {
        switch (attempt)
        {
            case 0:
            {
                // Primary: Fire ItemSearchResult list purchase callback (int 2, int rowIndex, updateState = false)
                var vals = stackalloc AtkValue[2];
                vals[0].Type = AtkValueType.Int;
                vals[0].Int = 2;
                vals[1].Type = AtkValueType.Int;
                vals[1].Int = rowIndex;
                rawRes->FireCallback(2, vals, false);
                break;
            }
            case 1:
            {
                // Fallback 1: Select row and synthesize real MouseClick event directly on the AtkComponentListItemRenderer
                if (resAddon->Results != null)
                {
                    resAddon->Results->SelectItem(rowIndex);
                    var renderer = resAddon->Results->GetItemRenderer(rowIndex);
                    if (renderer != null)
                    {
                        var owner = renderer->AtkComponentButton.AtkComponentBase.OwnerNode;
                        if (owner != null)
                        {
                            var evt = owner->AtkResNode.AtkEventManager.Event;
                            while (evt != null)
                            {
                                if (evt->State.EventType == AtkEventType.MouseClick)
                                {
                                    rawRes->ReceiveEvent(evt->State.EventType, (int)evt->Param, evt);
                                    return;
                                }
                                evt = evt->NextEvent;
                            }
                        }
                    }
                }
                break;
            }
            case 2:
            {
                // Fallback 2: 3-arg callback (2, 0, rowIndex)
                var vals = stackalloc AtkValue[3];
                vals[0].Type = AtkValueType.Int;
                vals[0].Int = 2;
                vals[1].Type = AtkValueType.Int;
                vals[1].Int = 0;
                vals[2].Type = AtkValueType.Int;
                vals[2].Int = rowIndex;
                rawRes->FireCallback(3, vals, true);
                break;
            }
            default:
            {
                // Fallback 3: 2-arg callback with updateState = true
                var vals = stackalloc AtkValue[2];
                vals[0].Type = AtkValueType.Int;
                vals[0].Int = 2;
                vals[1].Type = AtkValueType.Int;
                vals[1].Int = rowIndex;
                rawRes->FireCallback(2, vals, true);
                break;
            }
        }
    }

    /// <summary>
    /// Marks the current World as exhausted/overpriced for this item and automatically queues
    /// the remaining missing quantity onto the next cheapest World from Universalis (excluding
    /// every World already checked for this item).
    /// </summary>
    private bool TryRerouteItemToNextCheapestWorld(ShoppingListItem item, string reason)
    {
        var curStop = CurrentStop;
        if (curStop == null || curStop.IsNpcStop || item.MissingQty <= 0) return false;

        if (!exhaustedWorldsByItem.TryGetValue(item.ItemId, out var visited))
        {
            visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            exhaustedWorldsByItem[item.ItemId] = visited;
        }
        visited.Add(curStop.WorldName);

        if (!Plugin.Config.AllowWorldTravel) return false;
        if (!marketQuotes.TryGetValue(item.ItemId, out var quote) || quote.Listings.Count == 0) return false;

        var cfg = Plugin.Config;
        var candidates = quote.Listings
            .Where(l =>
                !string.IsNullOrWhiteSpace(l.WorldName)
                && !visited.Contains(l.WorldName)
                && (!cfg.OnlyNqsOnMarketBoard || !l.IsHq)
                && (cfg.AllowOversizedStacks || l.Quantity <= item.MissingQty)
                && l.PricePerUnit > 0
                && l.PricePerUnit <= cfg.MaxSingleItemGilCap)
            .OrderBy(l => l.PricePerUnit)
            .ToList();

        if (candidates.Count == 0 && !cfg.AllowOversizedStacks)
        {
            candidates = quote.Listings
                .Where(l =>
                    !string.IsNullOrWhiteSpace(l.WorldName)
                    && !visited.Contains(l.WorldName)
                    && (!cfg.OnlyNqsOnMarketBoard || !l.IsHq)
                    && l.PricePerUnit > 0
                    && l.PricePerUnit <= cfg.MaxSingleItemGilCap)
                .OrderBy(l => l.PricePerUnit)
                .ToList();
        }

        var nextBest = candidates.FirstOrDefault();
        if (nextBest == null) return false;

        item.TargetWorld = nextBest.WorldName;
        item.EstimatedUnitPrice = nextBest.PricePerUnit;
        item.EstimatedTotalCost = (long)nextBest.PricePerUnit * item.MissingQty;
        item.RunNote = $"Rerouted -> {nextBest.WorldName} (~{nextBest.PricePerUnit:N0}g)";

        // Reuse an upcoming stop for that World if already queued; otherwise append a new stop
        WorldShoppingStop? futureStop = null;
        for (var j = stopIdx + 1; j < stops.Count; j++)
        {
            if (!stops[j].IsNpcStop && string.Equals(stops[j].WorldName, nextBest.WorldName, StringComparison.OrdinalIgnoreCase))
            {
                futureStop = stops[j];
                break;
            }
        }

        if (futureStop == null)
        {
            futureStop = new WorldShoppingStop
            {
                WorldName = nextBest.WorldName,
                IsNpcStop = false,
                Items = [],
            };
            stops.Add(futureStop);
        }

        if (!futureStop.Items.Contains(item))
        {
            futureStop.Items.Add(item);
            futureStop.EstimatedCost += item.EstimatedTotalCost;
        }

        Plugin.ChatGui.Print($"[HousingFrenzy] {item.ResolvedName} ({item.MissingQty} left) {reason} on {curStop.WorldName} -> rerouted to {nextBest.WorldName} (~{nextBest.PricePerUnit:N0}g/ea)!");
        SetStatus($"Rerouted {item.ResolvedName} -> {nextBest.WorldName}", $"Redirecionado {item.ResolvedName} -> {nextBest.WorldName}");
        return true;
    }

    private static bool TryCloseOneBlockingWindow(bool includeShop)
    {
        if (TryGetReadyAddon("ItemSearchResult", out var res))
        {
            res->Close(true);
            return true;
        }
        if (TryGetReadyAddon("ItemSearch", out var search))
        {
            search->Close(true);
            return true;
        }
        if (includeShop)
        {
            if (TryGetReadyAddon("ShopExchangeCurrencyDialog", out var curDlg))
            {
                curDlg->Close(true);
                return true;
            }
            if (TryGetReadyAddon("ShopExchangeCurrency", out var curShop))
            {
                curShop->Close(true);
                return true;
            }
            if (TryGetReadyAddon("Shop", out var shop))
            {
                shop->Close(true);
                return true;
            }
            if (TryGetReadyAddon("SelectIconString", out var iconStr))
            {
                iconStr->Close(true);
                return true;
            }
        }
        return false;
    }

    private static void CloseAllMarketAddonsNow()
    {
        if (TryGetReadyAddon("ItemSearchResult", out var res)) res->Close(true);
        if (TryGetReadyAddon("ItemSearch", out var search)) search->Close(true);
    }

    private static uint ParseDigitsUInt(AtkTextNode* node)
    {
        if (node == null) return 0;
        var text = node->NodeText.ToString();
        if (string.IsNullOrEmpty(text)) return 0;
        uint val = 0;
        foreach (var ch in text)
        {
            if (ch >= '0' && ch <= '9')
                val = val * 10 + (uint)(ch - '0');
        }
        return val;
    }

    private void TickConfirmYesno(DateTime now)
    {
        var item = CurrentItem;
        if (item == null) { AdvanceItem(); return; }

        if (TryGetReadyAddon("SelectYesno", out var yesno))
        {
            var vals = stackalloc AtkValue[1];
            vals[0].Type = AtkValueType.Int;
            vals[0].Int = 0; // Yes
            yesno->FireCallback(1, vals, true);
            itemsBoughtInRun++;
            mbBuyAttempt = 0;
            nextTickUtc = now.AddMilliseconds(900);
            EnterPhase(CurrentStop is { IsNpcStop: true } ? AutoBuyPhase.NpcBuyFromShop : AutoBuyPhase.BuyListingOnMb);
            return;
        }

        if ((now - phaseEnteredUtc).TotalSeconds > 2.2)
            EnterPhase(CurrentStop is { IsNpcStop: true } ? AutoBuyPhase.NpcBuyFromShop : AutoBuyPhase.BuyListingOnMb);
        else
            nextTickUtc = now.AddMilliseconds(250);
    }

    // =========================================================================
    // MULTI-VENDOR NPC FLOW (Residential, Apartment Lobby, Gold Saucer MGP,
    // Doman Enclave, Cities & SpecialShop Currency Vendors — auto-indexed via Lumina!)
    // =========================================================================

    private void TickNpcNavigateToVendor(DateTime now)
    {
        var stop = CurrentStop;
        var item = CurrentItem;
        if (stop == null || item == null) { AdvanceStop(); return; }

        scanner.RefreshOwnership([item]);
        if (item.MissingQty <= 0)
        {
            item.PurchasedInRun = true;
            AdvanceItem();
            return;
        }

        var targetVendor = stop.TargetNpcVendor ?? item.SelectedVendor;

        // Live Quest & Currency re-validation before traveling to this NPC!
        if (targetVendor != null)
        {
            if (targetVendor.RequiredQuestId != 0 && !LuminaItemCatalog.IsQuestCompleted(targetVendor.RequiredQuestId))
            {
                item.RunNote = string.IsNullOrWhiteSpace(targetVendor.RequiredQuestName)
                    ? $"Locked (Quest #{targetVendor.RequiredQuestId})"
                    : $"Locked: requires quest '{targetVendor.RequiredQuestName}'";
                Plugin.ChatGui.Print($"[HousingFrenzy] Skipped {item.ResolvedName}: {item.RunNote}.");
                AdvanceItem();
                return;
            }

            if (!targetVendor.IsGil)
            {
                var need = (long)targetVendor.UnitCost * item.MissingQty;
                var have = LuminaItemCatalog.GetCurrencyBalance(targetVendor.CurrencyItemId);
                if (have < need)
                {
                    item.RunNote = $"Not enough {targetVendor.CurrencyName} (need {need:N0}, have {have:N0})";
                    Plugin.ChatGui.Print($"[HousingFrenzy] Skipped {item.ResolvedName}: {item.RunNote}.");
                    AdvanceItem();
                    return;
                }
            }
        }

        var useApartmentLobby = targetVendor is { IsApartmentLobby: true }
            || ((targetVendor == null || targetVendor.IsResidentialWard) && Plugin.Config.PreferredHousingNpcLocation == 1);

        var waitingForLobbySelect = useApartmentLobby && LuminaItemCatalog.ResidentialWardTerritories.Contains(Plugin.ClientState.TerritoryType);
        if (IsAddonReady("Shop") || IsAddonReady("ShopExchangeCurrency") || IsAddonReady("SelectIconString")
            || (!waitingForLobbySelect && IsAddonReady("SelectString")))
        {
            StopVnav();
            EnterPhase(AutoBuyPhase.NpcBuyFromShop);
            return;
        }

        // Close any open Market Board windows before walking/teleporting to a vendor
        if (TryCloseOneBlockingWindow(includeShop: false))
        {
            SetStatus("Closing Market Board before visiting NPC...", "Fechando Market Board antes de ir ao NPC...");
            nextTickUtc = now.AddMilliseconds(400);
            return;
        }

        if (Plugin.Condition[ConditionFlag.BetweenAreas]
            || Plugin.Condition[ConditionFlag.BetweenAreas51]
            || Plugin.Condition[ConditionFlag.Casting]
            || IsLifestreamBusy())
        {
            var destLabel = targetVendor?.DisplayLocation ?? "NPC Vendor";
            SetStatus($"Traveling to {destLabel}...", $"Viajando para {destLabel}...");
            nextTickUtc = now.AddMilliseconds(600);
            return;
        }

        var player = Plugin.ObjectTable.LocalPlayer;
        if (player == null) { nextTickUtc = now.AddMilliseconds(500); return; }

        var curTerr = Plugin.ClientState.TerritoryType;
        var hm = HousingManager.Instance();
        var isInsideHouseOrRoom = hm != null && hm->IsInside() && !LuminaItemCatalog.ApartmentLobbyTerritories.Contains(curTerr);

        // If the character is currently INSIDE a house or apartment room, exit through the door first!
        // (Exiting an apartment room drops you right into the Apartment Lobby; exiting a house drops you in the Residential Ward!)
        if (isInsideHouseOrRoom && (targetVendor == null || targetVendor.IsResidentialWard || targetVendor.IsApartmentLobby))
        {
            if (TryGetReadyAddon("SelectYesno", out var exitYesno))
            {
                var vals = stackalloc AtkValue[1];
                vals[0].Type = AtkValueType.Int;
                vals[0].Int = 0; // Yes, exit
                exitYesno->FireCallback(1, vals, true);
                nextTickUtc = now.AddMilliseconds(900);
                return;
            }
            if (FindNearestExitDoor(out var exitDoor))
            {
                WalkAndInteract(player, exitDoor, now);
                return;
            }
        }

        // ── CASE A: APARTMENT LOBBY VENDOR (enters Apartment Building Lobby -> Apartment Merchant!) ──
        if (useApartmentLobby)
        {
            // Inside any Apartment Lobby -> walk to Apartment Merchant / Housing Merchant and open!
            if (LuminaItemCatalog.ApartmentLobbyTerritories.Contains(curTerr))
            {
                if (FindLobbyMerchantInObjectTable(out var aptNpc))
                {
                    WalkAndInteract(player, aptNpc, now);
                    return;
                }

                if (targetVendor != null && HasVnavmesh && IsVnavReady() && !IsVnavMoving())
                    MoveTo(targetVendor.Position, fly: false);
                SetStatus("Walking to Apartment Merchant inside Lobby...",
                          "Andando até o Apartment Merchant no Lobby...");
                nextTickUtc = now.AddMilliseconds(500);
                return;
            }

            // If outside in a Residential Ward, interact with the Apartment Building Entrance -> Enter Lobby!
            if (LuminaItemCatalog.ResidentialWardTerritories.Contains(curTerr))
            {
                if (TryGetReadyAddon("SelectString", out var selStr))
                {
                    // Option 0 on Apartment Building Entrance is "Go to the lobby"
                    var vals = stackalloc AtkValue[1];
                    vals[0].Type = AtkValueType.Int;
                    vals[0].Int = 0;
                    selStr->FireCallback(1, vals, true);
                    SetStatus("Entering Apartment Lobby...", "Entrando no Lobby do Apartamento...");
                    nextTickUtc = now.AddMilliseconds(900);
                    return;
                }

                if (FindNearestApartmentEntrance(out var doorObj))
                {
                    WalkAndInteract(player, doorObj, now);
                    return;
                }
            }

            // Teleport directly OUTSIDE our Apartment Building using native Telepo (never enters the room!)
            if (!commandIssuedInPhase)
            {
                StopVnav();
                if (TryTeleportToOwnedEstateOutside(preferApartment: true))
                {
                    commandIssuedInPhase = true;
                    SetStatus("Teleporting outside Apartment Building...", "Teleportando para fora do prédio de Apartamentos...");
                    nextTickUtc = now.AddSeconds(2);
                    return;
                }
                if (HasLifestream)
                {
                    ExecuteCommand("/li apt");
                    commandIssuedInPhase = true;
                    SetStatus("Traveling to Apartment (/li apt)...", "Indo para o Apartamento (/li apt)...");
                    nextTickUtc = now.AddSeconds(2);
                    return;
                }
            }

            SetStatus("Enter an Apartment Lobby and talk to the Apartment Merchant.",
                      "Entre no Lobby do Apartamento e fale com o Apartment Merchant.");
            nextTickUtc = now.AddMilliseconds(800);
            return;
        }

        // ── CASE B: SPECIFIC NON-RESIDENTIAL VENDOR (Gold Saucer MGP, Doman Enclave, Cities, etc.) ──
        if (targetVendor != null && !targetVendor.IsResidentialWard)
        {
            if (curTerr != targetVendor.TerritoryId)
            {
                if (!commandIssuedInPhase)
                {
                    StopVnav();
                    var teleported = false;
                    if (targetVendor.AetheryteId != 0)
                    {
                        var telepo = Telepo.Instance();
                        if (telepo != null)
                            teleported = telepo->Teleport(targetVendor.AetheryteId, 0);
                    }
                    if (!teleported && HasLifestream && !string.IsNullOrWhiteSpace(targetVendor.AetheryteName))
                    {
                        ExecuteCommand($"/li tp {targetVendor.AetheryteName}");
                        teleported = true;
                    }
                    commandIssuedInPhase = true;
                    SetStatus($"Teleporting to {targetVendor.TerritoryName} ({targetVendor.NpcName})...",
                              $"Teleportando para {targetVendor.TerritoryName} ({targetVendor.NpcName})...");
                    nextTickUtc = now.AddSeconds(2);
                    return;
                }

                if ((now - phaseEnteredUtc).TotalSeconds > 35)
                {
                    item.RunNote = $"Could not teleport to {targetVendor.TerritoryName}";
                    AdvanceStop();
                    return;
                }

                nextTickUtc = now.AddMilliseconds(600);
                return;
            }

            // On the exact Territory! Walk to the NPC (by DataId/Name in ObjectTable, or Lumina Position!)
            if (FindVendorInObjectTable(targetVendor.NpcBaseId, targetVendor.NpcName, out var exactNpc))
            {
                WalkAndInteract(player, exactNpc, now);
                return;
            }

            var dist = Vector3.Distance(player.Position, targetVendor.Position);
            if (HasVnavmesh && IsVnavReady() && !IsVnavMoving())
                MoveTo(targetVendor.Position, fly: false);
            SetStatus($"Walking to {targetVendor.NpcName} in {targetVendor.TerritoryName} ({dist:F0}m)...",
                      $"Indo até {targetVendor.NpcName} em {targetVendor.TerritoryName} ({dist:F0}m)...");
            nextTickUtc = now.AddMilliseconds(500);
            return;
        }

        // ── CASE C: RESIDENTIAL WARD HOUSING MERCHANT / MATERIAL SUPPLIER ──
        // If currently inside an Apartment Lobby, exit to the outdoor Residential Ward first!
        if (LuminaItemCatalog.ApartmentLobbyTerritories.Contains(curTerr))
        {
            if (FindNearestExitDoor(out var lobbyExit))
            {
                WalkAndInteract(player, lobbyExit, now);
                return;
            }
        }

        if (FindNearbyHousingVendor(out var vendorObj))
        {
            WalkAndInteract(player, vendorObj, now);
            return;
        }

        if (catalog.TryGetNearestResidentialMerchant(curTerr, player.Position, out var luminaMerchant))
        {
            var dist = Vector3.Distance(player.Position, luminaMerchant.Position);
            if (HasVnavmesh && IsVnavReady() && !IsVnavMoving())
                MoveTo(luminaMerchant.Position, fly: false);
            SetStatus($"Walking to {luminaMerchant.NpcName} ({dist:F0}m)...",
                      $"Indo até {luminaMerchant.NpcName} ({dist:F0}m)...");
            nextTickUtc = now.AddMilliseconds(500);
            return;
        }

        // Teleport directly OUTSIDE our owned estate/apartment in the Residential Ward via native Telepo
        // (NEVER enters the house/apartment room like Lifestream's `/li apt` or `/li home`!)
        if (!commandIssuedInPhase)
        {
            StopVnav();
            var preferApt = Plugin.Config.PreferredEstateTarget == 2;
            if (TryTeleportToOwnedEstateOutside(preferApartment: preferApt))
            {
                commandIssuedInPhase = true;
                SetStatus("Teleporting to your Residential Ward (outside)...", "Teleportando para sua área residencial (lado de fora)...");
                nextTickUtc = now.AddSeconds(2);
                return;
            }

            if (HasLifestream)
            {
                var liCmd = Plugin.Config.PreferredEstateTarget switch
                {
                    1 => "/li fc",
                    2 => "/li apt",
                    _ => "/li home",
                };
                ExecuteCommand(liCmd);
                commandIssuedInPhase = true;
                SetStatus($"Traveling to your residential ward ({liCmd})...", $"Indo para sua área residencial ({liCmd})...");
                nextTickUtc = now.AddSeconds(2);
                return;
            }
        }

        SetStatus($"Walk to a Housing Merchant / NPC vendor for {item.ResolvedName} (x{item.MissingQty}).",
                  $"Vá até um Housing Merchant / NPC para {item.ResolvedName} (x{item.MissingQty}).");
        nextTickUtc = now.AddMilliseconds(800);
    }

    private void WalkAndInteract(Dalamud.Game.ClientState.Objects.Types.IGameObject player, Dalamud.Game.ClientState.Objects.Types.IGameObject targetObj, DateTime now)
    {
        var dist = Vector3.Distance(player.Position, targetObj.Position);
        if (dist <= 4.0f)
        {
            StopVnav();
            var ts = TargetSystem.Instance();
            if (ts != null) ts->InteractWithObject((GameObject*)targetObj.Address);
            SetStatus($"Opening {targetObj.Name.TextValue}...", $"Abrindo {targetObj.Name.TextValue}...");
            nextTickUtc = now.AddMilliseconds(900);
            return;
        }

        if (HasVnavmesh && IsVnavReady() && !IsVnavMoving())
            MoveTo(targetObj.Position, fly: false);
        SetStatus($"Walking to {targetObj.Name.TextValue} ({dist:F0}m)...",
                  $"Andando até {targetObj.Name.TextValue} ({dist:F0}m)...");
        nextTickUtc = now.AddMilliseconds(500);
    }

    private void TickNpcBuyFromShop(DateTime now)
    {
        var stop = CurrentStop;
        if (stop == null) { AdvanceStop(); return; }

        // Refresh ownership for ALL remaining NPC items in this stop
        scanner.RefreshOwnership(stop.Items);
        var anyMissing = stop.Items.Any(i => i.MissingQty > 0 && string.IsNullOrEmpty(i.RunNote));
        if (!anyMissing)
        {
            TryCloseOneBlockingWindow(includeShop: true);
            AdvanceStop();
            return;
        }

        if (IsAddonReady("SelectYesno"))
        {
            EnterPhase(AutoBuyPhase.ConfirmYesno);
            return;
        }

        // Confirm SpecialShop currency exchange dialog ("ShopExchangeCurrencyDialog") if open!
        if (TryGetReadyAddon("ShopExchangeCurrencyDialog", out var curDlg))
        {
            var vals = stackalloc AtkValue[1];
            vals[0].Type = AtkValueType.Int;
            vals[0].Int = 0; // Exchange / Confirm
            curDlg->FireCallback(1, vals, true);
            itemsBoughtInRun++;
            nextTickUtc = now.AddMilliseconds(900);
            return;
        }

        // If SelectString menu is open (e.g. Gold Saucer Attendant <Prize Claim> -> "Prize Exchange (Music/Furnishings)"!)
        if (TryGetReadyAddon("SelectString", out var rawSelStr))
        {
            var selStr = (AddonSelectString*)rawSelStr;
            var entryCount = selStr->PopupMenu.PopupMenu.EntryCount;
            var maxCategory = Math.Max(0, entryCount - 1); // Last entry is typically Nothing / Cancel

            // On first attempt, jump STRAIGHT to any option mentioning "Furnishing" / "Housing" / "Furniture"!
            var chosenIdx = -1;
            if (npcCategoryAttemptIndex == 0 && selStr->PopupMenu.PopupMenu.EntryNames != null)
            {
                for (var i = 0; i < maxCategory; i++)
                {
                    var namePtr = selStr->PopupMenu.PopupMenu.EntryNames[i].Value;
                    if (namePtr == null) continue;
                    var text = System.Runtime.InteropServices.Marshal.PtrToStringUTF8((nint)namePtr) ?? string.Empty;
                    if (text.Contains("Furnishing", StringComparison.OrdinalIgnoreCase)
                        || text.Contains("Housing", StringComparison.OrdinalIgnoreCase)
                        || text.Contains("Furniture", StringComparison.OrdinalIgnoreCase))
                    {
                        chosenIdx = i;
                        break;
                    }
                }
            }

            if (chosenIdx < 0)
            {
                if (npcCategoryAttemptIndex >= maxCategory)
                {
                    rawSelStr->Close(true);
                    foreach (var rem in stop.Items.Where(i => i.MissingQty > 0))
                        rem.RunNote = "Not sold in checked NPC menus";
                    AdvanceStop();
                    return;
                }
                chosenIdx = npcCategoryAttemptIndex;
            }

            var vals = stackalloc AtkValue[1];
            vals[0].Type = AtkValueType.Int;
            vals[0].Int = chosenIdx;
            rawSelStr->FireCallback(1, vals, true);
            SetStatus($"Opening NPC menu option #{chosenIdx + 1}/{maxCategory}...",
                      $"Abrindo opção #{chosenIdx + 1}/{maxCategory} do NPC...");
            nextTickUtc = now.AddMilliseconds(900);
            return;
        }

        // If SelectIconString shop category menu is open, cycle valid categories (skipping last "Cancel" row!)
        if (TryGetReadyAddon("SelectIconString", out var rawIconStr))
        {
            var iconStr = (AddonSelectIconString*)rawIconStr;
            var entryCount = iconStr->PopupMenu.PopupMenu.EntryCount;
            var maxCategory = Math.Max(0, entryCount - 1);

            if (npcCategoryAttemptIndex >= maxCategory)
            {
                rawIconStr->Close(true);
                foreach (var rem in stop.Items.Where(i => i.MissingQty > 0))
                    rem.RunNote = "Not sold in checked NPC tabs";
                AdvanceStop();
                return;
            }

            var vals = stackalloc AtkValue[1];
            vals[0].Type = AtkValueType.Int;
            vals[0].Int = npcCategoryAttemptIndex;
            rawIconStr->FireCallback(1, vals, true);
            SetStatus($"Checking NPC category #{npcCategoryAttemptIndex + 1}/{maxCategory}...",
                      $"Verificando categoria #{npcCategoryAttemptIndex + 1}/{maxCategory} do NPC...");
            nextTickUtc = now.AddMilliseconds(900);
            return;
        }

        // 1. SpecialShop / MGP / Bicolor Gemstones / Currency Shop ("ShopExchangeCurrency")
        // Verified ECommons offsets: [4]=NumEntries, [1066+i]=ItemId, [456+i]=CostAmount, [1310+i]=CallbackIndex
        if (TryGetReadyAddon("ShopExchangeCurrency", out var curShop))
        {
            if (curShop->AtkValues == null || curShop->AtkValuesCount <= 1310)
            {
                nextTickUtc = now.AddMilliseconds(350);
                return;
            }

            var maxSafe = (int)Math.Min(curShop->AtkValuesCount - 1310, 100);
            var numEntries = (int)Math.Min(curShop->AtkValues[4].UInt, (uint)maxSafe);

            ShoppingListItem? matchedItem = null;
            uint matchedCallbackIdx = 0;
            uint matchedCost = 0;
            for (var i = 0; i < numEntries; i++)
            {
                var shopItemId = curShop->AtkValues[1066 + i].UInt;
                if (shopItemId == 0) continue;
                var candidate = stop.Items.FirstOrDefault(x => x.ItemId == shopItemId && x.MissingQty > 0 && string.IsNullOrEmpty(x.RunNote));
                if (candidate != null)
                {
                    matchedItem = candidate;
                    matchedCost = curShop->AtkValues[456 + i].UInt;
                    matchedCallbackIdx = curShop->AtkValues[1310 + i].UInt;
                    break;
                }
            }

            if (matchedItem != null)
            {
                var maxPerBuy = Math.Clamp(matchedItem.MaxStackSize, 1, 99);
                var buyQty = Math.Clamp(matchedItem.MissingQty, 1, maxPerBuy);
                var vendor = matchedItem.SelectedVendor ?? stop.TargetNpcVendor;
                var curId = vendor?.CurrencyItemId ?? 29u;
                var curName = vendor?.CurrencyName ?? "Currency";
                var totalCost = (long)(matchedCost > 0 ? matchedCost : (uint)matchedItem.NpcUnitPrice) * buyQty;

                if (LuminaItemCatalog.GetCurrencyBalance(curId) < totalCost)
                {
                    matchedItem.RunNote = $"Not enough {curName} (need {totalCost:N0})";
                    Plugin.ChatGui.Print($"[HousingFrenzy] Skipped {matchedItem.ResolvedName}: not enough {curName}!");
                    nextTickUtc = now.AddMilliseconds(400);
                    return;
                }

                var vals = stackalloc AtkValue[3];
                vals[0].Type = AtkValueType.Int;
                vals[0].Int = 0;
                vals[1].Type = AtkValueType.UInt;
                vals[1].UInt = matchedCallbackIdx;
                vals[2].Type = AtkValueType.Int;
                vals[2].Int = buyQty;
                curShop->FireCallback(3, vals, true);

                SetStatus($"Exchanging {buyQty}x {matchedItem.ResolvedName} ({totalCost:N0} {curName})...",
                          $"Trocando {buyQty}x {matchedItem.ResolvedName} ({totalCost:N0} {curName})...");
                EnterPhase(AutoBuyPhase.ConfirmYesno);
                nextTickUtc = now.AddMilliseconds(500);
                return;
            }

            curShop->Close(true);
            npcCategoryAttemptIndex++;
            nextTickUtc = now.AddMilliseconds(700);
            return;
        }

        // 2. GilShop ("Shop") — verified ECommons offsets: [2]=NumEntries, [441+i]=ItemId
        if (TryGetReadyAddon("Shop", out var shopAddon))
        {
            if (shopAddon->AtkValues == null || shopAddon->AtkValuesCount <= 441)
            {
                nextTickUtc = now.AddMilliseconds(350);
                return;
            }

            var maxSafeEntries = (int)Math.Min(shopAddon->AtkValuesCount - 441, 100);
            var numEntries = (int)Math.Min(shopAddon->AtkValues[2].UInt, (uint)maxSafeEntries);

            // Scan for ANY missing NPC item in this open shop tab (buys everything in this tab without reopening!)
            ShoppingListItem? matchedItem = null;
            var matchedSlot = -1;
            for (var i = 0; i < numEntries; i++)
            {
                var shopItemId = shopAddon->AtkValues[441 + i].UInt;
                if (shopItemId == 0) continue;
                var candidate = stop.Items.FirstOrDefault(x => x.ItemId == shopItemId && x.MissingQty > 0 && string.IsNullOrEmpty(x.RunNote));
                if (candidate != null)
                {
                    matchedItem = candidate;
                    matchedSlot = i;
                    break;
                }
            }

            if (matchedItem != null && matchedSlot >= 0)
            {
                // CRITICAL: Furniture has StackSize == 1! Passing qty > MaxStackSize crashes AddonShop!
                var maxPerBuy = Math.Clamp(matchedItem.MaxStackSize, 1, 99);
                var buyQty = Math.Clamp(matchedItem.MissingQty, 1, maxPerBuy);

                if (InventoryScannerService.GetCurrentGil() < matchedItem.NpcUnitPrice * buyQty)
                {
                    Stop("Not enough Gil to continue!", "Gil insuficiente para continuar!");
                    return;
                }

                var vals = stackalloc AtkValue[3];
                vals[0].Type = AtkValueType.Int;
                vals[0].Int = 0;
                vals[1].Type = AtkValueType.Int;
                vals[1].Int = matchedSlot;
                vals[2].Type = AtkValueType.Int;
                vals[2].Int = buyQty;
                shopAddon->FireCallback(3, vals, false);

                SetStatus($"Buying {buyQty}x {matchedItem.ResolvedName} ({matchedItem.MissingQty} left)...",
                          $"Comprando {buyQty}x {matchedItem.ResolvedName} (faltam {matchedItem.MissingQty})...");
                EnterPhase(AutoBuyPhase.ConfirmYesno);
                nextTickUtc = now.AddMilliseconds(450);
                return;
            }

            // No remaining needed item in this shop tab -> close Shop and try next SelectIconString category!
            shopAddon->Close(true);
            npcCategoryAttemptIndex++;
            nextTickUtc = now.AddMilliseconds(700);
            return;
        }

        // Shop closed -> re-open vendor
        EnterPhase(AutoBuyPhase.NpcNavigateToVendor);
    }

    private static bool FindNearestMarketBoard(out Dalamud.Game.ClientState.Objects.Types.IGameObject mb)
    {
        mb = null!;
        var player = Plugin.ObjectTable.LocalPlayer;
        if (player == null) return false;
        var bestDist = float.MaxValue;
        foreach (var obj in Plugin.ObjectTable)
        {
            if (obj == null) continue;
            if (!string.Equals(obj.Name.TextValue, "Market Board", StringComparison.OrdinalIgnoreCase)) continue;
            var d = Vector3.Distance(player.Position, obj.Position);
            if (d < bestDist)
            {
                bestDist = d;
                mb = obj;
            }
        }
        return mb != null;
    }

    /// <summary>
    /// Teleports directly to the player's own House / FC House / Apartment outdoor Residential Ward
    /// using native FFXIV Telepo->TeleportList (lands OUTSIDE the door, never enters the room!).
    /// </summary>
    private static bool TryTeleportToOwnedEstateOutside(bool preferApartment)
    {
        try
        {
            var telepo = Telepo.Instance();
            if (telepo == null) return false;
            telepo->UpdateAetheryteList();
            var list = telepo->TeleportList;
            if (list.Count == 0) return false;

            TeleportInfo? aptEntry = null;
            TeleportInfo? houseEntry = null;

            for (var i = 0; i < list.Count; i++)
            {
                var info = list[i];
                if (info.Ward == 0) continue; // Not a residential estate/apartment teleport
                if (info.Plot == 0)
                    aptEntry ??= info;
                else
                    houseEntry ??= info;
            }

            var chosen = preferApartment ? (aptEntry ?? houseEntry) : (houseEntry ?? aptEntry);
            if (chosen is { } target)
            {
                Plugin.Log.Information($"[HousingFrenzy] Native estate teleport outside: Aetheryte={target.AetheryteId}, SubIndex={target.SubIndex}, Ward={target.Ward}, Plot={target.Plot}");
                return telepo->Teleport(target.AetheryteId, target.SubIndex);
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "[HousingFrenzy] TryTeleportToOwnedEstateOutside failed.");
        }
        return false;
    }

    private static bool FindNearestExitDoor(out Dalamud.Game.ClientState.Objects.Types.IGameObject exitDoor)
    {
        exitDoor = null!;
        var player = Plugin.ObjectTable.LocalPlayer;
        if (player == null) return false;
        var bestDist = 80f;
        foreach (var obj in Plugin.ObjectTable)
        {
            if (obj == null) continue;
            var n = obj.Name.TextValue;
            if (n.Contains("Exit", StringComparison.OrdinalIgnoreCase)
                || n.Equals("Entrance", StringComparison.OrdinalIgnoreCase))
            {
                var d = Vector3.Distance(player.Position, obj.Position);
                if (d < bestDist)
                {
                    bestDist = d;
                    exitDoor = obj;
                }
            }
        }
        return exitDoor != null;
    }

    private static bool FindLobbyMerchantInObjectTable(out Dalamud.Game.ClientState.Objects.Types.IGameObject vendor)
    {
        vendor = null!;
        var player = Plugin.ObjectTable.LocalPlayer;
        if (player == null) return false;
        var bestDist = 100f;
        foreach (var obj in Plugin.ObjectTable)
        {
            if (obj == null) continue;
            var n = obj.Name.TextValue;
            if (n.Contains("Apartment Merchant", StringComparison.OrdinalIgnoreCase)
                || n.Contains("Housing Merchant", StringComparison.OrdinalIgnoreCase)
                || n.Contains("Material Supplier", StringComparison.OrdinalIgnoreCase))
            {
                var d = Vector3.Distance(player.Position, obj.Position);
                if (d < bestDist)
                {
                    bestDist = d;
                    vendor = obj;
                }
            }
        }
        return vendor != null;
    }

    private static bool FindVendorInObjectTable(uint npcBaseId, string npcName, out Dalamud.Game.ClientState.Objects.Types.IGameObject vendor)
    {
        vendor = null!;
        var player = Plugin.ObjectTable.LocalPlayer;
        if (player == null) return false;
        var bestDist = 140f;
        foreach (var obj in Plugin.ObjectTable)
        {
            if (obj == null) continue;
            var matchId = npcBaseId != 0 && obj.BaseId == npcBaseId;
            var matchName = !string.IsNullOrWhiteSpace(npcName) && string.Equals(obj.Name.TextValue, npcName, StringComparison.OrdinalIgnoreCase);
            if (!matchId && !matchName) continue;
            var d = Vector3.Distance(player.Position, obj.Position);
            if (d < bestDist)
            {
                bestDist = d;
                vendor = obj;
            }
        }
        return vendor != null;
    }

    private static bool FindNearestApartmentEntrance(out Dalamud.Game.ClientState.Objects.Types.IGameObject door)
    {
        door = null!;
        var player = Plugin.ObjectTable.LocalPlayer;
        if (player == null) return false;
        var bestDist = 120f;
        foreach (var obj in Plugin.ObjectTable)
        {
            if (obj == null) continue;
            var n = obj.Name.TextValue;
            if (n.Contains("Apartment", StringComparison.OrdinalIgnoreCase)
                || n.Contains("Topmast", StringComparison.OrdinalIgnoreCase)
                || n.Contains("Lily Hills", StringComparison.OrdinalIgnoreCase)
                || n.Contains("Sultana's Breath", StringComparison.OrdinalIgnoreCase)
                || n.Contains("Kobai Goten", StringComparison.OrdinalIgnoreCase)
                || n.Contains("Ingleside", StringComparison.OrdinalIgnoreCase))
            {
                var d = Vector3.Distance(player.Position, obj.Position);
                if (d < bestDist)
                {
                    bestDist = d;
                    door = obj;
                }
            }
        }
        return door != null;
    }

    private static bool FindNearbyHousingVendor(out Dalamud.Game.ClientState.Objects.Types.IGameObject vendor)
    {
        vendor = null!;
        // Ignore indoor house servants/junkmongers — always use the real outdoor Housing Merchant!
        var hm = HousingManager.Instance();
        if (hm != null && hm->IsInside()) return false;

        var player = Plugin.ObjectTable.LocalPlayer;
        if (player == null) return false;
        var bestDist = 140f;
        foreach (var obj in Plugin.ObjectTable)
        {
            if (obj == null) continue;
            var n = obj.Name.TextValue;
            if (n.Contains("Housing Merchant", StringComparison.OrdinalIgnoreCase)
                || n.Contains("Material Supplier", StringComparison.OrdinalIgnoreCase))
            {
                var d = Vector3.Distance(player.Position, obj.Position);
                if (d < bestDist)
                {
                    bestDist = d;
                    vendor = obj;
                }
            }
        }
        return vendor != null;
    }

    private static bool TryGetReadyAddon(string name, out AtkUnitBase* addon)
    {
        addon = (AtkUnitBase*)Plugin.GameGui.GetAddonByName(name, 1).Address;
        return addon != null && addon->IsVisible && addon->UldManager.LoadedState == AtkLoadState.Loaded;
    }

    private static bool IsAddonReady(string name) => TryGetReadyAddon(name, out _);
    private bool IsLifestreamBusy() { try { return lsIsBusy.InvokeFunc(); } catch { return false; } }
    private bool IsVnavReady() { try { return vnavIsReady.InvokeFunc(); } catch { return false; } }
    private bool IsVnavMoving() { try { return vnavPathIsRunning.InvokeFunc() || vnavPathfindInProgress.InvokeFunc(); } catch { return false; } }
    private void MoveTo(Vector3 pos, bool fly) { try { vnavMoveTo.InvokeFunc(pos, fly); } catch { } }
    private void StopVnav() { try { vnavStop.InvokeAction(); } catch { } }

    private static void ExecuteCommand(string cmd)
    {
        try { Plugin.CommandManager.ProcessCommand(cmd); }
        catch (Exception ex) { Plugin.Log.Warning(ex, $"[HousingFrenzy] Command failed: {cmd}"); }
    }

    private void SetStatus(string en, string pt)
    {
        StatusEn = en;
        StatusPt = pt;
    }

    public void Dispose()
    {
        if (IsRunning) Stop();
    }
}
