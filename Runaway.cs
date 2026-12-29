using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using HarmonyLib;
using Meitou.Data.World;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Movement;

namespace AshenRiders;

public sealed partial class Seats
{
    // Stable keys go to disk. World slots can change on each activation.
    internal sealed class RunRide
    {
        internal CharacterId Animal;
        internal double Jump,End;
        internal Vector3 Goal;
        internal bool Wild;
        internal long OrderedAt;
    }

    internal readonly Dictionary<CharacterId,RunRide> runaway=new();
    readonly HashSet<CharacterId> bolting=new();
    readonly SortedDictionary<ulong,RunRide> runSave=new();
    internal bool Fleeing(CharacterId id)=>runaway.ContainsKey(id) || bolting.Contains(id);

    bool CanRun(World w,CharacterId rider,CharacterId animal,CharacterCold c)=>
        c is {IsPlayer:false,Animal:not null,InSomething:HeldState.None} &&
        c.Faction!=w.Player.Faction && Settings.Current.Get("Runaway")!=0 &&
        !Tethered(w,animal) && !bolting.Contains(animal) && c.ModHold==null &&
        TameFood.Cost(c)>0 && Available(c) && LegsReady(c) && !Mounted.ContainsValue(animal) &&
        RunPeaceful(w,rider,animal);

    CharacterCold ApproachTarget(World w,CharacterId id,CharacterId animal)
    {
        if(RidingAnimal(w,animal) is {} mount)return mount;
        var c=Resolve(w,animal);
        return CanRun(w,id,animal,c)?c:null;
    }

    void PublishRuns(World w,Roster view)
    {
        foreach(var (id,run) in runaway)
        {
            view.RunAnimals[id]=run.Animal;
            view.RunMinutes[id]=MinutesToJump(w,run);
        }
        if(Settings.Current.Get("Runaway")==0 || view.People.Count==0)return;
        // Enemy recognition can differ for two members wearing different uniforms.
        var rider=w.Player.Selection is {Count:1} chosen && view.People.ContainsKey(chosen[0])
            ? chosen[0] : view.People.Keys.First();
        var t=w.Characters;
        for(int i=0;i<t.HighWater;i++)
        {
            if(!t.Next[i].Alive || t.Next[i].Dormant || t.Cold(i) is not {IsPlayer:false,Animal:not null} c)continue;
            var animal=t.IdOf(i);
            if(CanRun(w,rider,animal,c) && !Pending.Values.Any(p=>p.Animal==animal))
                view.RunTargets.Add(animal);
        }
    }

    static int MinutesToJump(World w,RunRide ride)=>
        Math.Max(0,(int)Math.Ceiling((ride.Jump-w.GameHours)*60-1e-8));

    void AskDown(World w,CharacterId id,bool notify)
    {
        if(!runaway.TryGetValue(id,out var ride)){Down(w,id);return;}
        int minutes=MinutesToJump(w,ride);
        if(minutes==0)FallNow(w,id,false);
        else if(notify)ui.Notes.Enqueue(Text.T("RunawayWait",minutes));
    }

    static Vector3 RunPoint(World w,CharacterId animal)
    {
        var seed=Rng.Hash(w.Seed^Rng.StableHash("AshenRiders.Goal"),Rng.Key(animal),RngPurpose.Flee,(ulong)w.Tick);
        static float Axis(ulong value)=>(Rng.Float(value)*2-1)*(WorldLayout.HalfWorldSize-1);
        // A horizontal world destination. The native pathfinder owns elevation,
        // streaming, water crossings, obstacles and failure reporting.
        return new(Axis(seed),0,Axis(Rng.Mix(seed)));
    }

    static void RunOrder(World w,RunRide ride)
    {
        var goal=ride.Goal;
        MovementSystem.GoTo(w.Characters,ride.Animal.Slot,new(goal.X,goal.Z),2);
        ride.OrderedAt=w.Tick;
    }

    void StartRun(World w,CharacterId id,CharacterId animal,ulong riderKey)
    {
        ulong seed=Rng.Hash(w.Seed^Rng.StableHash("AshenRiders.Bolt"),Rng.Key(id),RngPurpose.Flee,(ulong)w.Tick);
        var ride=new RunRide{
            Animal=animal,Wild=RunWild(w,animal),Goal=RunPoint(w,animal),
            Jump=w.GameHours+(5+Rng.Int(seed,11))/60d,
            End=w.GameHours+(30+Rng.Int(Rng.Mix(seed),31))/60d
        };
        runSave.Add(riderKey,ride);
        AttachRun(w,id,animal,ride);
        if(!ride.Wild)StealRide(w,id,animal);
        ui.Notes.Enqueue(Text.T("RunawayWarning"));
    }

    void AttachRun(World w,CharacterId id,CharacterId animal,RunRide ride)
    {
        ride.Animal=animal;
        runaway[id]=ride;
        bolting.Add(animal);
        var beast=Resolve(w,animal);
        Load.SetUnburdened(beast,true);
        MovementSystem.Stop(w.Characters,animal.Slot);
        RunOrder(w,ride);
    }

    void RideRun(World w,CharacterId id,RunRide ride)
    {
        var animal=ride.Animal;
        var rider=Member(w,id);
        var beast=Resolve(w,animal);
        if(w.GameHours>=ride.End || !Available(rider) || !Available(beast) || beast.IsPlayer ||
            rider.InSomething!=HeldState.None || beast.InSomething!=HeldState.None)
        {
            FallNow(w,id,false);
            return;
        }
        ref var hot=ref w.Characters.Next[animal.Slot];
        if(w.Tick-ride.OrderedAt>=15)
        {
            // Do not repeatedly reset an outstanding native path request.
            bool replaced=hot.Task!=(byte)CharacterTask.GoTo ||
                Vector2.DistanceSquared(hot.Goal,new(ride.Goal.X,ride.Goal.Z))>1;
            bool ended=!OnWay(hot.Flags) && beast.WalkEnd is WalkEnd.Failed or WalkEnd.Finished;
            if(ended || replaced)
            {
                if(ended)ride.Goal=RunPoint(w,animal);
                RunOrder(w,ride);
            }
        }
        Seat(w,id,animal,rider,beast);
    }

    void EndRun(World w,CharacterId id,ulong riderKey)
    {
        if(!runaway.Remove(id,out var ride))return;
        runSave.Remove(riderKey);
        bolting.Remove(ride.Animal);
        if(Resolve(w,ride.Animal) is not {} beast)return;
        Load.SetUnburdened(beast,false);
        MovementSystem.Stop(w.Characters,ride.Animal.Slot);
        beast.Replan=true;
    }

    [HarmonyPatch(typeof(AiSystem),"ThinkOne")]
    static class RunMind
    {
        static bool Prefix(World world,int i)=>world.SystemOf<Seats>() is not {} seats ||
            seats.runaway.Count==0 || !seats.Fleeing(world.Characters.IdOf(i));
    }

    void WriteRuns(BinaryWriter output)
    {
        output.Write(runSave.Count);
        foreach(var (key,ride) in runSave)
        {
            output.Write(key);
            output.Write(ride.Jump);output.Write(ride.End);output.Write(ride.Wild);
            output.Write(ride.Goal.X);output.Write(ride.Goal.Y);output.Write(ride.Goal.Z);
        }
    }

    void ReadRuns(BinaryReader input,int version)
    {
        runSave.Clear();runaway.Clear();bolting.Clear();
        if(version<9)return;
        int n=input.ReadInt32();
        if(n<0 || n>Active.Count)throw new InvalidDataException("AR runaway count");
        for(int i=0;i<n;i++)
        {
            ulong key=input.ReadUInt64();
            var ride=new RunRide{Jump=input.ReadDouble(),End=input.ReadDouble(),Wild=input.ReadBoolean(),
                Goal=new(input.ReadSingle(),input.ReadSingle(),input.ReadSingle())};
            if(!Active.ContainsKey(key) || !double.IsFinite(ride.Jump) || !double.IsFinite(ride.End) ||
               !float.IsFinite(ride.Goal.LengthSquared()) || !runSave.TryAdd(key,ride))
                throw new InvalidDataException("AR runaway");
        }
    }

    void HashRuns(ref StateHasher h)
    {
        if(runSave.Count==0)return;
        h.Add(runSave.Count);
        foreach(var (key,ride) in runSave)
        {
            h.Add(key);h.Add(ride.Wild?1:0);
            h.Add(BitConverter.DoubleToInt64Bits(ride.Jump));h.Add(BitConverter.DoubleToInt64Bits(ride.End));
            h.Add(ride.Goal.X);h.Add(ride.Goal.Y);h.Add(ride.Goal.Z);
        }
    }
}
