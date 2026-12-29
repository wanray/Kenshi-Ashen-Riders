using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Meitou.Data.Gameplay;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Simulation;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Items;
using Meitou.Simulation.Player;

namespace AshenRiders;

internal sealed class Load
{
    internal float Weight,Capacity;
    internal float Ratio=>Capacity>0?Weight/Capacity:Weight>0?float.PositiveInfinity:0;
    internal float Factor=>Encumbrance.Factor(Weight,Capacity);
    internal const float MphPerUnit=.22369362f; // Meitou 0.51.0
    internal static float SpeedAt(float speed,float ratio)=>
        speed-Math.Clamp(ratio-1,0,1)*MathF.Max(0,speed-1/MphPerUnit);
    internal static float Intensity(float ratio,float rate)=>Math.Clamp(ratio/1.5f,0,1)*rate*.01f;

    static readonly Func<World,int,CharacterCold,RaceData,CharacterStats,MedicalState,float,float> Dry=
        AccessTools.Method(typeof(BodySystem),"DryTopSpeed")
            .CreateDelegate<Func<World,int,CharacterCold,RaceData,CharacterStats,MedicalState,float,float>>();

    // Meitou normally delays the mover's speed by two periodic updates. A new
    // passenger must not get a burst of unladen speed on the first order.
    internal static void Limit(World world,int slot,CharacterCold c)
    {
        if(!Find(c,out var load) || load.Ratio<=1 || c.WaterState==3 || !c.Carrying.IsNone) return;
        var max=Dry(world,slot,c,c.Race,c.Stats,c.Medical,load.Factor);
        ref var hot=ref world.Characters.Next[slot];
        hot.MaxSpeed=MathF.Min(hot.MaxSpeed,max);
        c.MoverTopSpeed=MathF.Min(c.MoverTopSpeed??max,max);
        c.StatsTopSpeed=MathF.Min(c.StatsTopSpeed??max,max);
    }

    // One instance per animal's stats. Refresh in the serial phase before parallel reads.
    static readonly ConditionalWeakTable<CharacterStats,Load> Loads=new();
    // NPCs have no entry in Loads. Ignore even the engine's own pack weight
    // only while this particular animal carries an NPC rider.
    static readonly ConditionalWeakTable<CharacterCold,object> Unburdened=new();
    internal static void SetUnburdened(CharacterCold beast,bool ignore)
    {
        if(ignore) Unburdened.GetOrCreateValue(beast);
        else Unburdened.Remove(beast);
    }

    static bool IgnoreWeight(CharacterCold beast)=>
        beast is {IsPlayer:false,Animal:not null} && Unburdened.TryGetValue(beast,out _);

    internal static bool Find(CharacterCold c,out Load load)
    {
        load=null;
        return c is { IsPlayer:true,Animal:not null,Stats:not null } && Loads.TryGetValue(c.Stats,out load);
    }

    static float Body(World world,CharacterCold body)
    {
        if (body?.Race is not {} race) return 0;
        float hull = race.HullX * race.HullY * race.HullZ;
        if (!(hull > 0) || !float.IsFinite(hull)) hull=425;
        float scale = Math.Max(0.01f,body.Animal?.Scale(body.Age) ?? 1);
        float height = body.Appearance?.Body?.Get("Height",100) ?? 100;
        float frame = body.Appearance?.Body?.Get("Frame",100) ?? 100;
        height = height > 0 ? height/100 : 1;
        frame = frame > 0 ? frame/100 : 1;
        float hunger = race.IsRobot ? 1.2f : 0.7f + 0.3f*Math.Clamp((body.Medical?.Hunger ?? 3)/3,0,1);
        float ratio = MathF.Sqrt(hull/425 * scale*scale*scale * height*height*height * frame) * hunger;
        float native = world.SystemOf<BodySystem>()?.Constants.CarryPersonWeight ?? 40;
        return native*ratio;
    }

    // Preserve native weapon/stack weight. Recurse without backpack reductions for riders.
    internal static float Full(ItemInstance item)
    {
        if(item.Contents==null) return item.WeightOf(false);
        float mass=item.UnitWeight*item.Quantity;
        foreach(var child in item.Contents.Items) mass+=Full(child);
        return mass;
    }

    static float InventoryMass(World world,Inventory grid,bool rider)
    {
        if(grid==null) return 0;
        float mass=rider?0:grid.ContentWeight(true);
        foreach(var item in grid.Items)
        {
            if(rider) mass+=Full(item);
            else if(!item.Death && item.Contents!=null && !string.IsNullOrEmpty(item.Section) &&
                    (item.Section=="backpack_attach" || item.Section==item.EquipmentSection))
            {
                mass+=item.UnitWeight*item.Quantity+item.Contents.ContentWeight(true)*Settings.Current.Factor(item)
                    -item.WeightOf(true);
            }
        }
        foreach(var seat in world.Players.Seats)
        {
            var held=seat.Held;
            if(held?.Grid!=grid) continue;
            if(rider) mass+=Full(held.Item);
            else if(held.Section=="backpack_content" && grid.Backpack is {} pack)
                mass+=held.Item.WeightOf(true)*Settings.Current.Factor(pack);
            else mass+=grid.HeldWeight(held,true);
        }
        return mass;
    }

    // Keep the engine's active terms and other mods' modifiers before applying the AR race factor.
    static readonly Func<CharacterStats,CarryModifiers> Carry=AccessTools.PropertyGetter(typeof(CharacterStats),
        "CarryModifiersOrNull").CreateDelegate<Func<CharacterStats,CarryModifiers>>();
    static readonly Func<CharacterStats,object> Terms=AccessTools.PropertyGetter(typeof(CharacterStats),
        "Terms").CreateDelegate<Func<CharacterStats,object>>();
    static readonly System.Reflection.MethodInfo Modified=AccessTools.Method(typeof(Encumbrance),"Modified");

    internal static void Refresh(World world,CharacterCold animal,CharacterCold rider)
    {
        if(animal is not {IsPlayer:true,Animal:not null,Stats:{} stats,Medical:{} medical,Race:{} race}) return;
        var constants=world.SystemOf<BodySystem>()?.Constants;
        if(constants==null) return;
        var load=Loads.GetValue(stats,_=>new Load());
        float health=medical.StatMultiplier(StatsEnumerated.Strength,(StatUse)31,null,false);
        // Strength is the unscaled game value. Scale carries the animal's current age.
        float capacity=Encumbrance.Capacity(constants,stats.Strength*stats.Scale,health);
        var carry=Carry(stats);
        var terms=Terms(stats);
        if(carry!=null || terms!=null) capacity=(float)Modified.Invoke(null,new object[]{capacity,carry,terms});
        load.Capacity=capacity*Settings.Current.Race(race.StringId);
        load.Weight=InventoryMass(world,animal.Inventory,false);
        if(rider!=null) load.Weight+=Body(world,rider)+InventoryMass(world,rider.Inventory,true);
    }

    [HarmonyPatch(typeof(BodySystem),"EncumbranceOf")]
    static class Burden
    {
        static void Postfix(CharacterCold cold,bool carrying,ref float __result)
        {
            if(carrying)return;
            if(IgnoreWeight(cold)) __result=1;
            else if(Find(cold,out var load)) __result=load.Factor;
        }
    }

    [HarmonyPatch(typeof(World),"InventoryViewOf")]
    static class Display
    {
        static void Postfix(CharacterCold cold,Inventory grid,ref InventoryView __result)
        {
            if(grid==cold?.Inventory && cold!=null && cold.Carrying.IsNone && Find(cold,out var load))
                __result=__result with {CarryCapacity=load.Capacity,TotalWeight=load.Weight};
        }
    }

    [HarmonyPatch(typeof(BodySystem),"DryTopSpeed")]
    static class Pace
    {
        static void Prefix(CharacterCold cold,ref float encumbrance,out Load __state)
        {
            if((Find(cold,out __state) || IgnoreWeight(cold)) && cold.Carrying.IsNone) encumbrance=1;
            else __state=null;
        }
        static void Postfix(Load __state,ref float __result)
        {
            if(__state!=null) __result=SpeedAt(__result,__state.Ratio);
        }
    }

    [HarmonyPatch(typeof(BodySystem),"TrainOnTheMove")]
    static class Training
    {
        static bool Prefix(CharacterStats stats,RaceData race,MedicalState medical,ref CharacterHot n,
            bool deepWater,bool carrying,float encumbrance,float dt,XpService ____xp)
        {
            if(deepWater || carrying || Settings.Current.Get("Power")==0 || !Loads.TryGetValue(stats,out var load)) return true;
            if(medical.Incapacitated) return false;
            float speed=MathF.Sqrt(n.Velocity.X*n.Velocity.X+n.Velocity.Z*n.Velocity.Z);
            if(speed>2) ____xp.AthleticsFromRunning(stats,race,encumbrance,speed,Speed.RunValue(race,stats),dt);
            float m=Intensity(load.Ratio,Settings.Current.Get("PowerRate"));
            if(speed>0 && m>0)
                ____xp.Continuous(stats,race,StatsEnumerated.Strength,dt,____xp.StrengthCarryRate(0,false)*m,ExperienceSource.Movement);
            return false;
        }
    }
}
