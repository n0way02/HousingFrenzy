using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using HousingFrenzy.Models;

namespace HousingFrenzy.Services;

/// <summary>
/// Parses shopping lists from plain-text (.txt / Clipboard) or MakePlace .json exports.
/// Supported text formats (auto-detected per line):
///   - "3x White Rectangular Partition"  /  "3 x White Rectangular Partition"
///   - "3 White Rectangular Partition"   /  "3\tWhite Rectangular Partition"
///   - "White Rectangular Partition x3"  /  "White Rectangular Partition: 3"
///   - "White Rectangular Partition, 3"  /  "3, White Rectangular Partition"
///   - "White Rectangular Partition"     (defaults to quantity 1)
/// </summary>
public static partial class ListParserService
{
    [GeneratedRegex(@"^\s*(\d+)\s*[xX×]?\s+(.+?)\s*$")]
    private static partial Regex QtyFirstRegex();

    [GeneratedRegex(@"^\s*(.+?)\s*[xX×]\s*(\d+)\s*$")]
    private static partial Regex QtySuffixXRegex();

    [GeneratedRegex(@"^\s*(.+?)\s*[:,\t]\s*(\d+)\s*$")]
    private static partial Regex NameSepQtyRegex();

    [GeneratedRegex(@"^\s*(\d+)\s*[,;\t]\s*(.+?)\s*$")]
    private static partial Regex QtySepNameRegex();

    public static List<ShoppingListItem> ParseFile(string path, LuminaItemCatalog catalog)
    {
        var text = File.ReadAllText(path);
        return ParseTextOrJson(text, catalog);
    }

    public static List<ShoppingListItem> ParseTextOrJson(string raw, LuminaItemCatalog catalog)
    {
        if (string.IsNullOrWhiteSpace(raw)) return [];
        var trimmed = raw.Trim();

        // Auto-detect MakePlace JSON export
        if (trimmed.StartsWith('{'))
        {
            var fromJson = TryParseMakePlaceJson(trimmed, catalog);
            if (fromJson.Count > 0) return fromJson;
        }

        return ParsePlainText(trimmed, catalog);
    }

    private static List<ShoppingListItem> TryParseMakePlaceJson(string json, LuminaItemCatalog catalog)
    {
        var countsById = new Dictionary<uint, (string Name, int Qty)>();
        var countsByName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            void ScanArray(string propName)
            {
                if (!root.TryGetProperty(propName, out var arr) || arr.ValueKind != JsonValueKind.Array) return;
                foreach (var el in arr.EnumerateArray())
                {
                    uint itemId = 0;
                    if (el.TryGetProperty("itemId", out var idP) && idP.TryGetUInt32(out var u)) itemId = u;
                    var name = el.TryGetProperty("name", out var nP) ? (nP.GetString() ?? string.Empty).Trim() : string.Empty;

                    if (itemId != 0)
                    {
                        if (countsById.TryGetValue(itemId, out var prev))
                            countsById[itemId] = (prev.Name, prev.Qty + 1);
                        else
                            countsById[itemId] = (name, 1);
                    }
                    else if (!string.IsNullOrEmpty(name))
                    {
                        countsByName[name] = countsByName.TryGetValue(name, out var q) ? q + 1 : 1;
                    }
                }
            }

            ScanArray("interiorFurniture");
            ScanArray("exteriorFurniture");
            ScanArray("interiorFixture");
            ScanArray("exteriorFixture");
        }
        catch
        {
            return [];
        }

        var result = new List<ShoppingListItem>();
        foreach (var (itemId, (name, qty)) in countsById)
        {
            if (catalog.TryResolveById(itemId, out var info))
            {
                result.Add(BuildItem(info.Name, qty, info));
            }
            else if (!string.IsNullOrEmpty(name) && catalog.TryResolveByName(name, out var byName))
            {
                result.Add(BuildItem(name, qty, byName));
            }
            else
            {
                result.Add(BuildUnresolved(string.IsNullOrEmpty(name) ? $"Item #{itemId}" : name, qty));
            }
        }

        foreach (var (name, qty) in countsByName)
        {
            if (catalog.TryResolveByName(name, out var info))
                result.Add(BuildItem(name, qty, info));
            else
                result.Add(BuildUnresolved(name, qty));
        }

        return MergeDuplicates(result);
    }

    private static List<ShoppingListItem> ParsePlainText(string text, LuminaItemCatalog catalog)
    {
        var items = new List<ShoppingListItem>();
        var lines = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        var inDyeSection = false;
        var ignoreRest = false;

        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (line.StartsWith('#') || line.StartsWith("//") || line.StartsWith("===") || line.StartsWith("---")) continue;

            // Detect MakePlace .list.txt section headers!
            if (line.Equals("Furniture", StringComparison.OrdinalIgnoreCase)
                || line.Equals("Fixtures", StringComparison.OrdinalIgnoreCase))
            {
                inDyeSection = false;
                continue;
            }
            if (line.Equals("Dyes", StringComparison.OrdinalIgnoreCase)
                || line.Equals("Dye", StringComparison.OrdinalIgnoreCase))
            {
                inDyeSection = true;
                continue;
            }
            if (line.Contains("With Dye", StringComparison.OrdinalIgnoreCase))
            {
                // MakePlace appends a duplicate "Furniture (With Dye)" section at the end — ignore everything below!
                ignoreRest = true;
                continue;
            }
            if (ignoreRest) continue;

            // Strip leading markdown bullets ("- ", "* ", "• ")
            if (line.Length > 2 && (line[0] is '-' or '*' or '•') && char.IsWhiteSpace(line[1]))
                line = line[2..].Trim();

            string name;
            int qty;

            Match m;
            if ((m = QtySepNameRegex().Match(line)).Success)
            {
                qty = ParseQty(m.Groups[1].Value);
                name = m.Groups[2].Value.Trim();
            }
            else if ((m = NameSepQtyRegex().Match(line)).Success)
            {
                name = m.Groups[1].Value.Trim();
                qty = ParseQty(m.Groups[2].Value);
            }
            else if ((m = QtySuffixXRegex().Match(line)).Success)
            {
                name = m.Groups[1].Value.Trim();
                qty = ParseQty(m.Groups[2].Value);
            }
            else if ((m = QtyFirstRegex().Match(line)).Success)
            {
                qty = ParseQty(m.Groups[1].Value);
                name = m.Groups[2].Value.Trim();
            }
            else
            {
                name = line;
                qty = 1;
            }

            if (string.IsNullOrWhiteSpace(name) || qty <= 0) continue;

            if (catalog.TryResolveByName(name, out var info, preferDye: inDyeSection))
                items.Add(BuildItem(name, qty, info));
            else
                items.Add(BuildUnresolved(name, qty));
        }

        return MergeDuplicates(items);
    }

    private static int ParseQty(string s) => int.TryParse(s, out var v) ? Math.Clamp(v, 1, 9999) : 1;

    private static ShoppingListItem BuildItem(string rawName, int qty, CatalogItemInfo info) => new()
    {
        RawName = rawName,
        ItemId = info.ItemId,
        ResolvedName = info.Name,
        RequiredQty = qty,
        IsMarketable = info.IsMarketable,
        IsDye = info.IsDye,
        IsExpensiveDye = info.IsExpensiveDye,
        IsNpcVendorItem = info.IsSoldByGilNpc || info.VendorSources.Count > 0,
        NpcUnitPrice = info.NpcGilPrice,
        MaxStackSize = info.MaxStackSize,
        NpcVendorHint = info.NpcHint,
        VendorSources = info.VendorSources,
    };

    private static ShoppingListItem BuildUnresolved(string rawName, int qty) => new()
    {
        RawName = rawName,
        ItemId = 0,
        ResolvedName = rawName,
        RequiredQty = qty,
        PlannedSource = AcquisitionSource.Unresolved,
    };

    private static List<ShoppingListItem> MergeDuplicates(List<ShoppingListItem> list)
    {
        var byId = new Dictionary<uint, ShoppingListItem>();
        var unresolved = new Dictionary<string, ShoppingListItem>(StringComparer.OrdinalIgnoreCase);
        var ordered = new List<ShoppingListItem>();

        foreach (var item in list)
        {
            if (item.ItemId != 0)
            {
                if (byId.TryGetValue(item.ItemId, out var existing))
                {
                    existing.RequiredQty += item.RequiredQty;
                }
                else
                {
                    byId[item.ItemId] = item;
                    ordered.Add(item);
                }
            }
            else
            {
                if (unresolved.TryGetValue(item.RawName, out var existing))
                {
                    existing.RequiredQty += item.RequiredQty;
                }
                else
                {
                    unresolved[item.RawName] = item;
                    ordered.Add(item);
                }
            }
        }

        return ordered;
    }
}
