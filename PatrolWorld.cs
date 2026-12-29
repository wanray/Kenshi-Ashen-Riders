using System;
using System.Collections.Generic;
using System.Linq;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Simulation;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Population;

namespace AshenRiders;

public sealed partial class Seats
{
    // NPCs stream out independently of the player. Keep their stable links in
    // Meitou's character tags, never in the player's assignment or order tables.
    const string PatrolTag=Entry.Key+".Patrol";
    const string RollTag=Entry.Key+".Formation";
    const string CountTag=RollTag+".Assigned";
    sealed class PatrolLink(CharacterId animal,ulong key,ulong mount,string state)
    {
        internal readonly CharacterId Animal=animal;
        internal readonly ulong Key=key,Mount=mount;
        internal string State=state;
    }
    readonly Dictionary<CharacterId,PatrolLink> patrols=new();
    readonly HashSet<CharacterId> patrolAnimals=new();
    bool IsPatrolActor(CharacterId id)=>patrols.ContainsKey(id) || patrolAnimals.Contains(id);

    static void SetPatrolState(World w,CharacterId id,PatrolLink link,string state)
    {
        link.State=state;
        w.CharacterTags.Set(id,PatrolTag,link.Mount+":"+state);
    }

    static bool PatrolEligible(World w,PopulationData data,Squad team,Platoon p,string faction)
    {
        if(team.Dead || team.Shop!=null || team.SlaveCreated || team.Members.Count==0 ||
           team.Faction==w.Player.Faction || p?.Held==true)return false;
        bool campaign=p?.Campaign!=null;
        if(!campaign && (!team.Wild && p?.Wild!=true || team.HomeBuilding!=null || team.TownOwn))return false;
        if(faction is "1233-gamedata.base" or "14508-gamedata.base")return !campaign;
        if(faction is not ("1083-gamedata.base" or "defaultEmpireFactionSID"))return false;
        if(PatrolRules.IsBaseMilitary(faction,team.TemplateId))return true;
        if(campaign && team.Members.Any(id=>Resolve(w,id)?.RecordId is
            "59164-Dialogue.mod" or "59165-Dialogue.mod" or "56576-Dialogue.mod"))return true;
        // A civilian caravan or bar party belonging to an army faction is
        // not an army patrol. Only use the military fallback for new records.
        if(string.IsNullOrEmpty(team.TemplateId) || data.Db.Find(team.TemplateId) is not {} record)return false;
        return record.DefinedBy is not ("gamedata.base" or "Newwworld.mod" or "Dialogue.mod" or "rebirth.mod") &&
            (record.GetBool("roaming military",false) || campaign && p.Campaign.Men>0);
    }

    void PatrolTick(World w)
    {
        if(w.SystemOf<PopulationSystem>() is not {} population)return;
        foreach(var team in w.Squads.All.ToArray())
        {
            if(team.Faction==w.Player.Faction || team.Dead || team.Members.Count==0)continue;
            var p=w.Platoons.Find(team.PlatoonId);
            var stamp=p?.ModTags.GetValueOrDefault(RollTag)??team.ModTags.GetValueOrDefault(RollTag);
            if(stamp!=null)RestorePatrol(w,team);
            if(stamp==ui.PatrolVersion)continue;
            var faction=population.Data.FactionId(team.Faction);
            if(!PatrolEligible(w,population.Data,team,p,faction) || !PatrolAnimal.CanAdd(w,team))continue;
            if(!PatrolOptions.Enabled(faction))
            {
                MarkPatrol(team,p);
                continue;
            }
            FormPatrol(w,team.Id,faction,team.TemplateId,PatrolOptions.Percent);
        }
    }

    void MarkPatrol(Squad team,Platoon p)
    {
        team.ModTags[RollTag]=ui.PatrolVersion;
        if(p!=null)p.ModTags[RollTag]=ui.PatrolVersion;
    }

    internal bool FormPatrol(World w,int squadId,string faction,string template,int percent)
    {
        var team=w.Squads.Find(squadId);
        if(!PatrolAnimal.CanAdd(w,team))return false;
        var p=w.Platoons.Find(team.PlatoonId);
        if(team.ModTags.GetValueOrDefault(RollTag)==ui.PatrolVersion ||
           p?.ModTags.GetValueOrDefault(RollTag)==ui.PatrolVersion)return false;
        var members=new List<PatrolMember>();
        var previous=new HashSet<int>();
        var priorSpecies=new HashSet<string>();
        int existing=0;
        foreach(var id in team.Members)
        {
            if(Resolve(w,id) is not {} c)return false;
            if(c.IsPlayer || c.Faction!=team.Faction)continue;
            if(c.Animal!=null)
            {
                if(w.CharacterTags.Get(id,RollTag)=="mount")
                {
                    existing++;
                    priorSpecies.Add(c.Race.StringId);
                }
                continue;
            }
            if(!string.IsNullOrEmpty(w.CharacterTags.Get(id,PatrolTag)))previous.Add(id.Slot);
            if(c.Medical?.Dead==true || c.IsImprisoned || c.Stats==null)continue;
            members.Add(new(id.Slot,c.RecordId,c.Stats[StatsEnumerated.MeleeAttack]+
                c.Stats[StatsEnumerated.MeleeDefence],team.Leader==id,w.LastingIds.GetOrGive(id).Value));
        }
        if(members.Count==0)return false;
        // On upgrade, existing and lost links both occupy their former seats.
        // Add only a positive difference and never re-equip a looted animal.
        if(previous.Count!=0)RestorePatrol(w,team);
        int seed=unchecked((int)(w.Seed ^ (p?.Key??(ulong)team.Id) ^ (ulong)w.Tick));
        var kinds=faction=="1233-gamedata.base"?PatrolAnimal.Available(w):new List<string>();
        var picks=PatrolRules.Plan(faction,template,members,kinds,percent,new Random(seed));
        MarkPatrol(team,p);
        // The entire pair can disappear between versions (both killed, for
        // example). A surviving squad must not receive the lost kit again.
        int.TryParse(p?.ModTags.GetValueOrDefault(CountTag)??team.ModTags.GetValueOrDefault(CountTag),out int issued);
        issued=Math.Max(issued,Math.Max(previous.Count,existing));
        int budget=picks.Count-issued;
        bool added=false;
        foreach(var pick in picks)
        {
            if(budget<=0)break;
            if(previous.Contains(pick.Id) || faction=="1233-gamedata.base" && priorSpecies.Contains(pick.Race))continue;
            var id=w.Characters.IdOf(pick.Id);
            if(Resolve(w,id) is not {} rider || !Available(rider) || !LegsReady(rider) ||
               rider.InSomething!=HeldState.None || w.Sight.PlaceAtPoint(Position(w,id))>=0)continue;
            try
            {
                if(!PatrolAnimal.TryCreate(w,id,pick,out var animal))continue;
                var link=new PatrolLink(animal,w.LastingIds.GetOrGive(id).Value,
                    w.LastingIds.GetOrGive(animal).Value,"seat");
                w.CharacterTags.Set(animal,RollTag,"mount");
                SetPatrolState(w,id,link,"seat");
                AttachPatrol(w,id,link);
                budget--;
                issued++;
                added=true;
            }
            catch(Exception e)
            {
                log($"AR patrol {template} rider {id} animal {pick.Race}: {e}");
            }
        }
        if(issued>0)
        {
            team.ModTags[CountTag]=issued.ToString();
            if(p!=null)p.ModTags[CountTag]=team.ModTags[CountTag];
        }
        return added;
    }

    void RestorePatrols(World w)
    {
        foreach(var team in w.Squads.All)
            if(team.Faction!=w.Player.Faction)RestorePatrol(w,team);
    }

    void RestorePatrol(World w,Squad team)
    {
        foreach(var id in team.Members)
        {
            if(patrols.ContainsKey(id) || Resolve(w,id) is not {IsPlayer:false,Animal:null} c ||
               w.CharacterTags.Get(id,PatrolTag) is not {Length:>0} tag)continue;
            int split=tag.IndexOf(':');
            if(split<1 || !ulong.TryParse(tag.AsSpan(0,split),out ulong key))continue;
            var state=tag[(split+1)..];
            if(state=="lost")continue;
            var animal=w.LastingIds.Find(new(key));
            if(Resolve(w,animal)==null || patrolAnimals.Contains(animal))continue;
            AttachPatrol(w,id,new(animal,c.LastingId.Value,key,state));
        }
    }

    void AttachPatrol(World w,CharacterId id,PatrolLink link)
    {
        patrols.Add(id,link);
        patrolAnimals.Add(link.Animal);
        var rider=Resolve(w,id);
        var beast=Resolve(w,link.Animal);
        if(!ValidPair(w,link,rider,beast)){ForgetPatrol(w,id,link,true);return;}
        MeasureEntry(w,beast);
        if(link.State=="seat" && Available(rider) && Available(beast) && LegsReady(rider) && LegsReady(beast))
        {
            Mounted[id]=link.Animal;
            Seat(w,id,link.Animal,rider,beast);
        }
        else Release(rider);
    }

    static bool ValidPair(World w,PatrolLink link,CharacterCold rider,CharacterCold beast)=>
        rider is {IsPlayer:false,Animal:null,IsImprisoned:false,Medical.Dead:false} &&
        beast is {IsPlayer:false,Animal:not null,IsImprisoned:false,Medical.Dead:false} &&
        rider.SquadId==beast.SquadId && rider.Faction==beast.Faction &&
        beast.CarriedBy.IsNone && BridleItem.Equipped(beast) && !Tethered(w,link.Animal);

    void ForgetPatrol(World w,CharacterId id,PatrolLink link,bool lost)
    {
        Down(w,id);
        if(lost && Resolve(w,id)!=null)SetPatrolState(w,id,link,"lost");
        patrols.Remove(id);
        patrolAnimals.Remove(link.Animal);
        if(Resolve(w,link.Animal) is {IsPlayer:false} old)entryBodies.Remove(old);
        heights.Remove(link.Key);
    }

    void PatrolDown(World w,CharacterId id,PatrolLink link)
    {
        var rider=Resolve(w,id);
        var beast=Resolve(w,link.Animal);
        CancelRam(id);
        EndApproach(w,link.Animal);
        Release(rider);
        poses.Remove(id);
        fittedFor.Remove(id);
        parts.Remove(id);
        falls.TryRemove(id,out _);
        heights.Remove(link.Key);
        if(rider==null || beast==null)return;
        SetPatrolState(w,id,link,"foot");
        rider.Replan=true;
        beast.Replan=true;
        if(rider.InSomething==HeldState.None && beast.InSomething==HeldState.None &&
           Available(rider) && beast.CarriedBy.IsNone && !beast.IsImprisoned &&
           LandingPoint(w,id,link.Animal,rider,beast) is {} at)
            w.Characters.Place(id.Slot,at,w.Characters.Next[link.Animal.Slot].Yaw,CharacterTask.Idle);
    }
}
