using System;
using System.Collections.Generic;
using System.Numerics;
using HarmonyLib;
using Meitou.Simulation;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Player;

namespace AshenRiders;

public sealed partial class Seats
{
    // One route per mount. A destination may be a moving character, a work
    // site, a door or just a position. The task always belongs to the rider.
    readonly record struct Route(CharacterTask Task,CharacterId Target,Vector3 Goal,bool Outside,
        StairStop? Stairs=null);
    readonly Dictionary<CharacterId,Route> autoApproach=new();
    static bool Directed(CharacterCold beast) =>
        beast.OrderQueue.Front?.IsMove==true;

    internal void ManualRoute(World w,CharacterId id,CharacterId animal)
    {
        autoApproach.Remove(animal);
        if(id.IsNone || Member(w,id) is not {} rider) return;
        if(TreatingMount(w,id,animal)) return;
        var task=(CharacterTask)w.Characters.Next[id.Slot].Task;
        if(!rider.FollowOrder.IsNone || task is not (CharacterTask.Idle or CharacterTask.Attack))
            PlayerOrders.Stop(w,id.Slot,rider);
    }

    void EndApproach(World w,CharacterId animal)
    {
        if(!autoApproach.Remove(animal,out var route) || Actor(w,animal) is not {} c ||
           Directed(c)) return;
        ref var hot=ref w.Characters.Next[animal.Slot];
        if(hot.Task==(byte)CharacterTask.GoTo) Stop(w,animal);
        // Stop clears the path but preserves momentum. Do not coast through a
        // body or a shop counter when the action opens before the route ends.
        if(route.Task is (CharacterTask.Loot or CharacterTask.Talk) &&
           hot.Task==(byte)CharacterTask.Idle)
        {
            hot.Velocity=Vector3.Zero;
            c.AgentSpeed=0;
        }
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
        if(Actor(w,animal) is not {} mount || Locked(mount,true)) return;
        var t=w.Characters;
        ref var hot=ref t.Next[animal.Slot];
        var beast=t.Cold(animal.Slot);
        if(autoApproach.TryGetValue(animal,out var prior) && prior.Task==task && prior.Target==target)
        {
            if(Vector3.DistanceSquared(prior.Goal,goal)<4)
            {
                if(OnWay(hot.Flags)) return;
                if(beast.WalkEnd is WalkEnd.Finished or WalkEnd.Failed)
                {
                    if(prior.Outside) { Denied(w,id,animal,goal); return; }
                    if(beast.WalkEnd==WalkEnd.Failed)
                        MovementSystem.FailWalk(w,id.Slot);
                    else MovementSystem.FinishWalk(w,id.Slot);
                    autoApproach.Remove(animal);
                    return;
                }
            }
            if(w.Tick%10!=0) return;
        }
        else if(Directed(beast)) StopOrders(w,animal);
        // The native entry check also covers shut, unlocked doors in 0.57.
        int walker=WaitOutside(w,animal,goal)?id.Slot:animal.Slot;
        if(w.SystemOf<LockSystem>() is {} locks && !locks.CanEnter(w,walker,goal))
        {
            Denied(w,id,animal,goal);
            return;
        }
        var building=w.Walkability.InteriorNear(goal,10);
        Vector3? door=building==null?null:KeptOutPoint(w,animal.Slot,building,goal);
        if(door.HasValue && door.Value==goal)
        {
            // The building excludes this animal and there is no door point.
            Denied(w,id,animal,goal);
            return;
        }
        StairStop? stairs=null;
        if(door.HasValue && walker==id.Slot && task is not (CharacterTask.Attack or CharacterTask.Follow) &&
           !FindStairStop(w,building,beast,door.Value,out stairs))
        {
            Denied(w,id,animal,goal);
            return;
        }
        autoApproach[animal]=new Route(task,target,goal,door.HasValue,stairs);
        // Meitou brakes for the last path point, not for ArriveWithin.
        // Leave the actual target and building check intact. Only shorten a
        // walk to a valid spot on this floor; otherwise use the native path.
        var waypoint=stairs?.Wait??door??goal;
        if(!door.HasValue && within>3 && task is (CharacterTask.Loot or CharacterTask.Talk))
        {
            var toward=hot.Position-goal;
            toward.Y=0;
            if(toward.LengthSquared()>within*within)
            {
                var stop=goal+Vector3.Normalize(toward)*(within-2);
                stop.Y=w.Walkability.GroundHeight(stop.X,stop.Z,hot.Position.Y);
                if(float.IsFinite(stop.Y) && Math.Abs(stop.Y-goal.Y)<(task==CharacterTask.Loot?19:34) &&
                    w.Walkability.IsWalkable(stop.X,stop.Z,stop.Y) && !Outside(w,animal,stop))
                {
                    waypoint=stop;
                    within=0;
                }
            }
        }
        MovementSystem.GoToAt(t,animal.Slot,waypoint,hot.Mode);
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
        if(Directed(beast) && (rider.OrderQueue.Front==null ||
            rider.OrderQueue.Front.IsMove && WaitOutside(w,animal,rider.OrderQueue.Front.Point)))return true;
        bool named=task is CharacterTask.Talk or CharacterTask.Loot or CharacterTask.Treat;
        if(task==CharacterTask.Treat) other=rider.TreatTarget;
        if(named && (other==animal || other==id || !w.Characters.TryResolveNext(other,out _)))
        {
            EndApproach(w,animal);
            return true;
        }
        if(named && task!=CharacterTask.Treat)
        {
            // Stop just inside the same radius used by the native action.
            bool talk=task==CharacterTask.Talk;
            float radius=talk || AshenRiders.Reach.Applies(w,id.Slot,other.Slot)
                ? AshenRiders.Reach.Radius(w,other.Slot,true,talk):0;
            var at=Position(w,other);
            var delta=at-Position(w,animal);
            if(Math.Abs(delta.Y)>=(talk?35:20) || WaitOutside(w,animal,at)) radius=0;
            if(delta.X*delta.X+delta.Z*delta.Z<radius*radius)
            {
                EndApproach(w,animal);
                return true;
            }
            float within=Math.Max(0,radius-1);
            Drive(w,id,animal,other,at,task,within);
            return true;
        }
        if(!OnWay(who.Flags))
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
