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
using System.Reflection.Emit;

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
        internal static readonly Func<FirstAidSystem,World,int,CharacterId,float> Splint=
            Bind<Func<FirstAidSystem,World,int,CharacterId,float>>("SplintOrderDesire");
        internal static readonly Func<CharacterCold,bool> Arm=Bind<Func<CharacterCold,bool>>("HasWorkingArm");
        internal static readonly Func<bool,int> Function=Bind<Func<bool,int>>("FunctionOf");
        internal static readonly Func<CharacterCold,int,(ItemInstance,Inventory)?> Kit=
            Bind<Func<CharacterCold,int,(ItemInstance,Inventory)?>>("OwnKit");
        internal static readonly Func<FirstAidSystem,CharacterCold,bool,float> Need=
            Bind<Func<FirstAidSystem,CharacterCold,bool,float>>("AidNeed");
    }

    static bool TreatingMount(World w,CharacterId id,CharacterId animal)=>
        Member(w,id) is {} rider && rider.TreatTarget==animal &&
        w.Characters.Next[id.Slot].Task==(byte)CharacterTask.Treat;

    // Only track jobs started by AR. A manual treatment does not depend on the job switch.
    readonly Dictionary<CharacterId,TaskType> automaticAid=new();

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
                (!JobActive(w,rider,job) || beast.InCombat))
                EndAid(w,id,animal);
            return;
        }
        automaticAid.Remove(id);
        if((w.Tick+id.Slot)%15!=0) return;
        bool medic=JobActive(w,rider,TaskType.JobMedic);
        bool repair=JobActive(w,rider,TaskType.JobRepairRobot);
        bool splint=JobActive(w,rider,TaskType.SplintJob);
        if(!medic && !repair && !splint) return;
        if(w.SystemOf<FirstAidSystem>() is not {} system) return;
        var (organic,mechanical)=Needs(system,beast);
        bool leg=splint && Aid.Splint(system,w,id.Slot,animal)>0;
        if(!organic && !mechanical && !leg) return;
        if(rider.InCombat || beast.InCombat ||
           rider.StaggeredUntil>w.Tick || rider.JobsWaitUntil>w.Tick || !Aid.Arm(rider) ||
           (beast.OrderQueue.Front!=null && !Directed(beast)) || rider.OrderQueue.Front!=null ||
           !rider.TreatTarget.IsNone || w.Characters.Next[id.Slot].Task!=(byte)CharacterTask.Idle) return;
        if(organic && medic && HasKit(rider,false)) automaticAid[id]=TaskType.JobMedic;
        else if(mechanical && repair && HasKit(rider,true)) automaticAid[id]=TaskType.JobRepairRobot;
        else if(leg) automaticAid[id]=TaskType.SplintJob;
        else return;
        Aid.Begin(w,id.Slot,animal,automaticAid[id]==TaskType.SplintJob);
    }

    static (bool Organic,bool Mechanical) Needs(FirstAidSystem system,CharacterCold beast) =>
        (Aid.Need(system,beast,false)>.01f,Aid.Need(system,beast,true)>.01f);

    static bool HasKit(CharacterCold rider,bool mechanical) =>
        Aid.Kit(rider,Aid.Function(mechanical)).HasValue;

    // Only the seated medic and their own mount share a frame of reference.
    // Other medics still require the patient to stand still.
    [HarmonyPatch(typeof(FirstAidSystem),"AskToStandStill")]
    static class KeepRiding
    {
        static bool Prefix(World world,int medic,int patient)=>
            world.SystemOf<Seats>() is not {} seats ||
            !seats.Mounted.TryGetValue(world.Characters.IdOf(medic),out var mount) || mount.Slot!=patient;
    }

    [HarmonyPatch(typeof(FirstAidSystem),"Act")]
    static class RelativeVelocity
    {
        static float PatientSpeed(float speed,World w,int medic,int patient)=>
            speed>0 && w.SystemOf<Seats>() is {} seats &&
            seats.Mounted.TryGetValue(w.Characters.IdOf(medic),out var mount) && mount.Slot==patient ? 0:speed;

        // Only adjust the second speed test (patient). Reuse the slot loads
        // from the two Velocity reads; no changes to movement or shared settings.
        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var code=new List<CodeInstruction>(instructions);
            var speed=AccessTools.Method(typeof(FirstAidSystem),"Speed2");
            var slots=new List<CodeInstruction>();
            for(int i=0;i<code.Count;i++)
            {
                yield return code[i];
                if(!code[i].Calls(speed)) continue;
                if(i<3 || !code[i-3].IsLdloc() || !code[i-1].LoadsField(AccessTools.Field(typeof(CharacterHot),"Velocity")))
                    throw new InvalidOperationException("AR: incompatible aid velocity");
                slots.Add(code[i-3].Clone());
                if(slots.Count!=2) continue;
                yield return new CodeInstruction(OpCodes.Ldarg_1);
                yield return slots[0];
                yield return slots[1];
                yield return CodeInstruction.Call(typeof(RelativeVelocity),nameof(PatientSpeed));
            }
            if(slots.Count!=2) throw new InvalidOperationException("AR: incompatible aid checks");
        }
    }
}
