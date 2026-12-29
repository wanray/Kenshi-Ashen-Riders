using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using Meitou.Simulation.Player;
using Meitou.Simulation;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Movement;

namespace AshenRiders;

public sealed partial class Seats
{
    delegate void ReloadBow(CombatSystem combat,World world,int i,ref CombatSlot slot,CharacterCold cold,
        EffectBuffer effects,float dt);
    static readonly ReloadBow LoadBow=AccessTools.Method(typeof(CombatSystem),"Reload").CreateDelegate<ReloadBow>();
    static readonly Action<CharacterCold,int> SetShots=AccessTools.PropertySetter(typeof(CharacterCold),
        "CrossbowShots").CreateDelegate<Action<CharacterCold,int>>();

    // ActOne runs once for each awake fighter. Use the same effect buffer as combat so
    // Meitou selects the bolt, consumes it once and reports item use in the normal phase.
    [HarmonyPatch(typeof(CombatSystem),"ActOne")]
    static class PrepareShot
    {
        static void Postfix(CombatSystem __instance,World world,int i,CharacterCold cold,ref CombatSlot s,
            EffectBuffer effects)
        {
            if(!cold.IsPlayer || cold.Animal!=null || s.Ranged || s.Loaded>0 || s.Down ||
               cold.InCombat || s.TargetSlot>=0 || s.AttackTech>=0 || s.ShotTick==world.Tick ||
               (cold.Orders&CharacterOrders.Ranged)==0 || cold.Fighter?.Crossbow is not {} bow ||
               Settings.Current.Get("BowAutoLoad")==0 || !Available(cold) || cold.InSomething!=HeldState.None ||
               !cold.Medical.BothArmsWork || cold.Medical.Prone || cold.WaterState==3 ||
               world.SystemOf<Seats>()?.Fleeing(world.Characters.IdOf(i))==true) return;
            var task=(CharacterTask)world.Characters.Previous[i].Task;
            if(task is not (CharacterTask.Idle or CharacterTask.Wander or CharacterTask.GoTo or CharacterTask.Follow)) return;
            if(!bow.InfiniteAmmo && Ammunition.FirstCarried(cold.Inventory,bow.Data)<0) return;
            LoadBow(__instance,world,i,ref s,cold,effects,world.StepSeconds(i));
        }
    }

    // An equipped bow's ready shots live in the fighter slot. No extra item is
    // created on load. The next normal shot decrements the same slot.
    readonly record struct Charge(string Weapon,string Ammo,int Count);
    readonly SortedDictionary<ulong,Charge> charged=new();
    bool restoreCharges;

    [HarmonyPatch(typeof(CombatSystem),"CopyStates")]
    static class RestoreShots
    {
        // Sync has created the slots for this generation. Restore before the
        // engine copies them to worker partitions, including dormant party members.
        static void Prefix(World world,CombatSlot[] ____read)
        {
            if(world.SystemOf<Seats>() is not {} seats || seats.charged.Count==0) return;
            foreach(var (key,charge) in seats.charged)
            {
                var id=world.LastingIds.Find(new(key));
                if(Member(world,id) is not {} c || (uint)id.Slot>=(uint)____read.Length) continue;
                ref var slot=ref ____read[id.Slot];
                if(slot.Generation!=id.Generation) continue;
                if(c.Fighter?.Crossbow is not {} bow || bow.Data.StringId!=charge.Weapon)
                {
                    slot.Loaded=0;
                    slot.LoadedKind=null;
                    slot.ReloadLeft=slot.ReloadTime=0;
                    SetShots(c,0);
                    continue;
                }
                if(!seats.restoreCharges || slot.Loaded>0 || charge.Count>bow.NumShots) continue;
                int index=0;
                while(index<bow.Data.AmmoCount && bow.Data.AmmoAt(index)!=charge.Ammo) index++;
                if(index==bow.Data.AmmoCount && !(bow.InfiniteAmmo && charge.Ammo=="")) continue;
                slot.LoadedKind=bow.Data.KindAt(index);
                slot.Loaded=charge.Count;
                SetShots(c,charge.Count);
            }
            seats.restoreCharges=false;
        }
    }

    // SystemAnchor.End observes the completed combat buffer after ammunition effects.
    public void SlowWorld(World world)
    {
        PatrolTick(world);
        var combat=world.SystemOf<CombatSystem>();
        if(combat==null || restoreCharges) return;
        charged.Clear();
        foreach(var squad in world.Squads.All)
        {
            if(squad.Faction!=world.Player.Faction) continue;
            foreach(var id in squad.Members)
            {
                if(Member(world,id) is not {Animal:null,Fighter.Crossbow:{} bow}) continue;
                var state=combat.StateOf(id);
                if(state.Loaded<=0) continue;
                ulong key=world.LastingIds.GetOrGive(id).Value;
                if(key!=0) charged[key]=new(bow.Data.StringId,state.LoadedKind?.StringId ?? bow.Data.AmmoId ?? "",state.Loaded);
            }
        }
    }

    void WriteCharges(BinaryWriter output)
    {
        output.Write(charged.Count);
        foreach(var (key,bolt) in charged)
        {
            output.Write(key);
            output.Write(bolt.Weapon);
            output.Write(bolt.Ammo);
            output.Write(bolt.Count);
        }
    }

    void ReadCharges(BinaryReader input,int version)
    {
        charged.Clear();
        int n=version>=4?input.ReadInt32():0;
        if(n is <0 or >100000) throw new InvalidDataException("AR bows");
        for(int i=0;i<n;i++)
        {
            ulong key=input.ReadUInt64();
            var bolt=new Charge(input.ReadString(),input.ReadString(),input.ReadInt32());
            if(key==0 || bolt.Weapon.Length==0 || bolt.Count<=0 || !charged.TryAdd(key,bolt))
                throw new InvalidDataException("AR shot");
        }
        restoreCharges=n>0;
    }
}
