using System.Collections.Generic;
using Meitou.Data;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Items;
using Meitou.Simulation.Population;
using Meitou.Simulation.Trading;

namespace AshenRiders;

internal static class Trade
{
    internal static void Install(ModContext c) =>
        c.AddSystem("saddlery", context => new Stock(context.Data), SystemAnchor.End);

    // Per thousand, in the order of the two tables in §4.2.
    readonly record struct Rates(int Travel, int Large, int Combat,
        int TravelPlan, int LargePlan, int CombatPlan);

    const string Hive = "18000-gamedata.base";
    // Stable town IDs, independent of translations and the shopkeeper's faction.
    // The current town owner still determines the rates, including after a takeover.
    static bool MarketTown(string id) => id is
        "18925-Newwworld.mod" or "12628-Newwworld.mod" or "18021-Newwworld.mod" or // Stack, Blister Hill, Bad Teeth
        "1076-gamedata.base" or "1074-gamedata.base" or // Bark, Heng
        "55651-rebirth.mod" or "2601-gamedata.base" or "1078-gamedata.base" or // Sho-Battai, Stoat, Heft
        "962-gamedata.base" or "33-gamedata.quack" or "1364-gamedata.base" or // Brink, Catun, Clownsteady
        "51402-rebirth.mod" or "55661-rebirth.mod" or // Drifter's Last, Trader's Edge
        "49386-rebirth.mod" or "55656-rebirth.mod" or "1082-gamedata.base" or // World's End, Black Scratch, Flats Lagoon
        "18022-Newwworld.mod"; // Mongrel
    static Rates RatesFor(string owner) => owner switch
    {
        "1083-gamedata.base"      => new(350,   0, 100, 175,  50, 50), // Holy Nation
        "defaultEmpireFactionSID" => new(350,   0, 100, 175,  75, 50), // United Cities
        "1233-gamedata.base"      => new(400, 100, 150, 200, 100, 75), // Tech Hunters
        "1088-gamedata.base"      => new(500,   0, 150, 250, 125, 75), // Traders Guild
        "18891-rebirth.mod"       => new(250,   0,  50, 125,  50, 25), // Mongrel
        Hive                      => new(250,   0,   0, 125,  50,  0),
        _                         => default
    };

    // Layout keys survive localisation. A sign alone can be misleading:
    // hat shops use Armor Sign, and travel/repair stores use Tech Signs.
    static bool Vendor(GameRecord shop, string id)
    {
        foreach (var link in shop.GetReferences("vendors"))
            if (link.TargetStringId == id) return true;
        return false;
    }

    sealed class Stock(PopulationData data) : ITickSystem, IStockFillFilter, ITradePriceFilter
    {
        public long Price(World world, in TradeDeal deal, long price)
        {
            if (!deal.Sell || price <= 0 ||
                !(Saddle.IsSaddle(deal.Record) || BridleItem.IsControl(deal.Record))) return price;
            // Scale the local 70% gear offer to 15%, retaining vendor modifiers.
            return System.Math.Max(1L, price * 3 / 14);
        }

        public void Filter(World world, in StockFill fill, List<ItemInstance> units)
        {
            if (fill.Home || (uint)fill.Town >= (uint)data.Sites.Count ||
                string.IsNullOrEmpty(fill.Template) || data.Db.Find(fill.Template) is not {} shop ||
                !shop.GetBool("is trader", false)) return;

            var owner = data.FactionId(data.FactionOfSite(fill.Town));
            if (owner == "11624-Dialogue (10).mod") return; // Shek towns, even foreign traders
            var town = data.Sites[fill.Town].Record.Id;
            bool scrap = town == "56153-rebirth.mod" && fill.Template == "56154-rebirth.mod";
            bool library = town == "55656-rebirth.mod" && fill.Template == "56146-rebirth.mod";
            // Western Hive queen's settlement only. Village templates also
            // occur on modded sites, so never allow by faction alone.
            if (owner == Hive ? town != "96293-Dialogue.mod" : !scrap && !library && !MarketTown(town)) return;
            var rates = scrap ? new Rates(150, 75, 150, 150, 150, 150) :
                library ? new Rates(0, 0, 0, 200, 200, 200) : RatesFor(owner);
            if (rates == default) return;

            var sign = shop.GetString("layout exterior", "");
            bool travel = scrap || library || (owner == Hive ? Vendor(shop, "43323-rebirth.mod") :
                sign == "Travel Sign" || sign == "Tech Signs" && Vendor(shop, "50386-rebirth.mod"));
            bool armour = scrap || library || sign == "armor" ||
                sign is "Armor Sign" or "Armour Sign" &&
                (shop.GetString("layout interior", "") is "Armor Shop" or "Armory" ||
                    Vendor(shop, "2248-gamedata.base") || Vendor(shop, "1533851-rebirth.mod"));
            if (!travel && !armour) return;

            // Separate deterministic rolls for each record, without advancing the
            // game's generator or depending on the order of other mods' goods.
            ulong key = ((ulong)(uint)fill.Town << 32) | (uint)fill.Squad;
            ulong seed = Rng.Hash(world.Seed ^ Rng.StableHash("AshenRiders.Trade"),
                key, RngPurpose.Trade, (ulong)fill.Tick);
            bool Won(int id, int chance) => chance > 0 && Rng.Int(Rng.Mix(seed ^ (uint)id), 1000) < chance;
            void Add(int id)
            {
                // ItemFactory resolves research records to native readable blueprints.
                if (data.Items.Create($"{id}-AshenRiders.mod", 1, 0) is {} item)
                    units.Add(item);
            }
            void Offer(int id, int chance)
            {
                if (Won(id, chance)) Add(id);
            }

            if (travel)
            {
                bool regular = Won(2, rates.Travel), large = Won(7, rates.Large);
                if (regular) Add(2);
                if (large) Add(7);
                if (!scrap && regular != large && Won(0, 500)) Add(regular ? 2 : 7);
                Offer(110, rates.TravelPlan);
                Offer(111, rates.LargePlan);
                // Ready-made dog, bull and garru bridles share the travel rate.
                Offer(19, rates.Travel);
                Offer(20, rates.Travel);
                Offer(21, rates.Travel);
            }
            if (armour)
            {
                Offer(4, rates.Combat);
                Offer(112, rates.CombatPlan);
            }
        }
    }
}
