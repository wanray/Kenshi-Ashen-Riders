using System;
using System.Collections.Generic;
using System.Numerics;
using HarmonyLib;
using Meitou.Simulation;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;

namespace AshenRiders;

// Rewrite only the movement command seen by the movement handler. UI selection
// and the rider's other actions continue to reference the rider.
[HarmonyPatch(typeof(MovementSystem),"GiveMove",new[]{typeof(World),typeof(MoveOrder)})]
internal static class Routing
{
    internal static bool Prefix(World world,ref MoveOrder order)
    {
        var seats=world.SystemOf<Seats>();
        if(seats==null || seats.Mounted.Count==0) return true;
        var ids=world.Ordered(order,order.Characters);
        // Steering filters tethered passengers out of the resolved selection.
        // An empty command would otherwise resolve to the selection again.
        if(ids.Count==0) return false;
        var winners=new Dictionary<CharacterId,CharacterId>();
        HashSet<CharacterId> waiting=null;
        bool changed=false;
        foreach(var id in ids)
        {
            if(seats.Mounted.TryGetValue(id,out var beast))
            {
                if(seats.EntryMove(world,id,beast,order))
                {
                    (waiting??=new()).Add(beast);
                    winners.Remove(beast);
                    winners[id]=id;
                    changed=true;
                    continue;
                }
                if(!order.Queued) seats.ManualRoute(world,id,beast);
                winners[beast]=id;
                changed=true;
            }
            else
            {
                if(waiting?.Contains(id)==true)continue;
                if(!order.Queued && seats.Mounted.ContainsValue(id))
                    seats.ManualRoute(world,CharacterId.None,id);
                winners.TryAdd(id,id);
            }
        }
        foreach(var (animal,source) in winners)
            if(seats.Mounted.ContainsValue(animal) && seats.CheckMove(world,animal,
                order.Points!=null && order.Points.TryGetValue(source,out var own)?own:order.Target)) break;
        if(!changed) return true;
        var points=Map(order.Points,winners);
        var facings=Map(order.Facings,winners);
        order=order with { Characters=new List<CharacterId>(winners.Keys),Points=points,Facings=facings };
        return true;
    }

    static IReadOnlyDictionary<CharacterId,T> Map<T>(IReadOnlyDictionary<CharacterId,T> data,
        Dictionary<CharacterId,CharacterId> winners)
    {
        if(data==null) return null;
        var result=new Dictionary<CharacterId,T>();
        foreach(var (target,source) in winners)
            if(data.TryGetValue(source,out var value)) result[target]=value;
        return result;
    }
}
