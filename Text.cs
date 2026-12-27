using System;
using System.IO;
using System.Globalization;
using System.Text.Json;
using System.Collections.Generic;

namespace AshenRiders;

internal static class Text
{
    static Dictionary<string,string> source, translated;
    static CultureInfo culture;

    public static void Load(string root,string language)
    {
        string path=Path.Combine(root,"locale");
        Dictionary<string,string> Read(string file) =>
            JsonSerializer.Deserialize<Dictionary<string,string>>(File.ReadAllText(file));
        source=Read(Path.Combine(path,"en.json"));
        translated=new(StringComparer.Ordinal);
        string code=(language??"en").Replace('_','-');
        try { culture=CultureInfo.GetCultureInfo(code); }
        catch(CultureNotFoundException) { culture=CultureInfo.InvariantCulture; }
        foreach(string variant in new[]{code.Split('-')[0],code})
        {
            if(variant.Length==0 || variant.Contains('/') || variant.Contains('\\')) continue;
            string file=Path.Combine(path,variant+".json");
            if(!File.Exists(file)) continue;
            try
            {
                if(Read(file) is {} map)
                    foreach(var (key,value) in map)
                        if(!string.IsNullOrWhiteSpace(value)) translated[key]=value;
            }
            catch(JsonException) { /* Incomplete community file: retain the base strings. */ }
        }
    }

    public static string T(string key,params object[] args)
    {
        if(translated.TryGetValue(key,out var pattern))
            try { return string.Format(culture,pattern,args); } catch(FormatException) { }
        return string.Format(culture,source[key],args);
    }
}
