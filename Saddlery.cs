using System;
using HarmonyLib;
using Meitou.Data;
using Meitou.Data.Gameplay.Construction;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Production;
using Meitou.Simulation.Construction;
using Meitou.Data.Gameplay.Bodies;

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

    // Available normally looks ahead one tier to allow queueing a parent.
    // These two unlocks explicitly require completed technologies.
    [HarmonyPatch(typeof(ProductionSystem),"Available",new[]{typeof(ResearchState),typeof(ResearchData)})]
    static class Prerequisites
    {
        static void Postfix(ResearchState __0,ResearchData __1,ref bool __result)
        {
            if(!__result)return;
            if(__1.Id=="102-AshenRiders.mod")
                __result=__0.IsDone("104-AshenRiders.mod") && __0.IsDone("110-AshenRiders.mod");
            else if(__1.Id=="113-AshenRiders.mod")
                __result=__0.IsDone("43921-rebirth.mod");
        }
    }

    const string Station="114-AshenRiders.mod";
    const string SkillReason="AR.Robotics30";
    // Admission uses the trained level. Health and other modifiers still
    // enter the native effective skill, production speed and experience.
    static bool Underqualified(Machine machine,CharacterCold worker)=>
        machine?.Data.Id==Station && worker!=null &&
        !(worker.Stats?[StatsEnumerated.Robotics]>=30);

    [HarmonyPatch(typeof(ProductionSystem),"NoWork")]
    static class CheckWorker
    {
        static bool Prefix(Machine __2,CharacterCold __3,ref JobStuck? __result)
        {
            if(!Underqualified(__2,__3))return true;
            __result=new JobStuck(JobStuckKind.InUse,SkillReason);
            return false;
        }
    }

    [HarmonyPatch(typeof(JobStuck),"Text",MethodType.Getter)]
    static class Reason
    {
        static bool Prefix(JobStuck __instance,ref string __result)
        {
            if(__instance.Item!=SkillReason)return true;
            __result=Text.T("RoboticsRequired");
            return false;
        }
    }

    // Also cover direct operation, fast crafting and a changed worker.
    [HarmonyPatch(typeof(ProductionSystem),"WorkStep")]
    static class CheckProgress
    {
        static bool Prefix(CharacterCold __2,Machine __3,ref bool __result)
        {
            if(!Underqualified(__3,__2))return true;
            __result=false;
            return false;
        }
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
