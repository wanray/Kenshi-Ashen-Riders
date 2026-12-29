using System;
using HarmonyLib;
using Meitou.Simulation;
using Meitou.Simulation.Carrying;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Dialogue;

namespace AshenRiders;

static class Reach
{
    internal static bool Applies(World w, int actor, int target)
    {
        var t = w.Characters;
        var body = t.Cold(target);
        if (!t.Cold(actor).IsPlayer || body.IsPlayer || body.IsImprisoned ||
            body.Medical is not { } m || !(m.Incapacitated || m.PlayingDead)) return false;
        var who = t.IdOf(actor);
        var what = t.IdOf(target);
        foreach (var seat in w.Players.Seats)
            if ((seat.LootWalker == who && seat.OpeningLoot == what) ||
                (seat.LootOpener == who && seat.OpenLoot == what)) return true;
        return false;
    }


    internal static float Distance(float metres,bool counter)=>
        Math.Min(150,10*(metres+(counter?1:0)));

    static bool Mounted(World w,int actor)=>
        w.SystemOf<Seats>() is {} seats && seats.Mounted.ContainsKey(w.Characters.IdOf(actor));

    internal static bool Closed(World w,int actor,int target) =>
        w.SystemOf<Seats>() is {} seats &&
        seats.Mounted.TryGetValue(w.Characters.IdOf(actor),out var beast) &&
        (w.SystemOf<LockSystem>()?.CanEnter(w,beast.Slot,w.Characters.Next[target].Position)==false ||
         Seats.WaitOutside(w,beast,w.Characters.Next[target].Position));

    internal static float Radius(World w,int target,bool ride,bool talk)
    {
        string key=talk?(ride?"RideTalk":"FootTalk"):(ride?"RideLoot":"FootLoot");
        return Distance(Settings.Current.Get(key),talk && Talk.Counter(w,target))+
            CombatSteering.Radius(w.Characters.Cold(target));
    }

    [HarmonyPatch(typeof(CarrySystem),"LootReach",new[]{typeof(World),typeof(int),typeof(int),typeof(bool)})]
    static class Loot
    {
        static void Postfix(World world,int looter,int target,bool stopped,ref float __result)
        {
            if(!Applies(world,looter,target)) return;
            __result=Closed(world,looter,target)?0:Radius(world,target,Mounted(world,looter),false);
        }
    }

    // Only the opening check. The engine retains eligibility, the counter rule
    // and its own rules for a conversation that has already started.
    [HarmonyPatch(typeof(DialogueSystem),"InTalkRange")]
    static class Talk
    {
        internal static readonly Func<World,int,bool> Counter=AccessTools.Method(typeof(DialogueSystem),"CounterReach")
            .CreateDelegate<Func<World,int,bool>>();

        static void Postfix(World world,int talker,int target,ref bool __result)
        {
            var t=world.Characters;
            if(!t.Cold(talker).IsPlayer) return;
            var a=t.Next[talker];
            var b=t.Next[target];
            float radius=Radius(world,target,Mounted(world,talker),true);
            var delta=a.Position-b.Position;
            __result=Math.Abs(delta.Y)<35 && delta.X*delta.X+delta.Z*delta.Z<radius*radius &&
                !Closed(world,talker,target);
        }
    }
}
