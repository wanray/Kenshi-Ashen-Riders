using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Meitou.Simulation;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Player;

namespace AshenRiders;

public sealed partial class Seats
{
    static readonly Action<CombatSystem,World,int> EndRunFight=
        AccessTools.Method(typeof(CombatSystem),"Disengage",new[]{typeof(World),typeof(int)})
            .CreateDelegate<Action<CombatSystem,World,int>>();

    // ActOne normally drives both melee and shooting. Late defences and the
    // optional out-of-combat reload also have independent entry points.
    [HarmonyPatch]
    static class Panic
    {
        static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(CombatSystem),"ActOne");
            yield return AccessTools.Method(typeof(CombatSystem),"StartDefence");
            yield return AccessTools.Method(typeof(CombatSystem),"Reload");
            yield return AccessTools.Method(typeof(CombatSystem),"TickRanged");
        }

        static bool Prefix(World world,int i,ref CombatSlot s)
        {
            if(world.SystemOf<Seats>() is not {} seats || seats.runaway.Count==0 ||
               !seats.Fleeing(world.Characters.IdOf(i)))return true;
            // Leave Loaded, LoadedKind and the remaining reload time intact.
            s.Ranged=false;
            s.RangedState=0;
            s.ReactTech=s.AttackTech=-1;
            s.Approaching=false;
            return false;
        }
    }

    // Reject a queued outgoing action, never an incoming hit or a bolt
    // already in flight before the character mounted.
    [HarmonyPatch]
    static class PanicEffects
    {
        static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(CombatSystem),"ApplyBlow");
            yield return AccessTools.Method(typeof(CombatSystem),"ApplyFire");
        }

        static bool Prefix(World world,in Effect e)=>world.SystemOf<Seats>() is not {} seats ||
            seats.runaway.Count==0 || !seats.Fleeing(world.Characters.IdOf(e.Source));
    }

    sealed record WildFight(CharacterId Animal,CharacterId Rider,long Start,HashSet<CharacterId> Bystanders);
    readonly List<WildFight> wildFights=new();

    void AttackAfterRun(World w,CharacterId rider,CharacterId animal,bool wild)
    {
        if(Resolve(w,animal) is not {IsPlayer:false,Animal:not null,Fighter.CanAttack:true} beast ||
           !Available(beast) || Resolve(w,rider) is not {Medical.Incapacitated:false,Medical.Dead:false} person ||
           person.IsImprisoned || !person.CarriedBy.IsNone || w.SystemOf<CombatSystem>() is not {} combat)return;

        // Two animals from one herd can throw their own riders separately.
        foreach(var fight in wildFights)fight.Bystanders.Remove(animal);

        // A single defensive engagement creates the native attack task. Neither
        // a player order nor Unprovoked is sent, so no new crime or diplomacy
        // event is generated. The AI owns any pursuit and subsequent retarget.
        React(combat,w,w.Characters,new AttackOrder(new[]{animal},rider){Tick=w.Tick,Defensive=true},(int)w.Tick);
        if(!wild || !beast.InCombat || beast.SquadId<0 || w.Squads.Find(beast.SquadId) is not {} herd)return;
        var peaceful=new HashSet<CharacterId>();
        foreach(var other in herd.Members)
            if(other!=animal && !Fleeing(other) &&
               Resolve(w,other) is {IsPlayer:false,Animal:not null,InCombat:false,Medical.Dead:false})
                peaceful.Add(other);
        if(peaceful.Count!=0)wildFights.Add(new(animal,rider,w.Tick,peaceful));
    }

    // Evaluated by the same filters as normal engage and target selection.
    // Workers only read the set. A direct attack always permits self-defence.
    bool JoinsWildFight(World w,CharacterId attacker,CharacterId target)
    {
        foreach(var fight in wildFights)
        {
            if(!fight.Bystanders.Contains(attacker) || Resolve(w,target) is not {IsPlayer:true} player)continue;
            var state=w.SystemOf<CombatSystem>().StateOf(target);
            return !player.InCombat || state.TargetSlot!=attacker.Slot || state.TargetGeneration!=attacker.Generation;
        }
        return false;
    }

    void RunCombatTick(World w)
    {
        if((runaway.Count==0 && wildFights.Count==0) || w.SystemOf<CombatSystem>() is not {} combat)return;
        void Interrupt(CharacterId id)
        {
            if(Resolve(w,id) is not {} c)return;
            var state=combat.StateOf(id);
            if(c.InCombat || state.TargetSlot>=0 || state.AttackTech>=0 || state.ReactTech>=0)
                EndRunFight(combat,w,id.Slot);
        }
        foreach(var (id,animal) in Mounted)
            if(Fleeing(id))
            {
                CancelRam(id);
                Interrupt(id);
                Interrupt(animal);
            }

        for(int i=wildFights.Count-1;i>=0;i--)
        {
            var fight=wildFights[i];
            if(Resolve(w,fight.Animal) is not {IsPlayer:false,InCombat:true,Medical.Dead:false} beast ||
               Resolve(w,fight.Rider) is not {Medical.Dead:false})
            {
                wildFights.RemoveAt(i);
                continue;
            }
            fight.Bystanders.RemoveWhere(id=>
            {
                if(Resolve(w,id) is not {IsPlayer:false,InCombat:false} other || other.SquadId!=beast.SquadId)return true;
                var state=combat.StateOf(id);
                return state.HitTick>=fight.Start && state.HitFrom>=0;
            });
            if(fight.Bystanders.Count==0)wildFights.RemoveAt(i);
        }
    }
}
