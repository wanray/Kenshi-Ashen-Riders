using System;
using System.Numerics;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Meitou.Data.Characters;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Simulation;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Movement;

namespace AshenRiders;

internal static class Saddle
{
    internal const string Travel="2-AshenRiders.mod";
    internal const string Combat="4-AshenRiders.mod";
    internal static bool IsSaddle(string record)=>record is Travel or Combat;
    const string Key="AshenRiders.Riding";
    internal static bool Worn(CharacterCold beast)=>beast?.Inventory?.Backpack is {} pack &&
        IsSaddle(pack.Record) && beast.Race is {} race && pack.WearableBy(race.StringId,true);
    internal static float Threshold(CharacterCold beast)=>
        Worn(beast) && Settings.Current.Get("SaddleBonus")!=0 ?
            (beast.Inventory.Backpack.Record==Combat?1.10f:1.05f) : 1;

    // Keyed terms replace the previous value. Never change the learned level.
    internal static void Apply(World w,CharacterId rider,CharacterCold beast)
    {
        bool bonus=Worn(beast);
        var set=w.Modifiers.ForCharacter(rider);
        if(Settings.Current.Get(bonus?"SaddleBonus":"BarePenalty")==0)
        {
            set.RemoveAll(Key);
            return;
        }
        void Add(StatsEnumerated stat,float value)=>set.Set(Key,ModifierTarget.Of(stat),ModifierOp.Add,value,0);
        bool combat=bonus && beast.Inventory.Backpack.Record==Combat;
        float melee=combat?15:bonus?2:-30;
        set.Set(Key,ModifierTarget.Of(StatsEnumerated.Dexterity),ModifierOp.Multiply,combat?1.10f:bonus?1.05f:.6f,0);
        Add(StatsEnumerated.MeleeAttack,melee);
        Add(StatsEnumerated.MeleeDefence,melee);
        Add(StatsEnumerated.Crossbows,bonus?5:-30);
        Add(StatsEnumerated.FriendlyFire,bonus?5:-40);
    }

    internal static void Remove(World w,CharacterId id,CharacterCold beast)
    {
        if(w.Characters.TryResolveNext(id,out var slot) && w.Characters.Cold(slot)?.Stats!=null)
            w.Modifiers.ForCharacter(id).RemoveAll(Key);
        if(beast!=null) Fittings.Remove(beast);
    }

    // Only the rendered copy changes. An appearance can be shared by several
    // characters and must not be edited in place or retained across worlds.
    sealed record Fitting(CharacterAppearance Source,CharacterAppearance Drawn,float Scale);
    static readonly ConditionalWeakTable<CharacterCold,Fitting> Fittings=new();
    static readonly Func<CharacterAppearance,CharacterAppearance> Clone=
        AccessTools.Method(typeof(CharacterAppearance),"CopyFull").CreateDelegate<Func<CharacterAppearance,CharacterAppearance>>();

    internal static Meitou.Data.GameRecord TravelMaterial,CombatMaterial;
    internal static void Unridden(World w,CharacterCold beast,Surfaces surfaces)
    {
        if(!Worn(beast) || (Anchor.Bull(beast) && !Anchor.Hornless(beast)))return;
        var source=beast.DrawnAppearance()??beast.Appearance;
        if(source==null || (Fittings.TryGetValue(beast,out var current) && current.Drawn==source &&
            Math.Abs(current.Scale-beast.Animal.Scale(beast.Age))<.005f))return;
        var rig=w.SystemOf<AnimationSystem>()?.Rigs?.For(beast.Appearance);
        Fit(beast,source,default,SaddleFrame.For(beast,source,rig,surfaces,w));
    }

    internal static void Fit(CharacterCold beast,CharacterAppearance source,Stirrups irons,SaddleFrame? fitting)
    {
        if(Fittings.TryGetValue(beast,out var old) && old.Drawn==source) source=old.Source;
        Fittings.Remove(beast);
        if(fitting is not {} frame || !Worn(beast))return;
        if(irons==default)
        {
            if(frame.Bull)return;
            irons=new(RidingLeg.Hanging(frame,1),RidingLeg.Hanging(frame,-1));
        }
        var id=beast.Inventory.Backpack.Record;
        var material=id==Combat?CombatMaterial:TravelMaterial;
        if(material==null)return;
        int i=source.Parts.FindIndex(p=>p.Record?.StringId==id);
        if(i<0)return;
        var part=source.Parts[i];
        string name=id==Combat?"combat.mesh":"travel.mesh";
        if(part.Mesh?.EndsWith(name,StringComparison.OrdinalIgnoreCase)!=true)return;
        var copy=Clone(source);
        string folder=part.Mesh[..^name.Length]+(id==Combat?"combat_":"");
        copy.Parts[i]=frame.Bull ? part with {Mesh=folder+"seat.mesh"} :
            part with {Mesh=folder+frame.Profile+"seat.mesh",Mode=AttachMode.Bone,
                Material=material,BindPose=(frame.Bone,frame.Transform)};
        void Attach(string mesh,Matrix4x4 transform)
        {
            copy.Parts.Add(part with {Mesh=folder+mesh, Mode=AttachMode.Bone,
                Material=material,BindPose=(frame.Bone,transform)});
        }
        if(frame.Split)Attach((frame.BaseProfile??frame.Profile)+"base.mesh",frame.Foundation);
        void Side(RidingLeg leg)
        {
            Attach("iron.mesh",leg.Iron);
            Attach("leather.mesh",leg.Strap);
        }
        Side(irons.Left);
        Side(irons.Right);
        Fittings.Add(beast,new(source,copy,beast.Animal.Scale(beast.Age)));
    }

    [HarmonyPatch]
    static class Appearance
    {
        static IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            var args=new[]{typeof(World).Assembly.GetType("Meitou.Simulation.ModSystemFaults")};
            yield return AccessTools.Method(typeof(CharacterCold),"DrawnAppearance",args);
            yield return AccessTools.Method(typeof(CharacterCold),"DrawnOwnAppearance",args);
        }
        static void Postfix(CharacterCold __instance,ref CharacterAppearance __result)
        {
            // Old saves may still contain a forbidden saddle. Leave its inventory
            // accessible for removal, but never render the bull mesh on that rig.
            if(__result!=null && __instance.Animal!=null &&
               IsSaddle(__instance.Inventory?.Backpack?.Record) && !Worn(__instance))
            {
                if(!Fittings.TryGetValue(__instance,out var hidden) || hidden.Source!=__result)
                {
                    var copy=Clone(__result);
                    copy.Parts.RemoveAll(p=>IsSaddle(p.Record?.StringId));
                    Fittings.Remove(__instance);
                    Fittings.Add(__instance,new(__result,copy,0));
                    __result=copy;
                }
                else __result=hidden.Drawn;
                return;
            }
            if(__result!=null && Fittings.TryGetValue(__instance,out var fit) && fit.Source==__result)
                __result=fit.Drawn;
        }
    }
}
