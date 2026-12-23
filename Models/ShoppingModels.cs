using System;
using System.Collections.Generic;
using System.Numerics;

namespace HousingFrenzy.Models;

public enum AcquisitionSource
{
    AlreadyOwned,
    NpcVendor,
    MarketBoard,
    UntradableOrManual,
    Unresolved,
}

public enum NpcShopKind
{
    GilShop = 0,
    SpecialShop = 1,
}

public sealed record NpcVendorSource(
    uint NpcBaseId,
    string NpcName,
    uint TerritoryId,
    string TerritoryName,
    Vector3 Position,
    uint AetheryteId,
    string AetheryteName,
    bool IsResidentialWard,
    bool IsApartmentLobby,
    NpcShopKind ShopKind,
    uint CurrencyItemId,
    string CurrencyName,
    int UnitCost,
    uint RequiredQuestId,
    string RequiredQuestName)
{
    public bool IsGil => CurrencyItemId == 1;
    public bool IsMgp => CurrencyItemId == 29;
    public string StopKey => IsResidentialWard
        ? "RESIDENTIAL_MERCHANT"
        : IsApartmentLobby
            ? "APARTMENT_LOBBY_MERCHANT"
            : $"{TerritoryId}:{NpcBaseId}";

    public string DisplayLocation => IsResidentialWard
        ? $"{NpcName} (Residential Ward)"
        : IsApartmentLobby
            ? $"{NpcName} (Apartment Lobby)"
            : string.IsNullOrWhiteSpace(TerritoryName)
                ? NpcName
                : $"{NpcName} ({TerritoryName})";
}

public sealed class OwnershipBreakdown
{
    public int Inventory { get; set; }
    public int Saddlebag { get; set; }
    public int Retainers { get; set; }
    public int HousingStoreroom { get; set; }
    public int PlacedFurniture { get; set; }

    public int GetEffectiveOwned(Configuration cfg)
    {
        var total = 0;
        if (cfg.IncludeInventory) total += Inventory;
        if (cfg.IncludeSaddlebag) total += Saddlebag;
        if (cfg.IncludeRetainers) total += Retainers;
        if (cfg.IncludeHousingStoreroom) total += HousingStoreroom;
        if (cfg.IncludePlacedFurniture) total += PlacedFurniture;
        return total;
    }
}

public sealed class UniversalisListingInfo
{
    public string WorldName { get; init; } = string.Empty;
    public int PricePerUnit { get; init; }
    public int Quantity { get; init; }
    public int Total { get; init; }
    public bool IsHq { get; init; }
}

public sealed class UniversalisItemQuote
{
    public uint ItemId { get; init; }
    public long LastUploadTimeMs { get; init; }
    public List<UniversalisListingInfo> Listings { get; init; } = [];
}

public sealed class ShoppingListItem
{
    public string RawName { get; set; } = string.Empty;
    public uint ItemId { get; set; }
    public string ResolvedName { get; set; } = string.Empty;
    public int RequiredQty { get; set; }
    public bool IsMarketable { get; set; }
    public bool IsDye { get; set; }
    public bool IsExpensiveDye { get; set; }
    public bool IsNpcVendorItem { get; set; }
    public int NpcUnitPrice { get; set; }
    public int MaxStackSize { get; set; } = 1;
    public string NpcVendorHint { get; set; } = string.Empty;
    public List<NpcVendorSource> VendorSources { get; set; } = [];
    public NpcVendorSource? SelectedVendor { get; set; }

    public OwnershipBreakdown Owned { get; set; } = new();
    public int OwnedEffective { get; set; }
    public int MissingQty => Math.Max(0, RequiredQty - OwnedEffective);

    // Planned purchase info (populated by ShoppingPlannerService)
    public AcquisitionSource PlannedSource { get; set; } = AcquisitionSource.Unresolved;
    public string TargetWorld { get; set; } = string.Empty;
    public string CurrencyName { get; set; } = "Gil";
    public int EstimatedUnitPrice { get; set; }
    public long EstimatedTotalCost { get; set; }
    public int HomeWorldUnitPrice { get; set; }
    public bool PurchasedInRun { get; set; }
    public string RunNote { get; set; } = string.Empty;
}

public sealed class WorldShoppingStop
{
    public string WorldName { get; init; } = string.Empty;
    public bool IsNpcStop { get; init; }
    public NpcVendorSource? TargetNpcVendor { get; init; }
    public List<ShoppingListItem> Items { get; init; } = [];
    public long EstimatedCost { get; set; }
}
