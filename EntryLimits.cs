using System;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Meitou.Simulation;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Movement;

namespace AshenRiders;

public sealed partial class Seats
{
    // AnimalEntry is called during parallel planning and has no World parameter.
    // Prepare the bare mesh in the serial phase. Growth is evaluated at the door.
    sealed record EntryBody(string Mesh,Vector2 Size);
    static readonly ConditionalWeakTable<CharacterCold,EntryBody> entryBodies=new();
    void MeasureEntry(World w,CharacterCold beast)
    {
        var mesh=beast.Appearance?.BodyMesh;
        if(entryBodies.TryGetValue(beast,out var body) && body.Mesh==mesh)return;
        var size=surfaces.Get(w,mesh)?.Dimensions ??
            new Vector2(beast.Race?.HullX??0,beast.Race?.HullY??0);
        entryBodies.AddOrUpdate(beast,new(mesh,size));
    }

    internal static bool Oversized(float height,float width)=>height>2.5f && width>1f;

    static bool EntrySize(CharacterCold beast,out bool large)
    {
        large=false;
        if(beast is not {Animal:not null} || Settings.Current.Get("LimitEntry")==0 ||
           !entryBodies.TryGetValue(beast,out var body) || body.Size.X<=0 || body.Size.Y<=0)return false;
        float scale=beast.Animal.Scale(beast.Age);
        large=Oversized(body.Size.Y*scale/10,body.Size.X*scale/10);
        return true;
    }

    internal static bool EntryLimited(CharacterCold beast)=>EntrySize(beast,out bool large) && large;

    // Replace the footprint test only. Race restrictions and the building's
    // own allowances still apply, except that a large animal always waits.
    [HarmonyPatch(typeof(AnimalEntry),"MayEnter")]
    static class AnimalSize
    {
        static void Postfix(CharacterCold __0,ref bool __result)
        {
            if(EntrySize(__0,out bool large))__result=!large && __0.Race?.CanEnterBuildings!=false;
        }
    }

    [HarmonyPatch(typeof(AnimalEntry),"KeptOut",new[]{typeof(CharacterCold),typeof(bool),typeof(bool)})]
    static class AnimalDoor
    {
        static void Postfix(CharacterCold __0,ref bool __result)
        {
            if(EntryLimited(__0))__result=true;
        }
    }

    // Plain following (without a formation slot) and combat steering can
    // bypass AnimalDoorAim. Clip only an actual crossing, preserving the
    // follow order so the animal can move again when the leader comes out.
    [HarmonyPatch(typeof(MovementSystem),"MoveCharacter")]
    static class AnimalThreshold
    {
        static void Postfix(World world,in CharacterHot p,ref CharacterHot n,CharacterCold cold)
        {
            if(cold is not {Animal:not null,InSomething:HeldState.None} ||
               !cold.CarriedBy.IsNone || cold.IsImprisoned || cold.ModHold!=null ||
               p.Position==n.Position || !EntryLimited(cold))return;
            int place=world.Sight.PlaceAtPoint(n.Position);
            if(place<0 || world.Sight.PlaceAtPoint(p.Position)==place)return;
            n.Position=p.Position;
            n.Velocity=Vector3.Zero;
            cold.AgentSpeed=0;
        }
    }

    internal static bool WaitOutside(World w,CharacterId animal,Vector3 goal)=>
        EntryLimited(Actor(w,animal)) && Outside(w,animal,goal);

    // Leave the move in the rider's native queue. PassengerPath holds the
    // pedestrian path until the mount has delivered its passenger to the door.
    internal bool EntryMove(World w,CharacterId id,CharacterId animal,MoveOrder order)
    {
        var goal=order.Points!=null && order.Points.TryGetValue(id,out var own)?own:order.Target;
        // Keep the walk indoors and its queued continuation on the passenger.
        // An existing outdoor waypoint still belongs to the mount.
        if(order.Queued && Member(w,id)?.OrderQueue.Front is {IsMove:true} prior &&
            WaitOutside(w,animal,prior.Point))return true;
        if(!WaitOutside(w,animal,goal))return false;
        if(order.Queued)return true;
        EndApproach(w,animal);
        StopOrders(w,animal);
        return true;
    }

    readonly record struct StairStop(Vector3 Edge,Vector3 Outward,Vector3 Wait)
    {
        internal bool Clear(World w,Vector3 p,float radius)=>
            Vector3.Dot(p-Edge,Outward)>=radius+1 &&
            Math.Abs(p.Y-w.Walkability.TerrainHeight(p.X,p.Z))<=2 &&
            w.Sight.PlaceAtPoint(p)<0;
    }

    // The usual Outer point is a fixed 48 units from the doorway. Trace the
    // walking surface from the sill down to the actual terrain instead of
    // assuming the stairs end at that point. Do this once per new approach.
    static bool FindStairStop(World w,string building,CharacterCold beast,Vector3 outer,out StairStop? stop)
    {
        stop=null;
        var door=w.Fixtures.DoorsByBuilding[building].FirstOrDefault(d=>d.DoorIndex==0);
        if(door==null || w.Fixtures.DoorSpotOf(door) is not {} spot)return true;
        var away=DoorPoints.Away(spot,door.Position);
        var axis=new Vector3(away.X,0,away.Y);
        var nav=w.Walkability;
        float y=spot.Foot;
        float outerDistance=Vector3.Dot(outer-spot.Centre,axis);
        float clearance=Math.Max(5,beast.FootprintRadius)+4;
        float edge=0;
        bool raised=false;
        // Require a continuous approach on natural ground, including a margin
        // in front of the animal. This excludes intermediate stair landings.
        for(int distance=2;distance<=240;distance+=2)
        {
            var p=spot.Centre+axis*distance;
            float previous=y;
            p.Y=nav.GroundHeight(p.X,p.Z,y);
            float terrain=nav.TerrainHeight(p.X,p.Z);
            if(float.IsFinite(p.Y))y=p.Y;
            bool elevated=y-terrain>1.5f || previous-y>1;
            raised|=elevated;
            if(elevated || !float.IsFinite(p.Y) || !float.IsFinite(terrain) ||
               Math.Abs(y-terrain)>1.5f || !nav.IsWalkable(p.X,p.Z,y) || w.Sight.PlaceAtPoint(p)>=0)
            {
                edge=distance;
                continue;
            }
            if(distance<outerDistance || distance-edge<clearance)continue;
            if(raised || edge>=outerDistance)
                stop=new(spot.Centre+axis*edge,axis,p);
            return true;
        }
        return !raised;
    }

    // Valid only during the serial landing check and the matching Down().
    // Manual dismounts, falls and other riders never inherit the restriction.
    (CharacterId Rider,StairStop Stairs)? entryLanding;
    bool EntryLanding(World w,CharacterId id,Vector3 p,float radius)=>
        entryLanding is not {} limit || id!=limit.Rider || limit.Stairs.Clear(w,p,radius);

    void EntryTick(World w)
    {
        if(Mounted.Count==0 || Settings.Current.Get("LimitEntry")==0)return;
        foreach(var (id,animal) in Mounted.ToArray())
        {
            if(!autoApproach.TryGetValue(animal,out var route) || !route.Outside ||
               route.Task is CharacterTask.Attack or CharacterTask.Follow ||
               Member(w,id) is not {} rider || !Available(rider) ||
               Member(w,animal) is not {} beast || !Available(beast) ||
               !EntryLimited(beast) || Locked(beast,true) || Directed(beast) ||
               rider.OrderQueue.Front is not {} order)continue;
            var table=w.Characters;
            if((CharacterTask)table.Next[id.Slot].Task!=route.Task)continue;
            var goal=route.Goal;
            if(order.IsMove)
            {
                if(Vector3.DistanceSquared(order.Point,goal)>=4)continue;
            }
            else if(!route.Target.IsNone)
            {
                if(order.Target!=route.Target || Resolve(w,route.Target)==null)continue;
                goal=Position(w,route.Target);
            }
            var key=w.Walkability.InteriorNear(goal,10);
            if(key==null || KeptOutPoint(w,animal.Slot,key,goal) is not {} door || door==goal ||
               w.SystemOf<LockSystem>()?.CanEnter(w,id.Slot,goal)==false)continue;
            var approach=route.Stairs?.Wait??door;
            var delta=Position(w,animal)-approach;
            float reach=Math.Max(10,beast.FootprintRadius+5);
            // DoorPoints returns the centre height of the fixture. The usable
            // approach can be on the ground several metres below the doorway.
            if(delta.X*delta.X+delta.Z*delta.Z>reach*reach)continue;
            if(Math.Abs(delta.Y)>15 && beast.WalkEnd!=WalkEnd.Finished)
            {
                float ground=w.Walkability.GroundHeight(approach.X,approach.Z,Position(w,animal).Y);
                if(!float.IsFinite(ground) || Math.Abs(ground-Position(w,animal).Y)>15)continue;
            }
            var facing=rider.ArrivalFacing;
            float within=rider.ArriveWithin;
            try
            {
                if(route.Stairs is {} stairs)
                {
                    if(!stairs.Clear(w,Position(w,animal),beast.FootprintRadius))continue;
                    entryLanding=(id,stairs);
                    if(!LandingPoint(w,id,animal,rider,beast).HasValue)continue;
                }
                EndApproach(w,animal);
                table.Next[animal.Slot].Velocity=Vector3.Zero;
                beast.AgentSpeed=0;
                Down(w,id);
            }
            finally { entryLanding=null; }
            // Down places the pedestrian in Idle. Recover the original task
            // and its destination without replacing the order or its queue.
            SetTask(table,id.Slot,route.Task);
            MovementSystem.AimAt(table,id.Slot,goal,table.Next[id.Slot].Mode);
            rider.OrderMove=order.IsMove;
            rider.ArrivalFacing=facing;
            rider.ArriveWithin=within;
        }
    }
}
