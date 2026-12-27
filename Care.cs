using System;
using System.Collections.Generic;
using HarmonyLib;
using Meitou.Data.Gameplay.Ai;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Simulation;
using Meitou.Simulation.FirstAid;
using Meitou.Simulation.Items;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Production;
using static AshenRiders.Text;

namespace AshenRiders;

public sealed partial class Seats
{
    // Look calls FromMates only after checking hunger, personal food and Share Food.
    // Return the actual pack grid so the engine consumes and reports exactly one meal.
    [HarmonyPatch(typeof(FeedSystem),"FromMates")]
    static class Saddlebag
    {
        static readonly Func<List<ItemInstance>,RaceData,bool,bool,ItemInstance> Best=
            AccessTools.Method(typeof(FeedSystem),"Best",new[]{typeof(List<ItemInstance>),
                typeof(RaceData),typeof(bool),typeof(bool)})
            .CreateDelegate<Func<List<ItemInstance>,RaceData,bool,bool,ItemInstance>>();

        static bool Prefix(World world,int slot,CharacterCold cold,RaceData race,bool animal,
            ref (Inventory,ItemInstance) __result)
        {
            if(animal || !cold.IsPlayer || !Available(cold) || world.SystemOf<Seats>() is not {} seats ||
               !seats.Mounted.TryGetValue(world.Characters.IdOf(slot),out var id)) return true;
            var mount=Member(world,id);
            if(!Available(mount) || mount.Inventory?.Backpack?.Contents is not {} bag ||
               Best(bag.Items,race,false,false) is not {} food) return true;
            __result=(bag,food);
            return false;
        }
    }

    // Only initiate/interrupt the normal Treat task. The engine owns its duration,
    // wounds, XP, kit selection, charge consumption and completion.
    static class Aid
    {
        static T Bind<T>(string name,params Type[] signature) where T:Delegate =>
            AccessTools.Method(typeof(FirstAidSystem),name,signature.Length==0?null:signature).CreateDelegate<T>();
        internal static readonly Action<World,int,CharacterId,bool> Begin=Bind<Action<World,int,CharacterId,bool>>("Begin");
        internal static readonly Action<World,int> End=Bind<Action<World,int>>("End",typeof(World),typeof(int));
        internal static readonly Func<CharacterCold,bool> Arm=Bind<Func<CharacterCold,bool>>("HasWorkingArm");
        internal static readonly Func<bool,int> Function=Bind<Func<bool,int>>("FunctionOf");
        internal static readonly Func<CharacterCold,int,(ItemInstance,Inventory)?> Kit=
            Bind<Func<CharacterCold,int,(ItemInstance,Inventory)?>>("OwnKit");
        internal static readonly Func<FirstAidSystem,CharacterCold,bool,float> Need=
            Bind<Func<FirstAidSystem,CharacterCold,bool,float>>("AidNeed");
    }

    static bool TreatingMount(World w,CharacterId id,CharacterId animal)=>
        Member(w,id) is {TreatSplint:false} rider && rider.TreatTarget==animal &&
        w.Characters.Next[id.Slot].Task==(byte)CharacterTask.Treat;

    // Only track jobs started by AR. A manual treatment does not depend on the job switch.
    readonly Dictionary<CharacterId,TaskType> automaticAid=new();
    readonly HashSet<CharacterId> aidCancelled=new();

    static bool JobActive(World w,CharacterCold rider,TaskType job) =>
        PermaJobs.SwitchLets(w,rider,job) && PermaJobs.IndexOf(rider,job)>=0;

    void EndAid(World w,CharacterId id,CharacterId animal)
    {
        automaticAid.Remove(id);
        if(TreatingMount(w,id,animal)) Aid.End(w,id.Slot);
    }

    void CheckAidJob(World w,CharacterId id,CharacterId animal,CharacterCold rider,CharacterCold beast)
    {
        if(TreatingMount(w,id,animal))
        {
            if(automaticAid.TryGetValue(id,out var job) &&
                (!JobActive(w,rider,job) || beast.InCombat || beast.OrderMove))
                EndAid(w,id,animal);
            return;
        }
        automaticAid.Remove(id);
        if((w.Tick+id.Slot)%15!=0) return;
        bool medic=JobActive(w,rider,TaskType.JobMedic);
        bool repair=JobActive(w,rider,TaskType.JobRepairRobot);
        if(!medic && !repair) { aidCancelled.Remove(id); return; }
        if(w.SystemOf<FirstAidSystem>() is not {} system) return;
        var (organic,mechanical)=Needs(system,beast);
        if(!organic && !mechanical) { aidCancelled.Remove(id); return; }
        if(aidCancelled.Contains(id) || rider.InCombat || beast.InCombat ||
           rider.StaggeredUntil>w.Tick || rider.JobsWaitUntil>w.Tick || !Aid.Arm(rider) ||
           beast.OrderMove || beast.OrderQueue.Front!=null || rider.OrderQueue.Front!=null ||
           !rider.TreatTarget.IsNone || w.Characters.Next[animal.Slot].Velocity.LengthSquared()>
              system.Settings.StillSpeed*system.Settings.StillSpeed) return;
        if(organic && medic && HasKit(rider,false)) automaticAid[id]=TaskType.JobMedic;
        else if(mechanical && repair && HasKit(rider,true)) automaticAid[id]=TaskType.JobRepairRobot;
        else return;
        Aid.Begin(w,id.Slot,animal,false);
    }

    static (bool Organic,bool Mechanical) Needs(FirstAidSystem system,CharacterCold beast) =>
        (Aid.Need(system,beast,false)>.01f,Aid.Need(system,beast,true)>.01f);

    static bool HasKit(CharacterCold rider,bool mechanical) =>
        Aid.Kit(rider,Aid.Function(mechanical)).HasValue;

    void GiveAid(World w,MountAid order)
    {
        var id=order.Rider;
        var animal=order.Animal;
        if(!Mounted.TryGetValue(id,out var current) || current!=animal) return;
        if(order.Cancel)
        {
            if(TreatingMount(w,id,animal)) aidCancelled.Add(id);
            EndAid(w,id,animal);
            return;
        }
        if(TreatingMount(w,id,animal)) return;
        var rider=Member(w,id);
        var beast=Member(w,animal);
        if(!Available(rider) || !Available(beast) || rider.InCombat || beast.InCombat ||
           rider.StaggeredUntil>w.Tick || !Aid.Arm(rider) || w.SystemOf<FirstAidSystem>() is not {} system)
        {
            ui.Notes.Enqueue(T("AidUnavailable"));
            return;
        }
        var (organic,mechanical)=Needs(system,beast);
        if(!organic && !mechanical) { ui.Notes.Enqueue(T("AidHealthy",beast.Name)); return; }
        if(!(organic && HasKit(rider,false)) && !(mechanical && HasKit(rider,true)))
        {
            ui.Notes.Enqueue(T("AidNoKit",rider.Name));
            return;
        }
        aidCancelled.Remove(id);
        automaticAid.Remove(id);
        Stop(w,animal);
        Aid.Begin(w,id.Slot,animal,false);
        ui.Notes.Enqueue(T("AidStarted",rider.Name,beast.Name));
    }
}
