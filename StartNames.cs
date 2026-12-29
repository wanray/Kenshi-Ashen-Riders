using System.Collections.Generic;
using HarmonyLib;
using Meitou.Data;
using Meitou.Modding;
using static AshenRiders.Text;

namespace AshenRiders;

internal static class StartNames
{
    internal static void Install(ModContext c)
    {
        var translate=AccessTools.Method(typeof(GameRecord),"Translate");
        var strings=AccessTools.Property(typeof(GameRecord),"StringTable");
        for(int id=200;id<=205;id++)
        {
            if(c.Data.Find($"{id}-AshenRiders.mod") is not {} start) continue;
            string key="Start"+id;
            translate.Invoke(start,new object[]{T(key)});
            var fields=(Dictionary<string,string>)strings.GetValue(start);
            fields["description"]=T(key+"Description");
            fields["difficulty"]=T(key+"Difficulty");
            fields["style"]=T(key+"Style");
        }
    }
}
