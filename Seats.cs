using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Carriers;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;
using static AshenRiders.Text;

namespace AshenRiders;

public sealed partial class Seats(Entry ui, Action<string> log) :
    IPausedCommandHandler, ISnapshotSource, IModSaveData, IStateHashed, IWorldReady
{
    // Persistent assignments and actual seats are independent, including manual rides.
    internal SortedDictionary<ulong,ulong> Pairs=new(), Active=new();
    internal readonly Dictionary<CharacterId,CharacterId> Mounted=new();
    readonly Dictionary<CharacterId,(CharacterId Animal,bool Notify)> Pending=new();
    readonly Dictionary<CharacterId,CharacterId> riders=new();

    void RefreshLoads(World w,bool updateSpeed=false)
    {
        riders.Clear();
        training.Clear();
        foreach(var (id,animal) in Mounted)
        {
            riders[animal]=id;
            if(Member(w,id) is {} person && Member(w,animal) is {} beast)
                training[person]=(beast,animal.Slot,ProgressFor(person));
        }
        foreach(var squad in w.Squads.All)
        {
            if(squad.Faction!=w.Player.Faction) continue;
            foreach(var animal in squad.Members)
                if(Member(w,animal) is {Animal:not null} beast)
                {
                    if(!riders.ContainsKey(animal)) Saddle.Unridden(w,beast,surfaces);
                    Load.Refresh(w,beast,riders.TryGetValue(animal,out var id)?Member(w,id):null);
                    if(updateSpeed) Load.Limit(w,animal.Slot,beast);
                }
        }
    }
    static readonly uint Owner=CarrierId.OwnerOf(Entry.Key);
    static readonly uint OldOwner=CarrierId.OwnerOf("KenshiRidingMeitou");

    static CharacterCold Member(World w,CharacterId id) =>
        !id.IsNone && w.Characters.TryResolveNext(id,out var slot) &&
        w.Characters.Cold(slot) is {IsPlayer:true} c ? c : null;

    static bool RestingMount(CharacterCold c) => c is {Animal:not null,InSomething:HeldState.Bed};

    internal const string BehemothHand="1535104-Throes of Obedience.mod";
    static bool Rideable(CharacterCold animal)=>animal?.Animal!=null && animal.Race?.StringId!=BehemothHand;

    static bool Available(CharacterCold c) => c!=null && !RestingMount(c) && c.Medical?.Incapacitated!=true &&
        c.Medical?.Dead!=true && !c.IsImprisoned && c.CarriedBy.IsNone && c.Carrying.IsNone &&
        (c.ModHold==null || c.ModHold.By.Owner==Owner);

    public object Publish(World w)
    {
        RefreshLoads(w);
        var v=new Roster();
        foreach(var squad in w.Squads.All)
        {
            if(squad.Faction!=w.Player.Faction) continue;
            foreach(var id in squad.Members)
            {
                if(Member(w,id) is not {} c || c.Medical?.Dead==true) continue;
                if(c.Animal==null) v.People[id]=c.Name;
                else
                {
                    if(!Rideable(c))continue;
                    v.Animals.Add(id);
                    if(!BridleItem.Equipped(c))continue;
                    bool saddled=Saddle.Worn(c);
                    var link=new ReinPose(BridleVisual.For(c.Race.StringId,saddled),c.Animal.Scale(c.Age),saddled);
                    if(saddled && !link.Rig.Mechanical)
                    {
                        link.Front=Saddle.Front(c);
                        link.War=Saddle.IsCombat(c.Inventory.Backpack.Record);
                    }
                    if(riders.TryGetValue(id,out var rider) && poses.TryGetValue(rider,out var seated) &&
                        !seated.Combat && Member(w,rider)?.DrawAnchor is {} mount)
                    {
                        link.Anchor=mount;
                        link.Ground=seated.Ground;
                        if(ui.Current.Grips.TryGetValue(rider,out var prior) && prior.Anchor==mount)
                            link.Hands=prior.Hands;
                        v.Grips[rider]=link;
                    }
                    if(!link.Rig.Mechanical || link.Anchor!=null)v.Bridles[id]=link;
                }
            }
        }
        foreach(var (r,a) in Pairs)
        {
            var id=w.LastingIds.Find(new(r));
            var animal=w.LastingIds.Find(new(a));
            if(!v.People.ContainsKey(id) || !v.Animals.Contains(animal)) continue;
            v.Owners[animal]=id;
            v.Assigned[id]=w.Characters.NameOf(animal);
        }
        v.Mounted.UnionWith(Mounted.Keys);
        v.Pending.UnionWith(Pending.Keys);
        foreach(var pair in poses) v.Poses.Add(pair.Key,pair.Value);
        return ui.Current=v;
    }

    void Change(World w,Assign cmd)
    {
        if(Member(w,cmd.Rider) is not {Animal:null} person ||
           Member(w,cmd.Animal) is not {} beast || !Rideable(beast)) return;
        ulong r=w.LastingIds.GetOrGive(cmd.Rider).Value,a=w.LastingIds.GetOrGive(cmd.Animal).Value;
        if(r==0 || a==0) return;
        if(cmd.Remove)
        {
            if(Pairs.GetValueOrDefault(r)!=a) return;
            Pairs.Remove(r);
        }
        else
        {
            ulong previous=Pairs.FirstOrDefault(p=>p.Value==a).Key;
            if(previous!=0) Pairs.Remove(previous);
            Pairs[r]=a;
        }
        ui.Notes.Enqueue(T(cmd.Remove?"Removed":"Assigned",person.Name,beast.Name));
    }

    static void CopyStance(World w,CharacterId mount,CharacterCold rider,CharacterCold animal)
    {
        const CharacterOrders mask=CharacterOrders.Hold|CharacterOrders.Block|CharacterOrders.Passive;
        var changed=(animal.Orders^rider.Orders)&mask;
        if(changed==CharacterOrders.None) return;
        animal.Orders=Orders.After(Orders.After(animal.Orders,changed,false),rider.Orders&changed,true);
        // As in Orders.Apply, hold at the mount's current ground position.
        if((changed&CharacterOrders.Hold)!=0)
            animal.HoldPoint=(animal.Orders&CharacterOrders.Hold)!=0 ? w.Characters.Next[mount.Slot].Position : null;
    }

    void SyncStances(World w)
    {
        foreach(var (id,animal) in Mounted)
            if(Member(w,id) is {} rider && Member(w,animal) is {} beast)
                CopyStance(w,animal,rider,beast);
    }

    static void CopyOrders(World w,CharacterId mount,CharacterCold rider,CharacterCold animal)
    {
        CopyStance(w,mount,rider,animal);
        animal.RunSpeed=rider.RunSpeed;
    }

    static void Stop(World w,CharacterId id)
    {
        if(Member(w,id)!=null) MovementSystem.Stop(w.Characters,id.Slot);
    }

    // MovementSystem.Stop alone leaves the previous move/follow order queued.
    // End the order just as a player Stop would. Permanent jobs are separate.
    static void StopOrders(World w,CharacterId id)
    {
        if(Member(w,id) is not {} c) return;
        PlayerOrders.Stop(w,id.Slot,c);
        MovementSystem.Stop(w.Characters,id.Slot);
        c.OrderMove=false;
    }

    static Vector3 Position(World w,CharacterId id)=>w.Characters.Next[id.Slot].Position;

    bool Start(World w,CharacterId id,RideOrder single=null)
    {
        var person=Member(w,id);
        bool Refuse(CharacterCold mount=null)
        {
            if(single!=null && person!=null)
                ui.Notes.Enqueue(RestingMount(mount)?T("MountInBed",mount.Name):T("Unavailable",person.Name));
            return false;
        }
        if(!Available(person) || person.Animal!=null || Mounted.ContainsKey(id) || Pending.ContainsKey(id)) return Refuse();
        var animal=single?.Animal??CharacterId.None;
        if(animal.IsNone)
        {
            if(!Pairs.TryGetValue(person.LastingId.Value,out ulong a)) return Refuse();
            animal=w.LastingIds.Find(new(a));
        }
        var beast=Member(w,animal);
        if(!Available(beast) || !Rideable(beast) || Mounted.ContainsValue(animal) ||
           Pending.Values.Any(request=>request.Animal==animal)) return Refuse(beast);
        if(!CheckLegs(person,beast,single!=null)) return false;
        Pending.Add(id,(animal,single!=null));
        Brake(w,animal);
        Approach(w,id,animal,true);
        return true;
    }

    void Approach(World w,CharacterId id,CharacterId animal,bool first)
    {
        var rider=Member(w,id);
        var beast=Member(w,animal);
        if(!Available(rider) || !Available(beast) || !Rideable(beast))
        {
            if(RestingMount(beast) && Pending[id].Notify) ui.Notes.Enqueue(T("MountInBed",beast.Name));
            Cancel(w,id);
            return;
        }
        if(!CheckLegs(rider,beast,Pending[id].Notify)) { Cancel(w,id); return; }
        var target=Position(w,animal);
        var pos=Position(w,id);
        float reach=MathF.Max(12,beast.FootprintRadius+rider.FootprintRadius+5);
        if(Vector3.DistanceSquared(target,pos)<=reach*reach && Math.Abs(target.Y-pos.Y)<10)
        {
            var r=w.LastingIds.GetOrGive(id).Value;
            var a=w.LastingIds.GetOrGive(animal).Value;
            if(r==0 || a==0) { Cancel(w,id); return; }
            Pending.Remove(id);
            BoardOrders(w,id,animal,rider,beast);
            Active[r]=a;
            Mounted.Add(id,animal);
            PauseJobs(w,animal,beast);
            CopyOrders(w,animal,rider,beast);
            Seat(w,id,animal,rider,beast);
        }
        else if(first || w.Tick%25==0)
        {
            ref var hot=ref w.Characters.Next[id.Slot];
            if(first || Vector2.DistanceSquared(hot.Goal,new(target.X,target.Z))>25)
                MovementSystem.GoToAt(w.Characters,id.Slot,target,hot.Mode);
            else if(rider.PathFailed) Cancel(w,id);
        }
    }

    readonly Surfaces surfaces=new(log);
    readonly Dictionary<CharacterId,SeatKey> fittedFor=new();
    void Seat(World w,CharacterId id,CharacterId animal,CharacterCold rider,CharacterCold beast,bool refresh=true)
    {
        var hot=w.Characters.Next[animal.Slot];
        ref var who=ref w.Characters.Next[id.Slot];
        if(refresh) Saddle.Apply(w,id,beast);
        if(refresh && (rider.ModHold==null || !fittedFor.TryGetValue(id,out var key) ||
            !key.Matches(beast,rider)))
        {
            var current=SeatKey.For(beast,rider);
            rider.DrawAnchor=Anchor.Fit(w,animal,beast,rider,surfaces,current,out var fitted);
            fittedFor[id]=SeatKey.For(beast,rider);
            var last=poses.GetValueOrDefault(id);
            poses[id]=fitted with {Yaw=last.Yaw,Lean=last.Lean,Combat=last.Combat};
            rider.ModHold=new CharacterHold(CarrierId.Of(Entry.Key,animal.Slot+1));
        }
        var heading=Quaternion.CreateFromAxisAngle(Vector3.UnitY,hot.Yaw);
        // Keep simulation coordinates at ground level. The draw transform carries seat height.
        who.Position=hot.Position;
        var pose=poses.GetValueOrDefault(id);
        who.Yaw=hot.Yaw+pose.Yaw;
        who.Velocity=Vector3.Zero;
        if(pose.Combat && rider.DrawAnchor!=null)
        {
            // Let the client animate the weapon. Pose.cs restores the seat and legs.
            rider.ModClip=null;
            return;
        }
        var clip=new ModClip("sitting chair",w.Tick+2);
        if(rider.DrawAnchor==null)
        {
            float offset=MathF.Max(1,beast.FootprintRadius*2*beast.Animal.Scale(beast.Age)-4);
            clip=clip with {Drawn=new ModClipPose(hot.Position+Vector3.UnitY*offset,heading)};
        }
        rider.ModClip=clip;
    }

    void Cancel(World w,CharacterId id)
    {
        if(Pending.Remove(id)) Stop(w,id);
    }

    static void Release(CharacterCold rider)
    {
        if(rider?.ModHold is {} hold && (hold.By.Owner==Owner || hold.By.Owner==OldOwner))
        {
            rider.ModHold=null;
            rider.ModClip=null;
            rider.DrawAnchor=null;
        }
    }

    void Down(World w,CharacterId id)
    {
        Cancel(w,id);
        if(!Mounted.Remove(id,out var animal)) return;
        Saddle.Remove(w,id,Member(w,animal));
        EndAid(w,id,animal);
        var rider=Member(w,id);
        var beast=Member(w,animal);
        ulong key=beast?.LastingId.Value ?? (rider==null?0:Active.GetValueOrDefault(rider.LastingId.Value));
        ulong riderKey=rider?.LastingId.Value ?? Active.FirstOrDefault(k=>k.Value==key).Key;
        Active.Remove(riderKey);
        Release(rider);
        RestoreJobs(key,beast);
        ResumeFollow(w,animal,beast,key,id,rider,riderKey);
        poses.Remove(id);
        fittedFor.Remove(id);
        foreach(var blocked in inaccessible.Keys.Where(k=>k.Item1==id).ToArray()) inaccessible.Remove(blocked);
        if(rider!=null) rider.Replan=true;
        EndApproach(w,animal);
        parts.Remove(id);
        falls.TryRemove(id,out _);
        if(rider==null || beast==null || !rider.CarriedBy.IsNone || rider.Medical?.Incapacitated==true) return;
        var hot=w.Characters.Next[animal.Slot];
        float width=Anchor.Width(beast,beast.Inventory?.Backpack!=null);
        float length=Anchor.Bull(beast)?22*beast.Animal.Scale(beast.Age):Math.Max(width,(beast.Race?.HullZ??0)*.5f);
        float person=Math.Max(3,CombatSteering.Radius(rider));
        float side=Math.Max(width,CombatSteering.Radius(beast))+person+2;
        for(int i=0;i<16;i++)
        {
            float turn=(i%2)*MathF.PI+((i/2%4) switch {0=>0,1=>.4f,2=>-.4f,_=>MathF.PI/2});
            float angle=hot.Yaw+turn;
            float step=Math.Max(side,(length+person+2)*Math.Abs(MathF.Sin(turn)))+(i>=8?5:0);
            var delta=step*new Vector2(MathF.Cos(angle),-MathF.Sin(angle));
            var p=hot.Position+new Vector3(delta.X,0,delta.Y);
            if(!w.Walkability.IsWalkable(p.X,p.Z,p.Y)) continue;
            if(Vector2.DistanceSquared(w.Walkability.Slide(hot.Position,delta,person),delta)>1) continue;
            float y=w.Walkability.GroundHeight(p.X,p.Z,p.Y);
            if(!float.IsFinite(y) || Math.Abs(y-p.Y)>5) continue;
            p.Y=y;
            w.Characters.Place(id.Slot,p,hot.Yaw,CharacterTask.Idle);
            break;
        }
    }

    public void Schedule(World w)
    {
        ApplyFalls(w);
        foreach(var (id,request) in Pending.ToArray()) Approach(w,id,request.Animal,false);
        foreach(var (id,animal) in Mounted.ToArray())
        {
            var rider=Member(w,id);
            var beast=Member(w,animal);
            if(!Available(rider) || !Available(beast) || !Rideable(beast)) { Down(w,id); continue; }
            CopyOrders(w,animal,rider,beast);
            PauseJobs(w,animal,beast);
            SyncFollow(w,id,animal,rider,beast);
            CombatPlan(w,id,animal,rider,beast);
            CheckAidJob(w,id,animal,rider,beast);
            Seat(w,id,animal,rider,beast);
        }
        RefreshLoads(w,true);
        RememberParts(w);
    }

    public void BeforeAct(World w,Partition part)
    {
        // Movement has finished for all partitions. Only write this partition's riders.
        foreach(var (id,animal) in Mounted)
            if(id.Slot>=part.Start && id.Slot<part.End && Member(w,id) is {} rider &&
                Member(w,animal) is {} beast && rider.ModHold?.By.Owner==Owner)
                Seat(w,id,animal,rider,beast,refresh:false);
    }

    public void Inputs(World w,IReadOnlyList<SimCommand> commands)
    {
        // Also process toggles while paused, before a possible dismount.
        if(commands.Count!=0) SyncStances(w);
        foreach(var cmd in commands)
        {
            switch(cmd)
            {
                case Assign assign: Change(w,assign); break;
                case RideOrder single:
                    if(single.Action==ActionKind.Mount) Start(w,single.Rider,single);
                    else if(single.Action==ActionKind.Cancel) Cancel(w,single.Rider);
                    else if(single.Action==ActionKind.Dismount && Mounted.ContainsKey(single.Rider)) Down(w,single.Rider);
                    break;
                case SquadOrder order:
                    var team=w.Squads.All.FirstOrDefault(s=>s.Id==order.Squad && s.Faction==w.Player.Faction);
                    if(team==null) break;
                    bool any=false;
                    foreach(var id in team.Members)
                        if(order.Mount) any|=Start(w,id); else Down(w,id);
                    if(!any && order.Mount) ui.Notes.Enqueue(T("NoPairs"));
                    break;
                case StopCommand stop:
                    foreach(var id in w.Ordered(stop,stop.Characters))
                    {
                        Cancel(w,id);
                        if(Mounted.TryGetValue(id,out var a)) { EndAid(w,id,a); StopOrders(w,a); }
                        else if(riders.TryGetValue(id,out var medic)) EndAid(w,medic,id);
                    }
                    break;
                case MoveOrder move:
                    foreach(var id in w.Ordered(move,move.Characters)) Pending.Remove(id);
                    break;
            }
        }
    }
}
