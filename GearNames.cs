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
        Set(2,"TravelBull","TravelDescription");
        Set(4,"CombatBull","CombatDescription");
        Set(7,"LargeTravel","LargeTravelDescription");
        Set(8,"LargeCombat","LargeCombatDescription");
        Set(100,"SaddleryWorkbench");
        Set(113,"RobotControls","RobotControlsDescription");
        Set(114,"RobotWorkbench");
        Set(115,"RobotFunction");
        Set(116,"RobotMesh");
        Set(120,"RailName");
        if(c.Data.Find("120-AshenRiders.mod") is {} rail)
        {
            var fields=(Dictionary<string,string>)strings.GetValue(rail);
            fields["Description"]=T("RailDescription");
            const string tab="building category";
            if(c.Data.Find("16845-nodes_otto1.mod") is {} bed &&
               ((Dictionary<string,string>)strings.GetValue(bed)).TryGetValue(tab,out var camping) &&
               !string.IsNullOrWhiteSpace(camping)) fields[tab]=camping;
        }
        foreach(int id in new[]{100,114})
        if(c.Data.Find($"{id}-AshenRiders.mod") is {} workshop)
        {
            var fields=(Dictionary<string,string>)strings.GetValue(workshop);
            fields["Description"]=T(id==100?"SaddleryWorkbenchDescription":"RobotWorkbenchDescription");
            // Build tabs group by the exact localized category of the vanilla bench.
            const string field="building category";
            if(c.Data.Find("2927-gamedata.base") is {} vanilla &&
               ((Dictionary<string,string>)strings.GetValue(vanilla)).TryGetValue(field,out var category) &&
               !string.IsNullOrWhiteSpace(category))
                fields[field]=category;
        }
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
