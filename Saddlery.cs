using System;
using HarmonyLib;
using Meitou.Data;
using Meitou.Data.Gameplay.Construction;
using Meitou.Modding;

namespace AshenRiders;

internal static class Saddlery
{
    // Meitou normally caps the number of ingredient sections at two.
    // The combat saddle uses four different materials.
    internal static void Install(ModContext c)
    {
        var original=AccessTools.Method(typeof(CraftBench),"InputSections");
        var postfix=AccessTools.Method(typeof(Saddlery),nameof(Sections));
        if(original==null || postfix==null) throw new MissingMethodException("Saddlery input sections");
        c.Harmony.Patch(original,postfix:new HarmonyMethod(postfix));
        c.Harmony.Patch(AccessTools.Method(typeof(CraftBench),"Recipe"),
            postfix:new HarmonyMethod(typeof(Saddlery),nameof(Duration)));
    }

    // Meitou 0.53 returns a fixed four hours for CraftKind.Backpack.
    // Keep the stock input calculation and any other workshop's recipes.
    static void Duration(GameDatabase __0, CraftOption __2, ref CraftRecipe __result)
    {
        if(__result==null || __2.Kind!=CraftKind.Backpack ||
            __2.Item is not (Saddle.Travel or Saddle.LargeTravel or Saddle.Combat))return;
        if(__0.Find(__2.Item)?.GetInt("production time",0) is int hours && hours>0)
            __result=__result with { Hours=hours };
    }

    static void Sections(GameRecord __1, ref (bool,int,int,int) __result)
    {
        if(__1?.StringId!="103-AshenRiders.mod") return;
        __result.Item4=4;
    }
}
