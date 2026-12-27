using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Meitou.Data.Fcs;
using Meitou.Modding;
using Meitou.Simulation.Items;
using static AshenRiders.Text;

namespace AshenRiders;

// Meitou reflects properties once at registration. Generate those properties
// from loaded records so that native presets and numeric input remain available.
public class Settings
{
    internal static Settings Current {get;private set;}
    readonly Dictionary<string,Control> values=new(StringComparer.Ordinal);
    readonly Dictionary<string,Control> races=new(),packs=new();
    bool restoring=true;
    sealed class Control(string key,string label,string group,float value,float min,float max,float step)
    {
        public readonly string Key=key,Label=label,Group=group;
        public readonly float Min=min,Max=max,Step=step;
        public volatile float Value=value;
        public string Hint="";
        public bool Flag=>Step==0;
    }
    public float Get(string key)=>values[key].Value;
    public void Set(string key,float value)
    {
        var c=values[key];
        if(!float.IsFinite(value)) return;
        value=Math.Clamp(value,c.Min,c.Max);
        if(key is "FootLoot" or "FootTalk" or "RideLoot" or "RideTalk")
        {
            float next=MathF.Ceiling(c.Min);
            // Native arrow keys supply a single 0.1 m tick. Advance to
            // the next allowed mark so the control never sticks at minimum.
            if(!restoring && Math.Abs(Math.Abs(c.Value-value)-.1f)<.0001f)
                value=value>c.Value?MathF.Floor(c.Value)+1:MathF.Ceiling(c.Value)-1;
            else value=value<(next+c.Min)*.5f ? c.Min : MathF.Max(next,MathF.Round(value));
        }
        else if(!c.Flag) value=MathF.Round(value/c.Step)*c.Step;
        c.Value=Math.Clamp(value,c.Min,c.Max);
        if(!restoring && key is "AthLow" or "AthHigh" or "DexLow" or "DexHigh")
        {
            string skill=key[..3];
            var low=values[skill+"Low"];
            low.Value=MathF.Min(low.Value,values[skill+"High"].Value);
        }
    }
    internal float Race(string id)=>id!=null && races.TryGetValue(id,out var c)?c.Value:1;
    internal float Factor(ItemInstance item)=>packs.TryGetValue(item.Record,out var c)?1-c.Value*.01f:item.ContentsFactor;
    internal static int Compensation(float factor)=>
        Math.Clamp((int)Math.Ceiling(85m*(1-(decimal)factor)),1,100);

    static float Base(string id)=>id switch
    {
        "50641-rebirth.mod"=>.3f, "3992-gamedata.base"=>.4f, "3976-gamedata.base"=>.5f,
        "97570-Newwworld.mod"=>.6f, "102-Symbiosis.mod"=>.8f, "66294-Newwworld.mod"=>.9f,
        "56088-rebirth.mod"=>1.2f, "43870-rebirth.mod"=>1.3f,
        "104-Symbiosis.mod" or "3987-gamedata.base" or "42070-small_changes_otto.mod"=>2,
        "43947-rebirth.mod" or "3985-gamedata.base" or "3998-gamedata.base"=>2.5f,
        "56089-Newwworld.mod" or "48689-rebirth.mod"=>3, "2860-gamedata.base"=>3.5f,
        "42068-small_changes_otto.mod"=>5, "56112-Newwworld.mod"=>8, "3966-gamedata.base"=>15,
        _=>1
    };

    static string Key(string prefix,string id)=>prefix+Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes(id));
    internal static void Register(ModContext context)
    {
        var src=new Settings();
        var v=src.values;
        string main=T("Options");
        v["Straddle"]=new("Straddle",T("Straddle"),main,1,0,1,0);
        v["Falls"]=new("Falls",T("Falls"),main,1,0,1,0){ Hint=T("HitHint") };
        v["HitLimit"]=new("HitLimit",T("HitLimit"),main,80,10,200,1);
        v["Power"]=new("Power",T("Power"),main,1,0,1,0);
        v["PowerRate"]=new("PowerRate",T("PowerRate"),main,100,0,200,10){ Hint=T("RateHint") };
        foreach(var (skill,low,high) in new[]{("Dex",10,30),("Ath",1,10)})
        {
            string group=T("Training");
            v[skill]=new(skill,T(skill),group,1,0,1,0);
            v[skill+"Low"]=new(skill+"Low",T(skill+"Low"),group,low,1,100,1);
            v[skill+"High"]=new(skill+"High",T(skill+"High"),group,high,1,100,1);
        }
        foreach(string key in new[]{"FootLoot","RideLoot","FootTalk","RideTalk"})
        {
            float start=key.EndsWith("Loot",StringComparison.Ordinal)?1.4f:2.1f;
            v[key]=new(key,T(key),T("Ranges"),start,start,15,.1f);
        }
        var ids=context.Data.OfType(FcsRecordType.AnimalCharacter)
            .SelectMany(a=>a.GetReferences("race")).Select(r=>r.TargetStringId).ToHashSet(StringComparer.Ordinal);
        foreach(var r in context.Data.OfType(FcsRecordType.Race).Where(r=>ids.Contains(r.StringId)).OrderBy(r=>r.StringId,StringComparer.Ordinal))
        {
            string key=Key("Race_",r.StringId);
            src.races[r.StringId]=v[key]=new(key,r.Name,T("Race"),Base(r.StringId),.1f,20,.1f);
        }
        foreach(var record in context.Data.OfType((FcsRecordType)46).OrderBy(r=>r.StringId,StringComparer.Ordinal))
        {
            var item=context.Population.Items.Create(record.StringId,1,1);
            if(item?.Contents is not {Width:>0,Height:>0} || !src.races.Keys.Any(id=>item.WearableBy(id,true))) continue;
            string key=Key("Pack_",record.StringId);
            src.packs[record.StringId]=v[key]=new(key,record.Name,T("Pack"),Compensation(item.ContentsFactor),1,100,1);
        }

        var assembly=AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("AshenRiders.Menu"),AssemblyBuilderAccess.RunAndCollect);
        var type=assembly.DefineDynamicModule("Menu").DefineType("Options",TypeAttributes.Public,typeof(Settings));
        foreach(var c in v.Values) AddProperty(type,c);
        var page=(Settings)Activator.CreateInstance(type.CreateType());
        foreach(var p in v) page.values.Add(p.Key,p.Value);
        foreach(var p in src.races) page.races.Add(p.Key,p.Value);
        foreach(var p in src.packs) page.packs.Add(p.Key,p.Value);
        Current=page;
        var menu=context.AddSettings(page);
        page.restoring=false;
        foreach(string key in new[]{"AthLow","DexLow"}) page.Set(key,page.Get(key));
        context.Log($"AR settings: {menu.Settings.Count}, races={page.races.Count}, packs={page.packs.Count}");
    }

    static void AddProperty(TypeBuilder type,Control c)
    {
        var kind=c.Flag?typeof(bool):typeof(float);
        var prop=type.DefineProperty(c.Key,PropertyAttributes.None,kind,Type.EmptyTypes);
        const MethodAttributes flags=MethodAttributes.Public|MethodAttributes.SpecialName|MethodAttributes.HideBySig;
        var getter=type.DefineMethod("get_"+c.Key,flags,kind,Type.EmptyTypes);
        var g=getter.GetILGenerator();
        g.Emit(OpCodes.Ldarg_0);
        g.Emit(OpCodes.Ldstr,c.Key);
        g.Emit(OpCodes.Call,typeof(Settings).GetMethod(nameof(Get)));
        if(c.Flag) g.Emit(OpCodes.Conv_I4);
        g.Emit(OpCodes.Ret);
        var setter=type.DefineMethod("set_"+c.Key,flags,typeof(void),new[]{kind});
        var s=setter.GetILGenerator();
        s.Emit(OpCodes.Ldarg_0);
        s.Emit(OpCodes.Ldstr,c.Key);
        s.Emit(OpCodes.Ldarg_1);
        if(c.Flag) s.Emit(OpCodes.Conv_R4);
        s.Emit(OpCodes.Call,typeof(Settings).GetMethod(nameof(Set)));
        s.Emit(OpCodes.Ret);
        prop.SetGetMethod(getter);
        prop.SetSetMethod(setter);
        var attr=typeof(SettingAttribute);
        var fields=new Dictionary<string,object>{{"SubGroup",c.Group},{"Hint",c.Hint}};
        if(!c.Flag)
        {
            fields.Add("Min",(double)(decimal)c.Min);
            fields.Add("Max",(double)(decimal)c.Max);
            fields.Add("Step",(double)(decimal)c.Step);
        }
        prop.SetCustomAttribute(new CustomAttributeBuilder(attr.GetConstructor(new[]{typeof(string)}),
            new object[]{c.Label},fields.Keys.Select(k=>attr.GetProperty(k)).ToArray(),fields.Values.ToArray()));
    }
}
