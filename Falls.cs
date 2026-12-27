using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Simulation;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Combat;

namespace AshenRiders;

public sealed partial class Seats : ICombatHitObserver
{
    // Snapshot full maxima before a hit can sever the limb or add wear.
    readonly Dictionary<CharacterId,float[]> parts=new();
    readonly ConcurrentDictionary<CharacterId,bool> falls=new();
    static readonly Func<HealthPart,float> MaxFactor=AccessTools.PropertyGetter(typeof(HealthPart),"MaxFactor")
        .CreateDelegate<Func<HealthPart,float>>();

    void RememberParts(World w)
    {
        foreach(var id in Mounted.Keys)
        {
            if(Member(w,id)?.Medical?.Parts is not {} body) continue;
            if(!parts.TryGetValue(id,out var maxima) || maxima.Length!=body.Count)
                parts[id]=maxima=new float[body.Count];
            for(int i=0;i<body.Count;i++)
            {
                var part=body[i];
                maxima[i]=part.Template.Type is BodyPartType.Head or BodyPartType.Torso or BodyPartType.Leg
                    ? part.EffectiveBaseHp*part.HpMultiplier*part.BodyScale*MaxFactor(part) : 0;
            }
        }
    }

    public void HitResolved(World world,in CombatHit hit)
    {
        if(Settings.Current.Get("Falls")==0 || !hit.VictimWasAlive || hit.VictimWasIncapacitated ||
           !parts.TryGetValue(hit.Victim,out var body) || (uint)hit.Part>=(uint)body.Length) return;
        float max=body[hit.Part];
        if(!(max>0)) return;
        var d=hit.Damage;
        if(d.Cut+d.Pierce+d.Blunt>=max*Settings.Current.Get("HitLimit")/100)
            falls.TryAdd(hit.Victim,hit.Source==CombatHitSource.Projectile);
    }

    delegate void Stagger(CombatSystem self,World w,ref CombatSlot slot,int index,CharacterCold victim,
        bool heavy,int tick,ulong counter,bool bolt);
    static class Reaction
    {
        internal static readonly Func<CombatSystem,World,CombatSlot[]> Slots=
            AccessTools.Method(typeof(CombatSystem),"Live").CreateDelegate<Func<CombatSystem,World,CombatSlot[]>>();
        internal static readonly Stagger Apply=AccessTools.Method(typeof(CombatSystem),"Stagger").CreateDelegate<Stagger>();
    }

    // Hit callbacks may run during combat resolution. Detach once in the next serial phase.
    void ApplyFalls(World w)
    {
        if(falls.IsEmpty) return;
        foreach(var id in falls.Keys.OrderBy(i=>i.Slot))
        {
            if(!falls.TryRemove(id,out bool bolt) || !Mounted.ContainsKey(id)) continue;
            Down(w,id);
            var victim=Member(w,id);
            if(!Available(victim) || victim.StaggeredUntil>w.Tick || w.SystemOf<CombatSystem>() is not {} combat) continue;
            var slots=Reaction.Slots(combat,w);
            if((uint)id.Slot<(uint)slots.Length && slots[id.Slot].Generation==id.Generation)
                Reaction.Apply(combat,w,ref slots[id.Slot],id.Slot,victim,true,(int)w.Tick,(ulong)w.Tick,bolt);
        }
    }
}
