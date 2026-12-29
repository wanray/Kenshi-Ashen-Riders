using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Meitou.Data.Fcs;
using Meitou.Simulation;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Items;
using Meitou.Simulation.Population;

namespace AshenRiders;

internal static class PatrolAnimal
{
    const string Wild="3985-gamedata.base", Domestic="43947-rebirth.mod", Robot="48689-rebirth.mod";
    // Prefer ordinary animals over named variants, bosses and pack animals.
    // The race is the unit of selection, even when several templates refer to it.
    static readonly Dictionary<string,string> Preferred=new(StringComparer.Ordinal){
        [Wild]="3986-gamedata.base",
        [Domestic]="43949-rebirth.mod",
        ["3976-gamedata.base"]="3979-gamedata.base",
        ["3992-gamedata.base"]="3993-gamedata.base",
        ["44910-rebirth.mod"]="44911-rebirth.mod",
        ["50641-rebirth.mod"]="44882-rebirth.mod",
        [Robot]="48670-rebirth.mod",
        ["66294-Newwworld.mod"]="62553-rebirth.mod",
        ["97570-Newwworld.mod"]="97572-Newwworld.mod",
        ["43870-rebirth.mod"]="43877-rebirth.mod",
        ["42071-small_changes_otto.mod"]="43326-rebirth.mod",
        ["56088-rebirth.mod"]="56087-rebirth.mod",
        ["102-Symbiosis.mod"]="16859-gamedata.base",
        ["104-Symbiosis.mod"]="62551-rebirth.mod"
    };

    sealed record Choice(string Record,string Control);
    static readonly ConditionalWeakTable<PopulationData,Dictionary<string,Choice>> catalogs=new();
    static Dictionary<string,Choice> Catalog(PopulationData data)=>catalogs.GetValue(data,Build);

    static Dictionary<string,Choice> Build(PopulationData data)
    {
        var db=data.Db;
        var choices=new Dictionary<string,Choice>(StringComparer.Ordinal);
        var templates=db.OfType(FcsRecordType.AnimalCharacter)
            .Where(a=>!UniqueCharacters.IsUnique(a) && !a.GetReferences("backpack").Any())
            .SelectMany(a=>a.GetReferences("race").Select(r=>(Race:r.TargetStringId,Record:a)))
            .ToLookup(x=>x.Race,x=>x.Record);
        var controls=BridleItem.ControlIds.Select(id=>db.Find($"{id}-AshenRiders.mod"))
            .Where(c=>c?.Type==FcsRecordType.Item && c.GetInt("slot",-1)==BridleItem.Slot)
            .SelectMany(c=>c.GetReferences("races").Select(r=>(Race:r.TargetStringId,Record:c.StringId)))
            .ToLookup(x=>x.Race,x=>x.Record);
        foreach(var (race,preferred) in Preferred)
        {
            if(db.Find(race)?.Type!=FcsRecordType.Race || controls[race].FirstOrDefault() is not {} control)continue;
            var record=templates[race].OrderByDescending(a=>a.StringId==preferred)
                .ThenBy(a=>a.GetReferences("race").Count()).ThenBy(a=>a.StringId,StringComparer.Ordinal).FirstOrDefault();
            if(record!=null)choices.Add(race,new(record.StringId,control));
        }
        return choices;
    }

    internal static List<string> Available(World world)
    {
        if(BridleItem.Slot<0 || world.SystemOf<PopulationSystem>() is not {} population)return new();
        var choices=Catalog(population.Data);
        return PatrolRules.TechRaces.Where(choices.ContainsKey).ToList();
    }

    // Same path as SpawnScriptMember for an existing NPC squad. CanAddMember
    // protects partially loaded saved platoons before the engine adopts them.
    static readonly Func<World,Squad,bool> CanAddMember=AccessTools.Method(typeof(PopulationSystem),"CanAddMember")
        .CreateDelegate<Func<World,Squad,bool>>();
    static readonly Func<PopulationSystem,World,Squad,int,string,Vector2,SpawnOptions,bool,CharacterId> Spawn=
        AccessTools.Method(typeof(PopulationSystem),"SpawnModMember")
            .CreateDelegate<Func<PopulationSystem,World,Squad,int,string,Vector2,SpawnOptions,bool,CharacterId>>();
    static readonly System.Reflection.FieldInfo Assembly=AccessTools.Field(typeof(PopulationSystem),"_assembly");
    static readonly System.Reflection.MethodInfo Refresh=AccessTools.Method(Assembly.FieldType,"RefreshEquipment");

    internal static bool CanAdd(World world,Squad squad)=>squad!=null && squad.Faction>=0 &&
        squad.Faction!=world.Player.Faction && world.Characters.Phase is TablePhase.Outside or TablePhase.Commit or TablePhase.SlowWorld &&
        CanAddMember(world,squad);

    internal static bool TryCreate(World world,CharacterId rider,PatrolPick pick,out CharacterId mount)
    {
        mount=CharacterId.None;
        var t=world.Characters;
        if(BridleItem.Slot<0 || string.IsNullOrEmpty(pick.Race) || !t.TryResolveNext(rider,out int slot) ||
           t.Cold(slot) is not {IsPlayer:false,Animal:null,Medical.Dead:false} person ||
           world.Squads.Find(person.SquadId) is not {} squad || person.Faction!=squad.Faction ||
           !squad.Members.Contains(rider) || !CanAdd(world,squad) ||
           world.SystemOf<PopulationSystem>() is not {} population ||
           !Catalog(population.Data).TryGetValue(pick.Race,out var choice) ||
           pick.Age is <0 or >3 || (pick.Age==0)!=(pick.Race==Robot) ||
           pick.Saddle is <0 or >2 || (pick.Saddle!=0 && pick.Race is not (Wild or Domestic)))return false;

        float age=pick.Age switch {1=>.5f,2=>.8f,3=>1.15f,_=>1f};
        var options=new SpawnOptions(age,true){AllowedRaces=new HashSet<string>{pick.Race}};
        var position=t.Next[slot].Position;
        var leader=squad.Leader;
        var created=CharacterId.None;
        var expected=t.PeekNextId();
        try
        {
            var items=population.Data.Items;
            var control=items.Create(choice.Control,1,1);
            var saddle=pick.Saddle==0?null:items.Create(pick.Saddle==1?Saddle.Travel:Saddle.Combat,1,1);
            if(control==null || (pick.Saddle!=0 && saddle==null))return false;
            created=Spawn(population,world,squad,squad.Faction,choice.Record,new(position.X,position.Z),options,false);
            if(created.IsNone || !t.TryResolveNext(created,out int animal) ||
               t.Cold(animal) is not {IsPlayer:false,Animal:not null,Inventory:{} inventory} beast ||
               beast.Faction!=squad.Faction || beast.SquadId!=squad.Id || !squad.Members.Contains(created) ||
               beast.Race?.StringId!=pick.Race || beast.Age!=age || inventory.Backpack!=null ||
               !InventoryCommands.TryEquip(inventory,control,beast) || !BridleItem.Equipped(beast) ||
               (saddle!=null && (!InventoryCommands.TryWearBag(inventory,saddle,beast) || !Saddle.Worn(beast))))
                return false;
            Refresh.Invoke(Assembly.GetValue(population),new object[]{beast});
            mount=created;
            return true;
        }
        finally
        {
            // A spawn observer may have thrown before Spawn returned its ID.
            if(created.IsNone && t.TryResolveNext(expected,out int pending) &&
               t.Cold(pending) is {IsPlayer:false} c && c.SquadId==squad.Id && c.RecordId==choice.Record)
                created=expected;
            if(!created.IsNone)
            {
                // Native spawning promotes the first addition to a leaderless squad.
                if(squad.Leader==created)squad.Leader=leader;
                if(mount.IsNone)
                {
                    squad.Members.Remove(created);
                    t.Remove(created);
                }
            }
        }
    }
}
