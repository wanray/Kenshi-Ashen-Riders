using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Meitou.Data;
using Meitou.Modding;
using static AshenRiders.Text;

namespace AshenRiders;

internal static class GearNames
{
    internal static void Install(ModContext c)
    {
        var type=typeof(GameRecord);
        var translate=AccessTools.Method(type,"Translate");
        var strings=AccessTools.Property(type,"StringTable");
        void Set(int id,string key,string description=null)
        {
            if(c.Data.Find($"{id}-AshenRiders.mod") is not {} record) return;
            translate.Invoke(record,new object[]{T(key)});
            if(description!=null)
                ((Dictionary<string,string>)strings.GetValue(record))["description"]=T(description);
        }

        foreach(int id in BridleItem.ControlIds)
        {
            Set(id,"Gear"+id);
            if(c.Data.Find($"{id}-AshenRiders.mod") is not {} item)continue;
            var races=item.GetReferences("races").Select(r=>c.Data.Find(r.TargetStringId)?.Name)
                .Where(n=>!string.IsNullOrWhiteSpace(n)).Distinct();
            ((Dictionary<string,string>)strings.GetValue(item))["description"]=string.Join(", ",races);
        }
        Set(7,"LargeTravel","LargeTravelDescription");
        Set(8,"LargeCombat","LargeCombatDescription");
        Set(100,"SaddleryWorkbench");
        if(c.Data.Find("100-AshenRiders.mod") is {} workshop)
            ((Dictionary<string,string>)strings.GetValue(workshop))["Description"]=T("SaddleryWorkbenchDescription");
        Set(101,"SaddleryResearch","SaddleryResearchDescription");
        Set(102,"ReinforcedTack","ReinforcedTackDescription");
        Set(103,"SaddleryFunction");
        Set(104,"AnimalControls","AnimalControlsDescription");
        Set(108,"WorkshopMaterial");
        Set(109,"WorkshopMesh");
        Set(110,"TravelBlueprint","TravelBlueprintDescription");
        Set(111,"LargeTravelBlueprint","LargeTravelBlueprintDescription");
        Set(112,"CombatBlueprint","CombatBlueprintDescription");
    }
}
