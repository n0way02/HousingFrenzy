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
    private int stopIdx = -1;
    private int itemIdx = -1;
    private DateTime phaseEnteredUtc = DateTime.UtcNow;
    private DateTime nextTickUtc = DateTime.MinValue;
    private bool commandIssuedInPhase;
    private int itemsBoughtInRun;
    private int npcCategoryAttemptIndex;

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

    public void Start(IReadOnlyList<WorldShoppingStop> plan)
    {
        if (!Plugin.ClientState.IsLoggedIn)
        {
            SetStatus("Log in to a character first.", "Entre em um personagem primeiro.");
            return;
        }

        catalog.EnsureInitialized();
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
            item.RunNote = "Not listed on this World's MB — skipped";
            Plugin.ChatGui.Print($"[HousingFrenzy] {item.ResolvedName} not found on this MB — skipping.");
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
        if (IsAddonReady("ItemSearchResult")
            && proxy != null
            && !proxy->WaitingForListings
            && NormalizeBaseItemId(proxy->SearchItemId) == item.ItemId)
        {
            EnterPhase(AutoBuyPhase.BuyListingOnMb);
            nextTickUtc = now.AddMilliseconds(250);
            return;
        }

        if ((now - phaseEnteredUtc).TotalSeconds > 8)
        {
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
            AdvanceItem();
            return;
        }

        if (IsAddonReady("SelectYesno"))
        {
            EnterPhase(AutoBuyPhase.ConfirmYesno);
            return;
        }

        var proxy = InfoProxyItemSearch.Instance();
        if (!TryGetReadyAddon("ItemSearchResult", out var rawRes) || proxy == null)
        {
            EnterPhase(AutoBuyPhase.SearchItemOnMb);
            return;
        }

        if (proxy->WaitingForListings || NormalizeBaseItemId(proxy->SearchItemId) != item.ItemId)
        {
            nextTickUtc = now.AddMilliseconds(300);
            return;
        }

        var count = (int)Math.Min(proxy->ListingCount, (uint)proxy->Listings.Length);
        if (count <= 0)
        {
            item.RunNote = "Sold out on this World";
            AdvanceItem();
            return;
        }

        // Compute live max allowed unit price
        var maxAllowedUnit = Plugin.Config.MaxSingleItemGilCap;
        if (item.EstimatedUnitPrice > 0)
        {
            var spikeLimit = (int)(item.EstimatedUnitPrice * (1.0 + Plugin.Config.MaxPriceSpikePercent / 100.0));
            maxAllowedUnit = Math.Min(maxAllowedUnit, Math.Max(item.EstimatedUnitPrice + 500, spikeLimit));
        }

        // Read REAL LIVE listings directly from InfoProxyItemSearch.Listings[]!
        var bestRow = -1;
        var bestUnitPrice = uint.MaxValue;
        ulong bestTotalCost = 0;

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

        if (bestRow < 0)
        {
            item.RunNote = $"Live price > {maxAllowedUnit:N0}g cap or stack too large — skipped";
            Plugin.ChatGui.Print($"[HousingFrenzy] Skipped {item.ResolvedName}: no live listing within {maxAllowedUnit:N0}g/unit cap.");
            AdvanceItem();
            return;
        }

        if ((ulong)InventoryScannerService.GetCurrentGil() < bestTotalCost)
        {
            Stop("Not enough Gil to continue!", "Gil insuficiente para continuar!");
            return;
        }

        var vals = stackalloc AtkValue[2];
        vals[0].Type = AtkValueType.Int;
        vals[0].Int = 2; // Buy listing callback
        vals[1].Type = AtkValueType.Int;
        vals[1].Int = bestRow;
        rawRes->FireCallback(2, vals, true);

        SetStatus($"Buying {item.ResolvedName} @ {bestUnitPrice:N0}g/ea (total {bestTotalCost:N0}g)...",
                  $"Comprando {item.ResolvedName} por {bestUnitPrice:N0}g/un (total {bestTotalCost:N0}g)...");
        EnterPhase(AutoBuyPhase.ConfirmYesno);
        nextTickUtc = now.AddMilliseconds(450);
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
            nextTickUtc = now.AddMilliseconds(900);
            EnterPhase(CurrentStop is { IsNpcStop: true } ? AutoBuyPhase.NpcBuyFromShop : AutoBuyPhase.BuyListingOnMb);
            return;
        }

        if ((now - phaseEnteredUtc).TotalSeconds > 4)
            EnterPhase(CurrentStop is { IsNpcStop: true } ? AutoBuyPhase.NpcBuyFromShop : AutoBuyPhase.BuyListingOnMb);
        else
            nextTickUtc = now.AddMilliseconds(250);
    }

    // =========================================================================
    // RESIDENTIAL NPC VENDOR FLOW (Real Lumina Level Coords + Real AddonShop!)
    // =========================================================================

    private void TickNpcNavigateToVendor(DateTime now)
    {
        var item = CurrentItem;
        if (item == null) { AdvanceStop(); return; }

        scanner.RefreshOwnership([item]);
        if (item.MissingQty <= 0)
        {
            item.PurchasedInRun = true;
            AdvanceItem();
            return;
        }

        if (IsAddonReady("Shop") || IsAddonReady("SelectIconString"))
        {
            StopVnav();
            EnterPhase(AutoBuyPhase.NpcBuyFromShop);
            return;
        }

        if (Plugin.Condition[ConditionFlag.BetweenAreas] || Plugin.Condition[ConditionFlag.BetweenAreas51] || IsLifestreamBusy())
        {
            SetStatus("Traveling to residential ward for Housing Merchant...", "Viajando para a área residencial (Housing Merchant)...");
            nextTickUtc = now.AddMilliseconds(600);
            return;
        }

        var player = Plugin.ObjectTable.LocalPlayer;
        if (player == null) { nextTickUtc = now.AddMilliseconds(500); return; }

        // 1. If a Housing Merchant / Material Supplier / Junkmonger is loaded in ObjectTable, walk to them & interact!
        if (FindNearbyHousingVendor(out var vendorObj))
        {
            var dist = Vector3.Distance(player.Position, vendorObj.Position);
            if (dist <= 4.0f)
            {
                StopVnav();
                var ts = TargetSystem.Instance();
                if (ts != null) ts->InteractWithObject((GameObject*)vendorObj.Address);
                SetStatus($"Opening {vendorObj.Name.TextValue}...", $"Abrindo {vendorObj.Name.TextValue}...");
                nextTickUtc = now.AddMilliseconds(900);
                return;
            }

            if (HasVnavmesh && IsVnavReady() && !IsVnavMoving())
                MoveTo(vendorObj.Position, fly: false);
            SetStatus($"Walking to {vendorObj.Name.TextValue} ({dist:F0}m)...",
                      $"Andando até {vendorObj.Name.TextValue} ({dist:F0}m)...");
            nextTickUtc = now.AddMilliseconds(500);
            return;
        }

        // 2. If inside a residential ward, query Lumina Level sheet for exact Housing Merchant coordinates!
        if (catalog.TryGetNearestResidentialMerchant(Plugin.ClientState.TerritoryType, player.Position, out var luminaMerchant))
        {
            var dist = Vector3.Distance(player.Position, luminaMerchant.Position);
            if (HasVnavmesh && IsVnavReady() && !IsVnavMoving())
                MoveTo(luminaMerchant.Position, fly: false);
            SetStatus($"Walking to {luminaMerchant.NpcName} ({dist:F0}m)...",
                      $"Indo até {luminaMerchant.NpcName} ({dist:F0}m)...");
            nextTickUtc = now.AddMilliseconds(500);
            return;
        }

        // 3. Not in a residential ward yet -> teleport to player's own estate ward using REAL Lifestream shortcut!
        if (!commandIssuedInPhase && HasLifestream)
        {
            StopVnav();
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

        SetStatus($"Walk to a Housing Merchant / NPC vendor for {item.ResolvedName} (x{item.MissingQty}).",
                  $"Vá até um Housing Merchant / NPC para {item.ResolvedName} (x{item.MissingQty}).");
        nextTickUtc = now.AddMilliseconds(800);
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
            AdvanceStop();
            return;
        }

        if (IsAddonReady("SelectYesno"))
        {
            EnterPhase(AutoBuyPhase.ConfirmYesno);
            return;
        }

        // If SelectIconString shop category menu is open, read REAL EntryCount and pick next valid category (skipping last "Cancel" row!)
        if (TryGetReadyAddon("SelectIconString", out var rawIconStr))
        {
            var iconStr = (AddonSelectIconString*)rawIconStr;
            var entryCount = iconStr->PopupMenu.PopupMenu.EntryCount;
            var maxCategory = Math.Max(0, entryCount - 1); // Last entry is typically Cancel

            if (npcCategoryAttemptIndex >= maxCategory)
            {
                // Checked all categories of this NPC — mark remaining items skipped and move to MB stops
                rawIconStr->Close(true);
                foreach (var rem in stop.Items.Where(i => i.MissingQty > 0))
                    rem.RunNote = "Not sold by this NPC";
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

        // REAL ECommons-verified AddonShop item scan & buy (with strict bounds check + MaxStackSize clamp to prevent crashes!)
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
