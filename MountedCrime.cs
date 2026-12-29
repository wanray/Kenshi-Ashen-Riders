using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Meitou.Simulation;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Crime;

namespace AshenRiders;

public sealed partial class Seats
{
    static int ActiveRider(World world,int slot)
    {
        var t=world.Characters;
        if(t.Cold(slot) is not {IsPlayer:true,Animal:not null} ||
           world.SystemOf<Seats>() is not {} seats) return -1;
        // The inverse index is rebuilt in Schedule. Mount and dismount can
        // both happen within a command batch, so use the live pair here.
        var animal=t.IdOf(slot);
        foreach(var (id,mount) in seats.Mounted)
            if(mount==animal && Member(world,id) is {Animal:null}) return id.Slot;
        return -1;
    }

    [HarmonyPatch]
    static class MountedLiability
    {
        static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(CrimeSystem),nameof(CrimeSystem.Assault));
            yield return AccessTools.Method(typeof(CrimeSystem),nameof(CrimeSystem.SetPending));
        }

        static bool Exempt(bool animal,World world,int culprit)=>animal && ActiveRider(world,culprit)<0;

        // Both client methods take (World, culprit slot, ...). Narrow only
        // their animal exemption. Keep the native checks for lawful acts.
        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var getter=AccessTools.PropertyGetter(typeof(Fighter),nameof(Fighter.IsAnimal));
            int count=0;
            foreach(var op in instructions)
            {
                yield return op;
                if(!op.Calls(getter)) continue;
                count++;
                yield return new CodeInstruction(OpCodes.Ldarg_1);
                yield return new CodeInstruction(OpCodes.Ldarg_2);
                yield return CodeInstruction.Call(typeof(MountedLiability),nameof(Exempt));
            }
            if(count!=1) throw new InvalidOperationException("AR: unexpected crime animal check");
        }
    }

    [HarmonyPatch(typeof(CrimeSystem),nameof(CrimeSystem.SetPending))]
    static class ShareOffence
    {
        // A rider is never an animal, so the second call cannot recurse.
        // The client handles witnesses, expiry and booking for each culprit.
        static void Postfix(CrimeSystem __instance,bool __result,World world,int culprit,CrimeCode code,
            int victimFaction,CharacterId victim,float timer,bool viaWrapper,string victimHolder,bool wasUp)
        {
            if(!__result) return;
            int rider=ActiveRider(world,culprit);
            if(rider>=0)
                __instance.SetPending(world,rider,code,victimFaction,victim,timer,viaWrapper,victimHolder,wasUp);
        }
    }
}
