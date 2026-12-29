using System;
using System.Collections.Generic;
using System.Linq;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay;
using Meitou.Data.Ui;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Items;
using Meitou.Simulation.Bodies;

namespace AshenRiders;

internal static class BridleItem
{
    internal const string Section="ar_bridle";
    // ID 34 was retired. Preserve the joystick IDs in existing saves.
    internal static readonly int[] ControlIds=Enumerable.Range(19,19).Where(n=>n!=34).ToArray();
    static readonly HashSet<string> Controls=ControlIds.Select(n=>$"{n}-AshenRiders.mod").ToHashSet();
    internal static bool IsControl(string record)=>Controls.Contains(record);
    static readonly Dictionary<string,string> ByRace=new();
    internal static int Slot {get; private set;}=-1;

    // Choose the slot before item factories are built. Save files retain the
    // section name, so the numeric FCS slot may be selected again on each load.
    internal static void EditData(ModDataContext c)
    {
        Slot=-1;
        ByRace.Clear();
        foreach(var id in Controls)
        {
            if(c.Data.Find(id) is not {Type:FcsRecordType.Item} item)throw new InvalidOperationException("Missing "+id);
            foreach(var r in item.GetReferences("races"))ByRace.Add(r.TargetStringId,id);
        }
        var used=new HashSet<int>();
        foreach(FcsRecordType type in Enum.GetValues(typeof(FcsRecordType)))
        foreach(var record in c.Data.OfType(type))
            if(!Controls.Contains(record.StringId))used.Add(record.GetInt("slot",-1));
        // The base game and other installed mods occupy the lower slots.
        // Avoid their slots even if their items belong to another item type.
        for(int candidate=64;candidate<256;candidate++)
            if(!used.Contains(candidate)) { Slot=candidate; break; }
        if(Slot<0)throw new InvalidOperationException("No free FCS slot for the bridle.");
        foreach(var id in Controls)c.Edit(id).Ints["slot"]=Slot;
    }

    internal static bool Supported(CharacterSnapshot c)=>c?.Animal==true &&
        c.Appearance?.Race?.StringId is {} race && ByRace.ContainsKey(race);

    internal static bool SupportedAnimal(CharacterCold c)=>c?.Animal!=null && c.Race!=null && ByRace.ContainsKey(c.Race.StringId);

    internal static bool Equipped(CharacterCold c)
    {
        if(c?.Animal==null || c.Race?.StringId is not {} race || !ByRace.TryGetValue(race,out var id) ||
           c.Inventory==null)return false;
        foreach(var i in c.Inventory.Items)if(i.Record==id && i.Section==Section)return true;
        return false;
    }

    internal static void Install(ModContext c)
    {
        if(Slot<0)return;
        // Native equipment slots participate in drag/drop and save loading.
        c.AddEquipmentSlot(new ModSlot(Section,Slot,3,2,0,0){Label=Text.T("BridleSlot"),MaxItems=1});
        c.AddWearRule((WearAsk a)=>{
            if(Controls.Contains(a.Item))
                return a.Animal && a.Race!=null && ByRace.TryGetValue(a.Race,out var id) && a.Item==id &&
                    a.Section is "" or Section ? WearAnswer.Allow : WearAnswer.Refuse;
            return a.Section==Section ? WearAnswer.Refuse : WearAnswer.NoOpinion;
        });
        c.Log($"Bridle slot: {Slot}");
    }
}
