using System;
using HarmonyLib;
using Meitou.Simulation;
using Meitou.Simulation.Carrying;
using Meitou.Simulation.Combat;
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


    internal static float Distance(float metres,bool stopped,bool counter)=>
        Math.Min(150,10*(stopped?2*metres:metres+(counter?1:0)));

    static bool Mounted(World w,int actor,ref bool stopped)
    {
        if(w.SystemOf<Seats>() is not {} seats || !seats.Mounted.TryGetValue(w.Characters.IdOf(actor),out var id) ||
            !w.Characters.TryResolveNext(id,out var slot)) return false;
        stopped=(w.Characters.Next[slot].Flags&7)==0;
        return true;
    }

    [HarmonyPatch(typeof(CarrySystem),"LootReach",new[]{typeof(World),typeof(int),typeof(int),typeof(bool)})]
    static class Loot
    {
        static void Postfix(World world,int looter,int target,bool stopped,ref float __result)
        {
            if(!Applies(world,looter,target)) return;
            bool ride=Mounted(world,looter,ref stopped);
            float d=Settings.Current.Get(ride?"RideLoot":"FootLoot");
            __result=Distance(d,stopped,false)+CombatSteering.Radius(world.Characters.Cold(target));
        }
    }

    // Only the opening check. The engine retains eligibility, the counter rule
    // and its own rules for a conversation that has already started.
    [HarmonyPatch(typeof(DialogueSystem),"InTalkRange")]
    static class Talk
    {
        static readonly Func<World,int,bool> Counter=AccessTools.Method(typeof(DialogueSystem),"CounterReach")
            .CreateDelegate<Func<World,int,bool>>();

        static void Postfix(World world,int talker,int target,ref bool __result)
        {
            var t=world.Characters;
            if(!t.Cold(talker).IsPlayer) return;
            var a=t.Next[talker];
            var b=t.Next[target];
            bool stopped=(a.Flags&7)==0;
            bool ride=Mounted(world,talker,ref stopped);
            float d=Settings.Current.Get(ride?"RideTalk":"FootTalk");
            if(!ride && d==2.1f) return;
            float radius=Distance(d,stopped,!stopped && Counter(world,target))+CombatSteering.Radius(t.Cold(target));
            var delta=a.Position-b.Position;
            __result=Math.Abs(delta.Y)<35 && delta.X*delta.X+delta.Z*delta.Z<radius*radius;
        }
    }
}
