using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Meitou.Game.Host;
using Meitou.Simulation;
using Meitou.Modding;

namespace AshenRiders;

public sealed partial class Entry
{
    internal static volatile Entry ClickEntry;
    // Replace only the quick action. Meitou keeps the pending gesture, tooltip
    // and long press menu. The simulation rechecks ownership, legs and occupancy.
    internal static bool QuickTarget(Roster v,CharacterId target,IReadOnlyList<CharacterId> selected)
    {
        if(selected is not {Count:1} || !v.FreeMounts.Contains(target) || v.RunTargets.Contains(target))return false;
        var id=selected[0];
        return v.People.ContainsKey(id) && !v.RunMinutes.ContainsKey(id) && !v.Mounted.Contains(id) && !v.Pending.Contains(id);
    }

    [HarmonyPatch]
    static class RidingClick
    {
        static readonly Type Player=typeof(ModContext).Assembly.GetType("Meitou.Game.PlayerInterface",true);
        static readonly PropertyInfo Session=AccessTools.Property(Player,"Session");
        static MethodBase TargetMethod()=>AccessTools.Method(Player,"QuickOrderFor",
            new[]{typeof(CharacterSnapshot),typeof(IReadOnlyList<CharacterId>),typeof(bool)});

        static void Postfix(object __instance,CharacterSnapshot __0,IReadOnlyList<CharacterId> __1,
            ref (string,CharacterId,Action)? __result)
        {
            if(__0==null || ClickEntry is not {} entry || !QuickTarget(entry.Current,__0.Id,__1))return;
            var target=__0.Id;
            var rider=__1[0];
            __result=(Text.T("Mount"),target,()=>{
                if(QuickTarget(entry.Current,target,new[]{rider}) && Session.GetValue(__instance) is ClientSession session)
                    session.Enqueue(new RideOrder(rider,ActionKind.Mount,target){Tick=session.CommandTick});
            });
        }
    }
}
