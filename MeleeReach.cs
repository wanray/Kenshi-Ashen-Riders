using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Meitou.Simulation;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Player;

namespace AshenRiders;

public sealed partial class Seats
{
    static readonly Func<CharacterCold,Vector3> BodyHalf=
        AccessTools.Method(typeof(CombatSystem),"HullHalf").CreateDelegate<Func<CharacterCold,Vector3>>();
    static readonly Func<CharacterCold,float> AimHeight=
        AccessTools.Method(typeof(CombatSystem),"AimHeightOf").CreateDelegate<Func<CharacterCold,float>>();
    static readonly Func<CombatSystem,World,int,bool> ImmediateThreat=
        AccessTools.Method(typeof(CombatSystem),"ImmediateThreat").CreateDelegate<Func<CombatSystem,World,int,bool>>();

    // Both simulation bodies remain on the navigation surface. A tall animal
    // presents its entire hull, independently of the passenger on its back.
    (float Low,float High) BodyHeight(World w,CharacterId id)
    {
        var c=w.Characters.Cold(id.Slot);
        float y=Position(w,id).Y;
        if(c.Animal!=null) return (y,y+2*BodyHalf(c).Y);
        if(Mounted.TryGetValue(id,out var mount))
        {
            if(c.DrawAnchor!=null && poses.TryGetValue(id,out var pose)) y+=pose.Lift;
            else
            {
                // Same fallback as Seat when the client has no animation rig.
                var beast=w.Characters.Cold(mount.Slot);
                y+=MathF.Max(1,beast.FootprintRadius*2*beast.Animal.Scale(beast.Age)-4);
            }
        }
        y+=AimHeight(c);
        return (y,y);
    }

    float HeightGap(World w,CharacterId attacker,CharacterId target)
    {
        var a=BodyHeight(w,attacker);
        var b=BodyHeight(w,target);
        // A rider can strike the top of a standing opponent's torso, and
        // someone on foot can reach the rider's hip before reaching the chest.
        // Animals already have their full vertical hull above.
        var victim=w.Characters.Cold(target.Slot);
        float allowance=(Mounted.ContainsKey(attacker)?6:3) +
            (victim.Animal==null?3*(victim.Medical?.ScaleK??1):0);
        return Math.Max(0,Math.Max(a.Low-b.High,b.Low-a.High)-allowance);
    }

    // Ten world units per metre. SwingReach also includes the technique's
    // forward travel. Neither that travel nor the footprint extends a blade
    // vertically. FISTS has an artificial weapon length for movement.
    static float VerticalReach(CharacterCold c)
    {
        var fighter=c.Fighter;
        if(fighter==null) return 0;
        float arms=5*(c.Medical?.ScaleK??1);
        return fighter.Unarmed ? arms : Math.Max(arms,.5f*fighter.WeaponLength);
    }

    bool CanReachHeight(World w,CharacterId attacker,CharacterId target)
    {
        if(!Mounted.ContainsKey(attacker) && !Mounted.ContainsKey(target)) return true;
        var t=w.Characters;
        return t.TryResolveNext(attacker,out int a) && t.TryResolveNext(target,out _) &&
            HeightGap(w,attacker,target)<=VerticalReach(t.Cold(a));
    }

    // Selection may precede ChooseMode, when CombatSlot.Ranged is still false.
    // ShotRangeOf checks the loaded bolt, ammo, arms and posture.
    bool CanTarget(World w,CharacterId attacker,CharacterId target)
    {
        if(CanReachHeight(w,attacker,target)) return true;
        return w.Characters.TryResolveNext(target,out _) && CanShootInstead(w,attacker);
    }

    static bool CanShootInstead(World w,CharacterId attacker)
    {
        if(!w.Characters.TryResolveNext(attacker,out int a) ||
           w.SystemOf<CombatSystem>() is not {} combat) return false;
        var c=w.Characters.Cold(a);
        if(c.Gunning!=null) return true;
        if(c.Fighter?.Crossbow==null || !Orders.RangedMode(c)) return false;
        var state=combat.StateOf(attacker);
        return ShotRange(in state,c)>0 && !MeleeThreat(combat,w,a);
    }

    // ImmediateThreat also controls inventory pauses, getting up and AI.
    // Narrow the filter to the archer's mode and target checks on this worker.
    [ThreadStatic] static bool checkingBow;
    static bool MeleeThreat(CombatSystem combat,World world,int self)
    {
        bool prior=checkingBow;
        checkingBow=true;
        try { return ImmediateThreat(combat,world,self); }
        finally { checkingBow=prior; }
    }

    [HarmonyPatch(typeof(CombatSystem),"ChooseMode")]
    static class BowThreat
    {
        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var threat=AccessTools.Method(typeof(CombatSystem),"ImmediateThreat");
            int calls=0;
            foreach(var op in instructions)
            {
                if(op.Calls(threat))
                {
                    op.opcode=OpCodes.Call;
                    op.operand=AccessTools.Method(typeof(Seats),nameof(MeleeThreat));
                    calls++;
                }
                yield return op;
            }
            if(calls!=1) throw new InvalidOperationException("AR: incompatible bow threat check");
        }
    }

    // AnyImmediate must keep looking after an unreachable enemy. Run only
    // after Meitou has checked life, generation, distance and obstructions.
    [HarmonyPatch(typeof(CombatSystem),"IsImmediate")]
    static class ThreatHeight
    {
        static void Postfix(World world,int self,CharacterId id,ref bool __result)
        {
            if(checkingBow && __result) __result=MeleePair(world,id.Slot,self);
        }
    }

    // Treat changes of equipment or seat height like a target that became
    // unavailable. Let Meitou finish the current swing, repick or end the
    // explicit attack using its normal invalid-target branch.
    [HarmonyPatch(typeof(CombatSystem),"ReviewTarget")]
    static class ReviewHeight
    {
        static bool Unavailable(bool down,World world,int i,ref CombatSlot s)
        {
            if(down || world.SystemOf<Seats>() is not {} seats || seats.Mounted.Count==0) return down;
            return !seats.CanTarget(world,world.Characters.IdOf(i),new(s.TargetSlot,s.TargetGeneration));
        }

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var down=AccessTools.Field(typeof(CombatSlot),nameof(CombatSlot.Down));
            int calls=0;
            foreach(var op in instructions)
            {
                yield return op;
                if(!op.LoadsField(down)) continue;
                calls++;
                yield return new CodeInstruction(OpCodes.Ldarg_1);
                yield return new CodeInstruction(OpCodes.Ldarg_2);
                yield return new CodeInstruction(OpCodes.Ldarg_3);
                yield return CodeInstruction.Call(typeof(ReviewHeight),nameof(Unavailable));
            }
            if(calls!=1) throw new InvalidOperationException("AR: incompatible target review");
        }
    }

    // A crossbow user may switch to melee in response to a nearby threat.
    // Keep the normal no-technique result and the game's horizontal reach.
    [HarmonyPatch(typeof(CombatSystem),"PickTechnique")]
    static class CheckSwing
    {
        static void Postfix(World world,int i,ref CombatSlot s,ref int __result)
        {
            if(__result>=0 && !MeleePair(world,i,s.TargetSlot)) __result=-1;
        }
    }

    static bool MeleePair(World world,int attacker,int target)=>
        world.SystemOf<Seats>() is not {} seats || seats.Mounted.Count==0 ||
        seats.CanReachHeight(world,world.Characters.IdOf(attacker),world.Characters.IdOf(target));

    // A seat can change after the attack zone was recorded. Skip stale threats
    // before comparing swing progress, so a second attacker can still be blocked.
    [HarmonyPatch]
    static class IncomingHeight
    {
        static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(CombatSystem),"Incoming");
            yield return AccessTools.Method(typeof(CombatSystem),"MostAdvanced");
        }

        static float Progress(float value,World world,int defender,int attacker)=>
            value>0 && !MeleePair(world,attacker,defender)?-1:value;

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions,
            ILGenerator generator)
        {
            var swing=AccessTools.Method(typeof(CombatSystem),"SwingProgress");
            var slot=generator.DeclareLocal(typeof(int));
            int calls=0;
            bool found=false;
            foreach(var op in instructions)
            {
                if(op.opcode==OpCodes.Ldelema && Equals(op.operand,typeof(CombatSlot)))
                {
                    // The index consumed by _read[index] is the attacker slot.
                    yield return new CodeInstruction(OpCodes.Dup).MoveLabelsFrom(op);
                    yield return new CodeInstruction(OpCodes.Stloc,slot);
                    found=true;
                }
                yield return op;
                if(!op.Calls(swing) || !found) continue;
                calls++;
                yield return new CodeInstruction(OpCodes.Ldarg_1);
                yield return new CodeInstruction(OpCodes.Ldarg_2);
                yield return new CodeInstruction(OpCodes.Ldloc,slot);
                yield return CodeInstruction.Call(typeof(IncomingHeight),nameof(Progress));
            }
            if(calls!=1) throw new InvalidOperationException("AR: incompatible incoming swing scan");
        }
    }

    // Both BeginSwing (the list used by Startable) and Strike (actual blows)
    // scan individual neighbours. Filter before they consume a target slot or
    // trigger a block, including secondary targets in a sweeping attack.
    [HarmonyPatch]
    static class MeleeZone
    {
        static MethodBase TargetMethod()
        {
            var scan=AccessTools.Inner(typeof(CombatSystem),"ZoneScan").MakeByRefType();
            return typeof(CombatSystem).GetNestedTypes(AccessTools.all)
                .SelectMany(t=>t.GetMethods(AccessTools.allDeclared))
                .Single(m=>m.Name.Contains("<Scan>") && m.ReturnType==typeof(void) &&
                    m.GetParameters() is [var slot,var state] && slot.ParameterType==typeof(int) &&
                    state.ParameterType==scan);
        }

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions,
            MethodBase original,ILGenerator generator)
        {
            var scan=original.GetParameters()[1].ParameterType.GetElementType();
            var skip=generator.DefineLabel();
            int arg=original.IsStatic?0:1;
            yield return CodeInstruction.LoadArgument(arg+1);
            yield return new CodeInstruction(OpCodes.Ldfld,AccessTools.Field(scan,"World"));
            yield return CodeInstruction.LoadArgument(arg+1);
            yield return new CodeInstruction(OpCodes.Ldfld,AccessTools.Field(scan,"Self"));
            yield return CodeInstruction.LoadArgument(arg);
            yield return CodeInstruction.Call(typeof(Seats),nameof(MeleePair));
            yield return new CodeInstruction(OpCodes.Brfalse,skip);
            foreach(var op in instructions) yield return op;
            yield return new CodeInstruction(OpCodes.Ret).WithLabels(skip);
        }
    }
}
