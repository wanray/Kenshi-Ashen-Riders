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
            if(Actor(w,id)?.Medical?.Parts is not {} body) continue;
            var animal=Mounted[id];
            float threshold=Saddle.Threshold(Actor(w,animal)??RidingAnimal(w,animal));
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

    // Some stances only define a heavy chest reaction from one side.
    // Probe the native selector before applying a single stagger, without a second hit.
    static void HeavyReaction(World w,CombatSystem combat,ref CombatSlot slot,CharacterId id,
        CharacterCold victim,bool behind,bool bolt)
    {
        slot.HitPart=Impact.Chest(victim.Medical);
        if(slot.HitPart>=0 && combat.StumbleChooser is {} choose)
        {
            var part=victim.Medical.Parts[slot.HitPart].Template.StringId;
            if(choose(victim,part,true,behind?1:0,.5f)==null &&
               choose(victim,part,true,behind?0:1,.5f)!=null)behind=!behind;
        }
        slot.HitBehind=behind;
        if(!slot.Down && !victim.Medical.Incapacitated && !victim.Medical.Prone &&
           slot.StunUntil>w.Tick)slot.StumbleClip=-1;
        Reaction.Apply(combat,w,ref slot,id.Slot,victim,true,(int)w.Tick,(ulong)w.Tick,bolt);
    }

    // Hit callbacks may run during combat resolution. Detach once in the next serial phase.
    void ApplyFalls(World w)
    {
        foreach(var (id,animal) in Mounted)
            if(Actor(w,id) is {} rider && (Actor(w,animal)??RidingAnimal(w,animal)) is {} beast &&
                (rider.Medical?.Incapacitated==true || beast.Medical?.Incapacitated==true ||
                 beast.Medical?.Dead==true || !LegsReady(rider) || !LegsReady(beast)))
                falls.TryAdd(id,false);
        if(falls.IsEmpty)return;
        foreach(var id in falls.Keys.OrderBy(i=>i.Slot))
            if(falls.TryRemove(id,out bool bolt))FallNow(w,id,bolt);
    }

    readonly SortedDictionary<ulong,float> heights=new();
    void RememberHeight(CharacterCold rider,float units)
    {
        if(float.IsFinite(units) && units>=0)heights.TryAdd(rider.LastingId.Value,units/10f);
    }

    static float FallLimit(float height,float dex,bool conscious)
    {
        static float Smooth(float t)
        {
            t=Math.Clamp(t,0,1);
            return t<.25f?8*t*t/3:t<=.75f?(t-.125f)/.75f:1-8*(1-t)*(1-t)/3;
        }
        float ceiling=150*Smooth((height-.5f)/3.5f);
        float protection=1-.5f*Smooth((height-4)/2);
        return ceiling*(1-(conscious?Math.Clamp(dex,0,100):0)*protection/100);
    }

    static readonly Action<ModifierTable,CharacterTable,int,CharacterCold> RefreshRider=
        AccessTools.Method(typeof(ModifierTable),"Refresh").CreateDelegate<Action<ModifierTable,CharacterTable,int,CharacterCold>>();

    void FallNow(World w,CharacterId id,bool bolt)
    {
        if(!Mounted.TryGetValue(id,out var animal))return;
        var victim=Actor(w,id);
        var beast=Actor(w,animal)??RidingAnimal(w,animal);
        float height=heights.GetValueOrDefault(victim?.LastingId.Value??0);
        runaway.TryGetValue(id,out var escape);
        Down(w,id);
        if(victim==null || beast==null || victim.Medical?.Dead!=false ||
            victim.IsImprisoned || beast.IsImprisoned || !victim.CarriedBy.IsNone || !beast.CarriedBy.IsNone)return;
        // Rebuild this rider's effective stats without the riding terms removed by Down.
        RefreshRider(w.Modifiers,w.Characters,id.Slot,victim);
        float maximum=FallLimit(height,victim.Stats?.Dexterity??0,!victim.Medical.Incapacitated);
        if(maximum>0)Impact.Fall(w,id,maximum);
        if(escape!=null)AttackAfterRun(w,id,animal,escape.Wild);
        if(!Available(victim) || victim.StaggeredUntil>w.Tick || w.SystemOf<CombatSystem>() is not {} combat)return;
        var slots=Reaction.Slots(combat,w);
        if((uint)id.Slot<(uint)slots.Length && slots[id.Slot].Generation==id.Generation)
            HeavyReaction(w,combat,ref slots[id.Slot],id,victim,false,bolt);
    }

    static int RamFallChance(World w,CharacterId bull)
    {
        var beast=Actor(w,bull);
        return !Saddle.Worn(beast)?80:Saddle.IsCombat(beast.Inventory.Backpack.Record)?0:50;
    }

    bool TryRamHit(World w,CharacterId rider,CharacterId bull,CharacterId target)
    {
        if(EvadesRam(w,bull,target) || !Impact.Ram(w,bull,target))return false;
        RamReaction(w,bull,target);
        int chance=RamFallChance(w,bull);
        if(chance>0 && Rng.Float(Rng.Hash(w.Seed^Rng.StableHash("AshenRiders.Unseat"),
            Rng.Key(rider),RngPurpose.Combat,(ulong)w.Tick))*100<chance)FallNow(w,rider,false);
        return true;
    }
}
