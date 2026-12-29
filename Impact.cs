using System;
using System.Collections.Generic;
using HarmonyLib;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Data.Gameplay.Combat;
using Meitou.Simulation;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Combat;

namespace AshenRiders;

internal static class Impact
{
    static T CombatMethod<T>(string name) where T:Delegate =>
        AccessTools.Method(typeof(CombatSystem),name).CreateDelegate<T>();

    delegate DamagePacket PacketOf(CombatSystem combat,World world,int slot,CharacterCold attacker,
        CharacterCold victim,Fighter fighter,Fighter target,CombatTechnique tech,int blow);
    delegate (bool,bool) Report(CombatSystem combat,World world,int slot,CharacterCold victim,MedicalState medical,
        RaceData race,int part,List<MedicalEvent> events,CharacterId source,float xpScale);
    delegate MedicalContext MakeContext(CombatSystem combat,World world,int slot,CharacterCold victim);

    static readonly PacketOf BlowPacket=CombatMethod<PacketOf>("BlowPacket");
    static readonly MakeContext Context=CombatMethod<MakeContext>("MakeContext");
    static readonly Report Events=CombatMethod<Report>("HitEvents");
    static readonly AccessTools.FieldRef<CombatSystem,CombatConstants> Constants=
        AccessTools.FieldRefAccess<CombatSystem,CombatConstants>("_combat");

    static readonly Type Observers=typeof(World).Assembly.GetType("Meitou.Simulation.Bodies.HealthObservers",true);
    static readonly Action<World,int> Before=AccessTools.Method(Observers,"Before").CreateDelegate<Action<World,int>>();
    static readonly Action<World,int,HealthChangeKind> After=AccessTools.Method(Observers,"After").CreateDelegate<Action<World,int,HealthChangeKind>>();

    delegate HitDamage Scale(in HitDamage hit,float factor);
    static readonly Scale Taken=AccessTools.Method(typeof(HitResolver),"Taken").CreateDelegate<Scale>();
    delegate ReadOnlySpan<ArmourPiece> Pieces(World w,CombatHitSource source,CharacterId wearer,Fighter fighter);
    static readonly Func<World,object> Filters=AccessTools.PropertyGetter(typeof(World),"ArmourFilters").CreateDelegate<Func<World,object>>();

    internal static void Fall(World w,CharacterId rider,float maximum)
    {
        if(maximum>0 && float.IsFinite(maximum) && w.Characters.TryResolveNext(rider,out int slot) &&
           w.Characters.Cold(slot) is {Medical.Dead:false} c && w.SystemOf<CombatSystem>() is {} combat)
            Apply(w,combat,rider,c,rider,maximum,-1);
    }

    internal static int Chest(MedicalState medical)
    {
        int chest=-1;
        var body=medical.Parts;
        for(int i=0;i<body.Count;i++)
        {
            var part=body[i].Template;
            if(part.Type!=BodyPartType.Torso) continue;
            if(part.StringId=="101-gamedata.quack" || part.BoneName=="Bip01 Spine2") { chest=i; break; }
            if(chest<0) chest=i;
        }
        return chest;
    }

    internal static bool Ram(World w,CharacterId bull,CharacterId target)
    {
        if(!w.Characters.TryResolveNext(bull,out int a) || !w.Characters.TryResolveNext(target,out int d) ||
           w.Characters.Cold(a) is not {Medical.Dead:false,Fighter.IsAnimal:true} attacker ||
           w.Characters.Cold(d) is not {Medical.Dead:false,Fighter.IsAnimal:false,Animal:null} victim ||
           w.SystemOf<CombatSystem>() is not {} combat || combat.AnimalBashTechnique(attacker) is not {} tech) return false;

        int chest=Chest(victim.Medical);
        if(chest<0) return false;

        // Compute the first blow of this animal's technique without submitting an attack.
        float damage=BlowPacket(combat,w,a,attacker,victim,attacker.Fighter,victim.Fighter,tech,1).Sum;
        if(!float.IsFinite(damage) || damage<0) return false;
        Apply(w,combat,target,victim,bull,damage,chest);
        return true;
    }

    // Mirror HitResolver.LandDetailed after its random part selection. The engine
    // supplies coverage, resistance, damage modifiers and the actual injury.
    static void Apply(World w,CombatSystem combat,CharacterId id,CharacterCold c,CharacterId source,float maximum,int chest)
    {
        var medical=c.Medical;
        var ctx=Context(combat,w,id.Slot,c);
        var filters=Filters(w);
        var pieces=AccessTools.Method(filters.GetType(),"Pieces").CreateDelegate<Pieces>(filters);
        var armour=pieces(w,CombatHitSource.Melee,id,c.Fighter);
        Span<bool> covering=armour.Length<=32 ? stackalloc bool[armour.Length] : new bool[armour.Length];
        var events=new List<MedicalEvent>();
        ulong key=Rng.Key(id);
        ulong seed=Rng.Hash(w.Seed ^ Rng.StableHash(chest<0?"AshenRiders.Fall":"AshenRiders.Ram"),
            Rng.Key(source),RngPurpose.Combat,(ulong)w.Tick);
        int knockedOut=-1;
        Before(w,id.Slot);
        for(int i=0;i<medical.Parts.Count && !medical.Dead;i++)
        {
            var part=medical.Parts[i];
            if(part.Limb is LimbState.Stump or LimbState.Crushed) continue;
            float roll=Rng.Float(Rng.Hash(seed,key,RngPurpose.Body,(ulong)i));
            float amount=maximum*(chest<0 ? roll : i==chest ? 1f : .1f+.1f*roll);
            if(amount<=0) continue;

            for(int j=0;j<armour.Length;j++)
            {
                float cover=CombatRolls.Float(seed,key,CombatRoll.Cover,CombatRolls.BlowCounter(source.Slot,(int)w.Tick,i,j));
                covering[j]=ArmourStack.Covers(armour[j].Data,part.Template.StringId,cover);
            }
            var packet=new DamagePacket(0,amount,0,0,1,0);
            var protection=ArmourStack.Stack(armour,covering,packet.ArmourPenetration);
            var hit=HitResolver.Resolve(packet,protection,ctx.Toughness,ctx.Options.GlobalDamageMultiplier,Constants(combat));
            if(ctx.DamageTaken!=1) hit=Taken(hit,ctx.DamageTaken);
            bool vital=part.IsVital && !part.IsDown;
            medical.ApplyHit(i,hit,ctx,events);
            if(vital && part.IsDown) knockedOut=i;
        }
        After(w,id.Slot,HealthChangeKind.Hit);
        Events(combat,w,id.Slot,c,medical,c.Race,knockedOut,events,source,1f);
    }
}

