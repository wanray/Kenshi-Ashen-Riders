using System;
using System.Collections.Generic;
using System.Linq;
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
    float Yaw=0,float Lean=0,bool Combat=false,LegFit Legs=default,Stirrups Irons=default,float Ground=0,
    bool WatchAfterMove=false);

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
            bool fire=original.Name=="ApplyFire";
            int calls=0,spreads=0;
            foreach(var op in instructions)
            {
                yield return op;
                if(fire && op.operand is MethodInfo {Name:"Deviation"} method &&
                   method.DeclaringType?.Name=="RangedFormulas")
                {
                    spreads++;
                    yield return new CodeInstruction(OpCodes.Ldarg_1);
                    yield return new CodeInstruction(OpCodes.Ldarg_2);
                    yield return new CodeInstruction(OpCodes.Ldfld,AccessTools.Field(typeof(Effect),"Source"));
                    yield return CodeInstruction.Call(typeof(Seats),nameof(MountedDeviation));
                }
                if(!op.Calls(barrel)) continue;
                calls++;
                yield return new CodeInstruction(OpCodes.Ldarg_1);
                yield return new CodeInstruction(OpCodes.Ldarg_2);
                if(original.Name=="ApplyFire")
                    yield return new CodeInstruction(OpCodes.Ldfld,AccessTools.Field(typeof(Effect),"Source"));
                yield return CodeInstruction.Call(typeof(Crossbow),nameof(FromSeat));
            }
            if(calls!=1) throw new InvalidOperationException("AR: incompatible projectile origin");
            if(fire && spreads!=1) throw new InvalidOperationException("AR: incompatible bolt deviation");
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

    // Redirect a player's explicit order only. A failed automatic selection
    // must not turn into a new order (especially for a passive mount).
    static readonly Func<AttackOrder,bool> AttackMove=AccessTools.PropertyGetter(typeof(AttackOrder),"FromAttackMove")
        .CreateDelegate<Func<AttackOrder,bool>>();
    AttackOrder RouteAttack(World w,AttackOrder order)
    {
        if(!order.Picked || AttackMove(order) || !w.Characters.TryResolveNext(order.Target,out _))return order;
        var ids=w.Ordered(order,order.Attackers);
        List<CharacterId> targets=null;
        for(int i=0;i<ids.Count;i++)
        {
            var id=ids[i];
            if(!Mounted.TryGetValue(id,out var animal) || order.Target==id || order.Target==animal ||
               Member(w,id) is not {} rider || Member(w,animal) is not {} beast ||
               Locked(beast,true) || !Available(rider) || !Available(beast) ||
               ((rider.Orders|beast.Orders)&(CharacterOrders.Block|CharacterOrders.Hold))!=0 ||
               (rider.Fighter is {CanAttack:true,Unarmed:false} && CanReachHeight(w,id,order.Target)) ||
               CanShootInstead(w,id) || beast.Fighter is not {CanAttack:true} ||
               !CanReachHeight(w,animal,order.Target))continue;
            (targets??=new(ids))[i]=animal;
        }
        return targets==null?order:order with {Attackers=targets.Distinct().ToArray()};
    }

    // CombatSystem processes the original MoveOrder independently of GiveMove.
    // Let it disengage the mount just as if the player had selected the mount.
    // Do not change the shared input batch or selection.
    [HarmonyPatch(typeof(CombatSystem),nameof(CombatSystem.Inputs))]
    static class MountedInputs
    {
        static void Prefix(CombatSystem __instance,World world,ref IReadOnlyList<SimCommand> commands)
        {
            if(commands.Count==0 || world.SystemOf<Seats>() is not {} seats || seats.Mounted.Count==0) return;
            seats.SyncStances(world);
            List<SimCommand> batch=null;
            for(int i=0;i<commands.Count;i++)
            {
                if(commands[i] is StopCommand stop)
                {
                    foreach(var who in world.Ordered(stop,stop.Characters))
                    {
                        var archer=seats.riders.TryGetValue(who,out var passenger)?passenger:who;
                        if(seats.poses.TryGetValue(archer,out var pose))
                            seats.poses[archer]=pose with {WatchAfterMove=false};
                    }
                    continue;
                }
                if(commands[i] is AttackOrder attack)
                {
                    var routed=seats.RouteAttack(world,attack);
                    if(!ReferenceEquals(routed,attack)) (batch??=new(commands))[i]=routed;
                    continue;
                }
                if(commands[i] is not MoveOrder {Queued:false} move) continue;
                List<CharacterId> targets=null;
                var ids=world.Ordered(move,move.Characters);
                for(int j=0;j<ids.Count;j++)
                {
                    var id=ids[j];
                    if(!seats.Mounted.TryGetValue(id,out var mount) || Member(world,id) is not {} rider ||
                       !FireAtWill(rider) || !__instance.StateOf(id).Ranged) continue;
                    (targets??=new(ids))[j]=mount;
                }
                if(targets==null) continue;
                batch??=new(commands);
                batch[i]=move with {Characters=targets.Distinct().ToArray()};
            }
            if(batch!=null) commands=batch;
        }
    }

    // Keep using the native threat list after arrival. A failed choice must never
    // be replaced with a scan of all nearby actors, including undiscovered ones.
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
        if(Fleeing(animal) || Ramming(animal) || JoinsWildFight(w,animal,target))return false;
        if(Mounted.ContainsKey(animal) && Resolve(w,animal)?.Fighter?.Unarmed==true)
            return CanShootInstead(w,animal);
        // A thrown rider has already left Mounted, before RefreshLoads rebuilds riders.
        if(!riders.TryGetValue(animal,out var id) || !Mounted.TryGetValue(id,out var current) ||
           current!=animal || w.SystemOf<CombatSystem>() is not {} combat) return true;
        var beast=Actor(w,animal);
        if(beast==null || (!ordered && beast.Orders.HasFlag(CharacterOrders.Passive))) return false;
        var state=combat.StateOf(id);
        var primary=Target(w,state);
        if(!state.Ranged && !primary.IsNone && primary!=target) return false;
        if(!state.Ranged && !beast.Orders.HasFlag(CharacterOrders.Hold) && !Locked(beast,true)) return true;
        if(!w.Characters.TryResolveNext(target,out int t)) return false;
        var own=combat.StateOf(animal);
        float reach=Reach(combat,in own,beast)+CombatSteering.Radius(w.Characters.Cold(t));
        return Vector3.DistanceSquared(Position(w,animal),Position(w,target))<=reach*reach;
    }

    // Crossbow users can still acquire targets, even without a backup weapon.
    [HarmonyPatch(typeof(CombatSystem),"StartAttack")]
    static class MountedWeapon
    {
        static bool Prefix(World __0,int __1,CharacterCold __3)=>
            __3.Fighter?.Unarmed!=true || __0.SystemOf<Seats>() is not {} seats ||
            !seats.Mounted.ContainsKey(__0.Characters.IdOf(__1));
    }

    public bool Allows(World world,in EngageAsk ask)
    {
        if(!ask.Picked && Mounted.TryGetValue(ask.Attacker,out var animal) &&
            Member(world,animal) is {} beast && Directed(beast) &&
            Member(world,ask.Attacker) is {} rider && rider.Orders.HasFlag(CharacterOrders.Passive)) return false;
        return Allowed(world,ask.Attacker,ask.Target,ask.Picked) &&
            CanTarget(world,ask.Attacker,ask.Target);
    }

    // Hold the bolt until the rider actually faces the target. State 3 is
    // Meitou's waiting pose: no aim animation and no aiming XP yet.
    [HarmonyPatch(typeof(CombatSystem),"Aim")]
    static class TurnBeforeAim
    {
        static bool Prefix(World world,int i,int t,ref CombatSlot s)
        {
            if(world.SystemOf<Seats>() is not {} seats ||
                !seats.Mounted.TryGetValue(world.Characters.IdOf(i),out var animal) ||
                !seats.poses.TryGetValue(world.Characters.IdOf(i),out var pose)) return true;
            var table=world.Characters;
            var mount=table.Previous[animal.Slot];
            var d=table.Previous[t].Position-mount.Position;
            float error=MathF.IEEERemainder(MathF.Atan2(d.X,d.Z)-mount.Yaw-pose.Yaw,MathF.Tau);
            if(Math.Abs(error)<AimTolerance || d.X*d.X+d.Z*d.Z<.01f) return true;
            s.RangedState=3;
            return false;
        }
    }

    const float FollowThrough=.16f;
    const float AimTolerance=.13f;
    const float SwivelSpeed=4*MathF.PI;

    [HarmonyPatch(typeof(CombatSystem),"Reload")]
    static class ReturnBeforeReload
    {
        static bool Prefix(World world,int i,ref CombatSlot s,CharacterCold cold,ref float dt)
        {
            if(s.ShotTick>0 && s.RangedState!=2 && world.SystemOf<Seats>() is {} seats &&
               seats.poses.TryGetValue(world.Characters.IdOf(i),out var pose) &&
               ((world.Tick-s.ShotTick)*world.TickSeconds<FollowThrough || Math.Abs(pose.Yaw)>=.01f)) return false;
            return AdvanceReload(world,i,cold,ref s,ref dt);
        }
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
        Allowed(world,ask.Chooser,ask.Target,false) && CanTarget(world,ask.Chooser,ask.Target)?ask.Score:0;

    public void HitLanding(World world,ref PendingHit hit)
    {
        if(hit.Cancelled || hit.Source!=CombatHitSource.Melee) return;
        var t=world.Characters;
        if(!t.TryResolveNext(hit.Attacker,out int a) || !t.TryResolveNext(hit.Victim,out int b)) return;
        if(world.SystemOf<CombatSystem>() is not {} combat) return;
        var state=combat.StateOf(hit.Attacker);
        if((Mounted.ContainsKey(hit.Attacker) && t.Cold(a).Fighter?.Unarmed==true) ||
           !Allowed(world,hit.Attacker,hit.Victim,state.Picked) ||
           !CanReachHeight(world,hit.Attacker,hit.Victim)) { hit.Cancelled=true; return; }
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
        poses[id]=basePose with {Yaw=0,Lean=0,Combat=false,WatchAfterMove=false};
        if(Fleeing(id) || runs.ContainsKey(id))return;
        var task=(CharacterTask)t.Next[id.Slot].Task;
        if(rider.IsPlayer && RouteWork(w,id,animal,rider,beast)) return;
        if(w.SystemOf<CombatSystem>() is not {} combat) { EndApproach(w,animal); return; }
        var state=combat.StateOf(id);
        var target=Target(w,state);
        var ranged=combat.RangedPoseOf(id,w.Tick,w.TickSeconds);
        bool shooting=ranged.HasValue || state.Ranged;
        bool reload=ranged?.Item1==RangedPose.Reload;
        float sinceShot=state.ShotTick>0?(w.Tick-state.ShotTick)*w.TickSeconds:float.MaxValue;
        bool returning=shooting && state.Loaded<=0 && sinceShot>=FollowThrough;
        ref var hot=ref t.Next[animal.Slot];
        // A patrolling archer has a native path instead of a player move
        // order. Keep the mount's course while the rider aims independently.
        bool directed=Directed(beast) || (!rider.IsPlayer && shooting &&
            OnWay(hot.Flags) && !combat.StateOf(animal).Approaching);
        // A completed move no longer has a queue entry. Remember the archer's
        // intent across that transition, but not a manual stop or another task.
        bool watching=rider.IsPlayer && (directed || basePose.WatchAfterMove) && FireAtWill(rider) &&
            task is CharacterTask.Idle or CharacterTask.Attack &&
            (directed || (beast.OrderQueue.Count==0 && beast.FollowOrder.IsNone));
        basePose=basePose with {WatchAfterMove=watching};
        poses[id]=poses[id] with {WatchAfterMove=watching};
        if(watching && task==CharacterTask.Idle && (directed || target.IsNone))
            WatchRoad(w,combat,id,animal,rider,state,basePose.Lift);
        bool hold=beast.Orders.HasFlag(CharacterOrders.Hold);
        bool reacting=!shooting && state.ReactTech>=0 && state.ReactedSlot>=0 &&
            w.Tick>=state.ReactStart && w.Tick-state.ReactStart<state.ReactTicks;
        if(reacting) target=t.IdOf(state.ReactedSlot);
        if(target.IsNone && task==CharacterTask.Attack)
            target=rider.Running?.Target ?? rider.OrderQueue.Front?.Target ?? CharacterId.None;
        if(shooting || directed || hold || target.IsNone || reacting) EndApproach(w,animal);
        if(shooting && !directed && combat.StateOf(animal).Approaching) Stop(w,animal);
        float step=SwivelSpeed*w.TickSeconds;
        if(shooting)
        {
            // Keep the last heading across target loss during the shot.
            float back=basePose.Yaw-Math.Clamp(basePose.Yaw,-step,step);
            poses[id]=basePose with {Yaw=reload?0:sinceShot<FollowThrough?basePose.Yaw:back,Lean=0,Combat=true};
        }
        if(target.IsNone || target==animal || target==id || !t.TryResolveNext(target,out _)) return;
        // A defence faces the attacker even when the rider cannot hit back.
        if(!shooting && !reacting && !CanReachHeight(w,id,target))
        {
            EndApproach(w,animal);
            return;
        }
        var delta=Position(w,target)-hot.Position;
        float horizontal=MathF.Sqrt(delta.X*delta.X+delta.Z*delta.Z);
        float yaw=horizontal<.01f?0:MathF.IEEERemainder(MathF.Atan2(delta.X,delta.Z)-hot.Yaw,MathF.Tau);
        // Reload facing forward. With no point order the animal still tracks
        // the target. During a player move only the rider swivels to shoot.
        if(!directed)
        {
            float turn=Math.Clamp(yaw,-step,step);
            hot.Yaw=MathF.IEEERemainder(hot.Yaw+turn,MathF.Tau);
            yaw-=turn;
        }
        if(shooting)
        {
            if(reload || returning) return;
            if(directed && sinceShot<FollowThrough) return;
            // Keep the same shoulder when the target crosses directly behind.
            if(Math.Abs(yaw)>MathF.PI-AimTolerance*.45f && Math.Abs(basePose.Yaw)>MathF.PI*.5f)
                yaw=MathF.CopySign(Math.Abs(yaw),basePose.Yaw);
            float swivel=directed ? basePose.Yaw+Math.Clamp(yaw-basePose.Yaw,-step,step) : 0;
            poses[id]=basePose with {Yaw=swivel,Lean=0,Combat=true};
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
