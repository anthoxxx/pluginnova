// Bourse - Create by Loris Strange feat Mathéo Mercier
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Life;
using Life.DB;
using Life.InventorySystem;
using Life.Network;
using Life.UI;
using Mirror;
using ModKit.Helper;
using ModKit.Helper.PointHelper;
using ModKit.Interfaces;
using ModKit.Internal;
using ModKit.ORM;
using ModKit.Utils;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SQLite;
using static ModKit.Helper.TextFormattingHelper;

namespace Bourse
{
    /// <summary>
    /// Points de vente de farm dont les prix suivent la vraie bourse.
    /// Le staff place les points et choisit les produits ; les prix changent toutes les 15 minutes.
    /// </summary>
    public class BoursePlugin : ModKit.ModKit
    {
        public const string Credits = "Create by Loris Strange feat Mathéo Mercier";

        public BoursePlugin(IGameAPI api) : base(api)
        {
            PluginInformations = new PluginInformations(AssemblyHelper.GetName(), "1.0.0", "Loris Strange feat Mathéo Mercier");
        }

        public override void OnPluginInit()
        {
            base.OnPluginInit();

            Orm.RegisterTable<BoursePattern>();
            Orm.RegisterTable<BourseProduit>();

            BourseConfig config = BourseConfig.Load(Path.Combine(pluginsPath, "Bourse", "config.json"));
            BourseMarket.Start(config);

            BoursePattern pattern = new BoursePattern(false);
            PointHelper.AddPattern(nameof(BoursePattern), pattern);
            if (AAMenu.AAMenu.menu != null)
                AAMenu.AAMenu.menu.AddBuilder(PluginInformations, "Bourse", pattern, this);
            else
                Logger.LogWarning(PluginInformations.SourceName, "AAMenu introuvable : utilisez la commande /bourse.");

            SChatCommand command = new SChatCommand("/bourse", "Gérer la bourse (staff)", "/bourse",
                (Action<Player, string[]>)((player, args) =>
                {
                    if (!player.IsAdmin || !player.serviceAdmin)
                    {
                        player.Notify("Bourse", "Vous devez être staff et en service admin.", NotificationManager.Type.Error, 5f);
                        return;
                    }
                    new BoursePattern(false) { Context = this }.CreateOrGenerate(player);
                }));
            command.Register();

            Logger.LogSuccess($"{PluginInformations.SourceName} v{PluginInformations.Version}", $"initialisé - {Credits}");
        }

        public override void OnPlayerSpawnCharacter(Player player, NetworkConnection conn, Characters character)
        {
            base.OnPlayerSpawnCharacter(player, conn, character);
            PointHelper.InitAllNPoint(player);
        }
    }

    // ======================================================================
    //  Configuration (Plugins/Bourse/config.json)
    // ======================================================================

    public class BourseConfig
    {
        /// <summary>Minutes réelles entre deux changements de prix.</summary>
        public int IntervalleMinutes = 15;
        /// <summary>Multiplie la variation réelle du jour : +1 % en bourse = +8 % en jeu.</summary>
        public double Amplification = 8;
        /// <summary>Petite variation aléatoire (± %), pour que les prix bougent même marché fermé.</summary>
        public double VariationAleatoirePourcent = 2;
        /// <summary>Limites du prix, en % du prix de base.</summary>
        public double PrixMinPourcent = 50;
        public double PrixMaxPourcent = 200;

        public static BourseConfig Load(string path)
        {
            BourseConfig config = new BourseConfig();
            try
            {
                if (File.Exists(path))
                {
                    config = JsonConvert.DeserializeObject<BourseConfig>(File.ReadAllText(path)) ?? new BourseConfig();
                }
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    File.WriteAllText(path, JsonConvert.SerializeObject(config, Formatting.Indented));
                }
            }
            catch (Exception e)
            {
                Logger.LogWarning("Bourse", $"config.json illisible, valeurs par défaut utilisées : {e.Message}");
                config = new BourseConfig();
            }

            config.IntervalleMinutes = Math.Max(1, config.IntervalleMinutes);
            config.PrixMinPourcent = Math.Max(0, config.PrixMinPourcent);
            config.PrixMaxPourcent = Math.Max(config.PrixMinPourcent, config.PrixMaxPourcent);
            return config;
        }
    }

    // ======================================================================
    //  Produit vendable
    // ======================================================================

    public class BourseProduit : ModEntity<BourseProduit>
    {
        [AutoIncrement]
        [PrimaryKey]
        public int Id { get; set; }

        public int ItemId { get; set; }
        /// <summary>Symbole Yahoo Finance suivi, ex. ZW=F (blé).</summary>
        public string Symbol { get; set; }
        public double BasePrice { get; set; }
        public double CurrentPrice { get; set; }
        public double PreviousPrice { get; set; }

        public BourseProduit() { }
    }

    // ======================================================================
    //  Marché : récupération des cours réels et calcul des prix
    // ======================================================================

    public static class BourseMarket
    {
        /// <summary>Cours proposés au staff (nom, symbole Yahoo Finance).</summary>
        public static readonly KeyValuePair<string, string>[] Symbols =
        {
            new KeyValuePair<string, string>("Blé", "ZW=F"),
            new KeyValuePair<string, string>("Maïs", "ZC=F"),
            new KeyValuePair<string, string>("Soja", "ZS=F"),
            new KeyValuePair<string, string>("Café", "KC=F"),
            new KeyValuePair<string, string>("Cacao", "CC=F"),
            new KeyValuePair<string, string>("Sucre", "SB=F"),
            new KeyValuePair<string, string>("Coton", "CT=F"),
            new KeyValuePair<string, string>("Jus d'orange", "OJ=F"),
            new KeyValuePair<string, string>("Bétail", "LE=F"),
            new KeyValuePair<string, string>("Bois", "LBR=F"),
            new KeyValuePair<string, string>("Cuivre", "HG=F"),
            new KeyValuePair<string, string>("Aluminium", "ALI=F"),
            new KeyValuePair<string, string>("Or", "GC=F"),
            new KeyValuePair<string, string>("Argent", "SI=F"),
            new KeyValuePair<string, string>("Pétrole", "CL=F"),
            new KeyValuePair<string, string>("Gaz naturel", "NG=F"),
            new KeyValuePair<string, string>("CAC 40", "^FCHI"),
            new KeyValuePair<string, string>("Bitcoin", "BTC-USD"),
        };

        /// <summary>Produits en mémoire (chargés depuis la base au démarrage).</summary>
        public static readonly List<BourseProduit> Produits = new List<BourseProduit>();
        public static DateTime NextUpdateUtc { get; private set; }

        private static readonly HttpClient Http = CreateClient();
        private static readonly Random Random = new Random();
        // Dernière variation réelle connue (en %) : conservée si l'API ne répond plus
        private static readonly ConcurrentDictionary<string, double> RealChanges = new ConcurrentDictionary<string, double>();
        private static BourseConfig _config = new BourseConfig();

        private static HttpClient CreateClient()
        {
            HttpClient client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            // Yahoo refuse les requêtes sans User-Agent de navigateur
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0");
            return client;
        }

        public static async void Start(BourseConfig config)
        {
            _config = config;
            NextUpdateUtc = NextSlot(DateTime.UtcNow, config.IntervalleMinutes);

            try
            {
                Produits.AddRange(await BourseProduit.QueryAll());
            }
            catch (Exception e)
            {
                Logger.LogError("Bourse", $"Chargement des produits impossible : {e.Message}");
            }

            // Temps réel, et non minutes du jeu. Appelé depuis OnPluginInit (thread
            // principal), la suite des await y revient aussi.
            while (true)
            {
                try
                {
                    await UpdatePrices();
                }
                catch (Exception e)
                {
                    Logger.LogError("Bourse", $"Mise à jour des prix impossible : {e.Message}");
                }

                NextUpdateUtc = NextSlot(DateTime.UtcNow, config.IntervalleMinutes);
                TimeSpan wait = NextUpdateUtc - DateTime.UtcNow;
                await Task.Delay(wait > TimeSpan.Zero ? wait : TimeSpan.Zero);
            }
        }

        /// <summary>Prochain créneau rond (ex. 10h00, 10h15, 10h30...).</summary>
        public static DateTime NextSlot(DateTime now, int minutes)
        {
            long step = TimeSpan.FromMinutes(minutes).Ticks;
            return new DateTime((now.Ticks / step + 1) * step, DateTimeKind.Utc);
        }

        public static async Task UpdatePrices()
        {
            string[] symbols = Produits.Select(p => p.Symbol).Distinct().ToArray();
            await Task.WhenAll(symbols.Select(RefreshSymbol));

            foreach (BourseProduit produit in Produits.ToList())
            {
                produit.PreviousPrice = produit.CurrentPrice;
                produit.CurrentPrice = NewPrice(produit);
            }
            foreach (BourseProduit produit in Produits.ToList())
                await produit.Save();
        }

        /// <summary>Récupère la variation réelle du jour. Renvoie false si le cours est indisponible.</summary>
        public static async Task<bool> RefreshSymbol(string symbol)
        {
            try
            {
                string url = $"https://query1.finance.yahoo.com/v8/finance/chart/{Uri.EscapeDataString(symbol)}?interval=15m&range=1d";
                using (HttpResponseMessage response = await Http.GetAsync(url))
                {
                    response.EnsureSuccessStatusCode();
                    RealChanges[symbol] = ParseChange(await response.Content.ReadAsStringAsync());
                    return true;
                }
            }
            catch (Exception e)
            {
                Logger.LogWarning("Bourse", $"Cours réel {symbol} indisponible, dernière valeur conservée : {e.Message}");
                return false;
            }
        }

        /// <summary>Variation en % entre la clôture précédente et le cours actuel.</summary>
        public static double ParseChange(string json)
        {
            JToken meta = JObject.Parse(json).SelectToken("chart.result[0].meta");
            double price = (double?)meta?["regularMarketPrice"] ?? 0;
            double previous = (double?)meta?["chartPreviousClose"] ?? 0;
            if (price <= 0 || previous <= 0) throw new InvalidDataException("réponse sans cours");
            return (price / previous - 1) * 100;
        }

        public static double NewPrice(BourseProduit produit)
        {
            RealChanges.TryGetValue(produit.Symbol, out double change);
            double noise = (Random.NextDouble() * 2 - 1) * _config.VariationAleatoirePourcent;
            return ComputePrice(produit.BasePrice, change, noise, _config);
        }

        public static double ComputePrice(double basePrice, double realChange, double noise, BourseConfig config)
        {
            double percent = 100 + realChange * config.Amplification + noise;
            percent = Math.Max(config.PrixMinPourcent, Math.Min(config.PrixMaxPourcent, percent));
            return Math.Max(0.01, Math.Round(basePrice * percent / 100, 2));
        }

        /// <summary>Variation réelle du jour, ou null si aucun cours n'a encore été reçu.</summary>
        public static double? GetRealChange(string symbol)
        {
            return RealChanges.TryGetValue(symbol, out double change) ? change : (double?)null;
        }

        public static string GetSymbolName(string symbol)
        {
            string name = Symbols.FirstOrDefault(s => s.Value == symbol).Key;
            return name != null ? $"{name} ({symbol})" : symbol;
        }
    }

    // ======================================================================
    //  Point de vente
    // ======================================================================

    /// <summary>
    /// Modèle de point de vente. Tous les points partagent la même liste de produits
    /// et les mêmes prix.
    /// </summary>
    public class BoursePattern : ModEntity<BoursePattern>, PatternData
    {
        [AutoIncrement]
        [PrimaryKey]
        public int Id { get; set; }

        public string PatternName { get; set; }

        [Ignore]
        public string TypeName { get; set; } = nameof(BoursePattern);

        [Ignore]
        public ModKit.ModKit Context { get; set; }

        public BoursePattern() { }

        public BoursePattern(bool isCreated)
        {
            TypeName = nameof(BoursePattern);
        }

        // ------------------------------------------------------------------
        //  Côté joueur : cours et vente
        // ------------------------------------------------------------------

        public void OnPlayerTrigger(Player player)
        {
            OpenMarket(player);
        }

        private void OpenMarket(Player player)
        {
            Dictionary<int, int> inventory = InventoryUtils.ReturnPlayerInventory(player);
            int minutes = Math.Max(1, (int)Math.Ceiling((BourseMarket.NextUpdateUtc - DateTime.UtcNow).TotalMinutes));

            Panel panel = Context.PanelHelper.Create($"{PatternName ?? "Bourse"} - nouveaux prix dans {minutes} min", UIPanel.PanelType.TabPrice, player, () => OpenMarket(player));

            if (BourseMarket.Produits.Count == 0)
            {
                panel.AddTabLine("Aucun produit coté pour le moment", _ => { });
            }
            foreach (BourseProduit produit in BourseMarket.Produits)
            {
                inventory.TryGetValue(produit.ItemId, out int owned);
                panel.AddTabLine($"{GetItemName(player, produit.ItemId)} (x{owned})",
                    $"{Money(produit.CurrentPrice)} {Trend(produit)}",
                    ItemUtils.GetIconIdByItemId(produit.ItemId),
                    _ => AskSell(player, produit));
            }

            if (BourseMarket.Produits.Count > 0)
                panel.NextButton("Vendre", () => panel.SelectTab());
            panel.NextButton("Infos", () => ShowInfos(player));
            panel.CloseButton();
            panel.Display();
        }

        private void ShowInfos(Player player)
        {
            Panel panel = Context.PanelHelper.Create("Bourse - Infos", UIPanel.PanelType.Text, player, () => ShowInfos(player));
            panel.TextLines.Add("Les prix suivent les vrais cours de la bourse et changent régulièrement.");
            panel.TextLines.Add("Vendez au bon moment !");
            panel.TextLines.Add(BoursePlugin.Credits);
            panel.PreviousButton();
            panel.CloseButton();
            panel.Display();
        }

        private void AskSell(Player player, BourseProduit produit)
        {
            string itemName = GetItemName(player, produit.ItemId);
            int owned = CountItem(player, produit.ItemId);
            double shownPrice = produit.CurrentPrice;
            double? change = BourseMarket.GetRealChange(produit.Symbol);

            Panel panel = Context.PanelHelper.Create($"Vendre : {itemName}", UIPanel.PanelType.Input, player, () => AskSell(player, produit));
            panel.TextLines.Add($"Prix unitaire : {Money(shownPrice)} {Trend(produit)}");
            panel.TextLines.Add($"Cours réel suivi : {BourseMarket.GetSymbolName(produit.Symbol)} {(change.HasValue ? Percent(change.Value) + " aujourd'hui" : "(indisponible)")}");
            panel.TextLines.Add($"Vous en avez {owned}, soit {Money(owned * shownPrice)}.");
            panel.SetInputPlaceholder("Quantité à vendre");

            panel.PreviousButtonWithAction("Vendre", () =>
            {
                if (!int.TryParse(panel.inputText, out int quantity) || quantity <= 0)
                {
                    player.Notify("Bourse", "Veuillez saisir une quantité valide.", NotificationManager.Type.Error, 5f);
                    return Task.FromResult(false);
                }
                return Task.FromResult(Sell(player, produit, itemName, quantity, shownPrice));
            });
            panel.PreviousButtonWithAction("Tout vendre", () =>
                Task.FromResult(Sell(player, produit, itemName, CountItem(player, produit.ItemId), shownPrice)));
            panel.PreviousButton();
            panel.CloseButton();
            panel.Display();
        }

        // Synchrone : aucun changement de prix ou d'inventaire possible entre la vérification et le paiement
        private static bool Sell(Player player, BourseProduit produit, string itemName, int quantity, double shownPrice)
        {
            // Renvoie true : retour à la liste, qui affiche les prix à jour
            if (!BourseMarket.Produits.Contains(produit) || produit.CurrentPrice != shownPrice)
            {
                player.Notify("Bourse", "Le cours vient de changer, vérifiez le nouveau prix.", NotificationManager.Type.Warning, 5f);
                return true;
            }
            if (quantity <= 0 || !InventoryUtils.CheckInventoryContainsItem(player, produit.ItemId, quantity))
            {
                player.Notify("Bourse", "Vous n'avez pas autant d'objets.", NotificationManager.Type.Error, 5f);
                return false;
            }
            if (!player.CanAddMoney(Math.Round(quantity * shownPrice, 2)))
            {
                player.Notify("Bourse", "Vous ne pouvez pas recevoir cette somme.", NotificationManager.Type.Error, 5f);
                return false;
            }

            int removed = InventoryUtils.RemoveFromInventory(player, produit.ItemId, quantity);
            if (removed <= 0)
            {
                player.Notify("Bourse", "Impossible de vendre cet objet.", NotificationManager.Type.Error, 5f);
                return false;
            }

            double total = Math.Round(removed * shownPrice, 2);
            player.AddMoney(total, "Bourse");
            player.Notify("Bourse", $"Vous avez vendu {removed} {itemName} pour {Money(total)}.", NotificationManager.Type.Success, 5f);
            return true;
        }

        private static int CountItem(Player player, int itemId)
        {
            return InventoryUtils.ReturnPlayerInventory(player).TryGetValue(itemId, out int quantity) ? quantity : 0;
        }

        private static string GetItemName(Player player, int itemId)
        {
            Item item = ItemUtils.GetItemById(itemId);
            return item != null ? player.NewTranslate("Items", item.itemName) : $"Objet #{itemId}";
        }

        private static string Money(double amount) => amount.ToString("0.00", CultureInfo.InvariantCulture) + " €";

        private static string Percent(double value) => value.ToString("+0.00;-0.00;0.00", CultureInfo.InvariantCulture) + " %";

        /// <summary>Variation depuis le prix précédent, en vert ou en rouge.</summary>
        private static string Trend(BourseProduit produit)
        {
            if (produit.PreviousPrice <= 0 || produit.PreviousPrice == produit.CurrentPrice) return "(=)";
            double change = (produit.CurrentPrice / produit.PreviousPrice - 1) * 100;
            return $"<color={(change > 0 ? "#3CC13B" : "#E0383E")}>{Percent(change)}</color>";
        }

        private static bool TryParsePrice(string text, out double price)
        {
            return double.TryParse(text?.Trim().Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out price)
                && price >= 0.01 && price <= 1000000;
        }

        // ------------------------------------------------------------------
        //  Côté staff : produits cotés
        // ------------------------------------------------------------------

        private void ManageProducts(Player player)
        {
            string action = "";
            Panel panel = Context.PanelHelper.Create("Bourse - Produits", UIPanel.PanelType.TabPrice, player, () => ManageProducts(player));

            if (BourseMarket.Produits.Count == 0)
            {
                panel.AddTabLine("Aucun produit, ajoutez-en un", _ => { });
            }
            foreach (BourseProduit produit in BourseMarket.Produits)
            {
                panel.AddTabLine($"{GetItemName(player, produit.ItemId)} - {BourseMarket.GetSymbolName(produit.Symbol)}",
                    $"base {Money(produit.BasePrice)}", ItemUtils.GetIconIdByItemId(produit.ItemId), async _ =>
                {
                    if (action == "price")
                    {
                        AskBasePrice(player, produit.ItemId, produit.Symbol);
                    }
                    else if (action == "symbol")
                    {
                        ChooseSymbol(player, produit.ItemId);
                    }
                    else if (action == "delete")
                    {
                        if (await produit.Delete())
                        {
                            BourseMarket.Produits.Remove(produit);
                            player.Notify("Bourse", "Produit retiré de la bourse.", NotificationManager.Type.Success, 5f);
                        }
                        else
                            player.Notify("Bourse", "Erreur lors de la suppression.", NotificationManager.Type.Error, 5f);
                        panel.Refresh();
                    }
                });
            }

            panel.NextButton("Ajouter", () => AddProduct(player));
            if (BourseMarket.Produits.Count > 0)
            {
                panel.NextButton("Prix", () => { action = "price"; panel.SelectTab(); });
                panel.NextButton("Cours suivi", () => { action = "symbol"; panel.SelectTab(); });
                panel.AddButton(Color("Retirer", Colors.Error), _ => { action = "delete"; panel.SelectTab(); });
            }
            panel.PreviousButton();
            panel.CloseButton();
            panel.Display();
        }

        /// <summary>Étape 1 : choisir l'objet dans son inventaire, ou par ID.</summary>
        private void AddProduct(Player player)
        {
            List<int> itemIds = InventoryUtils.ReturnPlayerInventory(player).Keys
                .Where(id => BourseMarket.Produits.All(p => p.ItemId != id)).ToList();

            Panel panel = Context.PanelHelper.Create("Bourse - Ajouter un objet de votre inventaire", UIPanel.PanelType.TabPrice, player, () => AddProduct(player));

            if (itemIds.Count == 0)
            {
                panel.AddTabLine("Aucun objet à ajouter dans votre inventaire", _ => { });
            }
            foreach (int itemId in itemIds)
            {
                panel.AddTabLine(GetItemName(player, itemId), $"ID {itemId}", ItemUtils.GetIconIdByItemId(itemId),
                    _ => ChooseSymbol(player, itemId));
            }

            if (itemIds.Count > 0)
                panel.NextButton("Choisir", () => panel.SelectTab());
            panel.NextButton("Par ID", () => AskItemId(player));
            panel.PreviousButton();
            panel.CloseButton();
            panel.Display();
        }

        private void AskItemId(Player player)
        {
            Panel panel = Context.PanelHelper.Create("Bourse - ID de l'objet", UIPanel.PanelType.Input, player, () => AskItemId(player));
            panel.TextLines.Add("Saisissez l'ID de l'objet à coter");
            panel.SetInputPlaceholder("ID");
            panel.AddButton("Suivant", ui =>
            {
                if (!int.TryParse(panel.inputText, out int itemId) || ItemUtils.GetItemById(itemId) == null)
                    player.Notify("Bourse", "Cet objet n'existe pas.", NotificationManager.Type.Error, 5f);
                else if (BourseMarket.Produits.Any(p => p.ItemId == itemId))
                    player.Notify("Bourse", "Cet objet est déjà coté.", NotificationManager.Type.Error, 5f);
                else
                {
                    player.ClosePanel(ui);
                    ChooseSymbol(player, itemId);
                }
            });
            panel.PreviousButton();
            panel.CloseButton();
            panel.Display();
        }

        /// <summary>Étape 2 : choisir le cours réel suivi par l'objet.</summary>
        private void ChooseSymbol(Player player, int itemId)
        {
            Panel panel = Context.PanelHelper.Create($"Cours suivi par {GetItemName(player, itemId)}", UIPanel.PanelType.Tab, player, () => ChooseSymbol(player, itemId));
            foreach (KeyValuePair<string, string> symbol in BourseMarket.Symbols)
                panel.AddTabLine($"{symbol.Key} ({symbol.Value})", _ => AskBasePrice(player, itemId, symbol.Value));

            panel.NextButton("Choisir", () => panel.SelectTab());
            panel.NextButton("Autre", () => AskSymbol(player, itemId));
            panel.PreviousButton();
            panel.CloseButton();
            panel.Display();
        }

        private void AskSymbol(Player player, int itemId)
        {
            Panel panel = Context.PanelHelper.Create("Bourse - Autre cours", UIPanel.PanelType.Input, player, () => AskSymbol(player, itemId));
            panel.TextLines.Add("Symbole du site finance.yahoo.com (ex. MC.PA pour LVMH)");
            panel.SetInputPlaceholder("MC.PA");
            panel.AddButton("Suivant", async ui =>
            {
                string symbol = panel.inputText?.Trim().ToUpperInvariant();
                if (!string.IsNullOrEmpty(symbol) && await BourseMarket.RefreshSymbol(symbol))
                {
                    player.ClosePanel(ui);
                    AskBasePrice(player, itemId, symbol);
                }
                else
                    player.Notify("Bourse", "Cours introuvable.", NotificationManager.Type.Error, 5f);
            });
            panel.PreviousButton();
            panel.CloseButton();
            panel.Display();
        }

        /// <summary>Étape 3 : prix de base, puis création ou mise à jour du produit.</summary>
        private void AskBasePrice(Player player, int itemId, string symbol)
        {
            BourseProduit existing = BourseMarket.Produits.FirstOrDefault(p => p.ItemId == itemId);

            Panel panel = Context.PanelHelper.Create($"Prix de base : {GetItemName(player, itemId)}", UIPanel.PanelType.Input, player, () => AskBasePrice(player, itemId, symbol));
            panel.TextLines.Add($"Cours suivi : {BourseMarket.GetSymbolName(symbol)}");
            panel.TextLines.Add("Prix unitaire moyen en €, autour duquel le prix va varier");
            panel.SetInputPlaceholder(existing != null ? existing.BasePrice.ToString(CultureInfo.InvariantCulture) : "10");

            panel.AddButton("Valider", async ui =>
            {
                if (!TryParsePrice(panel.inputText, out double price))
                {
                    player.Notify("Bourse", "Veuillez saisir un prix valide.", NotificationManager.Type.Error, 5f);
                    return;
                }

                player.ClosePanel(ui);
                await BourseMarket.RefreshSymbol(symbol);

                // Relu après l'attente : un autre staff a pu ajouter le même objet
                BourseProduit produit = BourseMarket.Produits.FirstOrDefault(p => p.ItemId == itemId);
                if (produit == null)
                {
                    produit = new BourseProduit { ItemId = itemId };
                    BourseMarket.Produits.Add(produit);
                }
                produit.Symbol = symbol;
                produit.BasePrice = price;
                produit.PreviousPrice = 0;
                produit.CurrentPrice = BourseMarket.NewPrice(produit);

                if (await produit.Save())
                    player.Notify("Bourse", $"{GetItemName(player, itemId)} est coté à {Money(produit.CurrentPrice)}.", NotificationManager.Type.Success, 5f);
                else
                    player.Notify("Bourse", "Erreur lors de l'enregistrement.", NotificationManager.Type.Error, 5f);
                CreateOrGenerate(player);
            });
            panel.PreviousButton();
            panel.CloseButton();
            panel.Display();
        }

        // ------------------------------------------------------------------
        //  Côté staff : gestion des modèles et des points (AAMenu / /bourse)
        // ------------------------------------------------------------------

        public async Task SetProperties(int id)
        {
            BoursePattern result = await Query(id);
            Id = id;
            TypeName = nameof(BoursePattern);
            PatternName = result?.PatternName;
        }

        /// <summary>Menu principal staff : choisir un modèle et placer un point de vente à sa position.</summary>
        public async void CreateOrGenerate(Player player)
        {
            if (!player.IsAdmin) return;

            List<BoursePattern> patterns = await QueryAll();

            Panel panel = Context.PanelHelper.Create("Bourse - Placer un point de vente", UIPanel.PanelType.Tab, player, () => CreateOrGenerate(player));

            if (patterns.Count == 0)
            {
                panel.AddTabLine("Aucun modèle, créez-en un", _ => { });
            }
            foreach (BoursePattern pattern in patterns)
            {
                panel.AddTabLine($"[{pattern.Id}] {pattern.PatternName}", async _ =>
                {
                    pattern.TypeName = nameof(BoursePattern);
                    pattern.Context = Context;
                    if (await Context.PointHelper.CreateNPoint(player, pattern))
                        player.Notify("Bourse", $"Point de vente « {pattern.PatternName} » placé à votre position.", NotificationManager.Type.Success, 5f);
                    else
                        player.Notify("Bourse", "Erreur lors de la création du point.", NotificationManager.Type.Error, 5f);
                });
            }

            if (patterns.Count > 0)
                panel.NextButton("Placer ici", () => panel.SelectTab());
            panel.NextButton("Produits", () => ManageProducts(player));
            panel.NextButton("Nouveau modèle", () => SetPatternData(player));
            panel.NextButton("Modèles", async () => await GetPatternData(player, true));
            panel.NextButton("Points", async () => await GetNPoints(player));
            panel.CloseButton();
            panel.Display();
        }

        /// <summary>Création d'un nouveau modèle de point de vente.</summary>
        public void SetPatternData(Player player)
        {
            Panel panel = Context.PanelHelper.Create("Bourse - Nouveau modèle", UIPanel.PanelType.Input, player, () => SetPatternData(player));
            panel.TextLines.Add("Nom du point de vente (affiché aux joueurs)");
            panel.SetInputPlaceholder("Bourse");

            panel.PreviousButtonWithAction("Créer", async () =>
            {
                string name = panel.inputText?.Trim();
                if (string.IsNullOrEmpty(name))
                {
                    player.Notify("Bourse", "Le nom ne peut pas être vide.", NotificationManager.Type.Error, 5f);
                    return false;
                }

                BoursePattern pattern = new BoursePattern(false) { PatternName = name };
                if (!await pattern.Save())
                {
                    player.Notify("Bourse", "Erreur lors de l'enregistrement.", NotificationManager.Type.Error, 5f);
                    return false;
                }

                player.Notify("Bourse", $"Modèle « {name} » créé. Choisissez-le puis « Placer ici ».", NotificationManager.Type.Success, 5f);
                return true;
            });
            panel.PreviousButton();
            panel.CloseButton();
            panel.Display();
        }

        /// <summary>Liste des modèles : renommer ou supprimer (avec tous ses points).</summary>
        public async Task GetPatternData(Player player, bool forEdit)
        {
            List<BoursePattern> patterns = await QueryAll();
            string action = "";

            Panel panel = Context.PanelHelper.Create("Bourse - Modèles", UIPanel.PanelType.Tab, player, async () => await GetPatternData(player, forEdit));

            if (patterns.Count == 0)
            {
                panel.AddTabLine("Aucun modèle", _ => { });
            }
            foreach (BoursePattern pattern in patterns)
            {
                panel.AddTabLine($"[{pattern.Id}] {pattern.PatternName}", async _ =>
                {
                    pattern.TypeName = nameof(BoursePattern);
                    pattern.Context = Context;

                    if (action == "rename")
                    {
                        RenamePattern(player, pattern);
                    }
                    else if (action == "delete")
                    {
                        await Context.PointHelper.DeleteNPointsByPattern(player, pattern);
                        if (await pattern.Delete())
                            player.Notify("Bourse", $"Modèle « {pattern.PatternName} » et ses points de vente supprimés.", NotificationManager.Type.Success, 5f);
                        else
                            player.Notify("Bourse", "Erreur lors de la suppression.", NotificationManager.Type.Error, 5f);
                        panel.Refresh();
                    }
                });
            }

            if (patterns.Count > 0 && forEdit)
            {
                panel.NextButton("Renommer", () => { action = "rename"; panel.SelectTab(); });
                panel.AddButton(Color("Supprimer", Colors.Error), _ => { action = "delete"; panel.SelectTab(); });
            }
            panel.PreviousButton();
            panel.CloseButton();
            panel.Display();
        }

        private void RenamePattern(Player player, BoursePattern pattern)
        {
            Panel panel = Context.PanelHelper.Create("Bourse - Renommer", UIPanel.PanelType.Input, player, () => RenamePattern(player, pattern));
            panel.TextLines.Add($"Nouveau nom pour « {pattern.PatternName} »");
            panel.SetInputPlaceholder(pattern.PatternName ?? "Bourse");

            panel.PreviousButtonWithAction("Valider", async () =>
            {
                string name = panel.inputText?.Trim();
                if (string.IsNullOrEmpty(name)) return false;
                pattern.PatternName = name;
                return await pattern.Save();
            });
            panel.PreviousButton();
            panel.CloseButton();
            panel.Display();
        }

        /// <summary>Liste de tous les points de vente placés : se téléporter, déplacer ou supprimer.</summary>
        public async Task GetNPoints(Player player)
        {
            List<NPoint> points = await ModEntity<NPoint>.Query(p => p.TypeName == nameof(BoursePattern));
            Dictionary<int, string> names = (await QueryAll()).ToDictionary(p => p.Id, p => p.PatternName);
            string action = "";

            Panel panel = Context.PanelHelper.Create("Bourse - Points placés", UIPanel.PanelType.Tab, player, async () => await GetNPoints(player));

            if (points.Count == 0)
            {
                panel.AddTabLine("Aucun point de vente placé", _ => { });
            }
            foreach (NPoint point in points)
            {
                string name = names.TryGetValue(point.PatternId, out string n) ? n : "?";
                panel.AddTabLine($"Point #{point.Id} - {name}", async _ =>
                {
                    switch (action)
                    {
                        case "tp":
                            Context.PointHelper.PlayerSetPositionToNPoint(player, point);
                            break;
                        case "move":
                            if (await Context.PointHelper.SetNPointPosition(player, point))
                                player.Notify("Bourse", "Point de vente déplacé à votre position.", NotificationManager.Type.Success, 5f);
                            break;
                        case "delete":
                            await Context.PointHelper.DeleteNPoint(point);
                            player.Notify("Bourse", $"Point de vente #{point.Id} supprimé.", NotificationManager.Type.Success, 5f);
                            panel.Refresh();
                            break;
                    }
                });
            }

            if (points.Count > 0)
            {
                panel.AddButton("Se téléporter", _ => { action = "tp"; panel.SelectTab(); });
                panel.AddButton("Déplacer ici", _ => { action = "move"; panel.SelectTab(); });
                panel.AddButton(Color("Supprimer", Colors.Error), _ => { action = "delete"; panel.SelectTab(); });
            }
            panel.PreviousButton();
            panel.CloseButton();
            panel.Display();
        }
    }
}
