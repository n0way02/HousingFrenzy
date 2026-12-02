using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HousingFrenzy.Models;

namespace HousingFrenzy.Services;

/// <summary>
/// Batched Universalis v2 API client with short in-memory caching.
/// Queries up to 80 items per request across the player's Data Center.
/// </summary>
public sealed class UniversalisClient : IDisposable
{
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private readonly Dictionary<string, (DateTime FetchedUtc, UniversalisItemQuote Quote)> cache = new();
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(2);

    public UniversalisClient()
    {
        http.DefaultRequestHeaders.UserAgent.ParseAdd("HousingFrenzy-Dalamud/1.0");
    }

    public async Task<Dictionary<uint, UniversalisItemQuote>> FetchQuotesAsync(
        string dataCenterName,
        IEnumerable<uint> itemIds,
        CancellationToken ct = default)
    {
        var result = new Dictionary<uint, UniversalisItemQuote>();
        var toFetch = new List<uint>();
        var now = DateTime.UtcNow;

        foreach (var id in itemIds.Distinct())
        {
            if (id == 0) continue;
            var key = $"{dataCenterName}:{id}";
            if (cache.TryGetValue(key, out var cached) && (now - cached.FetchedUtc) < CacheTtl)
                result[id] = cached.Quote;
            else
                toFetch.Add(id);
        }

        if (toFetch.Count == 0 || string.IsNullOrWhiteSpace(dataCenterName))
            return result;

        // Batch in chunks of 80 items (Universalis v2 supports up to 100 per call)
        for (var offset = 0; offset < toFetch.Count; offset += 80)
        {
            var chunk = toFetch.Skip(offset).Take(80).ToList();
            var idsParam = string.Join(",", chunk);
            var url = $"https://universalis.app/api/v2/{Uri.EscapeDataString(dataCenterName)}/{idsParam}?listings=25&entries=0";

            using var resp = await http.GetAsync(url, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (chunk.Count == 1)
            {
                var q = ParseSingleItemElement(root, chunk[0]);
                result[q.ItemId] = q;
                cache[$"{dataCenterName}:{q.ItemId}"] = (DateTime.UtcNow, q);
            }
            else if (root.TryGetProperty("items", out var itemsObj) && itemsObj.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in itemsObj.EnumerateObject())
                {
                    if (!uint.TryParse(prop.Name, out var itemId)) continue;
                    var q = ParseSingleItemElement(prop.Value, itemId);
                    result[itemId] = q;
                    cache[$"{dataCenterName}:{itemId}"] = (DateTime.UtcNow, q);
                }
            }
        }

        return result;
    }

    private static UniversalisItemQuote ParseSingleItemElement(JsonElement el, uint fallbackId)
    {
        var itemId = el.TryGetProperty("itemID", out var idP) && idP.TryGetUInt32(out var u) ? u : fallbackId;
        var lastUpload = el.TryGetProperty("lastUploadTime", out var luP) && luP.TryGetInt64(out var l) ? l : 0L;
        var listings = new List<UniversalisListingInfo>();

        if (el.TryGetProperty("listings", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var lEl in arr.EnumerateArray())
            {
                var world = lEl.TryGetProperty("worldName", out var wP) ? (wP.GetString() ?? string.Empty) : string.Empty;
                var ppu = lEl.TryGetProperty("pricePerUnit", out var pP) ? pP.GetInt32() : 0;
                var qty = lEl.TryGetProperty("quantity", out var qP) ? qP.GetInt32() : 1;
                var total = lEl.TryGetProperty("total", out var tP) ? tP.GetInt32() : ppu * qty;
                var hq = lEl.TryGetProperty("hq", out var hqP) && hqP.GetBoolean();

                if (ppu > 0 && qty > 0 && !string.IsNullOrWhiteSpace(world))
                {
                    listings.Add(new UniversalisListingInfo
                    {
                        WorldName = world,
                        PricePerUnit = ppu,
                        Quantity = qty,
                        Total = total,
                        IsHq = hq,
                    });
                }
            }
        }

        return new UniversalisItemQuote
        {
            ItemId = itemId,
            LastUploadTimeMs = lastUpload,
            Listings = listings,
        };
    }

    public void ClearCache() => cache.Clear();

    public void Dispose() => http.Dispose();
}
