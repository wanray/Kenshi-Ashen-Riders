using System;
using System.Numerics;
using HarmonyLib;
using Meitou.Modding;
using Meitou.Simulation;

namespace AshenRiders;

internal static class RiderLabels
{
    static Entry ui;
    static AccessTools.FieldRef<object,Func<CharacterId,Vector3?>> drawnHead;

    internal static void Install(ModContext c,Entry entry)
    {
        var view=typeof(ModContext).Assembly.GetType("Meitou.Game.Ui.StealthView",true);
        ui=entry;
        drawnHead=AccessTools.FieldRefAccess<Func<CharacterId,Vector3?>>(view,"<DrawnHead>k__BackingField");
        c.Harmony.Patch(AccessTools.Method(view,"TagAnchor"),
            postfix:new HarmonyMethod(typeof(RiderLabels),nameof(Anchor)));
    }

    static void Anchor(object __instance,CharacterSnapshot __0,ref Vector3 __result)
    {
        var roster=ui.Current;
        if(!roster.Mounted.Contains(__0.Id) || __0.InBed) return;

        // Match Meitou's bed labels. DrawnHead already includes the animated
        // carrier bone and the rider's pose, so never add seat height twice.
        if(drawnHead(__instance)?.Invoke(__0.Id) is {} head && float.IsFinite(head.LengthSquared()))
            __result=head+Vector3.UnitY*4;
        else if(__0.Anchor!=null && roster.Poses.TryGetValue(__0.Id,out var seat))
            __result.Y+=seat.Lift;
        else if(__0.DrawnPose is {} clip)
            __result.Y+=clip.Position.Y-__0.Position.Y;
    }
}
