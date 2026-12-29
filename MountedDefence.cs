using HarmonyLib;
using Meitou.Simulation;
using Meitou.Simulation.Combat;

namespace AshenRiders;

public sealed partial class Seats
{
    static bool RidingDefender(World world,int slot) =>
        world.SystemOf<Seats>() is {} seats && seats.Mounted.Count!=0 &&
        seats.Mounted.ContainsKey(world.Characters.IdOf(slot));

    static bool DodgeMove(CombatSystem combat,int technique) =>
        (uint)technique<(uint)combat.Techniques.Count && combat.Techniques[technique].IsDodge;

    // Guard can add 20 after the stat modifiers have already clamped Dodge to zero.
    [HarmonyPatch(typeof(CombatSystem),nameof(CombatSystem.EffectiveDodge))]
    static class MountedDodgeRating
    {
        static void Postfix(World world,int slot,ref float? __result)
        {
            if(__result.HasValue && RidingDefender(world,slot)) __result=0;
        }
    }

    // Skip the dodge attempt itself, including XP for a failed attempt.
    // Meitou still resolves weapon blocks with its normal timing and chance.
    [HarmonyPatch(typeof(CombatSystem),"StartDefence")]
    static class MountedDefence
    {
        static bool Prefix(World world,int i,CharacterCold cold) =>
            cold.Fighter?.CanBlock==true || !RidingDefender(world,i);
    }

    // A defence filter can replace a weapon block with a dodge.
    [HarmonyPatch(typeof(CombatSystem),"ChooseDefence")]
    static class MountedDefenceChoice
    {
        static void Postfix(CombatSystem __instance,World world,int i,ref int __result)
        {
            if(DodgeMove(__instance,__result) && RidingDefender(world,i)) __result=-1;
        }
    }

    // Cancel a dodge started on foot before it reaches any worker's combat snapshot.
    [HarmonyPatch(typeof(CombatSystem),"CopyStates")]
    static class MountedDefenceTransition
    {
        static void Prefix(CombatSystem __instance,World world,CombatSlot[] ____read)
        {
            if(world.SystemOf<Seats>() is not {} seats) return;
            foreach(var rider in seats.Mounted.Keys)
            {
                if((uint)rider.Slot>=(uint)____read.Length) continue;
                ref var slot=ref ____read[rider.Slot];
                if(slot.Generation==rider.Generation && DodgeMove(__instance,slot.ReactTech))
                    slot.ReactTech=-1;
            }
        }
    }
}
