using System;
using HarmonyLib;
using Meitou.Simulation;
using Meitou.Simulation.Aggro;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Crime;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Perception;
using Meitou.Simulation.Player;

namespace AshenRiders;

public sealed partial class Seats
{
    internal static bool RunWild(World w,CharacterId animal)=>
        Resolve(w,animal) is {IsPlayer:false,Animal:not null} beast &&
        !TameRecruit.Owned(w,w.Squads.Find(beast.SquadId));

    internal static bool RunPeaceful(World w,CharacterId rider,CharacterId animal)
    {
        if(Member(w,rider) is not {} person || Resolve(w,animal) is not {IsPlayer:false,Animal:not null} beast ||
           w.SystemOf<CombatSystem>() is not {} combat) return false;

        // A resting animal can still regard the rider as an enemy. Ask from the
        // animal's side, including faction, squad memory and the rider's disguise.
        if(CharacterFacts.RegardsEnemy(w,combat.Memory,combat.Relations,animal.Slot,beast,rider.Slot,person))
            return false;
        bool PlayerTarget(int slot,int generation)=>slot>=0 &&
            Resolve(w,new CharacterId(slot,generation)) is {IsPlayer:true} other && other.Faction==person.Faction;
        var (target,gen)=combat.TargetOf(animal.Slot,animal.Generation);
        if(PlayerTarget(target,gen)) return false;
        if(w.SystemOf<AggroSystem>()?.SensesOf(animal.Slot) is {} senses)
            foreach(var entry in senses.Entries)
                if((entry.Tags&SenseTag.Enemy)!=0 && PlayerTarget(entry.Target,entry.Generation)) return false;
        return true;
    }

    static class RideCrime
    {
        internal static readonly Func<World,Squad,int> Leader=
            AccessTools.Method(typeof(CrimeSystem),"LeaderOf").CreateDelegate<Func<World,Squad,int>>();
        internal static readonly Action<CrimeSystem,World,int,CharacterCold,bool,bool,float,int> Witnesses=
            AccessTools.Method(typeof(CrimeSystem),"Witnesses")
                .CreateDelegate<Action<CrimeSystem,World,int,CharacterCold,bool,bool,float,int>>();
    }

    void StealRide(World w,CharacterId rider,CharacterId animal)
    {
        if(Member(w,rider) is not {} person || Resolve(w,animal) is not {IsPlayer:false,Animal:not null} beast ||
           beast.Faction<0 || beast.Faction==person.Faction || w.Squads.Find(beast.SquadId) is not {} squad ||
           !TameRecruit.Owned(w,squad) || w.SystemOf<CrimeSystem>() is not {} crimes) return;

        int leader=RideCrime.Leader(w,squad);
        var owner=leader>=0?w.Characters.IdOf(leader):CharacterId.None;
        if(Resolve(w,owner) is not {Animal:null})
        {
            owner=CharacterId.None;
            foreach(var id in squad.Members)
                if(Resolve(w,id) is {Animal:null,Medical.Dead:false}) { owner=id; break; }
        }

        // Same pending theft as a visible pickup, even outside a building.
        // Let the native witness sweep decide who sees it before the animal bolts.
        if(!crimes.SetPending(w,rider.Slot,CrimeCode.Theft,beast.Faction,owner,3f,false,null,false)) return;
        var sneak=person.Orders&CharacterOrders.Sneak;
        person.Orders&=~CharacterOrders.Sneak;
        try
        {
            int every=w.Every(crimes.Settings.SweepEveryTicks);
            RideCrime.Witnesses(crimes,w,rider.Slot,person,false,false,w.TickSeconds*every,every);
        }
        finally { person.Orders|=sneak; }
    }
}
