using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Meitou.Data.Gameplay.Ai;
using Meitou.Simulation;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;
using Meitou.Simulation.Production;

namespace AshenRiders;

public sealed partial class Seats
{
    // Only one-shot orders need a bookmark. Permanent jobs stay in the client's
    // list, including their priority, target and player edits during the ride.
    readonly SortedDictionary<ulong,(ulong Target,bool Guard)> pausedFollow=new();

    bool Waiting(CharacterId animal)=>Pending.Count!=0 && Pending.Values.Any(p=>p.Animal==animal);

    // Keep the live follow order (including a bodyguard assignment) intact
    // until boarding succeeds. Cancelling the approach simply releases the brake.
    static readonly System.Action<CharacterTable,int,CharacterTask> SetTask=
        AccessTools.Method(typeof(CharacterTable),"SetTask",new[]{typeof(int),typeof(CharacterTask)})
            .CreateDelegate<System.Action<CharacterTable,int,CharacterTask>>();

    static void Brake(World w,CharacterId animal)
    {
        var t=w.Characters;
        if(t.Next[animal.Slot].Task!=(byte)CharacterTask.Follow) return;
        MovementSystem.Stop(t,animal.Slot);
        t.Cold(animal.Slot).FollowDirect=false;
        SetTask(t,animal.Slot,CharacterTask.Follow);
    }

    [HarmonyPatch(typeof(MovementSystem),"ThinkFollow")]
    static class WaitingFollow
    {
        static bool Prefix(World world,int i)
        {
            if(world.SystemOf<Seats>() is not {} s || !s.PauseFollowing(world,world.Characters.IdOf(i))) return true;
            if(OnWay(world.Characters.Next[i].Flags) || world.Characters.Cold(i).FollowDirect)
                Brake(world,world.Characters.IdOf(i));
            return false;
        }
    }

    static OrderEntry FollowOf(CharacterCold c) =>
        c?.OrderQueue.Front is {} o && PermaJobs.Follows(o.Row) ? o : null;

    static void Follow(World w,CharacterId who,CharacterId target,bool guard=false)
    {
        if(who==target || !w.Characters.TryResolveNext(target,out var slot) || Member(w,who)==null ||
            w.Characters.Cold(slot).Medical?.Dead==true) return;
        var type=guard?TaskType.Bodyguard:TaskType.StayCloseToTarget;
        PlayerOrders.Give(w,who.Slot,new OrderEntry(type,w.SystemOf<MovementSystem>()){Target=target},false,false);
    }

    void BoardOrders(World w,CharacterId id,CharacterId animal,CharacterCold rider,CharacterCold beast)
    {
        var order=FollowOf(rider);
        if(order?.Target==animal)
            pausedFollow[rider.LastingId.Value]=(beast.LastingId.Value,order.Row==TaskType.Bodyguard);
        if(FollowOf(beast) is {} prior && w.Characters.TryResolveNext(prior.Target,out _))
        {
            ulong target=w.LastingIds.GetOrGive(prior.Target).Value;
            if(target!=0) pausedFollow[beast.LastingId.Value]=(target,prior.Row==TaskType.Bodyguard);
        }
        StopOrders(w,id);
        StopOrders(w,animal);
        if(order!=null && order.Target!=animal) Follow(w,id,order.Target,order.Row==TaskType.Bodyguard);
    }

    void ResumeFollow(World w,CharacterId animal,CharacterCold beast,ulong key,CharacterId id,CharacterCold rider,ulong riderKey)
    {
        bool resume=pausedFollow.Remove(key,out var saved);
        bool reverse=pausedFollow.Remove(riderKey,out var previous);
        if(beast==null || beast.Medical?.Dead==true || beast.Medical?.Incapacitated==true || RestingMount(beast)) return;
        if(FollowOf(beast)!=null) StopOrders(w,animal);
        if(resume && !beast.IsImprisoned && !Locked(beast,false) && !(saved.Target==riderKey && (rider==null || Departed(rider))))
            Follow(w,animal,w.LastingIds.Find(new(saved.Target)),saved.Guard);
        if(reverse && previous.Target==key && rider!=null && rider.OrderQueue.Count==0 &&
            rider.Medical?.Incapacitated!=true && !(resume && saved.Target==riderKey))
            Follow(w,id,animal,previous.Guard);
        beast.Replan=true;
    }

    // Let Meitou resolve saved targets first. A temporarily unavailable target
    // makes the planner skip this job without deleting or reordering it.
    [HarmonyPatch(typeof(ProductionSystem),"FollowedBy")]
    static class FollowJobs
    {
        static void Postfix(World world,int slot,CharacterCold cold,ref CharacterId? __result)
        {
            if(__result is not {} target || !cold.IsPlayer || world.SystemOf<Seats>() is not {} s) return;
            var id=world.Characters.IdOf(slot);
            if(Locked(cold,false) || s.Mounted.ContainsValue(id) || s.Mounted.TryGetValue(id,out var own) && own==target)
                __result=null;
        }
    }

    [HarmonyPatch(typeof(MovementSystem),"GiveFollow")]
    static class FollowCommands
    {
        static bool Prefix(World world,ref FollowOrder follow)
        {
            if(world.SystemOf<Seats>() is not {} s || (s.Mounted.Count==0 && s.Pending.Count==0)) return true;
            var target=follow.Target;
            var ids=new List<CharacterId>();
            foreach(var id in world.Ordered(follow,follow.Characters))
            {
                if(s.Mounted.ContainsValue(id) || s.Waiting(id)) continue;
                if(s.Mounted.TryGetValue(id,out var mount))
                {
                    if(target==mount || target==id) continue;
                    if(!follow.Queued && world.Characters.TryResolveNext(target,out _))
                    {
                        s.autoApproach.Remove(mount);
                        StopOrders(world,mount);
                    }
                }
                ids.Add(id);
            }
            if(ids.Count==0) return false; // empty lists otherwise mean the player's selection
            follow=follow with {Characters=ids};
            return true;
        }
    }

    // Mirror only the rider's running follow, once per target change. Movement,
    // pathfinding, formation and speed are still handled by the native order.
    static void SyncFollow(World w,CharacterId id,CharacterId animal,CharacterCold rider,CharacterCold beast)
    {
        var own=FollowOf(beast);
        if(own==null && beast.OrderQueue.Count!=0) return;
        var target=rider.FollowOrder;
        bool active=w.Characters.Next[id.Slot].Task==(byte)CharacterTask.Follow &&
            target!=id && target!=animal && !target.IsNone && w.Characters.TryResolveNext(target,out _) &&
            !rider.InCombat && !beast.InCombat;
        if(active)
        {
            if(own?.Target!=target) Follow(w,animal,target);
        }
        else if(own!=null) StopOrders(w,animal);
    }
}
