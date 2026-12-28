using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Simulation;
using Meitou.Simulation.Items;

namespace AshenRiders;

internal static class Feed
{
    // Match race records, never translated names, meshes or an inferred animal family.
    internal static bool Grazes(string race)=>race is
        "3985-gamedata.base" or "43947-rebirth.mod" or "3998-gamedata.base" or // bulls, garru
        "3992-gamedata.base" or "3987-gamedata.base" or "3966-gamedata.base" or // goat, turtle, leviathan
        "42068-small_changes_otto.mod" or // cage beast
        "44910-rebirth.mod" or "42071-small_changes_otto.mod"; // river and swamp raptors

    internal static bool Hunts(string race)=>race is
        "3976-gamedata.base" or "66294-Newwworld.mod" or "2860-gamedata.base" or // bonedog, wolf, beak thing
        "43870-rebirth.mod" or "50641-rebirth.mod" or "56088-rebirth.mod" or // spiders, skimmer
        "97570-Newwworld.mod" or "56089-Newwworld.mod" or // land bat, crab
        "43898-rebirth.mod" or "55668-rebirth.mod" or // gorillo, black gorillo
        "102-Symbiosis.mod" or "104-Symbiosis.mod"; // mountain dog, horse dog

    static int Nutrition(string item)=>item switch
    {
        "1913-gamedata.base"=>12, // wheatstraw
        "42309-changes_otto.mod"=>10, // greenfruit
        "42304-changes_otto.mod"=>8, // cactus
        "42178-rebirth.mod" or "1965-gamedata.base"=>4, // cotton or hemp
        _=>0
    };

    static bool PlayerAnimal(CharacterCold c)=>c is {IsPlayer:true,Animal:not null,Race:{IsRobot:false}};

    // Keep the game's hunger, sharing, distance and inventory checks. Only replace
    // the choice within a grid already offered to this particular animal.
    [HarmonyPatch]
    static class PreferFeed
    {
        static readonly MethodInfo Original=AccessTools.Method(typeof(FeedSystem),"Best",
            new[]{typeof(List<ItemInstance>),typeof(RaceData),typeof(bool),typeof(bool)});
        static readonly Func<List<ItemInstance>,RaceData,bool,bool,ItemInstance> Best=
            Original.CreateDelegate<Func<List<ItemInstance>,RaceData,bool,bool,ItemInstance>>();

        static IEnumerable<MethodBase> TargetMethods()
        {
            foreach(var name in new[]{"Look","FromMates","StoreBite","CarriesFood"})
                yield return AccessTools.Method(typeof(FeedSystem),name);
        }

        static CharacterCold Eater(World world,int slot)=>world.Characters.Cold(slot);

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions,MethodBase original)
        {
            int index=Array.FindIndex(original.GetParameters(),p=>p.ParameterType==typeof(CharacterCold));
            int offset=original.IsStatic?0:1;
            foreach(var op in instructions)
            {
                if(!op.Calls(Original)) {yield return op; continue;}
                yield return CodeInstruction.LoadArgument(offset+Math.Max(index,0)).MoveLabelsFrom(op);
                if(index<0)
                {
                    yield return CodeInstruction.LoadArgument(offset+1);
                    yield return CodeInstruction.Call(typeof(PreferFeed),nameof(Eater));
                }
                yield return CodeInstruction.Call(typeof(PreferFeed),nameof(Choose));
            }
        }

        static ItemInstance Choose(List<ItemInstance> items,RaceData race,bool animal,bool ownerDead,CharacterCold eater)
        {
            if(PlayerAnimal(eater))
            {
                bool crops=Grazes(race.StringId) && Settings.Current.Get("Herbivores")!=0;
                bool meat=Hunts(race.StringId) && Settings.Current.Get("Carnivores")!=0;
                if(crops || meat)
                    foreach(var item in items)
                    {
                        if(item.Quantity<=0 || (item.Death && !ownerDead)) continue;
                        if(crops && Nutrition(item.Record)>0) return item;
                        if(meat && item.Charges>0 && item.ItemFunction is 3 or 15 &&
                           item.Record is "42243-rebirth.mod" or "50567-rebirth.mod" or "42334-changes_otto.mod")
                            return item;
                    }
            }
            return Best(items,race,animal,ownerDead);
        }
    }

    // One crop is one bite. Let Eat remove the unit and emit its normal effects.
    // Restore the stack's original crafting state even if the meal throws.
    [HarmonyPatch(typeof(FeedSystem),"Eat")]
    static class CropBite
    {
        static void Prefix(World world,int slot,ItemInstance item,out float? __state)
        {
            __state=null;
            int units=Nutrition(item.Record);
            if(units==0 || Settings.Current.Get("Herbivores")==0) return;
            var eater=world.Characters.Cold(slot);
            if(!PlayerAnimal(eater) || !Grazes(eater.Race.StringId)) return;
            __state=item.Charges;
            item.Charges=units;
        }
        static void Finalizer(ItemInstance item,float? __state)
        {
            if(__state.HasValue) item.Charges=__state.Value;
        }
    }
}
