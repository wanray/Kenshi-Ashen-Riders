using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using HarmonyLib;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Construction;
using static AshenRiders.Text;

namespace AshenRiders;

public enum TameAction { Tie, Release, Tame }
public sealed record TameOrder(CharacterId Actor, CharacterId Animal, TameAction Action,int Cost=0,string Rail=null)
    : SimCommand, IPausedCommand;

public sealed partial class Seats
{
    const string RailRecord="120-AshenRiders.mod";
    sealed class Tether
    {
        internal string Rail="";
        internal Vector3 Point,Origin;
        internal int Side;
        internal double Since=-1,ThrowAt=-1;
        internal bool Returning;
        internal int Minutes(double now)=>Since<0 ? 1440 : (int)Math.Clamp(Math.Ceiling((Since+24-now)*60),0,1440);
    }
    // Durable keys survive sector loading and slot reuse. The runtime index is rebuilt on load.
    readonly SortedDictionary<ulong,Tether> railState=new();
    readonly Dictionary<CharacterId,Tether> tethers=new();
    public static bool Tethered(World w,CharacterId animal)=>w.SystemOf<Seats>()?.tethers.ContainsKey(animal)==true;
    static float RailOffset(BuildSite site,Vector3 position)=>
        Vector3.Dot(position-site.Position,Vector3.Transform(Vector3.UnitX,site.Rotation));
    static Vector3 RailRing(BuildSite site,int side)=>site.Position+
        Vector3.Transform(new Vector3(.85f*side,8.15f,0),site.Rotation);
    static bool Eligible(CharacterCold c)=>c is {Animal:not null,IsPlayer:false,IsImprisoned:false,Medical.Dead:false}
        && string.IsNullOrEmpty(c.EnteringCage) && TetherAI.Bridled(c) && TameFood.Cost(c)>0;
    internal void RememberCapture(World w,CharacterId animal,Vector3 origin)
    {
        if(Resolve(w,animal) is not {IsPlayer:false,Animal:not null} c || TameFood.Cost(c)==0)return;
        railState.TryAdd(w.LastingIds.GetOrGive(animal).Value,new(){Origin=origin});
    }
    void RailNote(string key)=>ui.Notes.Enqueue(T(key));
    static bool BlockRail(World w,string site)
    {
        if(w.SystemOf<Seats>() is not {} s || s.railState.Count==0 || string.IsNullOrEmpty(site))return false;
        int count=0;
        bool ridden=false;
        foreach(var t in s.railState.Values)
            if(t.Rail==site){count++;ridden|=t.ThrowAt>=0;}
        if(count==0)return false;
        s.RailNote(count==2 ? (ridden?"RailBothDown":"RailBoth") : (ridden?"RailDownFree":"RailFree"));
        return true;
    }
    [HarmonyPatch(typeof(ConstructionSystem),"OrderDismantle")]
    static class RailOrder
    {
        static bool Prefix(World __0,DismantleOrder __1)=>!BlockRail(__0,__1.Site);
    }
    [HarmonyPatch(typeof(ConstructionSystem),"Apply")]
    static class RailCommand
    {
        static bool Prefix(World __0,SimCommand __1)=>__1 switch {
            DismantleOrder d=>!BlockRail(__0,d.Site),
            ConfirmDismantle d=>!BlockRail(__0,d.Site),
            _=>true
        };
    }
    [HarmonyPatch(typeof(ConstructionSystem),"DismantleStep")]
    static class RailWork
    {
        static bool Prefix(World __0,BuildSite __3)=>__3.Record!=RailRecord || !BlockRail(__0,__3.Id);
    }
    [HarmonyPatch(typeof(ConstructionSystem),"DismantleAtOnce")]
    static class RailInstant
    {
        static bool Prefix(World __0,BuildSite __1)=>__1.Record!=RailRecord || !BlockRail(__0,__1.Id);
    }
    void PublishTames(World w,Roster v)
    {
        var table=w.Characters;
        for(int i=0;i<table.HighWater;i++)
        {
            if(!table.Next[i].Alive || table.Cold(i) is not {IsPlayer:false,Animal:not null} c || !Eligible(c))continue;
            var animal=table.IdOf(i);
            if(Fleeing(animal))continue;
            if(!tethers.TryGetValue(animal,out var t)){v.Tieable.Add(animal);continue;}
            int stage=AnimalData.AgeWord(c.Age) switch {"Pup"=>0,"Teen"=>1,"Elder"=>3,_=>2};
            v.Tethers.Add(animal,new(t.Rail,c.Name,stage,TetherAI.Awake(c),t.ThrowAt>=0,t.Minutes(w.GameHours),TameFood.Cost(c),t.Side));
        }
        TameRope.Publish(w,v);
    }

    void TetherMounted(World w,CharacterId animal,CharacterId rider)
    {
        if(!tethers.TryGetValue(animal,out var t))return;
        t.Since=-1;
        float roll=Rng.Float(Rng.Hash(w.Seed^Rng.StableHash("AshenRiders.Hitch"),Rng.Key(rider),RngPurpose.Combat,(ulong)w.Tick));
        t.ThrowAt=w.GameHours+(3+Math.Min(7,(int)(roll*8)))/60d;
    }
    void TetherDown(World w,CharacterId animal)
    {
        if(!tethers.TryGetValue(animal,out var t))return;
        t.ThrowAt=-1;
        t.Since=TetherAI.Awake(Resolve(w,animal))?w.GameHours:-1;
    }
    void TameInputs(World w,IReadOnlyList<SimCommand> commands)
    {
        foreach(var cmd in commands)if(cmd is TameOrder order)HandleTame(w,order);
    }
    void HandleTame(World w,TameOrder cmd)
    {
        var actor=cmd.Actor;
        var id=cmd.Animal;
        if(Fleeing(actor) || Fleeing(id))return;
        if(Member(w,actor) is not {Animal:null,Medical.Incapacitated:false,IsImprisoned:false} person ||
            Resolve(w,id) is not {} c || !Eligible(c))return;
        var pos=Position(w,id);
        tethers.TryGetValue(id,out var t);
        if(cmd.Action==TameAction.Release && t is {ThrowAt:>=0}) {ui.Notes.Enqueue(T("RailDown"));return;}
        if(Mounted.ContainsKey(actor) || !person.CarriedBy.IsNone ||
           (person.Carrying!=id && Vector3.DistanceSquared(Position(w,actor),pos)>MathF.Pow(60+c.FootprintRadius,2)))
        {ui.Notes.Enqueue(T("RailBusy"));return;}
        if(cmd.Action==TameAction.Tie && t==null)
        {
            bool carried=person.Carrying==id;
            if(carried)pos=Position(w,actor);
            MeasureEntry(w,c);
            float width=entryBodies.TryGetValue(c,out var body)?body.Size.X*c.Animal.Scale(c.Age):0;
            float radius=Math.Max(c.FootprintRadius,width*.5f);
            float reach=radius+Math.Clamp(MathF.Round(width/10)*5+5,10,30);
            // Work in rail-local axes, so a rotated or indoor rail has the same two sides.
            int side=0;
            BuildSite site=null;
            float best=float.MaxValue;
            bool blocked=false;
            foreach(var candidate in w.Buildings.All)
            {
                if(candidate.Record!=RailRecord || candidate.Owner!=w.Player.Faction || !candidate.Complete ||
                   candidate.Destroyed || candidate.Ruined || candidate.Stowed || candidate.Hibernated ||
                   candidate.Dismantling || (cmd.Rail!=null && candidate.Id!=cmd.Rail))continue;
                var delta=pos-candidate.Position;
                float distance=delta.LengthSquared();
                if(Math.Abs(delta.Y)>=15 || distance>reach*reach || distance>=best)continue;
                float offset=RailOffset(candidate,pos);
                int facing=Math.Sign(offset);
                if(Math.Abs(offset)<1.2f || railState.Values.Any(x=>x.Rail==candidate.Id && x.Side==facing))
                {blocked=true;continue;}
                site=candidate;
                side=facing;
                best=distance;
            }
            if(site==null){ui.Notes.Enqueue(T(blocked?"RailSide":"RailNear"));return;}
            if(!TetherAI.Uncarry(w,actor,id)){ui.Notes.Enqueue(T("RailBusy"));return;}
            ulong key=w.LastingIds.GetOrGive(id).Value;
            var origin=railState.TryGetValue(key,out var old)?old.Origin:pos;
            t=new(){Rail=site.Id,Side=side,Point=pos,Origin=origin,Since=TetherAI.Awake(c)?w.GameHours:-1};
            railState[key]=t;
            tethers.Add(id,t);
            TetherAI.Hold(w,id,t.Point);
            TameRope.Update(w,id,RailRing(site,t.Side));
            return;
        }
        if(t==null || cmd.Rail!=null && cmd.Rail!=t.Rail)return;
        if(cmd.Action==TameAction.Release){Untie(w,id,t,actor);return;}
        if(cmd.Action!=TameAction.Tame)return;
        if(!TetherAI.Awake(c) || t.ThrowAt>=0 || t.Minutes(w.GameHours)>0){ui.Notes.Enqueue(T("RailWait"));return;}
        int cost=TameFood.Cost(c);
        if(cmd.Cost!=0 && cmd.Cost!=cost){ui.Notes.Enqueue(T("RailWait"));return;}
        if(!TameRecruit.Can(w,actor,id)){ui.Notes.Enqueue(T("RailFull"));return;}
        if(!TameFood.Spend(person,cost,()=>{
            TetherAI.Free(w,id);
            if(TameRecruit.Join(w,actor,id))return true;
            TetherAI.Hold(w,id,t.Point);
            return false;
        }))
        {
            float missing=cost-TameFood.Available(person);
            ui.Notes.Enqueue(missing>0?T("RailFood",missing):T("RailFull"));return;
        }
        TameRope.Clear(w,id);
        tethers.Remove(id);
        railState.Remove(c.LastingId.Value);
        ui.Notes.Enqueue(T("RailDone"));
    }
    void Untie(World w,CharacterId id,Tether t,CharacterId actor)
    {
        var c=Resolve(w,id);
        if(c==null)return;
        var key=c.LastingId.Value;
        TameRope.Clear(w,id);
        TetherAI.Free(w,id);
        tethers.Remove(id);
        railState.Remove(key);
        if(c.IsPlayer || c.Medical.Dead)return;
        TetherAI.ReturnBridle(w,actor,id);
        if(!TetherAI.Release(w,id,t.Origin))railState[key]=new(){Origin=t.Origin,Returning=true};
    }
    void TickTethers(World w)
    {
        if(railState.Count==0)return;
        foreach(var (key,t) in railState.ToArray())
        {
            var id=w.LastingIds.Find(new(key));
            if(Resolve(w,id) is not {} c)continue;
            if(t.Rail.Length==0)
            {
                if(t.Returning ? TetherAI.Release(w,id,t.Origin) : c.CarriedBy.IsNone && !Eligible(c))
                    railState.Remove(key);
                continue;
            }
            tethers[id]=t;
            var site=w.Buildings.Find(t.Rail);
            if(c.Medical.Dead || c.IsPlayer || site==null || site.Destroyed || site.Ruined || !TetherAI.Bridled(c))
            {
                if(t.ThrowAt>=0)ThrowTetherRider(w,Mounted.FirstOrDefault(x=>x.Value==id).Key);
                Untie(w,id,t,CharacterId.None);
                continue;
            }
            TetherAI.Hold(w,id,t.Point);
            TameRope.Update(w,id,RailRing(site,t.Side));
            if(t.ThrowAt>=0)
            {
                if(w.GameHours>=t.ThrowAt)ThrowTetherRider(w,Mounted.FirstOrDefault(x=>x.Value==id).Key);
            }
            else if(!TetherAI.Awake(c))t.Since=-1;
            else if(t.Since<0)t.Since=w.GameHours;
        }
    }
}
