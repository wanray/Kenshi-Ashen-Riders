using System;
using System.Numerics;
using HarmonyLib;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Simulation;
using Meitou.Simulation.Items;
using Meitou.Simulation.Player;

namespace AshenRiders;

internal static class SaddleAge
{
    // Body size, not the saddle's capacity. Beak things use the larger saddle.
    internal static bool Blocked(CharacterCold beast,string record) =>
        Saddle.IsSaddle(record) && beast?.Animal!=null &&
        beast.Race?.StringId is "3985-gamedata.base" or "43947-rebirth.mod" or "3998-gamedata.base"
            or "56089-Newwworld.mod" or "104-Symbiosis.mod" or "2860-gamedata.base" &&
        AnimalData.AgeWord(beast.Age)=="Pup";

    // TryWearBag, automatic purchases, quick moves and inventory transfers.
    [HarmonyPatch(typeof(InventoryCommands),"WearableBy")]
    static class Wear
    {
        static void Postfix(ItemInstance item,CharacterCold wearer,string section,ref bool __result)
        {
            if(__result && section=="backpack_attach" && Blocked(wearer,item.Record)) __result=false;
        }
    }

    // Dragging a held item (including a swap) has its own slot validation.
    [HarmonyPatch(typeof(InventoryCommands),nameof(InventoryCommands.SectionClosedFor))]
    static class Slot
    {
        static void Postfix(CharacterCold wearer,string section,ItemInstance item,ref bool __result)
        {
            if(!__result && section=="backpack_attach" && Blocked(wearer,item?.Record)) __result=true;
        }
    }

    // Cancelling a drag from an old save bypasses normal wear checks.
    // Let ReturnHeldItem use its usual inventory/ground fallback.
    [HarmonyPatch("Meitou.Simulation.Player.HeldItems","BackInPlace")]
    static class Return
    {
        static bool Prefix(HeldItem held,ItemInstance item,CharacterCold owner,ref bool __result)
        {
            if(held.Section!="backpack_attach" || !Blocked(owner,item.Record)) return true;
            __result=false;
            return false;
        }
    }

    internal static void Restore(World w)
    {
        var table=w.Characters;
        for(int i=0;i<table.HighWater;i++)
        {
            if(!table.Next[i].Alive || table.Cold(i) is not {Animal:not null,Inventory.Backpack:{} pack} beast ||
               !Blocked(beast,pack.Record)) continue;

            var body=table.Next[i];
            var side=new Vector3(MathF.Cos(body.Yaw),0,-MathF.Sin(body.Yaw));
            var position=body.Position+side*Math.Clamp(beast.FootprintRadius+2,4,12);
            // Place the original bag with its contents intact. Drop would evict
            // unrelated ground items if the world's loose-item limit is full.
            w.GroundItems.Place(pack,position,body.Yaw,null,pack.Mark.Faction,null);
            beast.Inventory.Items.Remove(pack);
            pack.Section="main";
            if(w.SystemOf<PlayerSystem>() is {} player &&
               AccessTools.Field(typeof(PlayerSystem),"_assembly").GetValue(player) is {} assembly)
                AccessTools.Method(assembly.GetType(),"RefreshEquipment").Invoke(assembly,new object[]{beast});
        }
    }
}
