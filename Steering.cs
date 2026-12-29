using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using HarmonyLib;
using Meitou.Simulation;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;
using Meitou.Simulation.Locks;
using Meitou.Data.Gameplay.Ai;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Production;
using Meitou.Simulation.Combat;

namespace AshenRiders;

public sealed partial class Seats
{
    // DoorWay belongs to OnItsWay since 0.57. Keep a fallback for older clients.
    static readonly ushort travelling=Enum.TryParse<MoveFlags>("OnItsWay",out var mask)
        ? (ushort)mask : (ushort)MoveFlags.AnyPath;
    static bool OnWay(ushort flags)=>(flags&travelling)!=0;
    internal static bool Locked(CharacterCold beast,bool ridden)=>
        beast is {IsPlayer:true} && BridleItem.SupportedAnimal(beast) &&
        Settings.Current.Get(ridden?"RequireMounted":"RequireLoose")!=0 && !BridleItem.Equipped(beast);

    const CharacterOrders looseMask=JobSwitches|CharacterOrders.Block|CharacterOrders.Passive|CharacterOrders.Hold;
    sealed record Bookmark(CharacterOrders Orders,Vector3? Hold,ulong Follow,bool Guard,ulong Leader);
    readonly SortedDictionary<ulong,Bookmark> loose=new();
    readonly HashSet<CharacterId> noSteering=new();
    readonly Dictionary<CharacterId,Vector3> roaming=new();
    readonly Dictionary<CharacterId,Vector3> origins=new();

    internal bool BlockOrder(World w,int slot,OrderEntry order)
    {
        var id=w.Characters.IdOf(slot);
        if(Fleeing(id))return true;
        if(Mounted.TryGetValue(id,out var mount))
            return (order.IsMove || PermaJobs.Follows(order.Row)) &&
                (Tethered(w,mount) || Locked(Member(w,mount),true));
        return Locked(Member(w,id),Mounted.ContainsValue(id));
    }

    // Filter the resolved order, not the selection. Empty input lists mean
    // "use the selection", so never send an empty rewritten command back.
    [HarmonyPatch(typeof(World),nameof(World.Ordered))]
    static class SteeringOrders
    {
        static void Postfix(World __instance,SimCommand __0,ref IReadOnlyList<CharacterId> __result)
        {
            if(__0 is AttackOrder {Defensive:true} || __0 is not (OrderCommand or StopCommand or OrdersCommand or RunSpeedCommand or
                ManoeuvreCommand or StandUpCommand or AddJob or AddOrderJob) ||
                __result.Count==0 || __instance.SystemOf<Seats>() is not {} s)return;
            List<CharacterId> allowed=null;
            for(int i=0;i<__result.Count;i++)
            {
                var id=__result[i];
                bool skip=s.Fleeing(id) || (s.Mounted.TryGetValue(id,out var animal)
                    ? __0 is MoveOrder or FollowOrder &&
                        (Tethered(__instance,animal) || Locked(Member(__instance,animal),true))
                    : Locked(Member(__instance,id),s.Mounted.ContainsValue(id)));
                if(skip) allowed??=__result.Take(i).ToList();
                else allowed?.Add(id);
            }
            if(allowed!=null)__result=allowed;
        }
    }

    static bool Interacting(World w,CharacterId who,CharacterId animal)
    {
        if(who.IsNone || who==animal || Member(w,who) is not {Animal:null} c ||
            c.Medical?.Incapacitated==true || c.Medical?.Dead==true)return false;
        foreach(var seat in w.Players.Seats)
            if((seat.LootWalker==who && seat.OpeningLoot==animal) ||
               (seat.LootOpener==who && seat.OpenLoot==animal))return true;
        var task=(CharacterTask)w.Characters.Next[who.Slot].Task;
        if(task==CharacterTask.Treat && c.TreatTarget==animal)return true;
        if(task is CharacterTask.Loot or CharacterTask.PickUp && c.CarryTarget==animal)return true;
        if(c.Running is {} running && running.Target==animal &&
            !PermaJobs.Follows(running.Row) && task!=CharacterTask.Attack)return true;
        return c.OrderQueue.Front is {} order && order.Target==animal &&
            !PermaJobs.Follows(order.Row) && task!=CharacterTask.Attack;
    }

    bool PauseFollowing(World w,CharacterId id)
    {
        if(Waiting(id)) return true;
        if(Member(w,id) is not {Animal:not null} c)return false;
        var target=c.FollowOrder;
        if(target.IsNone)target=FollowOf(c)?.Target??c.Running?.Target??CharacterId.None;
        return Interacting(w,target,id);
    }

    bool Approached(World w,CharacterId id)
    {
        if(Waiting(id))return true;
        foreach(var squad in w.Squads.All)
            if(squad.Faction==w.Player.Faction)
                foreach(var who in squad.Members)
                    if(Interacting(w,who,id))return true;
        return false;
    }

    void LeaveLoose(World w,CharacterId id,CharacterCold beast)
    {
        if(!loose.Remove(beast.LastingId.Value,out var prior))return;
        StopRoam(w,id);
        beast.Orders=(beast.Orders&~looseMask)|prior.Orders;
        beast.HoldPoint=prior.Hold;
        beast.Replan=true;
        if(prior.Follow!=0 && Available(beast) && !Locked(beast,false) && beast.OrderQueue.Count==0 &&
            !(beast.SavedOrders?.Count>0))
            Follow(w,id,w.LastingIds.Find(new(prior.Follow)),prior.Guard);
    }

    void StopRoam(World w,CharacterId id)
    {
        origins.Remove(id);
        if(roaming.Remove(id) && Member(w,id)!=null &&
            w.Characters.Next[id.Slot].Task==(byte)CharacterTask.GoTo)Stop(w,id);
    }

    static bool CanLead(World w,CharacterId id,int squad)=>
        Member(w,id) is {Animal:null} person && person.SquadId==squad && Available(person);

    CharacterId Leader(World w,CharacterId id,CharacterCold beast,ulong key,Bookmark state)
    {
        if(state.Leader!=0)
        {
            var old=w.LastingIds.Find(new(state.Leader));
            if(CanLead(w,old,beast.SquadId))return old;
        }
        var leader=CharacterId.None;
        float best=float.MaxValue;
        var squad=w.Squads.Find(beast.SquadId);
        if(squad!=null)
            foreach(var who in squad.Members)
                if(CanLead(w,who,beast.SquadId))
                {
                    float d=Vector3.DistanceSquared(Position(w,who),Position(w,id));
                    if(d<best){best=d;leader=who;}
                }
        ulong selected=leader.IsNone?0:w.LastingIds.GetOrGive(leader).Value;
        if(selected!=state.Leader)loose[key]=state with {Leader=selected};
        return leader;
    }

    void Roam(World w,CharacterId id,CharacterCold beast,CharacterId leader)
    {
        ref var hot=ref w.Characters.Next[id.Slot];
        if(!Available(beast) || beast.InCombat || (CharacterTask)hot.Task is not
           (CharacterTask.Idle or CharacterTask.GoTo or CharacterTask.Wander) || Approached(w,id))
        {
            StopRoam(w,id);
            return;
        }
        if(!leader.IsNone)
        {
            origins.Remove(id);
            var goal=Position(w,leader);
            float gap=Math.Max(22,beast.FootprintRadius+14);
            float dist=Vector3.DistanceSquared(hot.Position,goal);
            if(dist<gap*gap){StopRoam(w,id);return;}
            if(roaming.TryGetValue(id,out var previous) && OnWay(hot.Flags) &&
                (w.Tick%15!=0 || Vector3.DistanceSquared(previous,goal)<25))return;
            if(dist<gap*gap*1.7f && !roaming.ContainsKey(id))return;
            if(Outside(w,id,goal) || w.SystemOf<LockSystem>()?.CanEnter(w,id.Slot,goal)==false)
            {StopRoam(w,id);return;}
            // Avoid retrying a failed path on every tick.
            if(roaming.ContainsKey(id) && beast.PathFailed && w.Tick%30!=0)return;
            MovementSystem.GoToAt(w.Characters,id.Slot,goal,hot.Mode);
            beast.ArriveWithin=gap;
            roaming[id]=goal;
            return;
        }
        if(!origins.ContainsKey(id) && roaming.ContainsKey(id))StopRoam(w,id);
        // Short deterministic excursions with a pause between them.
        if(!origins.TryGetValue(id,out var home))origins[id]=home=hot.Position;
        if((w.Tick+id.Slot*17L)%210!=0 || OnWay(hot.Flags))return;
        float angle=(w.Tick/210+id.Slot)*2.399963f;
        var p=home+new Vector3(MathF.Cos(angle)*25,0,MathF.Sin(angle)*25);
        if(!w.Walkability.IsWalkable(p.X,p.Z,p.Y) || Outside(w,id,p) ||
            w.SystemOf<LockSystem>()?.CanEnter(w,id.Slot,p)==false)return;
        MovementSystem.GoToAt(w.Characters,id.Slot,p,hot.Mode);
        roaming[id]=p;
    }

    void ManageTack(World w)
    {
        if(w.Tick%120==0 && loose.Count!=0)
            foreach(var key in loose.Keys.ToArray())
                if(Member(w,w.LastingIds.Find(new(key)))==null)loose.Remove(key);
        foreach(var team in w.Squads.All)
        {
            if(team.Faction!=w.Player.Faction)continue;
            foreach(var id in team.Members)
            {
                if(Member(w,id) is not {Animal:not null} beast)continue;
                if(Mounted.ContainsValue(id))
                {
                    if(Locked(beast,true))
                    {
                        if(noSteering.Add(id))
                        {
                            EndApproach(w,id);
                            StopOrders(w,id);
                        }
                        Roam(w,id,beast,CharacterId.None);
                    }
                    else
                    {
                        loose.Remove(beast.LastingId.Value);
                        if(noSteering.Remove(id))StopRoam(w,id);
                    }
                    continue;
                }
                if(beast.IsImprisoned && beast.Medical?.Dead!=true)continue;
                if(!Locked(beast,false) || beast.Medical?.Dead==true)
                {
                    LeaveLoose(w,id,beast);
                    continue;
                }
                ulong key=w.LastingIds.GetOrGive(id).Value;
                if(key==0)continue;
                if(!loose.TryGetValue(key,out var state))
                {
                    var prior=FollowOf(beast);
                    ulong follow=prior!=null && w.Characters.TryResolveNext(prior.Target,out _)
                        ? w.LastingIds.GetOrGive(prior.Target).Value : 0;
                    loose[key]=state=new(beast.Orders&looseMask,beast.HoldPoint,follow,
                        prior?.Row==TaskType.Bodyguard,0);
                    if(beast.OrderQueue.Count!=0 || beast.OrderMove || !beast.FollowOrder.IsNone)
                        StopOrders(w,id);
                }
                beast.Orders=(beast.Orders&~looseMask)|CharacterOrders.AllJobsOff;
                beast.HoldPoint=null;
                if(beast.Running is {Source:TaskSource.Job,Implicit:false})
                {
                    TaskStart.End(w,id.Slot,TaskEnd.Stopped);
                    beast.Replan=true;
                }
                Roam(w,id,beast,Leader(w,id,beast,key,state));
            }
        }
    }

    void WriteLoose(BinaryWriter output)
    {
        output.Write(loose.Count);
        foreach(var (id,b) in loose)
        {
            output.Write(id);output.Write((int)b.Orders);
            output.Write(b.Hold.HasValue);
            if(b.Hold is {} p){output.Write(p.X);output.Write(p.Y);output.Write(p.Z);}
            output.Write(b.Follow);output.Write(b.Guard);output.Write(b.Leader);
        }
    }
    void ReadLoose(BinaryReader input,int version)
    {
        loose.Clear();roaming.Clear();origins.Clear();noSteering.Clear();
        if(version<6)return;
        int n=input.ReadInt32();
        if(n is <0 or >100000)throw new InvalidDataException("AR loose count");
        for(int i=0;i<n;i++)
        {
            ulong id=input.ReadUInt64();
            var flags=(CharacterOrders)input.ReadInt32();
            Vector3? point=input.ReadBoolean()?new Vector3(input.ReadSingle(),input.ReadSingle(),input.ReadSingle()):null;
            var state=new Bookmark(flags,point,input.ReadUInt64(),input.ReadBoolean(),input.ReadUInt64());
            if(id==0 || (flags&~looseMask)!=0 || !loose.TryAdd(id,state))
                throw new InvalidDataException("AR loose state");
        }
    }
}
