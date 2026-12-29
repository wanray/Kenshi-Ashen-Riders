using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Meitou.Simulation;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;

namespace AshenRiders;

public sealed record RamOrder(CharacterId Rider,CharacterId Target) : SimCommand;

public sealed partial class Seats
{
    readonly record struct RamRun(CharacterId Bull,CharacterId Target,Vector3 From,bool Started);
    readonly Dictionary<CharacterId,RamRun> runs=new();
    readonly Dictionary<CharacterId,CharacterId> npcRamTargets=new();

    bool Ramming(CharacterId id)=>runs.Count!=0 && (runs.ContainsKey(id) ||
        (riders.TryGetValue(id,out var rider) && runs.ContainsKey(rider)));
    void CancelRam(CharacterId id)
    {
        runs.Remove(id);
        if(!Mounted.ContainsKey(id)) npcRamTargets.Remove(id);
    }

    internal static bool RamBull(CharacterCold beast)=>beast?.Animal!=null &&
        beast.Race?.StringId is "3985-gamedata.base" or "43947-rebirth.mod";

    // The context menu and input handlers remain exclusive to the player's riders.
    internal bool RamReady(World w,CharacterId rider)=>Member(w,rider)!=null && CanCharge(w,rider);

    bool CanCharge(World w,CharacterId rider)=>
        Mounted.TryGetValue(rider,out var bull) && !Fleeing(rider) && !Fleeing(bull) &&
        Actor(w,rider) is {} person && Available(person) &&
        Actor(w,bull) is {} beast && RamBull(beast) && Available(beast) &&
        (person.IsPlayer ? beast.IsPlayer && !Locked(beast,true) : !beast.IsPlayer && BridleItem.Equipped(beast)) &&
        ((person.Orders|beast.Orders)&(CharacterOrders.Block|CharacterOrders.Hold))==0;

    static bool RamEnemy(World w,CharacterId bull,CharacterId target)=>
        Resolve(w,target) is {} other && (!other.IsPlayer || !w.Characters.Cold(bull.Slot).IsPlayer) &&
        other.Medical?.Dead!=true &&
        !w.Characters.Next[target.Slot].Dormant && other.CarriedBy.IsNone && !other.IsImprisoned &&
        w.SystemOf<CombatSystem>() is {} combat &&
        combat.IsEnemyOf(w,target.Slot,other,bull.Slot,w.Characters.Cold(bull.Slot).Faction);

    internal static bool RamTarget(World w,CharacterId bull,CharacterId target)=>
        Resolve(w,target) is {Animal:null} && RamEnemy(w,bull,target);

    internal bool CanRam(World w,CharacterId rider,CharacterId target)=>
        RamReady(w,rider) && RamTarget(w,Mounted[rider],target);

    internal static bool RamDistance(Vector3 bull,Vector3 target)=>
        Vector3.DistanceSquared(bull,target)>=150*150;

    internal static bool RamSpeed(Vector3 velocity)
    {
        const float minimum=12/Load.MphPerUnit;
        return velocity.X*velocity.X+velocity.Z*velocity.Z>=minimum*minimum;
    }

    // Meitou names its actors Characters, Medics, Carriers, Talker, etc.
    // For orders with a single actor, never treat the target as an actor.
    static IReadOnlyList<CharacterId> RamActors(World w,OrderCommand order)
    {
        foreach(var property in order.GetType().GetProperties())
        {
            if(property.PropertyType==typeof(IReadOnlyList<CharacterId>))
                return w.Ordered(order,(IReadOnlyList<CharacterId>)property.GetValue(order));
            if(property.Name is "Talker" or "Customer" or "Character" &&
               property.GetValue(order) is CharacterId actor) return new[]{actor};
        }
        return Array.Empty<CharacterId>();
    }

    void ResumeAttack(World w,CharacterId bull,CharacterId target)
    {
        if(Member(w,bull) is not {} beast || !Available(beast) || !RamEnemy(w,bull,target))return;
        var attack=new AttackOrder(new[]{bull},target){Tick=w.Tick,Picked=true};
        React(w.SystemOf<CombatSystem>(),w,w.Characters,attack,(int)w.Tick);
    }

    void RamInputs(World w,IReadOnlyList<SimCommand> commands)
    {
        if(Mounted.Count==0 || commands.Count==0)return;
        bool automatic=Settings.Current.Get("AutoRam")!=0;
        foreach(var cmd in commands)
        {
            IReadOnlyList<CharacterId> actors;
            var target=CharacterId.None;
            switch(cmd)
            {
                case RamOrder manual when !automatic:
                    actors=new[]{manual.Rider};
                    target=manual.Target;
                    break;
                case StopCommand stop:
                    actors=w.Ordered(stop,stop.Characters);
                    break;
                case AttackOrder {Queued:false,Defensive:false} attack:
                    actors=w.Ordered(attack,attack.Attackers);
                    if(automatic && attack.Picked && !AttackMove(attack))target=attack.Target;
                    break;
                case OrderCommand {Queued:false} order when runs.Count!=0:
                    actors=RamActors(w,order);
                    break;
                default: continue;
            }
            foreach(var actor in actors)
            {
                var rider=Mounted.ContainsKey(actor)?actor:riders.GetValueOrDefault(actor,CharacterId.None);
                if(!Mounted.TryGetValue(rider,out var bull) || Member(w,rider)==null)continue;
                if(runs.Remove(rider))EndApproach(w,bull);
                if(target.IsNone || !CanRam(w,rider,target))continue;
                var from=Position(w,bull);
                if(RamDistance(from,Position(w,target)))runs[rider]=new(bull,target,from,false);
                else if(cmd is RamOrder)ResumeAttack(w,bull,target);
            }
        }
    }

    // Use the same physical extent as dismount placement. The melee capsule
    // alone can end behind the stopping point of the navigation system.
    static float BullHalfLength(CharacterCold beast)=>22*beast.Animal.Scale(beast.Age);

    // Earliest entry into a hostile footprint along the last movement segment.
    // Use slot order for simultaneous contacts, including an intervening animal.
    static CharacterId RamContact(World w,RamRun run,Vector3 to,out Vector3 contact)
    {
        contact=to;
        var table=w.Characters;
        var step=to-run.From;
        step.Y=0;
        float length=step.Length();
        if(length<=0)return CharacterId.None;
        var heading=step/length;
        var beast=table.Cold(run.Bull.Slot);
        float radius=CombatSteering.Radius(beast);
        // Include the front of a long bull without widening the charge lane.
        float nose=Math.Max(0,Math.Max(BodyHalf(beast).Z,BullHalfLength(beast))-radius);
        float best=float.PositiveInfinity;
        var first=CharacterId.None;
        for(int i=0;i<table.HighWater;i++)
        {
            ref readonly var hot=ref table.Next[i];
            if(!hot.Alive || hot.Dormant || i==run.Bull.Slot)continue;
            var offset=hot.Position-run.From;
            float along=Vector3.Dot(offset,heading);
            if(along<0)continue;
            float side=offset.X*heading.Z-offset.Z*heading.X;
            float reach=radius+CombatSteering.Radius(table.Cold(i));
            if(Math.Abs(side)>reach)continue;
            float entry=Math.Max(0,along-nose-MathF.Sqrt(reach*reach-side*side));
            if(entry>length || entry>=best || Math.Abs(offset.Y-(to.Y-run.From.Y)*entry/length)>=15)continue;
            var foe=new CharacterId(i,hot.Generation);
            if(!RamEnemy(w,run.Bull,foe))continue;
            best=entry;
            first=foe;
            contact=Vector3.Lerp(run.From,to,entry/length);
        }
        return first;
    }

    // Treat a new melee target selected by native AI as the start of an attack.
    // Remember even short starts, so a retreating enemy never grants a free run.
    void PatrolCharges(World w)
    {
        if(Mounted.Count==0 || w.SystemOf<CombatSystem>() is not {} combat)return;
        bool automatic=Settings.Current.Get("AutoRam")!=0;
        foreach(var (id,bull) in Mounted)
        {
            if(Resolve(w,id) is not {IsPlayer:false} || !RamBull(Resolve(w,bull)))continue;
            var state=combat.StateOf(id);
            var target=Target(w,state);
            if(target.IsNone && !state.Ranged)target=Target(w,combat.StateOf(bull));
            if(!automatic || state.Ranged || !CanCharge(w,id) ||
               (!target.IsNone && !RamTarget(w,bull,target)))
            {
                if(runs.Remove(id))EndApproach(w,bull);
                npcRamTargets.Remove(id);
                continue;
            }
            // While Ramming suppresses melee engagement the native target can
            // disappear. Keep the run only until contact or a new selection.
            if(target.IsNone)
            {
                if(!runs.ContainsKey(id))npcRamTargets.Remove(id);
                continue;
            }
            if(npcRamTargets.TryGetValue(id,out var prior) && prior==target)continue;
            npcRamTargets[id]=target;
            if(runs.Remove(id))EndApproach(w,bull);
            var from=Position(w,bull);
            if(RamDistance(from,Position(w,target)))runs[id]=new(bull,target,from,false);
        }
    }

    void RamTick(World w)
    {
        PatrolCharges(w);
        if(runs.Count==0)return;
        foreach(var (id,run) in runs.ToArray())
        {
            var bull=run.Bull;
            if(!CanCharge(w,id) || Mounted[id]!=bull || !RamTarget(w,bull,run.Target))
            {
                CancelRam(id);
                EndApproach(w,bull);
                continue;
            }
            if(!run.Started)
            {
                EndApproach(w,bull);
                if(Member(w,id)!=null)
                {
                    StopOrders(w,id);
                    StopOrders(w,bull);
                }
            }
            ref var hot=ref w.Characters.Next[bull.Slot];
            var contact=hot.Position;
            var foe=run.Started?RamContact(w,run,hot.Position,out contact):CharacterId.None;
            if(!foe.IsNone)
            {
                bool fast=RamSpeed(hot.Velocity);
                CancelRam(id);
                EndApproach(w,bull);
                if(fast && RamTarget(w,bull,foe))
                {
                    // A fall places the rider beside the bull during TryRamHit.
                    var end=hot.Position;
                    hot.Position=contact;
                    if(TryRamHit(w,id,bull,foe))
                    {
                        Stop(w,bull);
                        hot.Velocity=Vector3.Zero;
                        w.Characters.Cold(bull.Slot).AgentSpeed=0;
                    }
                    else hot.Position=end;
                }
                ResumeAttack(w,bull,foe);
                continue;
            }
            Drive(w,id,bull,run.Target,Position(w,run.Target),CharacterTask.Attack);
            if(autoApproach.ContainsKey(bull))runs[id]=run with {From=hot.Position,Started=true};
            else
            {
                CancelRam(id);
                ResumeAttack(w,bull,run.Target);
            }
        }
    }
}
