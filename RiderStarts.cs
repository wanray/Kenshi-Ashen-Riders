using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Meitou.Data;
using Meitou.Data.Characters;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay.Economy;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Game.Host;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Crime;
using Meitou.Simulation.Items;
using Meitou.Simulation.Population;

namespace AshenRiders;

public sealed partial class Seats
{
    bool riderStartHandled;
    CharacterId apostate=CharacterId.None;
    CharacterId StartingApostate(World w)=>w.Player.InCreation?apostate:CharacterId.None;

    // Called just before RestoreSeats. The game has already made the starting
    // party and applied its money, research, relations and personal equipment.
    // Populate only the new party. Loading and importing must preserve spent items.
    void RiderStartReady(World w,bool fromSave)
    {
        if(riderStartHandled)return;
        riderStartHandled=true;
        if(fromSave || w.Start.FromSave)return;
        int scenario=w.Players.StartId switch {
            "200-AshenRiders.mod"=>200, "201-AshenRiders.mod"=>201,
            "202-AshenRiders.mod"=>202, "203-AshenRiders.mod"=>203,
            "204-AshenRiders.mod"=>204, "205-AshenRiders.mod"=>205, _=>0
        };
        if(scenario==0)return;
        var population=w.SystemOf<PopulationSystem>();
        var team=w.Squads.Find(w.Player.Squad);
        if(team==null || team.Faction!=w.Player.Faction || population==null)return;
        // Native squad creation randomises charges, including unopened food
        // and ammunition. The eight specified provisions total 500 NU when full.
        foreach(var id in team.Members)
        {
            if(Member(w,id) is not {Animal:null,Inventory:{} kit} human ||
                (human.RecordId!=$"{scenario+20}-AshenRiders.mod" &&
                 !(scenario==205 && human.RecordId=="226-AshenRiders.mod")))continue;
            // The default human creation template scales Science by 1.2.
            // Set the promised starting value without touching XP multipliers.
            if(scenario==204)human.Stats[StatsEnumerated.Science]=25;
            foreach(var grid in new[]{kit,kit.Backpack?.Contents})
                if(grid!=null)foreach(var item in grid.Items)
                    if(item.IsFood || item.Record is "96014-rebirth.mod" or "209-gamedata.base")
                        item.Charges=item.MaxCharges;
        }
        if(scenario==205)return;
        CharacterId FindStartMember(string record)=>team.Members.FirstOrDefault(id=>Member(w,id)?.RecordId==record,CharacterId.None);
        var rider=FindStartMember($"{scenario+20}-AshenRiders.mod");
        var animal=FindStartMember($"{scenario+30}-AshenRiders.mod");
        if(Member(w,rider) is not {Animal:null} person || Member(w,animal) is not {Animal:not null,Inventory:{} inv} beast)
        {
            log($"AR start {scenario}: missing starting rider or animal");
            return;
        }

        var data=population.Data;
        if(scenario==202)apostate=rider;
        if(scenario is 202 or 203)
        {
            // SpawnBounties.Roll is only called on NPCs. Use the same booking
            // faction and ledger fields as the native initial bounty.
            int faction=data.FactionIndex(scenario==202?"1083-gamedata.base":"defaultEmpireFactionSID");
            int key=faction<0?-1:CrimeFactions.BookingKey(data.Relations,faction);
            if(key>=0)
            {
                var bounty=(person.Bounties??=new BountyLedger()).Get(key,data.FactionRecord(key).Name);
                bounty.Amount=scenario==202?10000:20000;
                bounty.RaisedTick=w.Tick;
            }
            else log($"AR start {scenario}: missing bounty faction");
        }

        float age=scenario switch {200 or 201=>.5f,203=>1.15f,_=>.8f};
        int bridle=scenario switch {200=>21,204=>33,_=>20};
        if(!BodySystem.SetAnimalAge(beast,age,true) ||
           (!BridleItem.Equipped(beast) && (data.Items.Create($"{bridle}-AshenRiders.mod",1,1) is not {} control ||
            !InventoryCommands.TryEquip(inv,control,beast) || !BridleItem.Equipped(beast))) ||
           (scenario!=204 && inv.Backpack?.Record!=Saddle.Travel && (data.Items.Create(Saddle.Travel,1,1) is not {} saddle ||
            !InventoryCommands.TryWearBag(inv,saddle,beast))))
        {
            log($"AR start {scenario}: animal equipment unavailable");
            return;
        }
        var assembly=AccessTools.Field(typeof(PopulationSystem),"_assembly").GetValue(population);
        AccessTools.Method(assembly.GetType(),"RefreshEquipment").Invoke(assembly,new object[]{beast});
        if(scenario==200)CaravanGoods(data,inv.Backpack.Contents);

        ulong r=w.LastingIds.GetOrGive(rider).Value,a=w.LastingIds.GetOrGive(animal).Value;
        if(r==0 || a==0)return;
        Pairs[r]=a;
        Active[r]=a;
        log($"AR start {scenario}: rider={r} animal={a} age={beast.Age} bridle={bridle}");
    }

    // Base market value before local vendor margins. Food price multipliers
    // and crop values vary between profiles. Pack only real trade goods.
    void CaravanGoods(PopulationData data,Inventory bag)
    {
        var prices=PriceConstants.FromDatabase(data.Db);
        const int target=1000;
        var goods=new[]{"54030-Newwworld.mod","42307-changes_otto.mod","1914-gamedata.base",
            "42330-changes_otto.mod","42158-gamedata.base","42304-changes_otto.mod","42317-changes_otto.mod"};
        // Find the fewest pieces that make exactly 1,000 cats. In the base
        // game this is a fine rug and four waters, in the AR profile a rug
        // and two riceweeds. Never turn the shipment into cash.
        var count=Enumerable.Repeat(target+1,target+1).ToArray();
        var last=new (string Id,int Value)[target+1];
        count[0]=0;
        foreach(string id in goods)
        {
            if(data.Db.Find(id) is not {} record)continue;
            int value=ItemValue.Of(data.Db,record,1f,true,prices,null);
            if(value<=0)continue;
            for(int n=value;n<=target;n++)
                if(count[n-value]+1<count[n])
                {
                    count[n]=count[n-value]+1;
                    last[n]=(id,value);
                }
        }
        int remaining=target;
        while(remaining>0 && last[remaining].Id!=null)
        {
            var (id,value)=last[remaining];
            if(data.Items.Create(id,1,1) is not {} item || !bag.AddTo("backpack_content",item))break;
            remaining-=value;
        }
        if(remaining>0)log($"AR start 200: shipment short by {remaining} cats");
    }

    // Meitou combines the race and sex permissions. Mark just the creation
    // draft of the apostate. Neither human race record is changed globally.
    static readonly ConditionalWeakTable<CharacterDraft,object> apostates=new();
    internal static void MarkApostate(CharacterDraft draft)
    {
        if(!draft.Creation || apostates.TryGetValue(draft,out _))return;
        if(draft.Female)draft.SetFemale(false,0);
        apostates.Add(draft,new object());
    }

    [HarmonyPatch("Meitou.Game.Editor.CharacterEditorPanel","Draft")]
    static class ApostateDraft
    {
        static readonly FieldInfo Player=AccessTools.Field(typeof(ModContext).Assembly
            .GetType("Meitou.Game.Editor.CharacterEditorPanel",true),"<player>P");
        static readonly PropertyInfo Session=AccessTools.Property(Player.FieldType,"Session");
        static void Postfix(object __instance,CharacterId id,CharacterDraft __result)
        {
            if(__result is not {Creation:true} || apostates.TryGetValue(__result,out _))return;
            if(Session.GetValue(Player.GetValue(__instance)) is ClientSession session &&
               session.CurrentSnapshot.Extra<Roster>()?.Apostate==id)MarkApostate(__result);
        }
    }

    // Disable the gender arrows where the editor checks for single-sex
    // races, leaving both human subraces and the rest of the editor usable.
    [HarmonyPatch("Meitou.Game.Ui.Hud.MeitouCharacterEditor","DrawRaceCard")]
    static class ApostateGender
    {
        static bool Fixed(bool single,CharacterDraft draft)=>single || apostates.TryGetValue(draft,out _);
        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            bool gender=false;
            foreach(var op in instructions)
            {
                yield return op;
                if(op.operand is "single gender")gender=true;
                if(!gender || op.operand is not MethodInfo {Name:nameof(GameRecord.GetBool)})continue;
                yield return CodeInstruction.LoadArgument(5);
                yield return CodeInstruction.Call(typeof(ApostateGender),nameof(Fixed));
                gender=false;
            }
        }
    }

    [HarmonyPatch(typeof(CharacterDraft),nameof(CharacterDraft.SetFemale))]
    static class ApostateSwitch
    {
        static bool Prefix(CharacterDraft __instance,bool female)=>!female || !apostates.TryGetValue(__instance,out _);
    }

    // Returning false lets the editor show its normal incompatible-file notice.
    [HarmonyPatch(typeof(CharacterDraft),nameof(CharacterDraft.Import))]
    static class ApostateImport
    {
        static bool Prefix(CharacterDraft __instance,FcsRecord appearance,ref bool __result)
        {
            if(!apostates.TryGetValue(__instance,out _) || !appearance.Bools.TryGetValue("sex female",out bool female) || !female)
                return true;
            __result=false;
            return false;
        }
    }
}
