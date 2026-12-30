using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using HousingFrenzy.Models;
using HousingFrenzy.Services;

namespace HousingFrenzy.Windows;

public sealed class MainWindow : Window, IDisposable
{
    private static readonly Vector4 ColGold = new(0.98f, 0.85f, 0.25f, 1.0f);
    private static readonly Vector4 ColPurple = new(0.55f, 0.28f, 0.95f, 1.0f);
    private static readonly Vector4 ColGreen = new(0.25f, 0.95f, 0.50f, 1.0f);
    private static readonly Vector4 ColCyan = new(0.35f, 0.88f, 1.00f, 1.0f);
    private static readonly Vector4 ColAmber = new(1.00f, 0.72f, 0.24f, 1.0f);
    private static readonly Vector4 ColRed = new(0.95f, 0.36f, 0.38f, 1.0f);
    private static readonly Vector4 ColCardBg = new(0.10f, 0.07f, 0.19f, 0.92f);

    private readonly LuminaItemCatalog catalog;
    private readonly InventoryScannerService scanner;
    private readonly UniversalisClient universalis;
    private readonly AutoBuyerService buyer;
    private readonly Configuration config;

    private List<ShoppingListItem> items = [];
    private Dictionary<uint, UniversalisItemQuote> quotes = new();
    private List<WorldShoppingStop> stops = [];

    private string filePathInput;
    private string searchFilter = string.Empty;
    private int filterMode; // 0 = All, 1 = Missing, 2 = Owned, 3 = NPC, 4 = MB, 5 = Manual
    private bool isFetchingPrices;
    private string priceStatusEn = string.Empty;
    private string priceStatusPt = string.Empty;
    private CancellationTokenSource? priceCts;

    public MainWindow(
        LuminaItemCatalog catalog,
        InventoryScannerService scanner,
        UniversalisClient universalis,
        AutoBuyerService buyer,
        Configuration config)
        : base("HousingFrenzy###HousingFrenzyMain", ImGuiWindowFlags.None)
    {
        this.catalog = catalog;
        this.scanner = scanner;
        this.universalis = universalis;
        this.buyer = buyer;
        this.config = config;
        filePathInput = config.LastFilePath ?? string.Empty;

        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(680, 480),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue),
        };
        Size = new Vector2(860, 640);
        SizeCondition = ImGuiCond.FirstUseEver;
    }

    private string T(string pt, string en) => config.Language == "en" ? en : pt;

    private string GetCurrentDataCenterName()
    {
        return Plugin.ObjectTable.LocalPlayer?.HomeWorld.Value.DataCenter.Value.Name.ExtractText() ?? string.Empty;
    }

    private string GetHomeWorldName()
    {
        return Plugin.ObjectTable.LocalPlayer?.HomeWorld.Value.Name.ExtractText() ?? string.Empty;
    }

    public override void Draw()
    {
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(14, 12));
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(8, 8));
        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 6f);
        ImGui.PushStyleVar(ImGuiStyleVar.ChildRounding, 8f);

        try
        {
            DrawHeader();
            DrawImportAndOwnershipBar();

            if (ImGui.BeginTabBar("##HFMainTabs"))
            {
                if (ImGui.BeginTabItem(T($"Lista de Compras ({items.Count})###TabList", $"Shopping List ({items.Count})###TabList")))
                {
                    DrawShoppingListTab();
                    ImGui.EndTabItem();
                }

                if (ImGui.BeginTabItem(T($"Rota de Compras ({stops.Count})###TabRoute", $"Shopping Route ({stops.Count})###TabRoute")))
                {
                    DrawRoutePlanTab();
                    ImGui.EndTabItem();
                }

                if (ImGui.BeginTabItem(T("Configurações###TabSettings", "Settings###TabSettings")))
                {
                    DrawSettingsTab();
                    ImGui.EndTabItem();
                }

                ImGui.EndTabBar();
            }
        }
        finally
        {
            ImGui.PopStyleVar(4);
        }
    }

    private void DrawHeader()
    {
        ImGui.TextColored(ColGold, "★ HOUSINGFRENZY");
        ImGui.SameLine();
        ImGui.TextDisabled($"v{Plugin.CurrentVersion}");

        ImGui.SameLine(0, 14f);
        DrawDepDot("Lifestream", buyer.HasLifestream);
        ImGui.SameLine(0, 8f);
        DrawDepDot("vnavmesh", buyer.HasVnavmesh);
        ImGui.SameLine(0, 8f);
        DrawDepDot("AllaganTools", scanner.HasAllaganTools);

        ImGui.SameLine();
        var availW = ImGui.GetContentRegionAvail().X;
        var rightW = 324f;
        if (availW > rightW)
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + (availW - rightW));

        ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.24f, 0.27f, 0.65f, 0.92f));
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.35f, 0.40f, 0.95f, 1f));
        if (ImGui.Button("Discord", new Vector2(64, 24)))
        {
            try { Process.Start(new ProcessStartInfo("https://discord.gg/GPPtXCNzDT") { UseShellExecute = true }); } catch { }
        }
        ImGui.PopStyleColor(2);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(T("Entre no Discord oficial Frenzy Plugins!", "Join the Frenzy Plugins Discord community!"));

        ImGui.SameLine();
        ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.18f, 0.08f, 0.30f, 0.92f));
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.72f, 0.22f, 0.22f, 1f));
        if (ImGui.Button(T("Reportar Bug", "Report Bug"), new Vector2(84, 24)))
        {
            try { Process.Start(new ProcessStartInfo("https://github.com/n0way02/HousingFrenzy/issues/new") { UseShellExecute = true }); } catch { }
        }
        ImGui.PopStyleColor(2);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(T("Abrir GitHub Issues para reportar um bug ou sugerir melhoria", "Open GitHub Issues to report a bug or suggest a feature"));

        ImGui.SameLine();
        var isEn = config.Language == "en";
        if (ImGui.Button(isEn ? "EN / PT" : "PT / EN", new Vector2(64, 24)))
        {
            config.Language = isEn ? "pt" : "en";
            config.Save();
        }
        ImGui.SameLine();
        DrawSupportSplitPill(
            "HfSupport",
            new Vector2(82f, 28f),
            T(
                "O HousingFrenzy é 100% grátis e ajuda você a economizar Gil e tempo decorando sua casa. Considere apoiar!",
                "HousingFrenzy is 100% free, helping you save Gil and hours decorating your house. Please consider supporting!"),
            () => { try { Process.Start(new ProcessStartInfo("https://www.patreon.com/cw/n0way02") { UseShellExecute = true }); } catch { } },
            () => { try { Process.Start(new ProcessStartInfo("https://ko-fi.com/n0way02") { UseShellExecute = true }); } catch { } });
        ImGui.Separator();
    }

    private static void DrawDepDot(string name, bool ok)
    {
        ImGui.TextColored(ok ? ColGreen : ColAmber, $"{(ok ? "●" : "○")} {name}");
    }

    private void DrawImportAndOwnershipBar()
    {
        ImGui.PushStyleColor(ImGuiCol.ChildBg, ColCardBg);
        ImGui.BeginChild("##HFImportCard", new Vector2(-1, 108f), true, ImGuiWindowFlags.NoScrollbar);
        ImGui.PopStyleColor();

        // Row 1: File Path + Load + Paste Clipboard
        ImGui.SetNextItemWidth(MathF.Max(220f, ImGui.GetContentRegionAvail().X - 320f));
        ImGui.InputTextWithHint("##hf_path", T("Caminho do arquivo .txt ou MakePlace .json...", "Path to .txt or MakePlace .json file..."), ref filePathInput, 512);
        ImGui.SameLine();
        if (ImGui.Button(T("Carregar Arquivo", "Load File"), new Vector2(118, 26)))
            LoadFromFilePath();
        ImGui.SameLine();
        ImGui.PushStyleColor(ImGuiCol.Button, ColPurple);
        if (ImGui.Button(T("Colar Lista (Clipboard)", "Paste Clipboard"), new Vector2(184, 26)))
            LoadFromClipboard();
        ImGui.PopStyleColor();

        // Row 2: Ownership checkboxes (including the user's Placed Furniture toggle!)
        var changed = false;
        var incInv = config.IncludeInventory;
        if (ImGui.Checkbox(T("Inventário", "Inventory"), ref incInv)) { config.IncludeInventory = incInv; changed = true; }
        ImGui.SameLine();
        var incSad = config.IncludeSaddlebag;
        if (ImGui.Checkbox("Saddlebag", ref incSad)) { config.IncludeSaddlebag = incSad; changed = true; }
        ImGui.SameLine();
        var incRet = config.IncludeRetainers;
        if (ImGui.Checkbox($"Retainers ({scanner.CachedRetainerCount})", ref incRet)) { config.IncludeRetainers = incRet; changed = true; }
        ImGui.SameLine();
        var incSto = config.IncludeHousingStoreroom;
        if (ImGui.Checkbox("Storeroom", ref incSto)) { config.IncludeHousingStoreroom = incSto; changed = true; }
        ImGui.SameLine();
        ImGui.PushStyleColor(ImGuiCol.Text, ColGold);
        var incPlaced = config.IncludePlacedFurniture;
        if (ImGui.Checkbox(T("Incluir Móveis da Casa", "Include Placed Furniture"), ref incPlaced))
        {
            config.IncludePlacedFurniture = incPlaced;
            changed = true;
        }
        ImGui.PopStyleColor();
        if (ImGui.IsItemHovered())
        {
            ImGui.SetTooltip(T(
                "Marque para contar os móveis atualmente colocados na casa como já possuídos.\nDesmarque se quiser comprar novos sem tirar os atuais.",
                "Check to count furniture currently placed in your house as already owned.\nUncheck if you want to buy fresh ones without picking up placed items."));
        }

        if (changed)
        {
            config.Save();
            RecalculateOwnershipAndPlan();
        }

        // Row 3: Action buttons (Rescan, Save Current House Manual, Universalis, Buy All / Stop / Skip)
        if (ImGui.Button(T("Atualizar", "Rescan"), new Vector2(88, 28)))
            RecalculateOwnershipAndPlan();
        ImGui.SameLine();

        ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.32f, 0.20f, 0.65f, 0.95f));
        if (ImGui.Button(T($"Salvar Casa ({scanner.SavedHousesCount})", $"Save House ({scanner.SavedHousesCount})"), new Vector2(142, 28)))
        {
            var (ok, stTotal, plTotal) = scanner.CaptureCurrentHouseManual();
            RecalculateOwnershipAndPlan();
            if (ok)
            {
                priceStatusEn = $"Saved house! ({stTotal} storeroom, {plTotal} placed — {scanner.SavedHousesCount} house(s) cached)";
                priceStatusPt = $"Casa salva! ({stTotal} no storeroom, {plTotal} colocados — {scanner.SavedHousesCount} casa(s) salvas)";
            }
            else
            {
                priceStatusEn = "Enter your house & open the Storeroom menu first, then click Save House!";
                priceStatusPt = "Entre na casa e abra o menu do Storeroom primeiro, depois clique em Salvar Casa!";
            }
        }
        ImGui.PopStyleColor();
        if (ImGui.IsItemHovered())
        {
            ImGui.SetTooltip(T(
                "Entre na sua casa/apartamento, abra o Storeroom e clique aqui!\nVocê pode repetir em várias casas — o plugin soma todas automaticamente.",
                "Enter your house/apartment, open the Storeroom menu and click here!\nYou can repeat this across multiple houses — counts are accumulated automatically."));
        }
        ImGui.SameLine();

        ImGui.BeginDisabled(isFetchingPrices || items.Count == 0);
        if (ImGui.Button(isFetchingPrices ? T("Buscando...", "Fetching...") : T("Preços Universalis", "Universalis Prices"), new Vector2(148, 28)))
            TriggerFetchUniversalis();
        ImGui.EndDisabled();
        ImGui.SameLine();

        if (buyer.IsRunning)
        {
            ImGui.PushStyleColor(ImGuiCol.Button, ColRed);
            if (ImGui.Button(T("■ PARAR", "■ STOP"), new Vector2(96, 28)))
                buyer.Stop();
            ImGui.PopStyleColor();
            ImGui.SameLine();
            if (ImGui.Button(T("Pular »", "Skip »"), new Vector2(80, 28)))
                buyer.SkipCurrentItem();
        }
        else
        {
            ImGui.BeginDisabled(stops.Count == 0);
            ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.14f, 0.64f, 0.36f, 1f));
            if (ImGui.Button(T("▶ COMPRAR TUDO", "▶ BUY ALL"), new Vector2(150, 28)))
                buyer.Start(stops, quotes);
            ImGui.PopStyleColor();
            ImGui.EndDisabled();
        }

        ImGui.EndChild();
    }

    private void DrawShoppingListTab()
    {
        var totalReq = items.Sum(i => i.RequiredQty);
        var totalMissing = items.Sum(i => i.MissingQty);
        var totalOwned = totalReq - totalMissing;
        var estGil = stops.Sum(s => s.EstimatedCost);
        var freeSlots = InventoryScannerService.GetFreeInventorySlots();
        var myGil = InventoryScannerService.GetCurrentGil();

        // Summary strip
        ImGui.TextColored(ColGold,
            T($"Itens: {items.Count}  |  Já tem: {totalOwned}/{totalReq}  |  Faltam: {totalMissing}  |  Custo Est.: {estGil:N0} Gil",
              $"Items: {items.Count}  |  Owned: {totalOwned}/{totalReq}  |  Missing: {totalMissing}  |  Est. Cost: {estGil:N0} Gil"));
        ImGui.SameLine(0, 14f);
        ImGui.TextColored(myGil >= estGil ? ColGreen : ColRed, $"Gil: {myGil:N0}");
        ImGui.SameLine(0, 10f);
        ImGui.TextColored(freeSlots >= 5 ? ColCyan : ColAmber, T($"Slots livres: {freeSlots}", $"Free slots: {freeSlots}"));

        if (buyer.IsRunning || !string.IsNullOrEmpty(priceStatusEn))
        {
            var statusMsg = buyer.IsRunning
                ? $"● {T(buyer.StatusPt, buyer.StatusEn)}"
                : $"● {T(priceStatusPt, priceStatusEn)}";
            ImGui.TextColored(buyer.IsRunning ? ColGreen : ColCyan, statusMsg);
        }

        // Filter row
        string[] filterLabels =
        [
            T("Todos", "All"),
            T("Faltando", "Missing"),
            T("Já Tenho", "Owned"),
            "NPC",
            "Market Board",
            T("Manual", "Manual"),
        ];
        for (var i = 0; i < filterLabels.Length; i++)
        {
            if (i > 0) ImGui.SameLine(0, 4f);
            ImGui.PushStyleColor(ImGuiCol.Button, filterMode == i ? ColPurple : new Vector4(0.18f, 0.14f, 0.30f, 0.75f));
            if (ImGui.SmallButton($"{filterLabels[i]}##flt_{i}"))
                filterMode = i;
            ImGui.PopStyleColor();
        }

        ImGui.SameLine(0, 12f);
        ImGui.SetNextItemWidth(200f);
        ImGui.InputTextWithHint("##hf_search", T("Filtrar nome...", "Filter name..."), ref searchFilter, 64);

        // Table
        var flags = ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.Resizable | ImGuiTableFlags.SizingStretchProp;
        if (ImGui.BeginTable("##HFItemsTable", 6, flags, new Vector2(-1, -1)))
        {
            ImGui.TableSetupScrollFreeze(0, 1);
            ImGui.TableSetupColumn(T("Item", "Item"), ImGuiTableColumnFlags.WidthStretch, 2.4f);
            ImGui.TableSetupColumn(T("Precisa", "Need"), ImGuiTableColumnFlags.WidthFixed, 56f);
            ImGui.TableSetupColumn(T("Tem", "Own"), ImGuiTableColumnFlags.WidthFixed, 56f);
            ImGui.TableSetupColumn(T("Falta", "Buy"), ImGuiTableColumnFlags.WidthFixed, 56f);
            ImGui.TableSetupColumn(T("Onde Comprar", "Source / World"), ImGuiTableColumnFlags.WidthStretch, 1.5f);
            ImGui.TableSetupColumn(T("Custo Est.", "Est. Cost"), ImGuiTableColumnFlags.WidthFixed, 105f);
            ImGui.TableHeadersRow();

            foreach (var item in items)
            {
                if (!MatchesFilter(item)) continue;

                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                var isCurrent = buyer.IsRunning && buyer.CurrentItem == item;
                if (isCurrent) ImGui.TextColored(ColGreen, $"▶ {item.ResolvedName}");
                else ImGui.TextUnformatted(item.ResolvedName);

                if (ImGui.IsItemHovered())
                {
                    var o = item.Owned;
                    ImGui.SetTooltip(
                        $"{item.ResolvedName} (ID: {item.ItemId})\n" +
                        $"{T("Inventário", "Inventory")}: {o.Inventory}\n" +
                        $"Saddlebag: {o.Saddlebag}\n" +
                        $"Retainers: {o.Retainers}\n" +
                        $"Storeroom: {o.HousingStoreroom}\n" +
                        $"{T("Móveis na Casa", "Placed Furniture")}: {o.PlacedFurniture} {(config.IncludePlacedFurniture ? T("(contando)", "(counted)") : T("(ignorado)", "(ignored)"))}");
                }

                ImGui.TableNextColumn();
                ImGui.TextUnformatted(item.RequiredQty.ToString());

                ImGui.TableNextColumn();
                ImGui.TextColored(item.OwnedEffective >= item.RequiredQty ? ColGreen : ColCyan, item.OwnedEffective.ToString());

                ImGui.TableNextColumn();
                if (item.MissingQty == 0) ImGui.TextColored(ColGreen, "0 ✓");
                else ImGui.TextColored(ColGold, item.MissingQty.ToString());

                ImGui.TableNextColumn();
                DrawSourceBadge(item);

                ImGui.TableNextColumn();
                if (item.EstimatedTotalCost > 0)
                    ImGui.TextUnformatted(FormatCost(item.EstimatedTotalCost, item.CurrencyName));
                else
                    ImGui.TextDisabled("—");
            }

            ImGui.EndTable();
        }
    }

    private void DrawSourceBadge(ShoppingListItem item)
    {
        switch (item.PlannedSource)
        {
            case AcquisitionSource.AlreadyOwned:
                ImGui.TextColored(ColGreen, T("✓ Já possui", "✓ Already Owned"));
                break;
            case AcquisitionSource.NpcVendor:
                ImGui.TextColored(ColCyan, $"NPC ({FormatCost(item.NpcUnitPrice, item.CurrencyName)}) — {item.NpcVendorHint}");
                break;
            case AcquisitionSource.MarketBoard:
                var priceTxt = item.EstimatedUnitPrice > 0 ? $" ({item.EstimatedUnitPrice:N0}g/un)" : string.Empty;
                ImGui.TextColored(ColGold, $"MB: {item.TargetWorld}{priceTxt}");
                break;
            case AcquisitionSource.UntradableOrManual:
                ImGui.TextColored(ColAmber, T("Untradable / Craft / MGP", "Untradable / Craft / MGP"));
                break;
            default:
                ImGui.TextColored(ColRed, T("Não encontrado", "Not found"));
                break;
        }
    }

    private void DrawRoutePlanTab()
    {
        if (stops.Count == 0)
        {
            ImGui.TextDisabled(T("Nenhuma parada de compra planejada. Carregue uma lista e busque os preços do Universalis!",
                                 "No shopping stops planned yet. Load a list and fetch Universalis prices!"));
            return;
        }

        ImGui.BeginChild("##HFRouteScroll", new Vector2(-1, -1), false);
        for (var i = 0; i < stops.Count; i++)
        {
            var s = stops[i];
            var header = s.IsNpcStop
                ? T($"Parada {i + 1}: NPC Vendors ({s.Items.Count} itens — {s.EstimatedCost:N0} Gil)",
                    $"Stop {i + 1}: NPC Vendors ({s.Items.Count} items — {s.EstimatedCost:N0} Gil)")
                : T($"Parada {i + 1}: World {s.WorldName} ({s.Items.Count} itens — {s.EstimatedCost:N0} Gil)",
                    $"Stop {i + 1}: World {s.WorldName} ({s.Items.Count} items — {s.EstimatedCost:N0} Gil)");

            if (ImGui.CollapsingHeader($"{header}###stop_{i}", ImGuiTreeNodeFlags.DefaultOpen))
            {
                foreach (var it in s.Items)
                {
                    var doneTag = it.MissingQty == 0 ? " ✓" : string.Empty;
                    ImGui.BulletText($"{it.MissingQty}x {it.ResolvedName}  —  ~{FormatCost(it.EstimatedUnitPrice, it.CurrencyName)}/un (Total: {FormatCost(it.EstimatedTotalCost, it.CurrencyName)}){doneTag}");
                }
            }
        }
        ImGui.EndChild();
    }

    private void DrawSettingsTab()
    {
        ImGui.BeginChild("##HFSettingsScroll", new Vector2(-1, -1), false);

        var prefNpc = config.PreferNpcWhenCheaper;
        if (ImGui.Checkbox(T("Priorizar NPC Vendor quando for mais barato que o Market Board", "Prefer NPC Vendor when cheaper than Market Board"), ref prefNpc))
        { config.PreferNpcWhenCheaper = prefNpc; config.Save(); RecalculateOwnershipAndPlan(); }

        var mbFirst = config.BuyMarketBoardFirst;
        if (ImGui.Checkbox(T("Comprar no Market Board PRIMEIRO e nos NPCs por último", "Buy on Market Board FIRST and NPC Vendors last"), ref mbFirst))
        { config.BuyMarketBoardFirst = mbFirst; config.Save(); RecalculateOwnershipAndPlan(); }

        var allowTravel = config.AllowWorldTravel;
        if (ImGui.Checkbox(T("Permitir viajar para outros Worlds do Data Center (Lifestream)", "Allow World Travel across Data Center (Lifestream)"), ref allowTravel))
        { config.AllowWorldTravel = allowTravel; config.Save(); RecalculateOwnershipAndPlan(); }

        var minSav = config.MinSavingsToTravelGil;
        ImGui.SetNextItemWidth(160);
        if (ImGui.InputInt(T("Economia mínima (Gil) para viajar de World", "Min Gil savings to justify World Travel"), ref minSav, 500, 2000))
        { config.MinSavingsToTravelGil = Math.Max(0, minSav); config.Save(); RecalculateOwnershipAndPlan(); }

        var maxSpike = config.MaxPriceSpikePercent;
        ImGui.SetNextItemWidth(160);
        if (ImGui.SliderInt(T("Limite de alta de preço ao vivo (%)", "Live price spike protection (%)"), ref maxSpike, 5, 100))
        { config.MaxPriceSpikePercent = maxSpike; config.Save(); }

        var maxCap = config.MaxSingleItemGilCap;
        ImGui.SetNextItemWidth(160);
        if (ImGui.InputInt(T("Teto máximo por unidade (Gil)", "Max Gil cap per single unit"), ref maxCap, 10000, 100000))
        { config.MaxSingleItemGilCap = Math.Max(1000, maxCap); config.Save(); RecalculateOwnershipAndPlan(); }

        var overStack = config.AllowOversizedStacks;
        if (ImGui.Checkbox(T("Permitir comprar stacks maiores que a quantidade faltante", "Allow buying stacks larger than missing quantity"), ref overStack))
        { config.AllowOversizedStacks = overStack; config.Save(); RecalculateOwnershipAndPlan(); }

        var onlyNq = config.OnlyNqsOnMarketBoard;
        if (ImGui.Checkbox(T("Apenas itens NQ no Market Board", "NQ items only on Market Board"), ref onlyNq))
        { config.OnlyNqsOnMarketBoard = onlyNq; config.Save(); RecalculateOwnershipAndPlan(); }

        string[] hubs = ["Limsa Lominsa", "Gridania", "Ul'dah"];
        var hubIdx = Math.Clamp(config.PreferredMarketCity, 0, hubs.Length - 1);
        ImGui.SetNextItemWidth(180);
        if (ImGui.Combo(T("Cidade preferida para Market Board", "Preferred Market Board Hub"), ref hubIdx, hubs, hubs.Length))
        { config.PreferredMarketCity = hubIdx; config.Save(); }

        string[] estates = [T("Casa Privada (/li home)", "Private House (/li home)"), T("Casa da FC (/li fc)", "FC House (/li fc)"), T("Apartamento (/li apt)", "Apartment (/li apt)")];
        var estIdx = Math.Clamp(config.PreferredEstateTarget, 0, estates.Length - 1);
        ImGui.SetNextItemWidth(220);
        if (ImGui.Combo(T("Área Residencial (para ir ao Housing Merchant)", "Residential Ward (for Housing Merchant NPC)"), ref estIdx, estates, estates.Length))
        { config.PreferredEstateTarget = estIdx; config.Save(); }

        string[] npcLocs =
        [
            T("Housing Merchant (Fora / Distrito)", "Outdoor Housing Merchant (Residential Ward)"),
            T("Apartment Merchant (Dentro do Lobby — Sem Enrosco)", "Apartment Lobby Merchant (Inside Lobby — Anti-Stuck)")
        ];
        var npcLocIdx = Math.Clamp(config.PreferredHousingNpcLocation, 0, npcLocs.Length - 1);
        ImGui.SetNextItemWidth(340);
        if (ImGui.Combo(T("Onde comprar móveis de NPC", "Housing NPC Location"), ref npcLocIdx, npcLocs, npcLocs.Length))
        { config.PreferredHousingNpcLocation = npcLocIdx; config.Save(); }

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.TextColored(ColGold, T("Tintas (Dyes)", "Dyes"));
        var buyDyes = config.BuyDyes;
        if (ImGui.Checkbox(T("Comprar Tintas (desmarcado = pular todas as tintas)", "Buy Dyes (unchecked = skip all dyes)"), ref buyDyes))
        {
            config.BuyDyes = buyDyes;
            config.Save();
            RecalculateOwnershipAndPlan();
        }
        ImGui.BeginDisabled(!config.BuyDyes);
        var buyExp = config.BuyExpensiveDyes;
        if (ImGui.Checkbox(T("Comprar Tintas Caras (Pure White / Jet Black)", "Buy Expensive Dyes (Pure White / Jet Black)"), ref buyExp))
        {
            config.BuyExpensiveDyes = buyExp;
            config.Save();
            RecalculateOwnershipAndPlan();
        }
        ImGui.EndDisabled();

        ImGui.Spacing();
        if (ImGui.Button(T($"Limpar Cache das Casas Salvas ({scanner.SavedHousesCount})", $"Clear Saved Houses Cache ({scanner.SavedHousesCount})"), new Vector2(260, 26)))
        {
            scanner.ClearHouseSnapshots();
            RecalculateOwnershipAndPlan();
            priceStatusEn = "Cleared saved house cache.";
            priceStatusPt = "Cache das casas salvas limpo.";
        }

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.TextWrapped(T(
            "Dica: Para ler Retainers e Móveis/Storeroom da casa de qualquer mapa, instale o plugin Allagan Tools — ou simplesmente abra cada Retainer / entre na sua casa uma vez para o HousingFrenzy salvar o cache automaticamente!",
            "Tip: To read Retainers and Housing Storeroom/Placed Furniture from any zone, install Allagan Tools — or simply open each Retainer / enter your house once so HousingFrenzy caches them automatically!"));

        ImGui.EndChild();
    }

    private static string FormatCost(long amount, string currency)
    {
        if (string.IsNullOrWhiteSpace(currency) || string.Equals(currency, "Gil", StringComparison.OrdinalIgnoreCase))
            return $"{amount:N0}g";
        return $"{amount:N0} {currency}";
    }

    private bool MatchesFilter(ShoppingListItem item)
    {
        if (!string.IsNullOrWhiteSpace(searchFilter)
            && !item.ResolvedName.Contains(searchFilter, StringComparison.OrdinalIgnoreCase))
            return false;

        return filterMode switch
        {
            1 => item.MissingQty > 0,
            2 => item.MissingQty == 0 && item.ItemId != 0,
            3 => item.PlannedSource == AcquisitionSource.NpcVendor,
            4 => item.PlannedSource == AcquisitionSource.MarketBoard,
            5 => item.PlannedSource is AcquisitionSource.UntradableOrManual or AcquisitionSource.Unresolved,
            _ => true,
        };
    }

    private void LoadFromFilePath()
    {
        var path = filePathInput.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            priceStatusEn = "File not found! Check the path.";
            priceStatusPt = "Arquivo não encontrado! Verifique o caminho.";
            return;
        }

        try
        {
            items = ListParserService.ParseFile(path, catalog);
            config.LastFilePath = path;
            config.Save();
            RecalculateOwnershipAndPlan();
            priceStatusEn = $"Loaded {items.Count} unique items from {Path.GetFileName(path)}.";
            priceStatusPt = $"{items.Count} itens únicos carregados de {Path.GetFileName(path)}.";
        }
        catch (Exception ex)
        {
            priceStatusEn = $"Import error: {ex.Message}";
            priceStatusPt = $"Erro ao importar: {ex.Message}";
        }
    }

    private void LoadFromClipboard()
    {
        var clip = ImGui.GetClipboardText();
        if (string.IsNullOrWhiteSpace(clip))
        {
            priceStatusEn = "Clipboard is empty!";
            priceStatusPt = "A área de transferência está vazia!";
            return;
        }

        items = ListParserService.ParseTextOrJson(clip, catalog);
        RecalculateOwnershipAndPlan();
        priceStatusEn = $"Imported {items.Count} unique items from Clipboard.";
        priceStatusPt = $"{items.Count} itens únicos importados do Clipboard.";
    }

    private void RecalculateOwnershipAndPlan()
    {
        scanner.RefreshOwnership(items);
        stops = ShoppingPlannerService.BuildPlan(items, quotes, GetHomeWorldName(), config);
    }

    private void TriggerFetchUniversalis()
    {
        var dc = GetCurrentDataCenterName();
        if (string.IsNullOrWhiteSpace(dc))
        {
            priceStatusEn = "Log in to a character first to detect your Data Center.";
            priceStatusPt = "Entre em um personagem primeiro para detectar seu Data Center.";
            return;
        }

        scanner.RefreshOwnership(items);
        var missingMarketableIds = items
            .Where(i => i.ItemId != 0 && i.MissingQty > 0 && i.IsMarketable)
            .Select(i => i.ItemId)
            .Distinct()
            .ToList();

        if (missingMarketableIds.Count == 0)
        {
            RecalculateOwnershipAndPlan();
            priceStatusEn = "No missing Market Board items to price!";
            priceStatusPt = "Nenhum item faltando no Market Board para cotar!";
            return;
        }

        priceCts?.Cancel();
        priceCts = new CancellationTokenSource();
        var ct = priceCts.Token;
        isFetchingPrices = true;
        priceStatusEn = $"Querying Universalis ({dc}) for {missingMarketableIds.Count} items...";
        priceStatusPt = $"Consultando Universalis ({dc}) para {missingMarketableIds.Count} itens...";

        var homeWorld = GetHomeWorldName();
        _ = Task.Run(async () =>
        {
            try
            {
                var fetched = await universalis.FetchQuotesAsync(dc, missingMarketableIds, ct).ConfigureAwait(false);
                quotes = fetched;
                stops = ShoppingPlannerService.BuildPlan(items, quotes, homeWorld, config);
                priceStatusEn = $"Universalis updated ({dc}): {stops.Count} shopping stop(s) planned!";
                priceStatusPt = $"Universalis atualizado ({dc}): {stops.Count} parada(s) planejada(s)!";
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                priceStatusEn = $"Universalis error: {ex.Message}";
                priceStatusPt = $"Erro no Universalis: {ex.Message}";
            }
            finally
            {
                isFetchingPrices = false;
            }
        }, ct);
    }

    private static void DrawSupportSplitPill(string id, Vector2 size, string tooltipText, Action onPatreon, Action onKofi)
    {
        var pos = ImGui.GetCursorScreenPos();
        var halfH = MathF.Floor(size.Y * 0.5f);
        var botH = size.Y - halfH;
        var dl = ImGui.GetWindowDrawList();
        var rounding = MathF.Min(7f, halfH * 0.55f);

        ImGui.BeginGroup();
        var patreonClicked = ImGui.InvisibleButton($"##{id}_patreon", new Vector2(size.X, halfH));
        var patreonHovered = ImGui.IsItemHovered();
        var patreonActive = ImGui.IsItemActive();

        ImGui.SetCursorScreenPos(new Vector2(pos.X, pos.Y + halfH));
        var kofiClicked = ImGui.InvisibleButton($"##{id}_kofi", new Vector2(size.X, botH));
        var kofiHovered = ImGui.IsItemHovered();
        var kofiActive = ImGui.IsItemActive();
        ImGui.EndGroup();

        var patreonCol = patreonActive
            ? ImGui.GetColorU32(new Vector4(0.38f, 0.16f, 0.78f, 1f))
            : patreonHovered
                ? ImGui.GetColorU32(new Vector4(0.58f, 0.33f, 1.00f, 1f))
                : ImGui.GetColorU32(new Vector4(0.49f, 0.23f, 0.93f, 1f));

        var kofiCol = kofiActive
            ? ImGui.GetColorU32(new Vector4(0.84f, 0.70f, 0.04f, 1f))
            : kofiHovered
                ? ImGui.GetColorU32(new Vector4(1.00f, 0.90f, 0.30f, 1f))
                : ImGui.GetColorU32(new Vector4(0.96f, 0.82f, 0.09f, 1f));

        dl.AddRectFilled(pos, new Vector2(pos.X + size.X, pos.Y + halfH), patreonCol, rounding, ImDrawFlags.RoundCornersTop);
        dl.AddRectFilled(new Vector2(pos.X, pos.Y + halfH), new Vector2(pos.X + size.X, pos.Y + size.Y), kofiCol, rounding, ImDrawFlags.RoundCornersBottom);
        dl.AddLine(new Vector2(pos.X, pos.Y + halfH), new Vector2(pos.X + size.X, pos.Y + halfH), ImGui.GetColorU32(new Vector4(0f, 0f, 0f, 0.22f)), 1f);

        var font = ImGui.GetFont();
        var fontSize = ImGui.GetFontSize() * 0.82f;
        var white = ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 1f));
        var scaleRatio = fontSize / ImGui.GetFontSize();

        var pSize = ImGui.CalcTextSize("Patreon") * scaleRatio;
        dl.AddText(font, fontSize, new Vector2(pos.X + (size.X - pSize.X) * 0.5f, pos.Y + (halfH - pSize.Y) * 0.5f), white, "Patreon");

        var kSize = ImGui.CalcTextSize("Ko-Fi") * scaleRatio;
        var darkText = ImGui.GetColorU32(new Vector4(0.09f, 0.04f, 0.15f, 1f));
        dl.AddText(font, fontSize, new Vector2(pos.X + (size.X - kSize.X) * 0.5f, pos.Y + halfH + (botH - kSize.Y) * 0.5f), darkText, "Ko-Fi");

        if (patreonHovered || kofiHovered)
        {
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(12f, 8f));
            ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 6f);
            ImGui.PushStyleColor(ImGuiCol.PopupBg, new Vector4(0.08f, 0.08f, 0.11f, 0.96f));
            ImGui.PushStyleColor(ImGuiCol.Border, new Vector4(1f, 1f, 1f, 0.16f));
            ImGui.BeginTooltip();
            ImGui.TextUnformatted(tooltipText);
            ImGui.EndTooltip();
            ImGui.PopStyleColor(2);
            ImGui.PopStyleVar(2);
        }

        if (patreonClicked) onPatreon();
        if (kofiClicked) onKofi();
    }

    public void Dispose()
    {
        priceCts?.Cancel();
        priceCts?.Dispose();
    }
}
