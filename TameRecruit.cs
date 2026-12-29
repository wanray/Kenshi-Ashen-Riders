using System;
using System.Numerics;
using HarmonyLib;
using Meitou.Simulation;
using Meitou.Simulation.Aggro;
using Meitou.Simulation.Crime;
using Meitou.Simulation.Dialogue;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Player;
using Meitou.Simulation.Population;

namespace AshenRiders;

internal static class TameRecruit
{
    static readonly Func<PopulationSystem,World,Squad,bool> Full=
        AccessTools.Method(typeof(PopulationSystem),"PlayerSquadFull").CreateDelegate<Func<PopulationSystem,World,Squad,bool>>();
    static readonly Func<World,Squad,bool> PlayerSquad=
        AccessTools.Method(typeof(SquadManagement),"IsPlayerSquad").CreateDelegate<Func<World,Squad,bool>>();

    internal static bool Can(World w,CharacterId actor,CharacterId animal)
    {
        var t=w.Characters;
        return t.TryResolveNext(actor,out int a) && t.TryResolveNext(animal,out int b) &&
            t.Cold(a) is {IsPlayer:true,Animal:null,IsImprisoned:false,Medical.Incapacitated:false} person &&
            t.Cold(b) is {IsPlayer:false,Animal:not null,IsImprisoned:false,Medical.Incapacitated:false,DiedTick:<0} beast &&
            string.IsNullOrEmpty(beast.EnteringCage) && beast.CarriedBy.IsNone &&
            w.Squads.Find(person.SquadId) is {} squad && squad.Faction==person.Faction &&
            squad.Members.Contains(actor) && PlayerSquad(w,squad) &&
            w.SystemOf<PopulationSystem>() is {} population && !Full(population,w,squad);
    }

    internal static bool Join(World w,CharacterId actor,CharacterId animal)
    {
        if(!Can(w,actor,animal) || !Seats.Tethered(w,animal)) return false;
        var person=w.Characters.Cold(actor.Slot);
        var beast=w.Characters.Cold(animal.Slot);
        int owner=beast.Faction;
        var former=w.Squads.Find(beast.SquadId);
        var crimes=w.SystemOf<CrimeSystem>();
        int witness=Owned(w,former) && owner>=0 && owner!=person.Faction && crimes!=null
            ? Witness(w,crimes,actor,animal,owner) : -1;

        // Native recruitment leaves the former squad and preserves the same
        // character, inventory, medical state, skills, appearance and age.
        if(!w.SystemOf<PopulationSystem>().JoinPlayerSquad(w,animal,person.SquadId) ||
           !beast.IsPlayer || beast.SquadId!=person.SquadId) return false;

        if(witness>=0 && crimes.SetPending(w,actor.Slot,CrimeCode.Theft,owner,w.Characters.IdOf(witness),3f,false,null,false))
            Sensed(crimes,w,witness,actor.Slot);
        return true;
    }

    // Wild also marks roaming sector squads. A caravan with handlers still
    // owns its pack animals, unlike a herd or nest without a keeper.
    internal static bool Owned(World w,Squad squad)
    {
        if(squad==null) return false;
        if(!squad.Wild && w.SystemOf<CrimeSystem>()?.Factions.NotReal(squad.Faction)!=true) return true;
        foreach(var member in squad.Members)
            if(w.Characters.TryResolveNext(member,out int slot) &&
               w.Characters.Cold(slot) is {Animal:null}) return true;
        return false;
    }

    static readonly Func<CrimeSystem,CharacterTable,int,CharacterCold,CharacterCold> MayWitness=
        AccessTools.Method(typeof(CrimeSystem),"MayWitness").CreateDelegate<Func<CrimeSystem,CharacterTable,int,CharacterCold,CharacterCold>>();
    static readonly Func<CrimeSystem,World,int,CharacterId,bool> Spotted=
        AccessTools.Method(typeof(CrimeSystem),"Spotted").CreateDelegate<Func<CrimeSystem,World,int,CharacterId,bool>>();
    static readonly Action<CrimeSystem,World,int,int> Sensed=
        AccessTools.Method(typeof(CrimeSystem),"Sensed").CreateDelegate<Action<CrimeSystem,World,int,int>>();
    static readonly Func<World,int,int,Vector3,Vector3,float,float,float> Sees=
        AccessTools.Method(typeof(World).Assembly.GetType("Meitou.Simulation.Perception.SightRay",true),"Sees")
            .CreateDelegate<Func<World,int,int,Vector3,Vector3,float,float,float>>();

    // Use CrimeSystem.Witnesses' sight and stealth tests, restricted to the old owner.
    static int Witness(World w,CrimeSystem crimes,CharacterId actor,CharacterId animal,int owner)
    {
        var t=w.Characters;
        var person=t.Cold(actor.Slot);
        bool sneaking=(person.Orders&CharacterOrders.Sneak)!=0;
        float stealth=sneaking ? Orders.Stealth(person) : -1;
        var hot=t.Next;
        for(int i=0;i<t.HighWater;i++)
        {
            if(i==animal.Slot || !hot[i].Alive || t.Cold(i) is not {Animal:null} observer || observer.Faction!=owner ||
               MayWitness(crimes,t,i,person) is not {} watcher) continue;
            float range=AggroSystem.RangeOf(watcher,crimes.Settings.Sight);
            if(Sees(w,i,actor.Slot,hot[i].Position,hot[actor.Slot].Position,range,stealth)>0 &&
               (!sneaking || Spotted(crimes,w,i,actor))) return i;
        }
        return -1;
    }

    // Cage recruitment is a dialogue effect. Only suppress it while this
    // individual is attached to a post. The post uses JoinPlayerSquad directly.
    [HarmonyPatch(typeof(DialogueSystem),"JoinPlayer",new[]{typeof(World),typeof(PopulationData),
        typeof(int),typeof(PlayerSeat),typeof(CharacterCold)})]
    static class CageRecruit
    {
        static bool Prefix(World world,int slot,ref bool __result)
        {
            if(world.Characters.Cold(slot)?.Animal==null || !Seats.Tethered(world,world.Characters.IdOf(slot))) return true;
            __result=false;
            return false;
        }
    }
}
