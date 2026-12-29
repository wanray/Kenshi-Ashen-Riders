using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Meitou.Data.Ui;
using Meitou.Modding;
using Meitou.Simulation;

namespace AshenRiders;

internal static class BridleUI
{
    internal static void Install(ModContext c)
    {
        if(BridleItem.Slot<0)return;
        var layout=typeof(ModContext).Assembly.GetType("Meitou.Game.Ui.InventoryLayout",true);
        c.Harmony.Patch(AccessTools.Method(layout,"AddInventorySummary"),
            postfix:new HarmonyMethod(typeof(BridleUI),nameof(Arrange)){priority=Priority.Last});
    }

    // At this point CloseSlots (including HubBullArmour) and TrimAnimalWindow
    // have run, but ScreenRouter has not positioned any items yet.
    static void Arrange(List<UiControl> __0,CharacterSnapshot __1)
    {
        var controls=__0;
        const string section=BridleItem.Section;
        // AddModSlots places registered slots beside the human belt. Animal
        // windows have no belt. Keep the native section for hit tests and DnD.
        controls.RemoveAll(c=>c.Name==section || c.Name==section+"Label");
        if(!BridleItem.Supported(__1))return;
        var window=controls.FirstOrDefault(c=>c.Type=="Window");
        var bag=controls.FirstOrDefault(c=>c.Name=="backpack_attach");
        var label=controls.FirstOrDefault(c=>c.Name=="lbBackpack");
        if(window==null || bag==null || label==null)return;
        float w=bag.Bounds.Width/5,h=bag.Bounds.Height/4;
        if(w<=0 || h<=0)return;
        var clip=window.Clip is {} outer ? window.Bounds.Intersect(outer) : window.Bounds;
        var button=controls.FirstOrDefault(c=>c.Name=="OpenBagButton");
        var anchor=button?.Bounds ?? bag.Bounds;
        float top=anchor.Y+anchor.Height+.3f*h;
        float centre=anchor.X+anchor.Width*.5f;
        float title=MathF.Max(.8f*h,label.Bounds.Height);
        // Native Meitou adds Root@part#0 over the whole client area. As in
        // MeitouInventoryWindows.IsWindowChrome, window skins on Widgets are
        // frame decoration. Keep actual slots, labels and buttons as obstacles.
        var occupied=controls.Where(c=>c.Type!="Window" && c.Skin!="PanelEmpty" &&
                !(c.Type=="Widget" && c.Skin.Contains("Window",StringComparison.Ordinal)))
            .Select(c=>c.Clip is {} mask ? c.Bounds.Intersect(mask) : c.Bounds)
            .Where(b=>b.Width>0 && b.Height>0).ToArray();
        float left=clip.X+.6f*w,right=clip.X+clip.Width-.6f*w,bottom=clip.Y+clip.Height-.6f*h;
        // ScreenRouter sizes the item and drag target in native cells even if
        // TileSize is smaller. A scaled-down slot would crop its own item.
        float width=3*w,height=2*h;
        if(right-left<width)return;
        // Try the space under the bag button first. Every occupied rectangle
        // supplies additional candidate edges, regardless of the owning mod.
        var xs=new List<float>{Math.Clamp(centre-width*.5f,left,right-width),left};
        var ys=new List<float>{top,bag.Bounds.Y+bag.Bounds.Height+.3f*h};
        foreach(var b in occupied)
        {
            xs.Add(b.X+b.Width+.2f*w);
            ys.Add(b.Y+b.Height+.2f*h);
        }
        foreach(float y in ys)
        foreach(float x in xs)
        {
            if(x<left || x+width>right || y<MathF.Max(label.Bounds.Y,clip.Y) || y+title+height>bottom)continue;
            if(occupied.Any(b=>x<b.X+b.Width && x+width>b.X &&
                y<b.Y+b.Height && y+title+height>b.Y))continue;
            var props=new Dictionary<string,string>(bag.Properties){
                ["State"]="normal",["TileSize"]=FormattableString.Invariant($"{w} {h}")};
            controls.Add(label with {Name=section+"Label",Caption=Text.T("BridleSlot"),
                Bounds=new UiRect(x,y,width,title),Clip=clip});
            controls.Add(bag with {Name=section,Bounds=new UiRect(x,y+title,width,height),
                Clip=clip,Properties=props});
            return;
        }
    }
}
