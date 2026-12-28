using System;
using System.Numerics;
using HarmonyLib;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Simulation;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Combat;

namespace AshenRiders;

public sealed partial class Seats
{
    static readonly Func<CharacterCold,StatsEnumerated,float> EffectiveStat=
        AccessTools.Method(typeof(CombatSystem),"Eff").CreateDelegate<Func<CharacterCold,StatsEnumerated,float>>();

    // Read the same completed simulation frame as TickRanged and ApplyFire.
    // 0 = idle, 1 = ordinary walk, 2 = ordinary run. Never infer speed from an order.
    static bool BowMount(World world,int slot,out CharacterCold mount,out float pace)
    {
        mount=null;
        pace=0;
        if(Settings.Current.Get("BowBalance")==0 || world.SystemOf<Seats>() is not {} seats ||
           !seats.Mounted.TryGetValue(world.Characters.IdOf(slot),out var id)) return false;
        mount=Member(world,id);
        if(mount?.Race==null || mount.Stats==null) return false;
        Vector3 v=world.Characters.Previous[id.Slot].Velocity;
        pace=BowPace(MathF.Sqrt(v.X*v.X+v.Z*v.Z),mount.Race.WalkSpeed,Speed.RunValue(mount.Race,mount.Stats));
        return true;
    }

    internal static float BowPace(float speed,float walk,float run)
    {
        if(!(speed>.01f)) return 0;
        if(speed<=walk+.001f) return Math.Min(1,speed/Math.Max(.01f,walk));
        return run>walk?1+Math.Min(1,(speed-walk)/(run-walk)):2;
    }

    internal static float BowTime(Settings cfg,string record,float strength,float pace)
    {
        if(cfg.Get("BowBalance")==0) return 1;
        var (limit,walk,run)=record switch
        {
            "66534-Newwworld.mod"=>("BowTooth","LightWalk","LightRun"),
            "95724-Dialogue.mod"=>("BowJunk","LightWalk","LightRun"),
            "66169-Newwworld.mod"=>("BowRanger","LightWalk","LightRun"),
            "65870-rebirth.mod"=>("BowOld1","OldWalk","OldRun"),
            "53643-rebirth.mod"=>("BowOld2","OldWalk","OldRun"),
            "95764-rebirth.mod"=>("BowSpring","HeavyWalk","HeavyRun"),
            "66290-Newwworld.mod"=>("BowEagle","HeavyWalk","HeavyRun"),
            _=>(null,null,null)
        };
        float time=cfg.Get("BowReload");
        if(limit==null) return time;
        float required=cfg.Get(limit);
        if(required>0 && strength<required) return 0;
        return pace<=0 ? time : time*cfg.Get(pace<=1?walk:run);
    }

    static bool AdvanceReload(World world,int slot,CharacterCold cold,ref CombatSlot state,ref float dt)
    {
        if(!BowMount(world,slot,out _,out float pace) || cold.Fighter?.Crossbow is not {} bow) return true;
        float time=BowTime(Settings.Current,bow.Data.StringId,EffectiveStat(cold,StatsEnumerated.Strength),pace);
        if(time<=0)
        {
            // Keep a partial reload frozen. Do not start an aim pose on an empty weapon.
            state.RangedState=(byte)(state.ReloadLeft>0?2:3);
            return false;
        }
        // Reload consumes this local delta for both ReloadLeft and continuous XP.
        // Leave the native duration, magazine and ammunition accounting intact.
        dt/=time;
        return true;
    }

    internal static float BowSpread(Settings cfg,bool saddle,float pace)
    {
        if(cfg.Get("BowBalance")==0) return 0;
        float walk=cfg.Get(saddle?"SpreadSeatWalk":"SpreadBareWalk");
        if(pace<=1)
        {
            float idle=cfg.Get(saddle?"SpreadSeatIdle":"SpreadBareIdle");
            return idle+(walk-idle)*pace;
        }
        float run=cfg.Get(saddle?"SpreadSeatRun":"SpreadBareRun");
        return walk+(run-walk)*(pace-1);
    }

    // Add degrees before the engine draws a random fraction of the maximum.
    static float MountedDeviation(float degrees,World world,int slot)=>
        BowMount(world,slot,out var mount,out float pace)
            ? degrees+BowSpread(Settings.Current,Saddle.Worn(mount),pace)
            : degrees;
}
