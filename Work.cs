using System;
using System.Collections.Generic;
using System.Numerics;
using HarmonyLib;
using Meitou.Data.Gameplay.Ai;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;
using Meitou.Simulation.Production;
using static AshenRiders.Text;

namespace AshenRiders;

public sealed partial class Seats
{
    // Keep the editable job list in Meitou. Only the two switches belong
    // to the bookmark, so changes to combat orders survive dismounting.
    const CharacterOrders JobSwitches=CharacterOrders.Jobs|CharacterOrders.AllJobsOff;
    readonly SortedDictionary<ulong,CharacterOrders> pausedJobs=new();

    void PauseJobs(World w,CharacterId animal,CharacterCold beast)
    {
        ulong key=beast.LastingId.Value;
        if(!pausedJobs.ContainsKey(key)) pausedJobs.Add(key,beast.Orders&JobSwitches);
        beast.Orders=(beast.Orders&~JobSwitches)|CharacterOrders.AllJobsOff;
        // A pre-0.2.27 save can restore a job already in progress.
        if(beast.Running is {Source:TaskSource.Job,Implicit:false})
        {
            TaskStart.End(w,animal.Slot,TaskEnd.Stopped);
            beast.Replan=true;
        }
    }

    void RestoreJobs(ulong key,CharacterCold beast)
    {
        if(!pausedJobs.Remove(key,out var prior) || beast==null)return;
        beast.Orders=(beast.Orders&~JobSwitches)|prior;
        beast.Replan=true;
    }

    // Guard both the urgent and ordinary job passes. A resumed trip can
    // bypass the job switches. Orders mirrored from the rider are separate.
    [HarmonyPatch]
    static class AnimalJobs
    {
        static System.Reflection.MethodBase TargetMethod()=>
            AccessTools.Method(AccessTools.Inner(typeof(DecisionSystem),"JobSource"),"CanRun");

        static bool Prefix(World world,int slot,ref DecisionCheck __result)
        {
            if(world.Characters.Cold(slot) is not {IsPlayer:true,Animal:not null} ||
               world.SystemOf<Seats>() is not {} seats ||
               !seats.Mounted.ContainsValue(world.Characters.IdOf(slot)) && !Locked(world.Characters.Cold(slot),false))return true;
            __result=DecisionCheck.No("mounted");
            return false;
        }
    }

    // Storage and hauling have their own rows. They still work outdoors.
    static bool MachineWork(TaskType row) =>
        row is TaskType.OperateMachinery or TaskType.OperateAutomaticMachinery or TaskType.UseTrainingDummy;

    // A job can choose its destination only after it has started (e.g. building).
    // Remember just that failed job for this ride, never change the saved job list.
    readonly Dictionary<(CharacterId,PermaJob),Vector3> inaccessible=new();

    static bool Outside(World w,CharacterId animal,Vector3 goal)=>
        w.Walkability.InteriorNear(goal,10) is {} building &&
        KeptOutPoint(w,animal.Slot,building,goal).HasValue;

    bool SkipJob(World w,CharacterId id,CharacterId animal,PermaJob job)
    {
        if(MachineWork(job.Type)) return true;
        if(!string.IsNullOrEmpty(job.Site) && w.Machines.Find(job.Site) is {} machine)
            return Outside(w,animal,machine.Position);
        if(!inaccessible.TryGetValue((id,job),out var goal)) return false;
        if(!job.Character.IsNone && w.Characters.TryResolveNext(job.Character,out _))
            goal=Position(w,job.Character);
        return Outside(w,animal,goal);
    }

    // Run before contributors take a job, so the next row is considered in
    // this same planning pass. This check can run on worker threads.
    [HarmonyPatch("Meitou.Simulation.Ai.ListTests","JobSkipped")]
    static class MountedJobs
    {
        static void Postfix(World world,int slot,PermaJob job,ref string why,ref bool __result)
        {
            if(__result || world.SystemOf<Seats>() is not {} s) return;
            var id=world.Characters.IdOf(slot);
            if(!s.Mounted.TryGetValue(id,out var animal) || !s.SkipJob(world,id,animal,job)) return;
            __result=true;
            why=T(MachineWork(job.Type)?"OnFoot":"Unreachable");
        }
    }

    // Ignore a click before Give replaces the existing queue or move route.
    [HarmonyPatch(typeof(PlayerOrders),"Give")]
    static class MountedOrders
    {
        internal static bool Prefix(World world,int slot,OrderEntry order,ref OrderCheck __result)
        {
            if(world.SystemOf<Seats>() is {} seats && seats.BlockOrder(world,slot,order))
            {
                __result=OrderCheck.Gone;
                return false;
            }
            if(!MachineWork(order.Row) || world.SystemOf<Seats>() is not {} s ||
                !s.Mounted.ContainsKey(world.Characters.IdOf(slot))) return true;
            __result=OrderCheck.Gone;
            return false;
        }
    }

    [HarmonyPatch(typeof(PlayerOrders),"CanRun")]
    static class QueuedMachine
    {
        internal static bool Prefix(World world,int slot,OrderEntry order,ref OrderCheck __result)=>
            MountedOrders.Prefix(world,slot,order,ref __result);
    }

    internal bool CheckMove(World w,CharacterId animal,Vector3 target)
    {
        if(!Outside(w,animal,target)) return false;
        ui.Notes.Enqueue(T("Unreachable"));
        return true;
    }

    void Denied(World w,CharacterId id,CharacterId animal,Vector3 goal)
    {
        EndApproach(w,animal);
        var c=w.Characters.Cold(id.Slot);
        if(c.Running is {Source:TaskSource.Job,Implicit:false} job && (uint)job.Job<(uint)c.Jobs.Count)
            inaccessible[(id,c.Jobs[job.Job])]=goal;
        else if(c.OrderQueue.Front!=null || c.Running?.Source==TaskSource.Order)
            ui.Notes.Enqueue(T("Unreachable"));
        MovementSystem.FailWalk(w,id.Slot);
        TaskStart.End(w,id.Slot,TaskEnd.Done);
        c.Replan=true;
    }
}
