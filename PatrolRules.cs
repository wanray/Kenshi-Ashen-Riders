using System;
using System.Collections.Generic;
using System.Linq;

namespace AshenRiders;

internal record struct PatrolMember(int Id,string Template,float Score,bool Leader,ulong StableId=0);
internal record struct PatrolPick(int Id,string Race,int Age,int Saddle);

// Called once per eligible formation. The caller filters spawn context, civilians,
// animals and disabled factions and persists even an empty result.
internal static class PatrolRules
{
    const string Holy="1083-gamedata.base", Empire="defaultEmpireFactionSID";
    const string Wild="3985-gamedata.base", Domestic="43947-rebirth.mod", Goat="3992-gamedata.base";
    const string Spider="48689-rebirth.mod", Prayer="99003-Dialogue.mod";
    const string Tax="61858-rebirth.mod", Hunt="96173-rebirth.mod", Elite="61006-Dialogue.mod";
    const string Eyegore="56576-Dialogue.mod", Seta="59164-Dialogue.mod", Valtena="59165-Dialogue.mod";

    internal static readonly string[] TechRaces={
        "3976-gamedata.base", Goat, "44910-rebirth.mod", "50641-rebirth.mod", Spider,
        "66294-Newwworld.mod", "97570-Newwworld.mod", "43870-rebirth.mod",
        "42071-small_changes_otto.mod", "56088-rebirth.mod", "102-Symbiosis.mod", "104-Symbiosis.mod"
    };

    // A replacement leader in an existing squad retains its commander's table.
    enum Command { Unknown, Paladin, HighPaladin, InquisitorAssault, Sergeant, Samurai, Rogue }

    static Command Role(string faction,string squad) => faction switch {
        Holy => squad switch {
            "1532646-__world reactions.mod" or "1532658-__world reactions.mod" or
            "1532002-Dialogue.mod" or "55666-rebirth.mod" => Command.Paladin,
            "1412-gamedata.base" or "1532651-__world reactions.mod" or
            "1532647-__world reactions.mod" or "1532649-__world reactions.mod" or
            "1532650-__world reactions.mod" or "1532659-__world reactions.mod" or
            "1533322-__world reactions Shek.mod" or "1406-gamedata.base" => Command.HighPaladin,
            "95487-Dialogue.mod" => Command.InquisitorAssault,
            _ => Command.Unknown
        },
        Empire => squad switch {
            "1127-gamedata.base" or "64864-rebirth.mod" or "61910-rebirth.mod" or
            "1532846-__world reactions NE.mod" or "1532850-__world reactions NE.mod" or
            "1532851-__world reactions NE.mod" or "1532847-__world reactions NE.mod" or
            "1533701-__world reactions Slavers.mod" => Command.Sergeant,
            "55665-rebirth.mod" or "1532843-__world reactions NE.mod" => Command.Samurai,
            "1533149-__world reactions NE.mod" or "1533665-__world reactions Slavers.mod" or
            "1533666-__world reactions Slavers.mod" => Command.Rogue,
            _ => Command.Unknown
        },
        _ => Command.Unknown
    };

    internal static bool IsBaseMilitary(string faction,string squad) =>
        Role(faction,squad) is not (Command.Unknown or Command.Rogue) ||
        faction==Holy && squad==Prayer ||
        faction==Empire && squad is Hunt or Tax or Elite or "56577-Dialogue.mod";

    static bool Chance(Random random,int chance,int percent)
    {
        int scaled=chance*percent;
        return scaled>=10000 || scaled>0 && random.Next(10000)<scaled;
    }

    static PatrolPick Bull(PatrolMember member,int age,string race=Wild) =>
        new(member.Id,race,age,age-1);

    static int CommanderAge(Command role,bool holy,float score,int percent,Random random)
    {
        // Gear odds are conditional on riding. For a sergeant, 10 of the
        // original 75 mounted outcomes have a war saddle, even at 200%.
        var (chance,elder)=role switch {
            Command.Paladin or Command.Samurai => (50,0),
            Command.HighPaladin => (50,20),
            Command.InquisitorAssault => (75,20),
            Command.Sergeant => (75,10),
            _ when score>150 => (100,20),
            _ when score>(holy?130:120) => (100,0),
            _ when !holy && score>100 => (50,0),
            _ => (0,0)
        };
        if(!Chance(random,chance,percent))return 0;
        if(role==Command.Sergeant)return random.Next(75)<elder?3:2;
        return elder>0 && random.Next(5)==0?3:2;
    }

    static IEnumerable<PatrolMember> Ranked(List<PatrolMember> members) =>
        members.OrderByDescending(m=>m.Score).ThenBy(m=>m.StableId).ThenBy(m=>m.Id);

    internal static List<PatrolPick> Plan(string faction,string squad,List<PatrolMember> members,
        List<string> available,int percent,Random random)
    {
        var picks=new List<PatrolPick>();
        if(members.Count==0)return picks;
        percent=Math.Clamp(percent,0,200);
        bool holy=faction==Holy;
        switch(faction)
        {
            case "1233-gamedata.base":
                TechHunters(members,available,percent,random,picks);
                return picks;
            case "14508-gamedata.base":
                var best=Ranked(members).First();
                if(best.Score>110 && Chance(random,100,percent))
                    picks.Add(Bull(best,members.Count<5?1:2,Domestic));
                return picks;
            case Holy:
            case Empire:
                break;
            default:
                return picks;
        }

        var role=Role(faction,squad);
        if(role==Command.Rogue)return picks;
        if(holy && squad==Prayer || !holy && squad==Tax)
        {
            var head=members.Find(m=>m.Leader);
            if(head.Leader)picks.Add(holy?new(head.Id,Goat,3,0):Bull(head,2));
            return picks;
        }
        if(!holy && squad is Hunt or Elite)
        {
            foreach(var m in members)picks.Add(Bull(m,m.Leader && random.Next(5)==0?3:2));
            return picks;
        }

        // A campaign can insert a special leader into an ordinary squad.
        // Apply the personal escort rule only where that NPC actually appears.
        int named=members.FindIndex(m=>holy?m.Template is Seta or Valtena:m.Template==Eyegore);
        int leader=named>=0?named:members.FindIndex(m=>m.Leader);
        if(leader>=0)
        {
            var head=members[leader];
            int age=named>=0?3:CommanderAge(role,holy,head.Score,percent,random);
            if(age!=0)picks.Add(Bull(head,age));
        }

        int n=members.Count;
        int adults=n>=25?(holy?20:30):!holy && n>=15?20:0;
        int adultSeats=(int)((long)n*adults*percent/10000);
        int teenSeats=n>=25?(int)((long)n*10*percent/10000):0;
        if(named<0 && adultSeats+teenSeats==0)return picks;
        foreach(var m in Ranked(members))
        {
            if(leader>=0 && m.Id==members[leader].Id)continue;
            bool escort=named>=0 && (holy
                ? m.Template is "1408-gamedata.base" or "1411-gamedata.base" or "51412-rebirth.mod" or "33-Holy Nation Diversity.mod"
                : m.Template is "54293-rebirth.mod" or "2161-gamedata.base");
            // Mandatory escorts in the top ranks occupy a quota seat once.
            if(adultSeats>0 || escort)
            {
                if(adultSeats>0)adultSeats--;
                picks.Add(Bull(m,2));
            }
            else if(teenSeats>0)
            {
                teenSeats--;
                picks.Add(Bull(m,1));
            }
        }
        return picks;
    }

    static void TechHunters(List<PatrolMember> members,List<string> available,int percent,
        Random random,List<PatrolPick> picks)
    {
        // Half the party at 100%, with a single fair coin for odd party sizes.
        // Keep fractional seats until after scaling, then cap at three.
        int units=(int)Math.Min(600L,(long)members.Count*percent);
        int seats=units/200;
        if(units%200!=0 && random.Next(200)<units%200)seats++;
        if(seats==0)return;
        var races=TechRaces.Where(available.Contains).ToList();
        var riders=new List<PatrolMember>(members);
        while(seats-->0 && races.Count>0)
        {
            int i=random.Next(riders.Count), j=random.Next(races.Count);
            string race=races[j];
            picks.Add(new(riders[i].Id,race,race==Spider?0:1+random.Next(2),0));
            riders.RemoveAt(i);
            races.RemoveAt(j);
        }
    }
}
