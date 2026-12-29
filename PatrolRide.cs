using System;
using System.Collections.Generic;
using Meitou.Simulation.Locks;
using System.Linq;
using System.Numerics;
using Meitou.Simulation;
using Meitou.Simulation.Movement;

namespace AshenRiders;

public sealed partial class Seats
{
    void CheckPatrols(World w)
    {
        if(patrols.Count==0)return;
        var t=w.Characters;
        foreach(var (id,link) in patrols.ToArray())
        {
            var animal=link.Animal;
            var rider=Resolve(w,id);
            var beast=Resolve(w,animal);
            // A streamed-out participant can return under a new slot.
            if(rider==null || beast==null){ForgetPatrol(w,id,link,false);continue;}
            if(!ValidPair(w,link,rider,beast))
            {
                if(beast.Medical?.Dead==true && Mounted.ContainsKey(id))FallNow(w,id,false);
                ForgetPatrol(w,id,link,true);
                continue;
            }
            if(Mounted.ContainsKey(id) || bolting.Contains(animal))continue;
            if(!Available(rider) || !Available(beast) || rider.InCombat || beast.InCombat ||
               rider.InSomething!=HeldState.None || beast.InSomething!=HeldState.None ||
               rider.StaggeredUntil>w.Tick || !LegsReady(rider) || !LegsReady(beast) ||
               t.Next[id.Slot].Dormant || t.Next[animal.Slot].Dormant)continue;
            var here=Position(w,id);
            var at=Position(w,animal);
            if(link.State is "door" or "inside")
            {
                if(OnWay(t.Next[animal.Slot].Flags))Stop(w,animal);
                if(w.Sight.PlaceAtPoint(here)>=0)
                {
                    if(link.State!="inside")SetPatrolState(w,id,link,"inside");
                    continue;
                }
                if(link.State=="door" && OnWay(t.Next[id.Slot].Flags) &&
                   WaitOutside(w,animal,PatrolGoal(w,id,rider)))continue;
            }
            if(w.Sight.PlaceAtPoint(here)>=0)continue;
            float reach=Math.Max(12,beast.FootprintRadius+rider.FootprintRadius+5);
            if(Vector3.DistanceSquared(at,here)>reach*reach || Math.Abs(at.Y-here.Y)>=10)
            {
                if(w.Tick%15==0)MovementSystem.GoToAt(t,animal.Slot,here,t.Next[id.Slot].Mode);
                continue;
            }
            Mounted[id]=animal;
            SetPatrolState(w,id,link,"seat");
            Seat(w,id,animal,rider,beast);
        }
    }

    static Vector3 PatrolGoal(World w,CharacterId id,CharacterCold rider)
    {
        ref var who=ref w.Characters.Next[id.Slot];
        var flat=who.Goal;
        float y=rider.GoalHeightAt==flat && float.IsFinite(rider.GoalHeight)?rider.GoalHeight:who.Position.Y;
        return new(flat.X,y,flat.Y);
    }

    void RidePatrol(World w,CharacterId id,CharacterId animal)
    {
        var t=w.Characters;
        var rider=Resolve(w,id);
        var beast=Resolve(w,animal);
        if(!Available(rider) || !Available(beast)){Down(w,id);return;}
        ref var who=ref t.Next[id.Slot];
        if(who.Dormant || t.Next[animal.Slot].Dormant)return;
        if(rider.InCombat || beast.InCombat || runs.ContainsKey(id) ||
           who.Task==(byte)CharacterTask.Attack)
            CombatPlan(w,id,animal,rider,beast);
        else
        {
            poses[id]=poses.GetValueOrDefault(id) with {Combat=false,Yaw=0,Lean=0};
            if(OnWay(who.Flags))
            {
                var goal=PatrolGoal(w,id,rider);
                if(WaitOutside(w,animal,goal))
                {
                    if(PatrolDoor(w,id,animal,rider,beast,goal))return;
                }
                else
                {
                    if(autoApproach.TryGetValue(animal,out var route) && route.Outside)EndApproach(w,animal);
                    Drive(w,id,animal,CharacterId.None,goal,(CharacterTask)who.Task,rider.ArriveWithin);
                }
            }
            else EndApproach(w,animal);
        }
        Seat(w,id,animal,rider,beast);
    }

    bool PatrolDoor(World w,CharacterId id,CharacterId animal,CharacterCold rider,CharacterCold beast,Vector3 goal)
    {
        var t=w.Characters;
        if(!autoApproach.TryGetValue(animal,out var route) || !route.Outside ||
           Vector3.DistanceSquared(route.Goal,goal)>=4)
        {
            Drive(w,id,animal,CharacterId.None,goal,CharacterTask.GoTo);
            if(!autoApproach.TryGetValue(animal,out route) || !route.Outside)return false;
        }
        var building=w.Walkability.InteriorNear(goal,10);
        if(building==null || KeptOutPoint(w,animal.Slot,building,goal) is not {} door)return false;
        var delta=Position(w,animal)-(route.Stairs?.Wait??door);
        float reach=Math.Max(10,beast.FootprintRadius+5);
        if(delta.X*delta.X+delta.Z*delta.Z>reach*reach)return false;
        try
        {
            if(route.Stairs is {} stairs)
            {
                if(!stairs.Clear(w,Position(w,animal),beast.FootprintRadius))return false;
                entryLanding=(id,stairs);
                if(!LandingPoint(w,id,animal,rider,beast).HasValue)return false;
            }
            var task=(CharacterTask)t.Next[id.Slot].Task;
            Down(w,id);
            SetPatrolState(w,id,patrols[id],"door");
            Stop(w,animal);
            t.Next[animal.Slot].Velocity=Vector3.Zero;
            beast.AgentSpeed=0;
            SetTask(t,id.Slot,task);
            MovementSystem.AimAt(t,id.Slot,goal,t.Next[id.Slot].Mode);
            return true;
        }
        finally { entryLanding=null; }
    }
}
