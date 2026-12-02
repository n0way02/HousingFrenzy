using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Ipc;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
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
    CaptureSnapshot,
    Done,
}

/// <summary>
/// Automatically travels to the player's Private House, FC House, or Apartment via Lifestream,
/// walks to the Entrance via vnavmesh, enters the interior, opens the Housing Storeroom/Placed
/// containers so the game loads every item into memory, and captures a full snapshot!
/// </summary>
public sealed unsafe class HousingScanService : IDisposable
{
    // All FFXIV indoor housing & apartment territory IDs (Mist, Lavender Beds, Goblet, Shirogane, Empyreum — S/M/L/Apt/FC Room)
    private static readonly HashSet<uint> IndoorHousingTerritories =
    [
        282, 283, 284, 342, 343, 344, 345, 346, 347, // Mist, Lavender Beds, Goblet S/M/L
        384, 385, 386,                               // FC Private Chambers (ARR)
        608, 609, 610,                               // Apartments (ARR)
        649, 650, 651, 652, 655,                     // Shirogane S/M/L/FC/Apt
        980, 981, 982, 983, 999,                     // Empyreum S/M/L/FC/Apt
    ];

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

    public HousingScanService(InventoryScannerService scanner)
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

    public static bool IsInsideHousingInterior()
    {
        return IndoorHousingTerritories.Contains(Plugin.ClientState.TerritoryType);
    }

    public void Start(Action? onCompleted = null)
    {
        if (!Plugin.ClientState.IsLoggedIn)
        {
            SetStatus("Log in to a character first.", "Entre em um personagem primeiro.");
            return;
        }

        onCompletedCallback = onCompleted;

        // If already inside a house/apartment, jump straight to opening Housing menu & scanning!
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
            case HousingScanPhase.TeleportToEstate: TickTeleportToEstate(now); break;
            case HousingScanPhase.WalkToEntrance:   TickWalkToEntrance(now); break;
            case HousingScanPhase.EnterInterior:    TickEnterInterior(now); break;
            case HousingScanPhase.WaitInteriorLoad: TickWaitInteriorLoad(now); break;
            case HousingScanPhase.OpenHousingMenu:  TickOpenHousingMenu(now); break;
            case HousingScanPhase.CaptureSnapshot:  TickCaptureSnapshot(now); break;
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
            EnterPhase(HousingScanPhase.OpenHousingMenu);
            return;
        }

        if (Plugin.Condition[ConditionFlag.BetweenAreas] || Plugin.Condition[ConditionFlag.BetweenAreas51] || IsLifestreamBusy())
        {
            SetStatus("Teleporting to your estate...", "Teleportando para sua casa/apartamento...");
            nextTickUtc = now.AddMilliseconds(500);
            return;
        }

        if (commandIssued)
        {
            // Arrived outside estate (or Lifestream already walked us inside)
            EnterPhase(HousingScanPhase.WalkToEntrance);
            nextTickUtc = now.AddMilliseconds(800);
            return;
        }

        var liCmd = Plugin.Config.PreferredEstateTarget switch
        {
            1 => "/li fc",
            2 => "/li apt",
            _ => "/li home",
        };
        var labelEn = Plugin.Config.PreferredEstateTarget switch
        {
            1 => "FC House",
            2 => "Apartment",
            _ => "Private House",
        };
        var labelPt = Plugin.Config.PreferredEstateTarget switch
        {
            1 => "Casa da FC",
            2 => "Apartamento",
            _ => "Casa Privada",
        };

        ExecuteCommand(liCmd);
        commandIssued = true;
        SetStatus($"Traveling to {labelEn} ({liCmd})...", $"Indo para {labelPt} ({liCmd})...");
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
                Stop("Could not find house/apartment entrance nearby.", "Não encontrei a entrada da casa/apartamento por perto.");
                return;
            }
            SetStatus("Looking for estate entrance...", "Procurando a entrada da casa/apartamento...");
            nextTickUtc = now.AddMilliseconds(600);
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
        if (IsInsideHousingInterior())
        {
            EnterPhase(HousingScanPhase.WaitInteriorLoad);
            return;
        }

        if (Plugin.Condition[ConditionFlag.BetweenAreas] || Plugin.Condition[ConditionFlag.BetweenAreas51])
        {
            EnterPhase(HousingScanPhase.WaitInteriorLoad);
            return;
        }

        // Confirm "Enter estate?" SelectYesno
        if (TryGetReadyAddon("SelectYesno", out var yesno))
        {
            var vals = stackalloc AtkValue[1];
            vals[0].Type = AtkValueType.Int;
            vals[0].Int = 0; // Yes
            yesno->FireCallback(1, vals, true);
            SetStatus("Confirming entry...", "Confirmando entrada...");
            nextTickUtc = now.AddMilliseconds(800);
            return;
        }

        // For Apartments: SelectString ("Go to your apartment." is index 0)
        if (TryGetReadyAddon("SelectString", out var selStr))
        {
            var vals = stackalloc AtkValue[1];
            vals[0].Type = AtkValueType.Int;
            vals[0].Int = 0;
            selStr->FireCallback(1, vals, true);
            SetStatus("Entering your apartment...", "Entrando no seu apartamento...");
            nextTickUtc = now.AddMilliseconds(800);
            return;
        }

        if (FindNearestEntrance(out var entrance))
        {
            var ts = TargetSystem.Instance();
            if (ts != null)
            {
                ts->InteractWithObject((GameObject*)entrance.Address);
                SetStatus("Interacting with entrance...", "Abrindo a porta...");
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
        if (Plugin.Condition[ConditionFlag.BetweenAreas] || Plugin.Condition[ConditionFlag.BetweenAreas51])
        {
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
        // Trigger Housing Goods / Storeroom menu so the server sends all HousingInteriorStoreroom & PlacedItems packets!
        if (!commandIssued)
        {
            try
            {
                var am = ActionManager.Instance();
                if (am != null)
                {
                    // GeneralAction 22 = Housing (opens Housing menu / loads storeroom containers)
                    am->UseAction(ActionType.GeneralAction, 22);
                }
            }
            catch { }

            commandIssued = true;
            SetStatus("Opening Housing Storeroom to load all furniture...", "Abrindo menu da casa para ler Storeroom e móveis...");
            nextTickUtc = now.AddMilliseconds(1800);
            return;
        }

        // If HousingGoods addon opened, close it cleanly after containers load
        EnterPhase(HousingScanPhase.CaptureSnapshot);
    }

    private void TickCaptureSnapshot(DateTime now)
    {
        // Force immediate snapshot of Storeroom + Placed Furniture!
        scanner.ForceHousingSnapshotNow();

        // Close HousingGoods window if open so screen stays tidy
        if (TryGetReadyAddon("HousingGoods", out var hg))
            hg->Close(true);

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
        var best = 35f;
        foreach (var obj in Plugin.ObjectTable)
        {
            if (obj == null) continue;
            var n = obj.Name.TextValue;
            if (n.Equals("Entrance", StringComparison.OrdinalIgnoreCase)
                || n.Contains("Apartment Building Entrance", StringComparison.OrdinalIgnoreCase)
                || n.Contains("Entrance", StringComparison.OrdinalIgnoreCase))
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

    private void MoveTo(Vector3 pos)
    {
        try { vnavMoveTo.InvokeFunc(pos, false); } catch { }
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
