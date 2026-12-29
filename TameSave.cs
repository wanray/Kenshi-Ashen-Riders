using System;
using System.IO;
using System.Collections.Generic;
using System.Numerics;
using Meitou.Modding;
using HarmonyLib;
using Meitou.Data.Save;
using Meitou.Simulation.Population;
using Meitou.Simulation.Factions;
using Meitou.Simulation;

namespace AshenRiders;
public sealed partial class Seats
{
    void WriteTethers(BinaryWriter b)
    {
        void WritePoint(Vector3 p){b.Write(p.X);b.Write(p.Y);b.Write(p.Z);}
        b.Write(railState.Count);
        foreach(var (key,t) in railState)
        {
            b.Write(key);b.Write(t.Rail);WritePoint(t.Point);WritePoint(t.Origin);
            b.Write(t.Since);b.Write(t.ThrowAt);b.Write(t.Returning);b.Write(t.Side);
        }
    }
    void ReadTethers(BinaryReader b,int version)
    {
        tethers.Clear();railState.Clear();
        if(version<8)return;
        Vector3 ReadPoint()
        {
            Vector3 p=new(b.ReadSingle(),b.ReadSingle(),b.ReadSingle());
            if(!float.IsFinite(p.LengthSquared()))throw new InvalidDataException("AR rail position");
            return p;
        }
        int count=b.ReadInt32();
        if(count<0 || count>100000)throw new InvalidDataException("AR rails");
        HashSet<(string,int)> occupied=new();
        for(int i=0;i<count;i++)
        {
            ulong key=b.ReadUInt64();
            var t=new Tether{Rail=b.ReadString(),Point=ReadPoint(),Origin=ReadPoint(),
                Since=b.ReadDouble(),ThrowAt=b.ReadDouble(),Returning=b.ReadBoolean(),Side=b.ReadInt32()};
            if(!double.IsFinite(t.Since)|| !double.IsFinite(t.ThrowAt)|| !railState.TryAdd(key,t) ||
               t.Rail.Length>0 && (Math.Abs((long)t.Side)!=1 || !occupied.Add((t.Rail,t.Side))))throw new InvalidDataException("AR rail");
        }
    }
    // A non-player platoon can still be stored when IWorldReady runs.
    // Ask the game's loader for the existing member before restoring rider links.
    static readonly Func<LastingIds,SaveCharacter,LastingId> SavedId=
        AccessTools.Method(typeof(LastingIds),"ForSaved").CreateDelegate<Func<LastingIds,SaveCharacter,LastingId>>();
    static readonly Action<PopulationSystem,World,Platoon> WakePlatoon=
        AccessTools.Method(typeof(PopulationSystem),"Activate").CreateDelegate<Action<PopulationSystem,World,Platoon>>();
    void LoadRailAnimals(World w)
    {
        if((railState.Count==0 && runSave.Count==0) || w.SystemOf<PopulationSystem>() is not {} population)return;
        var pending=new HashSet<ulong>();
        foreach(var (key,t) in railState)
            if(t.Rail.Length>0 && w.LastingIds.Find(new(key)).IsNone)pending.Add(key);
        foreach(var rider in runSave.Keys)
            if(Active.TryGetValue(rider,out ulong animal) && w.LastingIds.Find(new(animal)).IsNone)pending.Add(animal);
        if(pending.Count==0)return;
        var wake=new List<Platoon>();
        foreach(var p in w.Platoons.All)
        {
            if(p.Saved?.Members is not {} members)continue;
            foreach(var m in members)
            {
                if(m.Gone || m.Source==null || !pending.Contains(SavedId(w.LastingIds,m.Source).Value))continue;
                wake.Add(p);
                break;
            }
        }
        foreach(var p in wake)
        {
            loadingRail=(population,w,p.Id);
            try{WakePlatoon(population,w,p);}
            finally{loadingRail=null;}
        }
        log($"AR rail load pending={pending.Count} activated={wake.Count}");
    }

    // A paused load must not wait for a later simulation tick. Use the same
    // build and commit steps as Activate's synchronous branch, only for the
    // specific saved platoon requested above. Leave other spawn work queued.
    [ThreadStatic] static (PopulationSystem Population, World World, int Id)? loadingRail;

    [HarmonyPatch(typeof(PopulationSystem),"QueueRoamer")]
    static class BuildRailParty
    {
        static readonly System.Reflection.MethodInfo Finish=AccessTools.Method(typeof(PopulationSystem),"FinishRoamer");
        static bool Prefix(PopulationSystem __instance,int __0,Delegate __1)
        {
            if(loadingRail is not {} request || request.Population!=__instance || request.Id!=__0)return true;
            var built=__1.DynamicInvoke();
            Finish.Invoke(__instance,new object[]{request.World,built});
            return false;
        }
    }

    // A paused game may receive its NPCs on separate worker completions.
    // Reconnect as soon as the engine has registered each character.
    [HarmonyPatch(typeof(PopulationSystem),"FinishRoamer")]
    static class LoadedRail
    {
        static void Postfix(World __0)=>__0.SystemOf<Seats>()?.FinishTethers(__0);
    }

    [HarmonyPatch(typeof(PopulationSystem),"StaysActive")]
    static class KeepTether
    {
        static void Postfix(World __0,Squad __2,ref bool __result)
        {
            if(__result || __0.SystemOf<Seats>() is not {} s || (s.tethers.Count==0 && s.runaway.Count==0) || __2==null)return;
            foreach(var id in __2.Members)
                if(s.tethers.ContainsKey(id) || s.bolting.Contains(id)){__result=true;break;}
        }
    }

    readonly HashSet<ulong> restoring=new();
    bool RestoreRail(World w,ulong key)
    {
        if(!railState.TryGetValue(key,out var t))return !w.LastingIds.Find(new(key)).IsNone;
        var id=w.LastingIds.Find(new(key));
        if(Resolve(w,id) is not {} c)return false;
        if(c.IsPlayer || c.Animal==null || c.Medical.Dead)return true;
        tethers[id]=t;
        TetherAI.Hold(w,id,t.Point);
        if(w.Buildings.Find(t.Rail) is {} site) TameRope.Update(w,id,RailRing(site,t.Side));
        if(t.ThrowAt>=0 && !Active.ContainsValue(key))TetherDown(w,id);
        return true;
    }

    void RestoreTethers(World w)
    {
        tethers.Clear();
        restoring.Clear();
        LoadRailAnimals(w);
        foreach(var rider in runSave.Keys)
            if(Active.TryGetValue(rider,out ulong animal) && w.LastingIds.Find(new(animal)).IsNone)restoring.Add(animal);
        foreach(var (key,t) in railState)
            if(t.Rail.Length>0 && !RestoreRail(w,key))restoring.Add(key);
    }
    void FinishTethers(World w)
    {
        if(restoring.Count==0)return;
        // A worker may finish loading an NPC after Ready. Retain the original
        // rider, throw deadline and height until its real character exists.
        RestoreSeats(w,true);
        restoring.RemoveWhere(key=>RestoreRail(w,key));
    }
    void HashTethers(ref StateHasher h)
    {
        if(railState.Count==0)return;
        h.Add(railState.Count);
        foreach(var (key,t) in railState)
        {
            h.Add(key);h.Add(t.Side);h.Add(t.Rail.Length);
            foreach(char c in t.Rail)h.Add((int)c);
            h.Add(t.Point.X);h.Add(t.Point.Y);h.Add(t.Point.Z);
            h.Add(t.Origin.X);h.Add(t.Origin.Y);h.Add(t.Origin.Z);
            h.Add(BitConverter.DoubleToUInt64Bits(t.Since));h.Add(BitConverter.DoubleToUInt64Bits(t.ThrowAt));
            h.Add(t.Returning?1:0);
        }
    }
}