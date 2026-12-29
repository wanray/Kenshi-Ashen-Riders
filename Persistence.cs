using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using HarmonyLib;
using Meitou.Modding;
using Meitou.Simulation;

namespace AshenRiders;

public sealed partial class Seats
{
    bool initialized;
    readonly HashSet<ulong> legacyRiders=new();

    [HarmonyPatch(typeof(ModHost),nameof(ModHost.RestoreSaveData))]
    static class Import
    {
        // The client owns the container format. Bind its internal reader once.
        static readonly Func<byte[],Dictionary<string,byte[]>> ReadFile =
            AccessTools.Method(typeof(ModHost).Assembly.GetType("Meitou.Modding.ModSaveFile"),"Read")
                ?.CreateDelegate<Func<byte[],Dictionary<string,byte[]>>>();

        static void Postfix(World world,IReadOnlyDictionary<string,byte[]> files)
        {
            var seats=world.SystemOf<Seats>();
            if(seats==null || seats.initialized || ReadFile==null) return;
            foreach(var (path,bytes) in files)
            {
                string key=Path.GetFileNameWithoutExtension(path);
                if(key!="HubSquadMounts" && key!="KenshiRidingMeitou") continue;
                try
                {
                    bool assignments=key=="HubSquadMounts";
                    if(!ReadFile(bytes).TryGetValue(assignments?"pairs":"riding",out var data)) continue;
                    using var reader=new BinaryReader(new MemoryStream(data));
                    if(reader.ReadInt32()!=1) continue;
                    var table=ReadTable(reader);
                    if(assignments) seats.Pairs=table;
                    else seats.legacyRiders.UnionWith(table.Keys);
                }
                catch(Exception e) when(e is IOException or InvalidDataException or ArgumentException)
                {
                    seats.Warn(key,e.Message);
                }
            }
        }
    }

    void Warn(string key,string reason)=>log($"AR import skipped {key}: {reason}");

    public void Ready(World w,bool fromSave)
    {
        RestoreTethers(w);
        SaddleAge.Restore(w);
        if(!initialized)
        {
            foreach(var team in w.Squads.All.Where(s=>s.Faction==w.Player.Faction))
                foreach(var id in team.Members)
                    if(Member(w,id) is {} c && (c.Animal!=null || legacyRiders.Contains(c.LastingId.Value) ||
                        c.ModHold?.By.Owner==OldOwner))
                    {
                        Release(c);
                        Stop(w,id);
                    }
            log($"AR first load: assignments={Pairs.Count}, legacy riders={legacyRiders.Count}");
            legacyRiders.Clear();
            initialized=true;
        }
        CheckAssignments(w);
        RiderStartReady(w,fromSave);
        RestoreSeats(w,false);
        RestorePatrols(w);
        Publish(w);
    }

    void RestoreSeats(World w,bool deferred)
    {
        foreach(var (r,a) in Active.ToArray())
        {
            var id=w.LastingIds.Find(new(r));
            var animal=w.LastingIds.Find(new(a));
            if(deferred && !restoring.Contains(a))continue;
            if(restoring.Contains(a))
            {
                if(!RestoreRail(w,a))continue;
                restoring.Remove(a);
            }
            var rider=Member(w,id);
            bool escaping=runSave.TryGetValue(r,out var ride);
            var beast=escaping?Resolve(w,animal):RidingAnimal(w,animal);
            if(!Available(rider) || !Available(beast) || rider.Animal!=null || !Rideable(beast) || (escaping && beast.IsPlayer))
            {
                Active.Remove(r);
                runSave.Remove(r);
                heights.Remove(r);
                if(beast is {IsPlayer:false}) TetherDown(w,animal);
                else
                {
                    RestoreJobs(a,beast);
                    ResumeFollow(w,animal,beast,a,id,rider,r);
                }
                Release(Resolve(w,id));
                continue;
            }
            Mounted[id]=animal;
            if(escaping)AttachRun(w,id,animal,ride);
            if(!LegsReady(rider) || !LegsReady(beast)) { Down(w,id); continue; }
            if(beast.IsPlayer)
            {
                PauseJobs(w,animal,beast);
                CopyOrders(w,animal,rider,beast);
            }
            Seat(w,id,animal,rider,beast);
        }
    }

    static SortedDictionary<ulong,ulong> ReadTable(BinaryReader input)
    {
        var result=new SortedDictionary<ulong,ulong>();
        var seen=new HashSet<ulong>();
        int count=input.ReadInt32();
        if(count is <0 or >100000) throw new InvalidDataException("AR count");
        for(int i=0;i<count;i++)
        {
            ulong r=input.ReadUInt64(),a=input.ReadUInt64();
            if(r==0 || a==0 || r==a || !seen.Add(a) || !result.TryAdd(r,a))
                throw new InvalidDataException("AR pair");
        }
        return result;
    }

    public void Write(Stream stream)
    {
        using var output=new BinaryWriter(stream,Encoding.UTF8,true);
        int version=runSave.Count>0?9:railState.Count>0?8:heights.Count>0?7:loose.Count>0?6:pausedJobs.Count>0?5:charged.Count>0?4:pausedFollow.Count==0?2:3;
        output.Write(version);
        output.Write(initialized);
        foreach(var table in new[]{Pairs,Active})
        {
            output.Write(table.Count);
            foreach(var (r,a) in table) { output.Write(r); output.Write(a); }
        }
        output.Write(credit.Count);
        foreach(var (id,p) in credit)
        {
            output.Write(id);
            output.Write(p.Athletics);
            output.Write(p.Dexterity);
        }
        if(version<3)return;
        output.Write(pausedFollow.Count);
        foreach(var (animal,order) in pausedFollow)
        {
            output.Write(animal);
            output.Write(order.Target);
            output.Write(order.Guard);
        }
        if(version>=4)WriteCharges(output);
        if(version<5)return;
        output.Write(pausedJobs.Count);
        foreach(var (key,flags) in pausedJobs) { output.Write(key); output.Write((int)flags); }
        if(version>=6)WriteLoose(output);
        if(version<7)return;
        // Patrol heights are restored with the NPC from its own character tag.
        output.Write(heights.Keys.Count(Active.ContainsKey));
        foreach(var (key,height) in heights)if(Active.ContainsKey(key)){output.Write(key);output.Write(height);}
        if(version>=8)WriteTethers(output);
        if(version>=9)WriteRuns(output);
    }

    public void Read(Stream stream)
    {
        using var input=new BinaryReader(stream,Encoding.UTF8,true);
        int version=input.ReadInt32();
        if(version is <1 or >9) throw new InvalidDataException("AR version");
        bool ready=input.ReadBoolean();
        var pairs=ReadTable(input);
        var active=ReadTable(input);
        int count=version>=2?input.ReadInt32():0;
        if(count is <0 or >100000) throw new InvalidDataException("AR riders");
        credit.Clear();
        for(int i=0;i<count;i++)
        {
            ulong key=input.ReadUInt64();
            double a=input.ReadDouble(),d=input.ReadDouble();
            if(key==0 || !(a>=0 && a<.25 && d>=0 && d<.1) ||
               !credit.TryAdd(key,new Progress{Athletics=a,Dexterity=d}))
                throw new InvalidDataException("AR training");
        }
        pausedFollow.Clear();
        int orders=version>=3?input.ReadInt32():0;
        if(orders<0 || orders>2*active.Count) throw new InvalidDataException("AR follow count");
        var mounts=new HashSet<ulong>(active.Values);
        for(int i=0;i<orders;i++)
        {
            ulong animal=input.ReadUInt64(),target=input.ReadUInt64();
            if((!mounts.Contains(animal) && active.GetValueOrDefault(animal)!=target) || target==0 || target==animal ||
                !pausedFollow.TryAdd(animal,(target,input.ReadBoolean())))
                throw new InvalidDataException("AR follow");
        }
        ReadCharges(input,version);
        pausedJobs.Clear();
        int jobs=version>=5?input.ReadInt32():0;
        if(jobs<0 || jobs>mounts.Count)throw new InvalidDataException("AR job count");
        for(int i=0;i<jobs;i++)
        {
            ulong key=input.ReadUInt64();
            int flags=input.ReadInt32();
            if(!mounts.Contains(key) || (flags&~(int)JobSwitches)!=0 ||
               !pausedJobs.TryAdd(key,(Meitou.Simulation.Player.CharacterOrders)flags))
                throw new InvalidDataException("AR job switches");
        }
        ReadLoose(input,version);
        runs.Clear();
        npcRamTargets.Clear();
        patrols.Clear();
        patrolAnimals.Clear();
        heights.Clear();
        int seated=version>=7?input.ReadInt32():0;
        if(seated<0 || seated>active.Count)throw new InvalidDataException("AR height count");
        for(int i=0;i<seated;i++)
        {
            ulong key=input.ReadUInt64();
            float height=input.ReadSingle();
            if(!active.ContainsKey(key) || !float.IsFinite(height) || height<0 || !heights.TryAdd(key,height))
                throw new InvalidDataException("AR height");
        }
        ReadTethers(input,version);
        Pairs=pairs;
        Active=active;
        ReadRuns(input,version);
        wildFights.Clear();
        initialized=ready;
        automaticAid.Clear();
        Pending.Clear();
        autoApproach.Clear();
        inaccessible.Clear();
        Mounted.Clear();
    }

    public void Hash(ref StateHasher h)
    {
        h.Add(initialized?1:0);
        HashTethers(ref h);
        HashRuns(ref h);
        h.Add(loose.Count);
        foreach(var (key,b) in loose)
        {
            h.Add(key);h.Add((int)b.Orders);h.Add(b.Leader);h.Add(b.Follow);h.Add(b.Guard?1:0);
            h.Add(b.Hold.HasValue?1:0);
            if(b.Hold is {} p){h.Add(p.X);h.Add(p.Y);h.Add(p.Z);}
        }
        h.Add(pausedJobs.Count);
        foreach(var (key,flags) in pausedJobs) { h.Add(key); h.Add((int)flags); }
        h.Add(charged.Count);
        foreach(var (key,bolt) in charged)
        {
            h.Add(key);
            h.Add(bolt.Weapon.Length);
            foreach(char c in bolt.Weapon) h.Add((int)c);
            h.Add(bolt.Ammo.Length);
            foreach(char c in bolt.Ammo) h.Add((int)c);
            h.Add(bolt.Count);
        }
        h.Add(pausedFollow.Count);
        foreach(var (animal,order) in pausedFollow)
        {
            h.Add(animal); h.Add(order.Target); h.Add(order.Guard?1:0);
        }
        h.Add(automaticAid.Count);
        foreach(var (id,job) in automaticAid.OrderBy(p=>p.Key.Slot))
        {
            h.Add(id.Slot); h.Add(id.Generation); h.Add((int)job);
        }
        h.Add(credit.Count);
        foreach(var (id,p) in credit)
        {
            h.Add(id);
            h.Add(BitConverter.DoubleToInt64Bits(p.Athletics));
            h.Add(BitConverter.DoubleToInt64Bits(p.Dexterity));
        }
        foreach(var table in new[]{Pairs,Active})
        {
            h.Add(table.Count);
            foreach(var (r,a) in table) { h.Add(r); h.Add(a); }
        }
        h.Add(heights.Count);
        foreach(var (key,height) in heights){h.Add(key);h.Add(height);}
        foreach(var id in Mounted.Keys.OrderBy(i=>i.Slot))
            h.Add(poses.GetValueOrDefault(id).WatchAfterMove?1:0);
        h.Add(runs.Count);
        foreach(var (id,run) in runs.OrderBy(p=>p.Key.Slot))
        {
            h.Add(id.Slot);h.Add(id.Generation);h.Add(run.Bull.Slot);h.Add(run.Bull.Generation);
            h.Add(run.Target.Slot);h.Add(run.Target.Generation);
            h.Add(run.From.X);h.Add(run.From.Y);h.Add(run.From.Z);h.Add(run.Started?1:0);
        }
        h.Add(Pending.Count);
        foreach(var (id,request) in Pending.OrderBy(p=>p.Key.Slot))
        {
            var animal=request.Animal;
            h.Add(id.Slot); h.Add(id.Generation); h.Add(animal.Slot); h.Add(animal.Generation);
        }
    }
}
