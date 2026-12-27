using System;
using System.Collections.Generic;
using System.Numerics;
using HarmonyLib;
using Meitou.Simulation;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;

namespace AshenRiders;

public sealed partial class Seats
{
    // One route per mount. A destination may be a moving character, a work
    // site, a door or just a position. The task always belongs to the rider.
    readonly record struct Route(CharacterTask Task,CharacterId Target,Vector3 Goal,bool Outside);
    readonly Dictionary<CharacterId,Route> autoApproach=new();
    static bool Directed(CharacterCold beast) =>
        beast.OrderQueue.Front?.IsMove==true;

    internal void ManualRoute(World w,CharacterId id,CharacterId animal)
    {
        autoApproach.Remove(animal);
        if(id.IsNone || Member(w,id) is not {} rider) return;
        var task=(CharacterTask)w.Characters.Next[id.Slot].Task;
        if(!rider.FollowOrder.IsNone || task is not (CharacterTask.Idle or CharacterTask.Attack))
            PlayerOrders.Stop(w,id.Slot,rider);
    }

    void EndApproach(World w,CharacterId animal)
    {
        if(autoApproach.Remove(animal) && Member(w,animal) is {} c &&
            w.Characters.Next[animal.Slot].Task==(byte)CharacterTask.GoTo &&
            !Directed(c)) Stop(w,animal);
    }

    // Do not submit a second, humanoid path for a passenger. Keep its goal
    // pending until Meitou finishes or rejects the animal's walk.
    [HarmonyPatch(typeof(MovementSystem),"SubmitPath")]
    static class PassengerPath
    {
        static bool Prefix(World world,int slot,CharacterCold cold)=>
            cold.ModHold?.By.Owner!=Owner || world.SystemOf<Seats>() is not {} s ||
            !s.Mounted.ContainsKey(world.Characters.IdOf(slot));
    }

    // Same building filter as MovePoints for a normal order to this animal.
    static readonly Func<World,int,string,Vector3,Vector3?> KeptOutPoint=
        AccessTools.Method(typeof(MovementSystem),"KeptOutPoint").CreateDelegate<Func<World,int,string,Vector3,Vector3?>>();

    void Drive(World w,CharacterId id,CharacterId animal,CharacterId target,Vector3 goal,CharacterTask task,float within=0)
    {
        var t=w.Characters;
        ref var hot=ref t.Next[animal.Slot];
        var beast=t.Cold(animal.Slot);
        if(autoApproach.TryGetValue(animal,out var prior) && prior.Task==task && prior.Target==target)
        {
            if(Vector3.DistanceSquared(prior.Goal,goal)<4)
            {
                if((hot.Flags&7)!=0) return;
                if(beast.WalkEnd is WalkEnd.Finished or WalkEnd.Failed)
                {
                    if(prior.Outside || beast.WalkEnd==WalkEnd.Failed)
                        MovementSystem.FailWalk(w,id.Slot);
                    else MovementSystem.FinishWalk(w,id.Slot);
                    autoApproach.Remove(animal);
                    return;
                }
            }
            if(w.Tick%10!=0) return;
        }
        else if(Directed(beast)) StopOrders(w,animal);
        var building=w.Walkability.InteriorNear(goal,10);
        Vector3? door=building==null?null:KeptOutPoint(w,animal.Slot,building,goal);
        if(door.HasValue && door.Value==goal)
        {
            // The building excludes this animal and there is no door point.
            EndApproach(w,animal);
            MovementSystem.FailWalk(w,id.Slot);
            return;
        }
        autoApproach[animal]=new Route(task,target,goal,door.HasValue);
        MovementSystem.GoToAt(t,animal.Slot,door??goal,hot.Mode);
        beast.ArriveWithin=door.HasValue?0:within;
    }

    // Mirror the current *movement request*, irrespective of who started it
    // (context menu, queued order or active job). Never mirror the job list.
    bool RouteWork(World w,CharacterId id,CharacterId animal,CharacterCold rider,CharacterCold beast)
    {
        ref var who=ref w.Characters.Next[id.Slot];
        var task=(CharacterTask)who.Task;
        if(task is CharacterTask.Attack or CharacterTask.Follow or CharacterTask.Idle ||
            TreatingMount(w,id,animal)) return false;
        var other=rider.Running?.Target ?? rider.OrderQueue.Front?.Target ?? CharacterId.None;
        if(task==CharacterTask.Loot)
        {
            other=rider.CarryTarget;
            foreach(var seat in w.Players.Seats)
                if(seat.LootOpener==id && seat.OpenLoot==other)
                {
                    EndApproach(w,animal);
                    return true;
                }
        }
        if(Directed(beast) && rider.OrderQueue.Front==null) return true;
        bool named=task is CharacterTask.Talk or CharacterTask.Loot or CharacterTask.Treat;
        if(task==CharacterTask.Treat) other=rider.TreatTarget;
        if(named && (other==animal || other==id || !w.Characters.TryResolveNext(other,out _)))
        {
            EndApproach(w,animal);
            return true;
        }
        if(named && task!=CharacterTask.Treat)
        {
            Drive(w,id,animal,other,Position(w,other),task);
            return true;
        }
        if((who.Flags&7)==0)
        {
            EndApproach(w,animal);
            return true;
        }
        var flat=who.Goal;
        float y=rider.GoalHeightAt==flat && float.IsFinite(rider.GoalHeight)?rider.GoalHeight:who.Position.Y;
        var point=new Vector3(flat.X,y,flat.Y);
        Drive(w,id,animal,other,point,task,rider.ArriveWithin);
        return true;
    }
}
