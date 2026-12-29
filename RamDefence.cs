using System;
using System.Buffers;
using System.Reflection;
using HarmonyLib;
using Meitou.Simulation;
using Meitou.Simulation.Combat;

namespace AshenRiders;

public sealed partial class Seats
{
    static class RamDefence
    {
        internal static readonly MethodInfo Start=AccessTools.Method(typeof(CombatSystem),"StartDefence");
        internal static readonly Type Blow=AccessTools.Inner(typeof(CombatSystem),"IncomingBlow");
        internal static readonly FieldInfo Read=AccessTools.Field(typeof(CombatSystem),"_read");
        internal static readonly MethodInfo Clone=AccessTools.Method(typeof(object),"MemberwiseClone");
    }

    static bool EvadesRam(World w,CharacterId bull,CharacterId target)
    {
        var victim=Resolve(w,target);
        if(victim?.Animal!=null || victim?.Fighter is not {Unarmed:true,CanBlock:false} ||
           victim.Stats==null || victim.Medical is not {Incapacitated:false,Prone:false} ||
           w.SystemOf<CombatSystem>() is not {} combat || Actor(w,bull) is not {} beast ||
           CombatSystem.AttackSkill(w,bull.Slot) is not float skill ||
           combat.AnimalBashTechnique(beast) is not {} bash) return false;

        var live=Reaction.Slots(combat,w);
        if((uint)target.Slot>=(uint)live.Length || (uint)bull.Slot>=(uint)live.Length ||
           live[bull.Slot].Generation!=bull.Generation) return false;
        ref var defender=ref live[target.Slot];
        int now=(int)w.Tick;
        if(defender.Generation!=target.Generation || defender.Down || defender.AttackTech>=0 ||
           defender.Approaching || now<defender.PauseUntil || now<defender.DefendReadyTick) return false;

        int tech=0;
        while(tech<combat.Techniques.Count && combat.Techniques[tech].StringId!=bash.StringId) tech++;
        if(tech==combat.Techniques.Count) return false;

        // StartDefence reads attack skill, sequence and direction from _read. Give it
        // a private view of this blow without scheduling a melee swing or altering AI.
        var view=(CombatSystem)RamDefence.Clone.Invoke(combat,null);
        var slots=ArrayPool<CombatSlot>.Shared.Rent(bull.Slot+1);
        try
        {
            RamDefence.Read.SetValue(view,slots);
            ref var attack=ref slots[bull.Slot];
            attack=live[bull.Slot];
            attack.AttackSkill=skill;
            attack.AttackTech=tech;
            // Reserve a distinct sequence so the next real swing is not already defended.
            attack.AttackSeq=~attack.AttackSeq;
            var blow=Activator.CreateInstance(RamDefence.Blow,bull.Slot,attack.AttackSeq,0,1f,now);
            var attempt=defender;
            attempt.ReactTech=-1;
            object[] args={w,target.Slot,attempt,victim,Rng.Key(target),now,w.StepSeconds(target.Slot),
                new EffectBuffer(),blow,now<defender.StunUntil,false};
            RamDefence.Start.Invoke(view,args);
            attempt=(CombatSlot)args[2];
            if(attempt.ReactTech<0 || !combat.Techniques[attempt.ReactTech].IsDodge) return false;
            defender=attempt;
            return true;
        }
        finally { ArrayPool<CombatSlot>.Shared.Return(slots); }
    }

    static void RamReaction(World w,CharacterId bull,CharacterId target)
    {
        if(w.SystemOf<CombatSystem>() is not {} combat || Resolve(w,target) is not {} victim ||
           victim.Animal!=null || victim.Medical is not {Dead:false} || Actor(w,bull)==null) return;
        var live=Reaction.Slots(combat,w);
        if((uint)target.Slot>=(uint)live.Length || live[target.Slot].Generation!=target.Generation) return;
        ref var slot=ref live[target.Slot];
        var previous=w.Characters.Previous;
        slot.HitFrom=bull.Slot;
        slot.HitTick=(int)w.Tick;
        bool behind=HitOutcomes.Behind(previous[bull.Slot].Position,previous[target.Slot].Position,
            previous[target.Slot].Yaw);
        HeavyReaction(w,combat,ref slot,target,victim,behind,false);
    }
}
