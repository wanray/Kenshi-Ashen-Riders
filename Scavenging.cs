using System;
using System.Reflection;
using HarmonyLib;
using Meitou.Data.Gameplay.Ai;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Kidnap;
using Meitou.Simulation.Movement;

namespace AshenRiders;

// Eating a body is a captive AI job, independent of hunger and regular food.
// Tack alone never reserves an animal. An active follow counts even at rest.
internal static class Scavenging
{
    static bool Busy(World world,int slot,CharacterCold animal)
    {
        if(animal?.Animal==null || !animal.IsPlayer)return false;
        if(animal.OrderQueue.Front!=null || animal.Running is {Source:TaskSource.Order}
            or {Source:TaskSource.Job,Implicit:false})return true;
        var table=world.Characters;
        if(table.Next[slot].Task==(byte)CharacterTask.Follow &&
            table.TryResolveNext(animal.FollowOrder,out _))return true;
        return world.SystemOf<Seats>()?.Mounted.ContainsValue(table.IdOf(slot))==true;
    }

    [HarmonyPatch]
    static class Choose
    {
        static MethodBase TargetMethod()=>AccessTools.Method(
            AccessTools.TypeByName("Meitou.Simulation.Kidnap.CaptiveGoals"),"DesireOf");

        static void Postfix(World world,int s,CharacterCold cold,TaskType type,ref float __result)
        {
            if(type is (TaskType.EatARandomDeadBody or TaskType.EatARandomKoBody) && Busy(world,s,cold))
                __result=0;
        }
    }

    [HarmonyPatch(typeof(CaptiveSystem),"StepEatBody")]
    static class AlreadyChosen
    {
        static readonly Func<CaptiveJob,bool> Ordered=AccessTools.PropertyGetter(typeof(CaptiveJob),"Ordered")
            .CreateDelegate<Func<CaptiveJob,bool>>();

        static bool Prefix(World world,CaptiveJob j,int w,CharacterCold wc,ref bool __result)
        {
            if(Ordered(j) || !Busy(world,w,wc))return true;
            // Same termination as End(world,j,null). StepJobs owns removal
            // and releases the AI target, including after loading a saved job.
            if(wc.ActionClip=="eat")wc.ActionClip=null;
            __result=false;
            return false;
        }
    }
}
