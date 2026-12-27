using System;
using System.Collections.Generic;
using System.Numerics;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Meitou.Simulation;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;

namespace AshenRiders;

internal readonly record struct MountedPose(Vector3 Pelvis,float Lift,float HalfWidth,bool Packed,float Size,
    float Yaw=0,float Lean=0,bool Combat=false);

public sealed partial class Seats : ICombatEngageFilter, ITargetScoreFilter, ICombatHitFilter
{
    readonly Dictionary<CharacterId,MountedPose> poses=new();


    // Both the line-of-fire test and the physical bolt use the same height.
    // Do not move the simulation body off the walkable surface.
    [HarmonyPatch]
    static class Crossbow
    {
        static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(CombatSystem),"TickRanged");
            yield return AccessTools.Method(typeof(CombatSystem),"ApplyFire");
        }

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions,MethodBase original)
        {
            var barrel=AccessTools.Method(typeof(CombatSystem),"Barrel");
            int calls=0;
            foreach(var op in instructions)
            {
                yield return op;
                if(!op.Calls(barrel)) continue;
                calls++;
                yield return new CodeInstruction(OpCodes.Ldarg_1);
                yield return new CodeInstruction(OpCodes.Ldarg_2);
                if(original.Name=="ApplyFire")
                    yield return new CodeInstruction(OpCodes.Ldfld,AccessTools.Field(typeof(Effect),"Source"));
                yield return CodeInstruction.Call(typeof(Crossbow),nameof(FromSeat));
            }
            if(calls!=1) throw new InvalidOperationException("AR: incompatible projectile origin");
        }

        static Vector3 FromSeat(Vector3 source,World w,int index)
        {
            var seats=w.SystemOf<Seats>();
            if(seats!=null && seats.poses.TryGetValue(w.Characters.IdOf(index),out var pose)) source.Y+=pose.Lift;
            return source;
        }
    }
    delegate float ReachOf(CombatSystem combat,in CombatSlot state,CharacterCold cold);
    static readonly ReachOf Reach=AccessTools.Method(typeof(CombatSystem),"SwingReach").CreateDelegate<ReachOf>();
    delegate float RangeOf(in CombatSlot state,CharacterCold cold);
    delegate int PickOf(CombatSystem combat,World w,int i,in CombatSlot state,CharacterCold cold);
    static readonly RangeOf ShotRange=AccessTools.Method(typeof(CombatSystem),"ShotRangeOf").CreateDelegate<RangeOf>();
    static readonly PickOf Choose=AccessTools.Method(typeof(CombatSystem),"ChooseTarget").CreateDelegate<PickOf>();
    static readonly Action<CombatSystem,World,CharacterTable,AttackOrder,int> React=
        AccessTools.Method(typeof(CombatSystem),"AttackOrderInput").CreateDelegate<Action<CombatSystem,World,CharacterTable,AttackOrder,int>>();

    static bool FireAtWill(CharacterCold rider)=>
        (rider.Orders&(CharacterOrders.Ranged|CharacterOrders.Passive))==CharacterOrders.Ranged &&
        rider.Fighter?.Crossbow!=null;

    // A player's MoveOrder ends combat on the selected actor. On the road
    // ask the game's chooser for a known enemy, never an arbitrary nearby NPC.
    static void WatchRoad(World w,CombatSystem combat,CharacterId id,CharacterId animal,
        CharacterCold rider,CombatSlot state,float lift)
    {
        if(!FireAtWill(rider) || state.Engaged || rider.InCombat || rider.OrderQueue.Count!=0 ||
           rider.StaggeredUntil>w.Tick || (w.Tick+id.Slot)%8!=0) return;
        float range=ShotRange(in state,rider);
        if(!(range>0)) return;
        state.Ranged=true; // local copy: hold-position uses ranged targeting limits
        int i=id.Slot;
        int foe=Choose(combat,w,i,in state,rider);
        var t=w.Characters;
        if(foe<0 || foe==i || foe==animal.Slot || !t.Next[foe].Alive ||
            t.Previous[foe].Generation!=t.Next[foe].Generation || t.Cold(foe) is not {} other ||
            !combat.IsEnemyOf(w,foe,other,i,rider.Faction)) return;
        var at=t.Next[i].Position;
        var aim=t.Next[foe].Position;
        float factor=RangedFormulas.HeightFactor(at.Y+lift+RangedTuning.BarrelHeight,aim.Y);
        if(!RangedFormulas.InRange(Vector3.DistanceSquared(at,aim),range,factor)) return;
        React(combat,w,t,new AttackOrder(new[]{id},t.IdOf(foe)){Tick=w.Tick,Defensive=true},(int)w.Tick);
    }

    static CharacterId Target(World w,CombatSlot state)
    {
        if(state.TargetSlot<0 || !(state.Engaged || state.Ranged || state.Approaching)) return CharacterId.None;
        var id=new CharacterId(state.TargetSlot,state.TargetGeneration);
        return w.Characters.TryResolveNext(id,out _) ? id : CharacterId.None;
    }

    bool Allowed(World w,CharacterId animal,CharacterId target,bool ordered)
    {
        if(!riders.TryGetValue(animal,out var id) || w.SystemOf<CombatSystem>() is not {} combat) return true;
        var beast=Member(w,animal);
        if(beast==null || (!ordered && beast.Orders.HasFlag(CharacterOrders.Passive))) return false;
        var state=combat.StateOf(id);
        var primary=Target(w,state);
        if(!state.Ranged && !primary.IsNone && primary!=target) return false;
        if(!state.Ranged && !beast.Orders.HasFlag(CharacterOrders.Hold)) return true;
        if(!w.Characters.TryResolveNext(target,out int t)) return false;
        var own=combat.StateOf(animal);
        float reach=Reach(combat,in own,beast)+CombatSteering.Radius(w.Characters.Cold(t));
        return Vector3.DistanceSquared(Position(w,animal),Position(w,target))<=reach*reach;
    }

    public bool Allows(World world,in EngageAsk ask)
    {
        if(!ask.Picked && Mounted.TryGetValue(ask.Attacker,out var animal) &&
            Member(world,animal) is {} beast && Directed(beast) &&
            Member(world,ask.Attacker) is {} rider && rider.Orders.HasFlag(CharacterOrders.Passive)) return false;
        return Allowed(world,ask.Attacker,ask.Target,ask.Picked);
    }

    // Recheck the toggles even if the player changes them after acquiring a target.
    [HarmonyPatch(typeof(CombatSystem),"TickRanged")]
    static class MovingShot
    {
        static bool Prefix(World world,int i,CharacterCold cold)
        {
            if(!cold.IsPlayer || FireAtWill(cold) || world.SystemOf<Seats>() is not {} seats ||
               !seats.Mounted.TryGetValue(world.Characters.IdOf(i),out var animal)) return true;
            return Member(world,animal) is not {} beast || !Directed(beast);
        }
    }

    public float Score(World world,in TargetScoreAsk ask)=>
        Allowed(world,ask.Chooser,ask.Target,false)?ask.Score:0;

    // Both feet remain in the navmesh. Only mounted interactions need a
    // vertical reach check. Lean can bridge part of the height difference.
    float HeightGap(World w,CharacterId attacker,CharacterId target)
    {
        float a=Position(w,attacker).Y+poses.GetValueOrDefault(attacker).Lift;
        float b=Position(w,target).Y+poses.GetValueOrDefault(target).Lift;
        float allowance=Mounted.ContainsKey(attacker)?6:3;
        return Math.Max(0,Math.Abs(a-b)-allowance);
    }

    public void HitLanding(World world,ref PendingHit hit)
    {
        if(hit.Cancelled || hit.Source!=CombatHitSource.Melee) return;
        var t=world.Characters;
        if(!t.TryResolveNext(hit.Attacker,out int a) || !t.TryResolveNext(hit.Victim,out int b)) return;
        if(world.SystemOf<CombatSystem>() is not {} combat) return;
        var state=combat.StateOf(hit.Attacker);
        if(!Allowed(world,hit.Attacker,hit.Victim,state.Picked)) { hit.Cancelled=true; return; }
        if(!Mounted.ContainsKey(hit.Attacker) && !Mounted.ContainsKey(hit.Victim)) return;
        var delta=Position(world,hit.Attacker)-Position(world,hit.Victim);
        float height=HeightGap(world,hit.Attacker,hit.Victim);
        float reach=Reach(combat,in state,t.Cold(a))+CombatSteering.Radius(t.Cold(b));
        if(delta.X*delta.X+delta.Z*delta.Z+height*height>reach*reach) hit.Cancelled=true;
    }

    void CombatPlan(World w,CharacterId id,CharacterId animal,CharacterCold rider,CharacterCold beast)
    {
        var t=w.Characters;
        var basePose=poses.GetValueOrDefault(id);
        poses[id]=basePose with {Yaw=0,Lean=0,Combat=false};
        var task=(CharacterTask)t.Next[id.Slot].Task;
        if(RouteWork(w,id,animal,rider,beast)) return;
        if(w.SystemOf<CombatSystem>() is not {} combat) { EndApproach(w,animal); return; }
        var state=combat.StateOf(id);
        var target=Target(w,state);
        var ranged=combat.RangedPoseOf(id,w.Tick,w.TickSeconds);
        bool shooting=ranged.HasValue || state.Ranged;
        bool reload=ranged?.Item1==RangedPose.Reload;
        ref var hot=ref t.Next[animal.Slot];
        bool directed=Directed(beast);
        if(directed && task==CharacterTask.Idle) WatchRoad(w,combat,id,animal,rider,state,basePose.Lift);
        bool hold=beast.Orders.HasFlag(CharacterOrders.Hold);
        bool reacting=!shooting && state.ReactTech>=0 && state.ReactedSlot>=0 &&
            w.Tick>=state.ReactStart && w.Tick-state.ReactStart<state.ReactTicks;
        if(reacting) target=t.IdOf(state.ReactedSlot);
        if(target.IsNone && task==CharacterTask.Attack)
            target=rider.Running?.Target ?? rider.OrderQueue.Front?.Target ?? CharacterId.None;
        if(shooting || directed || hold || target.IsNone || reacting) EndApproach(w,animal);
        if(shooting && !directed && combat.StateOf(animal).Approaching) Stop(w,animal);
        if(ranged.HasValue) poses[id]=basePose with {Yaw=0,Lean=0,Combat=true};
        if(target.IsNone || target==animal || target==id || !t.TryResolveNext(target,out _)) return;
        var delta=Position(w,target)-hot.Position;
        float horizontal=MathF.Sqrt(delta.X*delta.X+delta.Z*delta.Z);
        float yaw=horizontal<.01f?0:MathF.IEEERemainder(MathF.Atan2(delta.X,delta.Z)-hot.Yaw,MathF.Tau);
        // Reload facing forward. With no point order the animal still tracks
        // the target. During a player move only the rider swivels to shoot.
        if(!directed)
        {
            float step=4*MathF.PI*w.TickSeconds;
            float turn=Math.Clamp(yaw,-step,step);
            hot.Yaw=MathF.IEEERemainder(hot.Yaw+turn,MathF.Tau);
            yaw-=turn;
        }
        if(shooting)
        {
            poses[id]=basePose with {Yaw=reload?0:yaw,Lean=0,Combat=true};
            return;
        }
        float reach=Reach(combat,in state,rider)+CombatSteering.Radius(t.Cold(target.Slot));
        float gap=HeightGap(w,id,target);
        float range=MathF.Sqrt(Math.Max(0,reach*reach-gap*gap));
        bool near=horizontal<=Math.Max(2,range*.92f);
        if(near || reacting || state.AttackTech>=0)
            poses[id]=basePose with {Yaw=0,Lean=Math.Clamp((basePose.Lift-delta.Y)/22,0,.49f),Combat=true};
        if(near) EndApproach(w,animal);
        else if(!directed && !hold && !reacting) Drive(w,id,animal,target,Position(w,target),CharacterTask.Attack);
    }
}
