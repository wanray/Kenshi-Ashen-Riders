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
    // The vanilla IsDown comparison is strictly negative. Riding also stops at zero.
    static bool LegsReady(CharacterCold c)
    {
        if(Settings.Current.Get("Legs")==0) return true;
        if(c?.Medical?.Parts is not {} body || c.Race?.Anatomy is not {} anatomy) return false;
        int required=0,live=0;
        for(int i=0;i<anatomy.Count;i++)
            if(anatomy[i].Part.Type==BodyPartType.Leg) required++;
        if(c.Animal==null) required=Math.Max(2,required);
        for(int i=0;i<body.Count;i++)
        {
            var part=body[i];
            if(part.Template.Type!=BodyPartType.Leg) continue;
            if(part.Limb is LimbState.Stump or LimbState.Crushed ||
               (part.Limb==LimbState.Replaced && part.Replacement==null) ||
               !(part.Flesh-part.Stun+part.Rig>0)) return false;
            live++;
        }
        return live>=required;
    }

    bool CheckLegs(CharacterCold rider,CharacterCold mount,bool notify)
    {
        var injured=!LegsReady(rider)?rider:!LegsReady(mount)?mount:null;
        if(injured==null) return true;
        if(notify) ui.Notes.Enqueue(Text.T("LegsBlocked",injured.Name));
        return false;
    }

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
            float threshold=Saddle.Threshold(Member(w,Mounted[id]));
            if(!parts.TryGetValue(id,out var maxima) || maxima.Length!=body.Count)
                parts[id]=maxima=new float[body.Count];
            for(int i=0;i<body.Count;i++)
            {
                var part=body[i];
                maxima[i]=part.Template.Type is BodyPartType.Head or BodyPartType.Torso or BodyPartType.Leg
                    ? part.EffectiveBaseHp*part.HpMultiplier*part.BodyScale*MaxFactor(part)*threshold : 0;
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
        if(Settings.Current.Get("Legs")!=0)
            foreach(var (id,animal) in Mounted)
                if(!LegsReady(Member(w,id)) || !LegsReady(Member(w,animal)))
                    falls.TryAdd(id,false);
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
