using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Meitou.Simulation;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Movement;

namespace AshenRiders;

public sealed partial class Seats
{
    // Seat writes the carrier's slot + 1. This is the live, world-local link,
    // not the persistent assignment. Release clears it even on a forced fall.
    static bool SameRide(CharacterTable table,int self,int other)
    {
        if(self==other || table.Cold(self) is not {IsPlayer:true} a) return false;
        if(a.ModHold is {} rider && rider.By.Owner==Owner && rider.By.Number==other+1) return true;
        return a.Animal!=null && table.Cold(other)?.ModHold is {} passenger &&
            passenger.By.Owner==Owner && passenger.By.Number==self+1;
    }

    // These are per-neighbour callbacks, not the outer queries. Returning here
    // skips exactly one body and leaves the rest of the scan intact. Read the
    // private ref structs directly, with no reflection or boxing per neighbour.
    [HarmonyPatch]
    static class PairContact
    {
        static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(MovementSystem),"AddSeparation");
            yield return AccessTools.Method(typeof(MovementSystem),"CoversGoal");
            yield return AccessTools.Method(typeof(CombatSteering),"Gather");
            // The nearest ally determines whether there is room to swing.
            // Find the callback by its scan type, not a generated method number.
            var scan=AccessTools.Inner(typeof(CombatSystem),"FriendScan").MakeByRefType();
            yield return typeof(CombatSystem).GetNestedTypes(AccessTools.all)
                .SelectMany(t=>t.GetMethods(AccessTools.allDeclared))
                .Single(m=>m.Name.Contains("NearestFriend") &&
                    m.GetParameters() is [_,var state] && state.ParameterType==scan);
        }

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions,
            MethodBase original,ILGenerator generator)
        {
            if(original is not MethodInfo method || method.ReturnType!=typeof(void) ||
                method.GetParameters() is not [var slot,var state] || slot.ParameterType!=typeof(int) ||
                !state.ParameterType.IsByRef)
                throw new InvalidOperationException($"AR: unsupported neighbour scan {original}");
            var type=state.ParameterType.GetElementType();
            bool movement=method.DeclaringType==typeof(MovementSystem);
            var source=AccessTools.Field(type,movement?"Table":"World");
            var self=AccessTools.Field(type,movement?"Self":"Me");
            if(source?.FieldType!=(movement?typeof(CharacterTable):typeof(World)) || self?.FieldType!=typeof(int))
                throw new InvalidOperationException($"AR: unsupported scan fields {type}");
            var skip=generator.DefineLabel();
            int arg=method.IsStatic?0:1;
            yield return CodeInstruction.LoadArgument(arg+1);
            yield return new CodeInstruction(OpCodes.Ldfld,source);
            if(!movement)
                yield return new CodeInstruction(OpCodes.Callvirt,AccessTools.PropertyGetter(typeof(World),nameof(World.Characters)));
            yield return CodeInstruction.LoadArgument(arg+1);
            yield return new CodeInstruction(OpCodes.Ldfld,self);
            yield return CodeInstruction.LoadArgument(arg);
            yield return CodeInstruction.Call(typeof(Seats),nameof(SameRide));
            yield return new CodeInstruction(OpCodes.Brtrue,skip);
            foreach(var instruction in instructions) yield return instruction;
            yield return new CodeInstruction(OpCodes.Ret).WithLabels(skip);
        }
    }
}
