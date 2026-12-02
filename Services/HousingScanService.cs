using System;
using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Ipc;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace HousingFrenzy.Services;

public enum HousingScanPhase
{
    Idle,
    TeleportToEstate,
    WalkToEntrance,
    EnterInterior,
    WaitInteriorLoad,
    OpenHousingMenu,
    WaitStoreroomLoad,
    CaptureSnapshot,
    Done,
}

/// <summary>
/// Automatically travels to the player's Private House (/li home), FC House (/li fc), or Apartment (/li apt)
/// via Lifestream, uses native HousingManager.IsInside() to verify interior entry, opens the real Housing
/// MainCommand menu so the server populates Storeroom &amp; Placed Furniture containers, and snapshots them!
/// </summary>
public sealed unsafe class HousingScanService : IDisposable
{
    private readonly LuminaItemCatalog catalog;
    private readonly InventoryScannerService scanner;
    private readonly ICallGateSubscriber<bool> lsIsBusy;
    private readonly ICallGateSubscriber<bool> vnavIsReady;
    private readonly ICallGateSubscriber<bool> vnavPathIsRunning;
    private readonly ICallGateSubscriber<bool> vnavPathfindInProgress;
    private readonly ICallGateSubscriber<Vector3, bool, bool> vnavMoveTo;
    private readonly ICallGateSubscriber<object> vnavStop;

    private Action? onCompletedCallback;
    private DateTime phaseEnteredUtc = DateTime.UtcNow;
    private DateTime nextTickUtc = DateTime.MinValue;
    private bool commandIssued;

    public HousingScanPhase Phase { get; private set; } = HousingScanPhase.Idle;
    public bool IsRunning => Phase is not HousingScanPhase.Idle and not HousingScanPhase.Done;
    public string StatusEn { get; private set; } = string.Empty;
    public string StatusPt { get; private set; } = string.Empty;

    public HousingScanService(LuminaItemCatalog catalog, InventoryScannerService scanner)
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

    public static bool IsInsideHousingInterior()
    {
        var hm = HousingManager.Instance();
        return hm != null && hm->IsInside();
    }

    public void Start(Action? onCompleted = null)
    {
        if (!Plugin.ClientState.IsLoggedIn)
        {
            SetStatus("Log in to a character first.", "Entre em um personagem primeiro.");
            return;
        }

        catalog.EnsureInitialized();
        onCompletedCallback = onCompleted;

        if (IsInsideHousingInterior())
        {
            EnterPhase(HousingScanPhase.OpenHousingMenu);
            return;
        }

        EnterPhase(HousingScanPhase.TeleportToEstate);
    }

    public void Stop(string? en = null, string? pt = null)
    {
        StopVnav();
        Phase = HousingScanPhase.Idle;
        SetStatus(en ?? "Housing scan stopped.", pt ?? "Scan da casa parado.");
    }

    public void Update()
    {
        if (!IsRunning) return;
        if (!Plugin.ClientState.IsLoggedIn)
        {
            Stop("Stopped (logged out).", "Parado (deslogado).");
            return;
        }

        var now = DateTime.UtcNow;
        if (now < nextTickUtc) return;

        switch (Phase)
        {
            case HousingScanPhase.TeleportToEstate:  TickTeleportToEstate(now); break;
            case HousingScanPhase.WalkToEntrance:    TickWalkToEntrance(now); break;
            case HousingScanPhase.EnterInterior:     TickEnterInterior(now); break;
            case HousingScanPhase.WaitInteriorLoad:  TickWaitInteriorLoad(now); break;
            case HousingScanPhase.OpenHousingMenu:   TickOpenHousingMenu(now); break;
            case HousingScanPhase.WaitStoreroomLoad: TickWaitStoreroomLoad(now); break;
            case HousingScanPhase.CaptureSnapshot:   TickCaptureSnapshot(); break;
        }
    }

    private void EnterPhase(HousingScanPhase next)
    {
        Phase = next;
        phaseEnteredUtc = DateTime.UtcNow;
        nextTickUtc = DateTime.UtcNow;
        commandIssued = false;
    }

    private void TickTeleportToEstate(DateTime now)
    {
        if (IsInsideHousingInterior())
        {
            EnterPhase(HousingScanPhase.WaitInteriorLoad);
            return;
        }

        if (Plugin.Condition[ConditionFlag.BetweenAreas] || Plugin.Condition[ConditionFlag.BetweenAreas51] || IsLifestreamBusy())
        {
            SetStatus("Traveling to your estate via Lifestream...", "Indo para sua casa/apartamento via Lifestream...");
            nextTickUtc = now.AddMilliseconds(600);
            return;
        }

        if (commandIssued)
        {
            // Lifestream finished — if it already entered the house, IsInsideHousingInterior() catches it above;
            // otherwise walk to the front door / apartment entrance!
            EnterPhase(HousingScanPhase.WalkToEntrance);
            nextTickUtc = now.AddMilliseconds(700);
            return;
        }

        var liCmd = Plugin.Config.PreferredEstateTarget switch
        {
            1 => "/li fc",
            2 => "/li apt",
            _ => "/li home",
        };
        ExecuteCommand(liCmd);
        commandIssued = true;
        SetStatus($"Executing {liCmd}...", $"Executando {liCmd}...");
        nextTickUtc = now.AddSeconds(2);
    }

    private void TickWalkToEntrance(DateTime now)
    {
        if (IsInsideHousingInterior())
        {
            StopVnav();
            EnterPhase(HousingScanPhase.WaitInteriorLoad);
            return;
        }

        var player = Plugin.ObjectTable.LocalPlayer;
        if (player == null) { nextTickUtc = now.AddMilliseconds(500); return; }

        if (!FindNearestEntrance(out var entrance))
        {
            if ((now - phaseEnteredUtc).TotalSeconds > 15)
            {
                Stop("Could not find estate entrance nearby.", "Não encontrei a entrada da casa/apartamento por perto.");
                return;
            }
            SetStatus("Looking for estate entrance...", "Procurando a entrada da casa/apartamento...");
            nextTickUtc = now.AddMilliseconds(500);
            return;
        }

        var dist = Vector3.Distance(player.Position, entrance.Position);
        if (dist <= 3.8f)
        {
            StopVnav();
            EnterPhase(HousingScanPhase.EnterInterior);
            return;
        }

        if (IsVnavReady() && (!commandIssued || !IsVnavMoving()))
        {
            MoveTo(entrance.Position);
            commandIssued = true;
        }

        SetStatus($"Walking to entrance ({dist:F0}m)...", $"Andando até a entrada ({dist:F0}m)...");
        nextTickUtc = now.AddMilliseconds(400);
    }

    private void TickEnterInterior(DateTime now)
    {
        if (IsInsideHousingInterior() || Plugin.Condition[ConditionFlag.BetweenAreas] || Plugin.Condition[ConditionFlag.BetweenAreas51])
        {
            EnterPhase(HousingScanPhase.WaitInteriorLoad);
            return;
        }

        if (TryGetReadyAddon("SelectYesno", out var yesno))
        {
            var vals = stackalloc AtkValue[1];
            vals[0].Type = AtkValueType.Int;
            vals[0].Int = 0; // Yes
            yesno->FireCallback(1, vals, true);
            SetStatus("Confirming entry...", "Confirmando entrada...");
            nextTickUtc = now.AddMilliseconds(900);
            return;
        }

        if (TryGetReadyAddon("SelectString", out var selStr))
        {
            var vals = stackalloc AtkValue[1];
            vals[0].Type = AtkValueType.Int;
            vals[0].Int = 0; // "Go to your apartment."
            selStr->FireCallback(1, vals, true);
            SetStatus("Selecting your apartment...", "Selecionando seu apartamento...");
            nextTickUtc = now.AddMilliseconds(900);
            return;
        }

        if (FindNearestEntrance(out var entrance))
        {
            var ts = TargetSystem.Instance();
            if (ts != null)
            {
                ts->InteractWithObject((GameObject*)entrance.Address);
                SetStatus("Opening door...", "Abrindo a porta...");
                nextTickUtc = now.AddMilliseconds(900);
                return;
            }
        }

        if ((now - phaseEnteredUtc).TotalSeconds > 15)
            Stop("Could not enter estate automatically.", "Não foi possível entrar na casa automaticamente.");
        else
            nextTickUtc = now.AddMilliseconds(500);
    }

    private void TickWaitInteriorLoad(DateTime now)
    {
        if (Plugin.Condition[ConditionFlag.BetweenAreas] || Plugin.Condition[ConditionFlag.BetweenAreas51] || !IsInsideHousingInterior())
        {
            if ((now - phaseEnteredUtc).TotalSeconds > 20)
            {
                Stop("Timed out waiting to enter house.", "Tempo esgotado aguardando entrar na casa.");
                return;
            }
            SetStatus("Loading house interior...", "Carregando interior da casa...");
            nextTickUtc = now.AddMilliseconds(500);
            return;
        }

        if ((now - phaseEnteredUtc).TotalSeconds < 1.5)
        {
            nextTickUtc = now.AddMilliseconds(400);
            return;
        }

        EnterPhase(HousingScanPhase.OpenHousingMenu);
    }

    private void TickOpenHousingMenu(DateTime now)
    {
        if (!commandIssued)
        {
            try
            {
                var ui = UIModule.Instance();
                if (ui != null)
                    ui->ExecuteMainCommand(catalog.HousingMainCommandId);
            }
            catch (Exception ex)
            {
                Plugin.Log.Warning(ex, "[HousingFrenzy] ExecuteMainCommand(Housing) failed.");
            }

            commandIssued = true;
            SetStatus("Opening Housing menu to load Storeroom...", "Abrindo menu de Housing para carregar o Storeroom...");
            nextTickUtc = now.AddMilliseconds(900);
            return;
        }

        // If HousingMenu opened, click "Indoor Furnishings" (button 0) to open HousingGoods
        if (TryGetReadyAddon("HousingMenu", out var hmAddon))
        {
            var vals = stackalloc AtkValue[1];
            vals[0].Type = AtkValueType.Int;
            vals[0].Int = 0; // Indoor Furnishings
            hmAddon->FireCallback(1, vals, true);
            SetStatus("Opening Indoor Furnishings...", "Abrindo Indoor Furnishings...");
            nextTickUtc = now.AddMilliseconds(1000);
            return;
        }

        if (TryGetReadyAddon("HousingGoods", out var goodsAddon))
        {
            // Click the Storeroom tab in HousingGoods so the server sends HousingInteriorStoreroom1..8!
            try
            {
                var vals = stackalloc AtkValue[2];
                vals[0].Type = AtkValueType.Int;
                vals[0].Int = 1; // Switch view mode
                vals[1].Type = AtkValueType.Int;
                vals[1].Int = 1; // Storeroom tab (right yellow cart button)
                goodsAddon->FireCallback(2, vals, true);
            }
            catch { }

            EnterPhase(HousingScanPhase.WaitStoreroomLoad);
            nextTickUtc = now.AddMilliseconds(1400);
            return;
        }

        if ((now - phaseEnteredUtc).TotalSeconds > 5)
            EnterPhase(HousingScanPhase.WaitStoreroomLoad);
        else
            nextTickUtc = now.AddMilliseconds(400);
    }

    private void TickWaitStoreroomLoad(DateTime now)
    {
        // Wait until InventoryManager has loaded HousingInteriorStoreroom1 or HousingInteriorPlacedItems1 (up to 4s)
        var im = InventoryManager.Instance();
        var loaded = false;
        if (im != null)
        {
            var s1 = im->GetInventoryContainer(InventoryType.HousingInteriorStoreroom1);
            var p1 = im->GetInventoryContainer(InventoryType.HousingInteriorPlacedItems1);
            loaded = (s1 != null && s1->IsLoaded) || (p1 != null && p1->IsLoaded);
        }

        if (loaded || (now - phaseEnteredUtc).TotalSeconds >= 4.0)
        {
            EnterPhase(HousingScanPhase.CaptureSnapshot);
            return;
        }

        SetStatus("Waiting for Storeroom & Placed Furniture data...", "Aguardando dados do Storeroom e móveis...");
        nextTickUtc = now.AddMilliseconds(400);
    }

    private void TickCaptureSnapshot()
    {
        scanner.ForceHousingSnapshotNow();

        // Cleanly close HousingGoods / HousingMenu windows
        if (TryGetReadyAddon("HousingGoods", out var hg)) hg->Close(true);
        if (TryGetReadyAddon("HousingMenu", out var hm)) hm->Close(true);

        Phase = HousingScanPhase.Done;
        SetStatus("House Storeroom & Placed Furniture scanned!", "Storeroom e móveis da casa verificados com sucesso!");
        Plugin.ChatGui.Print("[HousingFrenzy] Housing Storeroom & Placed Furniture scan complete!");
        onCompletedCallback?.Invoke();
    }

    private static bool FindNearestEntrance(out Dalamud.Game.ClientState.Objects.Types.IGameObject entrance)
    {
        entrance = null!;
        var player = Plugin.ObjectTable.LocalPlayer;
        if (player == null) return false;
        var best = 40f;
        foreach (var obj in Plugin.ObjectTable)
        {
            if (obj == null) continue;
            var n = obj.Name.TextValue;
            if (n.Contains("Entrance", StringComparison.OrdinalIgnoreCase))
            {
                var d = Vector3.Distance(player.Position, obj.Position);
                if (d < best)
                {
                    best = d;
                    entrance = obj;
                }
            }
        }
        return entrance != null;
    }

    private static bool TryGetReadyAddon(string name, out AtkUnitBase* addon)
    {
        addon = (AtkUnitBase*)Plugin.GameGui.GetAddonByName(name, 1).Address;
        return addon != null && addon->IsVisible && addon->UldManager.LoadedState == AtkLoadState.Loaded;
    }

    private bool IsLifestreamBusy() { try { return lsIsBusy.InvokeFunc(); } catch { return false; } }
    private bool IsVnavReady() { try { return vnavIsReady.InvokeFunc(); } catch { return false; } }
    private bool IsVnavMoving() { try { return vnavPathIsRunning.InvokeFunc() || vnavPathfindInProgress.InvokeFunc(); } catch { return false; } }
    private void MoveTo(Vector3 pos) { try { vnavMoveTo.InvokeFunc(pos, false); } catch { } }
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
