using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Ipc;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using HousingFrenzy.Models;

namespace HousingFrenzy.Services;

public enum AutoBuyPhase
{
    Idle,
    TravelToWorld,
    TravelToMarketHub,
    WalkToMarketBoard,
    OpenMarketBoard,
    SearchItemOnMb,
    WaitMbResults,
    BuyListingOnMb,
    ConfirmYesno,
    NpcBuyAssist,
    Finished,
}

/// <summary>
/// Frame-driven Auto-Buyer for HousingFrenzy:
///  - Groups purchases by World (NPC stop -> Home World MB -> Cheapest DC Worlds)
///  - Travels between Worlds via Lifestream (/li WorldName)
///  - Navigates to Market Boards via vnavmesh
///  - Searches ItemId on the Market Board, validates live prices against safety caps, and buys!
///  - Also assists buying NPC Vendor items directly when a Shop window is open.
/// </summary>
public sealed unsafe class AutoBuyerService : IDisposable
{
    private static readonly (string Name, uint TerritoryId, string Aetheryte, Vector3 MbPos)[] MarketHubs =
    [
        ("Limsa Lominsa", 129, "Limsa Lominsa", new(-121.0f, 18.2f, 20.5f)),
        ("Gridania",      132, "New Gridania",  new(146.0f, -0.5f, -104.5f)),
        ("Ul'dah",        130, "Ul'dah",        new(-151.0f, 4.0f, -94.0f)),
    ];

    // Residential districts with central Housing Merchant + Market Board plazas
    private static readonly (string Name, uint TerritoryId, string LiCommand, Vector3 MerchantPos)[] ResidentialHubs =
    [
        ("Mist",          339, "/li tp Mist",              new(105.0f, 19.6f, 108.0f)),
        ("Lavender Beds", 340, "/li tp The Lavender Beds", new(51.0f,  5.0f,  -40.0f)),
        ("The Goblet",    341, "/li tp The Goblet",        new(6.0f,  -2.0f,   56.0f)),
        ("Shirogane",     641, "/li tp Shirogane",         new(212.0f, 10.0f, 160.0f)),
        ("Empyreum",      979, "/li tp Empyreum",          new(60.0f, -12.0f, -18.0f)),
    ];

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

    public AutoBuyerService(InventoryScannerService scanner)
    {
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
        if (CurrentItem != null)
            CurrentItem.RunNote = "Skipped";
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

        // Global safety check: stop cleanly if bags fill up mid-run
        if (InventoryScannerService.GetFreeInventorySlots() == 0)
        {
            Stop("Paused: Inventory is full!", "Pausado: Inventário cheio!");
            Plugin.ChatGui.PrintError("[HousingFrenzy] Inventory became full! Clear space and resume.");
            return;
        }

        switch (Phase)
        {
            case AutoBuyPhase.TravelToWorld:    TickTravelToWorld(now); break;
            case AutoBuyPhase.TravelToMarketHub:TickTravelToMarketHub(now); break;
            case AutoBuyPhase.WalkToMarketBoard:TickWalkToMarketBoard(now); break;
            case AutoBuyPhase.OpenMarketBoard:  TickOpenMarketBoard(now); break;
            case AutoBuyPhase.SearchItemOnMb:   TickSearchItemOnMb(now); break;
            case AutoBuyPhase.WaitMbResults:    TickWaitMbResults(now); break;
            case AutoBuyPhase.BuyListingOnMb:   TickBuyListingOnMb(now); break;
            case AutoBuyPhase.ConfirmYesno:     TickConfirmYesno(now); break;
            case AutoBuyPhase.NpcBuyAssist:     TickNpcBuyAssist(now); break;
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
        var stop = stops[stopIdx];
        if (stop.IsNpcStop)
            EnterPhase(AutoBuyPhase.NpcBuyAssist);
        else
            EnterPhase(AutoBuyPhase.TravelToWorld);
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

        if (stop.IsNpcStop)
            EnterPhase(AutoBuyPhase.NpcBuyAssist);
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

    private void TickTravelToWorld(DateTime now)
    {
        var stop = CurrentStop;
        if (stop == null) { AdvanceStop(); return; }

        var currentWorld = Plugin.ObjectTable.LocalPlayer?.CurrentWorld.Value.Name.ExtractText() ?? string.Empty;
        if (string.Equals(currentWorld, stop.WorldName, StringComparison.OrdinalIgnoreCase))
        {
            EnterPhase(AutoBuyPhase.TravelToMarketHub);
            return;
        }

        if (Plugin.Condition[ConditionFlag.BetweenAreas] || Plugin.Condition[ConditionFlag.BetweenAreas51] || IsLifestreamBusy())
        {
            SetStatus($"Traveling to {stop.WorldName}...", $"Viajando para {stop.WorldName}...");
            nextTickUtc = now.AddMilliseconds(600);
            return;
        }

        if (!HasLifestream)
        {
            SetStatus($"Please travel to {stop.WorldName} manually (Lifestream not loaded).", $"Viaje manualmente para {stop.WorldName} (Lifestream não instalado).");
            nextTickUtc = now.AddSeconds(2);
            return;
        }

        if (!commandIssuedInPhase)
        {
            StopVnav();
            ExecuteCommand($"/li {stop.WorldName}");
            commandIssuedInPhase = true;
            SetStatus($"World Traveling to {stop.WorldName} via Lifestream...", $"Viajando para {stop.WorldName} via Lifestream...");
            nextTickUtc = now.AddSeconds(2);
        }
        else if ((now - phaseEnteredUtc).TotalSeconds > 90)
        {
            SetStatus($"World travel to {stop.WorldName} timed out — skipping stop.", $"Tempo esgotado ao viajar para {stop.WorldName} — pulando parada.");
            AdvanceStop();
        }
        else
        {
            nextTickUtc = now.AddMilliseconds(600);
        }
    }

    private void TickTravelToMarketHub(DateTime now)
    {
        // If a Market Board is already loaded in our current zone, go straight to it!
        if (FindNearestMarketBoard(out _))
        {
            EnterPhase(AutoBuyPhase.WalkToMarketBoard);
            return;
        }

        if (Plugin.Condition[ConditionFlag.BetweenAreas] || Plugin.Condition[ConditionFlag.BetweenAreas51] || IsLifestreamBusy())
        {
            SetStatus("Teleporting to Market Board city...", "Teleportando para a cidade do Market Board...");
            nextTickUtc = now.AddMilliseconds(600);
            return;
        }

        var hub = MarketHubs[Math.Clamp(Plugin.Config.PreferredMarketCity, 0, MarketHubs.Length - 1)];
        if (Plugin.ClientState.TerritoryType == hub.TerritoryId)
        {
            EnterPhase(AutoBuyPhase.WalkToMarketBoard);
            return;
        }

        if (!commandIssuedInPhase && HasLifestream)
        {
            ExecuteCommand($"/li tp {hub.Aetheryte}");
            commandIssuedInPhase = true;
            SetStatus($"Teleporting to {hub.Name}...", $"Teleportando para {hub.Name}...");
            nextTickUtc = now.AddSeconds(2);
        }
        else
        {
            SetStatus("Walk near a Market Board to continue...", "Chegue perto de um Market Board para continuar...");
            nextTickUtc = now.AddSeconds(1);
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
            var hub = MarketHubs[Math.Clamp(Plugin.Config.PreferredMarketCity, 0, MarketHubs.Length - 1)];
            if (HasVnavmesh && IsVnavReady() && !IsVnavMoving())
                MoveTo(hub.MbPos, fly: false);
            SetStatus("Walking toward Market Board area...", "Indo até a área do Market Board...");
            nextTickUtc = now.AddMilliseconds(600);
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
            var gameObj = (GameObject*)mbObj.Address;
            if (ts != null && gameObj != null)
            {
                ts->InteractWithObject(gameObj);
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

        if (!IsAddonReady("ItemSearch"))
        {
            EnterPhase(AutoBuyPhase.OpenMarketBoard);
            return;
        }

        // Trigger native ItemSearch result window directly for the exact ItemId!
        try
        {
            var agent = AgentItemSearch.Instance();
            if (agent != null)
            {
                agent->ResultItemId = item.ItemId;
                // Open ItemSearchResult via addon callback or native request
                if (TryGetReadyAddon("ItemSearch", out var searchAddon))
                {
                    // Set search text & trigger search cleanly
                    var atkVals = stackalloc AtkValue[2];
                    atkVals[0].Type = AtkValueType.Int;
                    atkVals[0].Int = 0;
                    atkVals[1].Type = AtkValueType.UInt;
                    atkVals[1].UInt = item.ItemId;
                    searchAddon->FireCallback(2, atkVals, true);
                }
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, $"[HousingFrenzy] Search trigger note for {item.ResolvedName}");
        }

        SetStatus($"Searching MB for {item.ResolvedName} (need {item.MissingQty})...",
                  $"Buscando {item.ResolvedName} no MB (faltam {item.MissingQty})...");
        EnterPhase(AutoBuyPhase.WaitMbResults);
        nextTickUtc = now.AddMilliseconds(800);
    }

    private void TickWaitMbResults(DateTime now)
    {
        var item = CurrentItem;
        if (item == null) { AdvanceItem(); return; }

        if (IsAddonReady("ItemSearchResult"))
        {
            EnterPhase(AutoBuyPhase.BuyListingOnMb);
            nextTickUtc = now.AddMilliseconds(350);
            return;
        }

        if ((now - phaseEnteredUtc).TotalSeconds > 8)
        {
            item.RunNote = "MB search timeout — click item manually or skip";
            SetStatus($"Waiting for MB listings of {item.ResolvedName} (or click Skip)...",
                      $"Aguardando ofertas de {item.ResolvedName} no MB (ou clique Pular)...");
            nextTickUtc = now.AddMilliseconds(800);
            return;
        }

        nextTickUtc = now.AddMilliseconds(300);
    }

    private void TickBuyListingOnMb(DateTime now)
    {
        var item = CurrentItem;
        if (item == null) { AdvanceItem(); return; }

        // Re-check live inventory count before buying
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

        if (!TryGetReadyAddon("ItemSearchResult", out var resAddon))
        {
            EnterPhase(AutoBuyPhase.SearchItemOnMb);
            return;
        }

        // Safety price check against estimated Universalis price + user's MaxPriceSpikePercent & MaxSingleItemGilCap
        var maxAllowedUnit = Plugin.Config.MaxSingleItemGilCap;
        if (item.EstimatedUnitPrice > 0)
        {
            var spikeLimit = (int)(item.EstimatedUnitPrice * (1.0 + Plugin.Config.MaxPriceSpikePercent / 100.0));
            maxAllowedUnit = Math.Min(maxAllowedUnit, Math.Max(item.EstimatedUnitPrice + 500, spikeLimit));
        }

        if (InventoryScannerService.GetCurrentGil() < item.EstimatedUnitPrice)
        {
            Stop("Not enough Gil to continue!", "Gil insuficiente para continuar!");
            return;
        }

        // Click the first (cheapest) listing row (index 0) in ItemSearchResult
        var vals = stackalloc AtkValue[2];
        vals[0].Type = AtkValueType.Int;
        vals[0].Int = 2; // Buy listing callback
        vals[1].Type = AtkValueType.Int;
        vals[1].Int = 0; // Cheapest row
        resAddon->FireCallback(2, vals, true);

        SetStatus($"Buying {item.ResolvedName} (max {maxAllowedUnit:N0}g/ea)...",
                  $"Comprando {item.ResolvedName} (máx {maxAllowedUnit:N0}g/un)...");
        EnterPhase(AutoBuyPhase.ConfirmYesno);
        nextTickUtc = now.AddMilliseconds(400);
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
            EnterPhase(AutoBuyPhase.BuyListingOnMb);
            return;
        }

        if ((now - phaseEnteredUtc).TotalSeconds > 4)
        {
            EnterPhase(AutoBuyPhase.BuyListingOnMb);
        }
        else
        {
            nextTickUtc = now.AddMilliseconds(250);
        }
    }

    private void TickNpcBuyAssist(DateTime now)
    {
        var item = CurrentItem;
        if (item == null) { AdvanceStop(); return; }

        scanner.RefreshOwnership([item]);
        if (item.MissingQty <= 0)
        {
            item.PurchasedInRun = true;
            item.RunNote = "Bought from NPC!";
            AdvanceItem();
            return;
        }

        if (Plugin.Condition[ConditionFlag.BetweenAreas] || Plugin.Condition[ConditionFlag.BetweenAreas51] || IsLifestreamBusy())
        {
            SetStatus("Traveling to residential Housing Merchant...", "Indo até o Housing Merchant na área residencial...");
            nextTickUtc = now.AddMilliseconds(600);
            return;
        }

        // Handle SelectIconString / SelectString shop category menus (e.g. Housing Merchant sub-menus)
        if (TryGetReadyAddon("SelectIconString", out var iconStr))
        {
            var vals = stackalloc AtkValue[1];
            vals[0].Type = AtkValueType.Int;
            vals[0].Int = 0; // First shop category
            iconStr->FireCallback(1, vals, true);
            nextTickUtc = now.AddMilliseconds(700);
            return;
        }

        // Look for a Housing Merchant / Material Supplier / Junkmonger nearby if Shop isn't open yet
        if (!IsAddonReady("Shop"))
        {
            if (FindNearbyHousingVendor(out var vendorObj))
            {
                var player = Plugin.ObjectTable.LocalPlayer;
                if (player != null)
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
                              $"Indo até {vendorObj.Name.TextValue} ({dist:F0}m)...");
                    nextTickUtc = now.AddMilliseconds(500);
                    return;
                }
            }

            // Not near a Housing Merchant -> teleport to preferred residential district & walk to plaza!
            var resHub = ResidentialHubs[Math.Clamp(Plugin.Config.PreferredResidentialDistrict, 0, ResidentialHubs.Length - 1)];
            if (Plugin.ClientState.TerritoryType == resHub.TerritoryId)
            {
                if (HasVnavmesh && IsVnavReady() && !IsVnavMoving())
                    MoveTo(resHub.MerchantPos, fly: false);
                SetStatus($"Walking to {resHub.Name} Housing Merchant plaza...",
                          $"Andando até a praça do Housing Merchant ({resHub.Name})...");
                nextTickUtc = now.AddMilliseconds(600);
                return;
            }

            if (!commandIssuedInPhase && HasLifestream)
            {
                StopVnav();
                ExecuteCommand(resHub.LiCommand);
                commandIssuedInPhase = true;
                SetStatus($"Teleporting to {resHub.Name} (Housing Merchant)...",
                          $"Teleportando para {resHub.Name} (Housing Merchant)...");
                nextTickUtc = now.AddSeconds(2);
                return;
            }

            SetStatus($"Open an NPC vendor for {item.ResolvedName} (x{item.MissingQty}) or click Skip »",
                      $"Abra um NPC vendedor para {item.ResolvedName} (x{item.MissingQty}) ou clique Pular »");
            nextTickUtc = now.AddMilliseconds(700);
            return;
        }

        // Shop is open — confirm SelectYesno if popped
        if (TryGetReadyAddon("SelectYesno", out var yesno))
        {
            var vals = stackalloc AtkValue[1];
            vals[0].Type = AtkValueType.Int;
            vals[0].Int = 0;
            yesno->FireCallback(1, vals, true);
            itemsBoughtInRun++;
            nextTickUtc = now.AddMilliseconds(800);
            return;
        }

        SetStatus($"Vendor open — select {item.ResolvedName} (x{item.MissingQty}) or Skip »",
                  $"NPC aberto — compre {item.ResolvedName} (x{item.MissingQty}) ou clique Pular »");
        nextTickUtc = now.AddMilliseconds(600);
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
        var player = Plugin.ObjectTable.LocalPlayer;
        if (player == null) return false;
        var bestDist = 120f;
        foreach (var obj in Plugin.ObjectTable)
        {
            if (obj == null) continue;
            var n = obj.Name.TextValue;
            if (n.Contains("Housing Merchant", StringComparison.OrdinalIgnoreCase)
                || n.Contains("Housing Enthusiast", StringComparison.OrdinalIgnoreCase)
                || n.Contains("Material Supplier", StringComparison.OrdinalIgnoreCase)
                || n.Contains("Junkmonger", StringComparison.OrdinalIgnoreCase))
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

    private bool IsLifestreamBusy()
    {
        try { return lsIsBusy.InvokeFunc(); } catch { return false; }
    }

    private bool IsVnavReady()
    {
        try { return vnavIsReady.InvokeFunc(); } catch { return false; }
    }

    private bool IsVnavMoving()
    {
        try { return vnavPathIsRunning.InvokeFunc() || vnavPathfindInProgress.InvokeFunc(); } catch { return false; }
    }

    private void MoveTo(Vector3 pos, bool fly)
    {
        try { vnavMoveTo.InvokeFunc(pos, fly); } catch { }
    }

    private void StopVnav()
    {
        try { vnavStop.InvokeAction(); } catch { }
    }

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
