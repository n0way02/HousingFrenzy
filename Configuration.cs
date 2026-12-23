using System;
using System.Collections.Generic;
using Dalamud.Configuration;

namespace HousingFrenzy;

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;

    /// <summary>"en" (default) or "pt".</summary>
    public string Language { get; set; } = "en";

    /// <summary>Last imported .txt/.json file path for quick reload.</summary>
    public string LastFilePath { get; set; } = string.Empty;

    // ── Ownership Scan Toggles ──
    public bool IncludeInventory { get; set; } = true;
    public bool IncludeSaddlebag { get; set; } = true;
    public bool IncludeRetainers { get; set; } = true;
    public bool IncludeHousingStoreroom { get; set; } = true;

    /// <summary>User-requested toggle: whether currently placed furniture in the house counts as "already owned".</summary>
    public bool IncludePlacedFurniture { get; set; } = false;

    // ── Pricing & World Travel Preferences ──
    public bool PreferNpcWhenCheaper { get; set; } = true;
    public bool BuyMarketBoardFirst { get; set; } = false;
    public bool AllowWorldTravel { get; set; } = true;
    public int MinSavingsToTravelGil { get; set; } = 3000;
    public int MaxPriceSpikePercent { get; set; } = 25;
    public int MaxSingleItemGilCap { get; set; } = 500_000;
    public bool AllowOversizedStacks { get; set; } = false;
    public bool OnlyNqsOnMarketBoard { get; set; } = false;

    // ── Dye Purchasing Toggles (both OFF by default!) ──
    public bool BuyDyes { get; set; } = false;
    public bool BuyExpensiveDyes { get; set; } = false;

    /// <summary>Preferred city hub for Market Board visits: 0 = Limsa, 1 = Gridania, 2 = Ul'dah.</summary>
    public int PreferredMarketCity { get; set; } = 0;

    /// <summary>Estate to auto-enter when scanning Storeroom &amp; Placed Furniture: 0 = Private House, 1 = FC House, 2 = Apartment.</summary>
    public int PreferredEstateTarget { get; set; } = 0;

    /// <summary>Preferred residential ward for Housing Merchant NPC shopping: 0 = Mist, 1 = Lavender Beds, 2 = The Goblet, 3 = Shirogane, 4 = Empyreum.</summary>
    public int PreferredResidentialDistrict { get; set; } = 0;

    /// <summary>Where to buy Housing Merchant items: 0 = Outdoor Residential Ward, 1 = Inside Apartment Lobby (avoids Shirogane vnavmesh stuck).</summary>
    public int PreferredHousingNpcLocation { get; set; } = 0;

    /// <summary>
    /// Built-in local cache of Retainer / Storeroom / Placed Furniture counts (updated automatically
    /// whenever the user opens a retainer or enters their house, as a fallback if Allagan Tools isn't installed).
    /// Keyed by ContentId -> SourceKey ("retainer:<id>" / "storeroom" / "placed") -> ItemId -> Count.
    /// </summary>
    public Dictionary<ulong, Dictionary<string, Dictionary<uint, int>>> LocalSnapshotCache { get; set; } = new();

    public void Save()
    {
        Plugin.PluginInterface.SavePluginConfig(this);
    }
}
