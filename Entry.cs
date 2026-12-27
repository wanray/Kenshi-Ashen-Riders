using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Meitou.Data.Ui;
using Meitou.Game.Ui;
using Meitou.Modding;
using Meitou.Simulation;
using static AshenRiders.Text;

namespace AshenRiders;

public sealed record Assign(CharacterId Rider,CharacterId Animal,bool Remove) : SimCommand, IPausedCommand;
public sealed record SquadOrder(int Squad,bool Mount) : SimCommand, IPausedCommand;
public enum ActionKind { Mount, Cancel, Dismount, Disabled }
public sealed record RideOrder(CharacterId Rider,ActionKind Action,CharacterId? Animal=null) : SimCommand, IPausedCommand;
public sealed record MountAid(CharacterId Rider,CharacterId Animal,bool Cancel) : SimCommand, IPausedCommand;

// Replaced as a whole on publish. UI callbacks never touch live simulation objects.
internal sealed class Roster
{
    internal readonly HashSet<CharacterId> Mounted = new(), Pending = new(), Animals = new();
    internal readonly Dictionary<CharacterId,string> People = new(), Assigned = new();
    internal readonly Dictionary<CharacterId,CharacterId> Owners = new();
    internal readonly Dictionary<CharacterId,CharacterId> Mounts = new();
    internal readonly HashSet<CharacterId> Treating = new();
    internal readonly Dictionary<CharacterId,MountedPose> Poses=new();
    internal ActionKind Action(CharacterId id) => Mounted.Contains(id) ? ActionKind.Dismount :
        Pending.Contains(id) ? ActionKind.Cancel : Assigned.ContainsKey(id) ? ActionKind.Mount : ActionKind.Disabled;
}

public sealed partial class Entry : IMod, IUiExtension, IPoseModifier
{
    public const string Key="AshenRiders";
    public string Id => Key;
    internal volatile Roster Current = new();
    internal readonly ConcurrentQueue<string> Notes = new();
    public void Initialize(ModContext c)
    {
        Text.Load(c.Folder,c.Language);
        Settings.Register(c);
        c.AddSystem("seats", _ => new Seats(this,c.Log), SystemAnchor.End);
        c.AddUi(this);
        c.AddPoseModifier(this);
        c.MeitouUi.AddUtilityPill("ar-squad",10,Draw);
        c.MeitouUi.AddPortraitOverlay(Portrait);
        c.AddFrame(f=>{ while(Notes.TryDequeue(out var note)) f.Notify(note); });
        c.Harmony.PatchAll(typeof(Entry).Assembly);
        c.Log($"Ashen Riders ready [{c.Language}]");
    }

    public void Register(UiRegistration reg) => reg.AddCharacterMenuVerbs(Menu);

    internal IEnumerable<UiMenuVerb> Menu(UiMenuContext c)
    {
        var v=Current;
        if(c.Selected.Count!=1 || !v.People.TryGetValue(c.Selected[0],out var name)) yield break;
        var id=c.Selected[0];
        var target=c.Target.Id;
        if(v.Mounts.TryGetValue(id,out var mount) && (target==mount || target==id))
        {
            bool cancel=v.Treating.Contains(id);
            yield return new UiMenuVerb(T(cancel?"EndAid":"Aid"),
                ()=>c.Enqueue(new MountAid(id,mount,cancel){Tick=c.Tick}));
        }
        if(!v.Animals.Contains(target)) yield break;
        var action=v.Action(id);
        if(action is ActionKind.Disabled or ActionKind.Mount) action=ActionKind.Mount;
        yield return new UiMenuVerb(T(action.ToString()),()=>c.Enqueue(new RideOrder(id,action,target){Tick=c.Tick}));
        bool taken=v.Owners.TryGetValue(target,out var owner);
        bool remove=taken && owner==id;
        var label=remove ? T("Remove",name) : taken ? T("Replace",v.People[owner],name) : T("Assign");
        yield return new UiMenuVerb(label,()=>c.Enqueue(new Assign(id,target,remove){Tick=c.Tick}));
    }

    internal static void Portrait(MeitouHudContext hud,CharacterSnapshot who,IMeitouCanvas ui,UiRect frame)
    {
        var v=hud.Snapshot.Extra<Roster>();
        if(v==null || !v.People.ContainsKey(who.Id)) return;
        var action=v.Action(who.Id);
        float size=MathF.Round(MathF.Min(MathF.Min(frame.Width,frame.Height)*.34f,22*ui.Scale));
        if(size<6) return;
        float pad=MathF.Max(1,MathF.Round(2*ui.Scale));
        var rect=new UiRect(frame.X+frame.Width-size-pad,frame.Y+frame.Height-size-pad,size,size);
        string icon=action switch {ActionKind.Cancel=>"cancel",ActionKind.Dismount=>"dismount",_=>"mount"};
        var hint=T(action.ToString());
        if(action==ActionKind.Mount) hint+=" • "+v.Assigned[who.Id];
        bool off=action==ActionKind.Disabled;
        if(ui.ImageButton($"ar-{who.Id.Slot}",rect,$"icons/{icon}.png",disabled:off,tooltip:hint)==MeitouClick.Left && !off)
            hud.Enqueue(new RideOrder(who.Id,action){Tick=hud.Snapshot.Tick});
    }

    internal static void Draw(MeitouHudContext hud,IMeitouCanvas ui,UiRect rect)
    {
        var snap=hud.Snapshot;
        var team=snap.PlayerSquads.FirstOrDefault(s=>s.Id==snap.ActiveSquad);
        if(team==null) return;
        float size=MathF.Min(rect.Height,rect.Width*.47f);
        float y=rect.Y+(rect.Height-size)*.5f,mid=rect.X+rect.Width*.5f,gap=ui.Scale*2;
        var roster=snap.Extra<Roster>();
        var hint=T("SquadMount",team.Name);
        int count=0;
        if(roster!=null)
            foreach(var id in team.Members)
                if(roster.Assigned.TryGetValue(id,out var animal) && ++count<=6)
                    hint+=$"\n{roster.People[id]} → {animal}";
        if(count>6) hint+="\n"+T("More",count-6);
        if(count==0) hint+="\n"+T("Disabled");
        if(ui.ImageButton("mount",new(mid-gap-size,y,size,size),"icons/mount.png",tooltip:hint)==MeitouClick.Left)
            hud.Enqueue(new SquadOrder(team.Id,true){Tick=snap.Tick});
        if(ui.ImageButton("dismount",new(mid+gap,y,size,size),"icons/dismount.png",tooltip:T("SquadDown",team.Name))==MeitouClick.Left)
            hud.Enqueue(new SquadOrder(team.Id,false){Tick=snap.Tick});
    }
}
