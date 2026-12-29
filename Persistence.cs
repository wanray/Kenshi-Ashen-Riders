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
        foreach(var (r,a) in Pairs.ToArray())
            if(Member(w,w.LastingIds.Find(new(a)))?.Race?.StringId==BehemothHand)
                Pairs.Remove(r);
        foreach(var (r,a) in Active.ToArray())
        {
            var id=w.LastingIds.Find(new(r));
            var animal=w.LastingIds.Find(new(a));
            var rider=Member(w,id);
            var beast=Member(w,animal);
            if(!Available(rider) || !Available(beast) || rider.Animal!=null || !Rideable(beast))
            {
                Active.Remove(r);
                RestoreJobs(a,beast);
                pausedFollow.Remove(a);
                pausedFollow.Remove(r);
                Release(rider);
                continue;
            }
            Mounted[id]=animal;
            if(!LegsReady(rider) || !LegsReady(beast)) { Down(w,id); continue; }
            PauseJobs(w,animal,beast);
            CopyOrders(w,animal,rider,beast);
            Seat(w,id,animal,rider,beast);
        }
        Publish(w);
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
        output.Write(pausedJobs.Count>0?5:charged.Count>0?4:pausedFollow.Count==0?2:3);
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
        if(pausedFollow.Count==0 && charged.Count==0 && pausedJobs.Count==0) return;
        output.Write(pausedFollow.Count);
        foreach(var (animal,order) in pausedFollow)
        {
            output.Write(animal);
            output.Write(order.Target);
            output.Write(order.Guard);
        }
        if(charged.Count>0 || pausedJobs.Count>0) WriteCharges(output);
        if(pausedJobs.Count==0)return;
        output.Write(pausedJobs.Count);
        foreach(var (key,flags) in pausedJobs) { output.Write(key); output.Write((int)flags); }
    }

    public void Read(Stream stream)
    {
        using var input=new BinaryReader(stream,Encoding.UTF8,true);
        int version=input.ReadInt32();
        if(version is <1 or >5) throw new InvalidDataException("AR version");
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
        Pairs=pairs;
        Active=active;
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
        h.Add(Pending.Count);
        foreach(var (id,request) in Pending.OrderBy(p=>p.Key.Slot))
        {
            var animal=request.Animal;
            h.Add(id.Slot); h.Add(id.Generation); h.Add(animal.Slot); h.Add(animal.Generation);
        }
    }
}
