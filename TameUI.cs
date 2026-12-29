using System;
using System.Collections.Generic;
using System.Linq;
using Meitou.Data.Ui;
using Meitou.Game.Ui;
using Meitou.Modding;
using Meitou.Simulation;
using static AshenRiders.Text;

namespace AshenRiders;

internal sealed record TameView(string Rail,string Name,int Stage,bool Awake,bool Ridden,int Minutes,int Cost,int Side)
{
    internal string SideName=>T(Side==1?"RailFront":"RailBack");
    internal bool Ready=>Awake && !Ridden && Minutes==0;
    internal string Age=>T("RailAge"+Stage);
    internal string State=>T(!Awake?"RailSleep":Ready?"RailReady":"RailSettling");
    internal string Time=>Awake && Ridden ? T("RailRestart") : T("RailClock",Minutes/60,Minutes%60);
    internal float Progress=>Awake && !Ridden ? Math.Clamp(1-Minutes/1440f,0,1) : 0;
}

public sealed partial class Entry
{
    const string RailPanel="ar-taming",RailRecord="120-AshenRiders.mod";
    ModInterface railUi;
    CharacterId keeper,captive;
    string site;
    int quote;

    void InstallTaming(ModContext c)
    {
        railUi=c.Interface;
        c.MeitouUi.AddPanel(RailPanel,new MeitouPanelOptions(T("RailName"),450,326),DrawRail);
    }

    static string RailId(UiBuildingContext c)=>
        string.IsNullOrEmpty(c.Building.SiteId)?c.Building.Instance:c.Building.SiteId;

    static KeyValuePair<CharacterId,TameView> Occupant(string rail,Roster roster,int side)=>
        roster.Tethers.FirstOrDefault(p=>p.Value.Rail==rail && p.Value.Side==side);

    IEnumerable<UiBuildingRow> RailRows(UiBuildingContext c)
    {
        if(c.Building.Record!=RailRecord || c.Snapshot.Extra<Roster>() is not {} roster) yield break;
        var rail=RailId(c);
        for(int side=1;side>=-1;side-=2)
        {
            var (_,v)=Occupant(rail,roster,side);
            if(v==null)
            {
                yield return new UiBuildingRow(T(side==1?"RailFront":"RailBack"),0,T("RailVacant"),T("RailDescription"));
                continue;
            }
            string price=T("RailPrice",v.Cost);
            string info=$"{v.SideName} • {v.Name}\n{v.Age} • {price}\n{v.State}\n{v.Time}";
            yield return new UiBuildingRow(v.SideName,0,v.Name,info);
            yield return new UiBuildingRow(v.Age,0,price,info);
            yield return new UiBuildingRow(v.State,v.Progress,v.Awake && v.Ridden?"":v.Time,info);
            if(v.Awake && v.Ridden) yield return new UiBuildingRow(v.Time,0,"",info);
        }
    }

    IEnumerable<UiBuildingAction> RailActions(UiBuildingContext c)
    {
        if(c.Building.Record!=RailRecord || c.Snapshot.Extra<Roster>() is not {} roster) yield break;
        var actor=c.Snapshot.Characters.FirstOrDefault(ch=>ch.FirstSelected && roster.People.ContainsKey(ch.Id));
        if(actor!=null && roster.RunMinutes.ContainsKey(actor.Id)) yield break;
        var rail=RailId(c);
        bool vacant=false;
        for(int side=1;side>=-1;side-=2)
        {
            var (animal,v)=Occupant(rail,roster,side);
            if(v==null){vacant=true;continue;}
            yield return new UiBuildingAction(T("RailAction",v.SideName,v.Name),T("RailInspect"),
                ()=>OpenRail(actor?.Id??CharacterId.None,animal));
        }
        if(vacant && !string.IsNullOrEmpty(rail) && actor!=null && roster.Tieable.Contains(actor.Carrying))
            yield return new UiBuildingAction(T("RailTie"),T("RailDescription"),
                ()=>c.Enqueue(new TameOrder(actor.Id,actor.Carrying,TameAction.Tie,Rail:rail){Tick=c.Tick}));
    }

    void OpenRail(CharacterId actor,CharacterId animal)
    {
        if(!Current.Tethers.TryGetValue(animal,out var v)) return;
        keeper=actor;
        captive=animal;
        site=v.Rail;
        quote=v.Ready?v.Cost:0;
        railUi.OpenWindow(RailPanel);
    }

    void DrawRail(MeitouHudContext hud,IMeitouCanvas ui,UiRect rect)
    {
        void Close()=>railUi.CloseWindow(RailPanel);
        var roster=hud.Snapshot.Extra<Roster>();
        if(roster==null || !roster.Tethers.TryGetValue(captive,out var v) || site!=v.Rail)
        {
            Close();
            return;
        }
        if(!v.Ready) quote=0;
        else if(quote==0) quote=v.Cost;
        if(keeper.IsNone && hud.Lead is {} lead && roster.People.ContainsKey(lead.Id)) keeper=lead.Id;
        bool selected=roster.People.TryGetValue(keeper,out var name) && !roster.RunMinutes.ContainsKey(keeper);
        float s=ui.Scale,width=rect.Width-24*s;
        UiRect Row(int y)=>new(rect.X+12*s,rect.Y+y*s,width,26*s);
        void Pair(int y,string label,string value)=>ui.KeyValue(Row(y),T(label),ui.FitText(value,width*.67f,13),size:13,tooltip:value);
        Pair(6,"RailAnimal",T("RailAction",v.SideName,v.Name));
        Pair(32,"RailAge",v.Age);
        Pair(58,"RailState",v.State);
        if(v.Awake && v.Ridden) ui.KeyValue(Row(84),v.Time,"",size:13);
        else Pair(84,"RailLeft",v.Time);
        Pair(110,"RailCost",T("RailPrice",v.Ready?quote:v.Cost));
        Pair(136,"RailKeeper",selected?name:T("RailSelect"));
        ui.Rule(rect.X+12*s,rect.Y+166*s,width);
        if(v.Ready && ui.Button("tame",Row(176),T("RailTame",quote),disabled:!selected) && selected)
            hud.Enqueue(new TameOrder(keeper,captive,TameAction.Tame,quote,site){Tick=hud.Snapshot.Tick});
        if(ui.Button("release",Row(210),T("RailRelease"),disabled:!selected) && selected)
        {
            if(v.Ridden) Notes.Enqueue(T("RailDown"));
            else hud.Enqueue(new TameOrder(keeper,captive,TameAction.Release,Rail:site){Tick=hud.Snapshot.Tick});
        }
        if(ui.Button("leave",Row(244),T("RailLeave"))) Close();
    }
}
