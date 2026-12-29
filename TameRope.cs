using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using Meitou.Data.Characters;
using Meitou.Simulation;
using Meitou.Simulation.Movement;

namespace AshenRiders;

internal static class TameRope
{
    internal const int Segments=10;
    sealed class Tie(CharacterCold beast,Vector3 anchor)
    {
        internal readonly CharacterCold Beast=beast;
        internal Vector3 Anchor=anchor;
    }
    static readonly ConditionalWeakTable<World,Dictionary<CharacterId,Tie>> Worlds=new();
    static readonly ConditionalWeakTable<CharacterCold,Tie> Ties=new();

    internal static bool Tied(CharacterCold beast)=>Ties.TryGetValue(beast,out _);

    internal static void Update(World w,CharacterId animal,Vector3 anchor)
    {
        if(!w.Characters.TryResolveNext(animal,out int i) || w.Characters.Cold(i) is not {} beast)
        {
            Clear(w,animal);
            return;
        }
        var active=Worlds.GetOrCreateValue(w);
        if(active.TryGetValue(animal,out var tie))
        {
            if(tie.Beast==beast) { tie.Anchor=anchor; return; }
            Ties.Remove(tie.Beast);
        }
        active[animal]=tie=new(beast,anchor);
        Ties.Add(beast,tie);
    }

    internal static void Clear(World w,CharacterId animal)
    {
        if(Worlds.TryGetValue(w,out var active) && active.Remove(animal,out var tie))
            Ties.Remove(tie.Beast);
    }

    // NPCs are absent from the squad roster. Publish a pose for them as well,
    // preserving the existing grip and saddle data when a rider is present.
    internal static void Publish(World w,Roster view)
    {
        if(!Worlds.TryGetValue(w,out var active)) return;
        foreach(var (id,tie) in active)
        {
            var c=tie.Beast;
            if(!w.Characters.TryResolveNext(id,out var i) || w.Characters.Cold(i)!=c ||
               !BridleItem.Equipped(c) || c.Medical?.Dead==true) continue;
            if(!view.Bridles.TryGetValue(id,out var pose))
            {
                bool saddled=Saddle.Worn(c);
                var rig=BridleVisual.For(c.Race.StringId,saddled);
                if(rig.Mechanical) continue;
                view.Bridles[id]=pose=new(rig,c.Animal.Scale(c.Age),saddled);
            }
            pose.Rail=tie.Anchor;
        }
    }

    // Two short straps meet below the jaw. Work in world space so gravity and
    // rope thickness stay independent of the animal's age, tilt and animation.
    internal static void Draw(ReinPose pose,SkeletonRig rig,ReadOnlySpan<Matrix4x4> skin,
        Matrix4x4 world,Span<Matrix4x4> spans)
    {
        spans.Fill(Matrix4x4.CreateScale(0));
        if(pose.Rail is not {} anchor || !Matrix4x4.Invert(world,out var local) ||
           rig.Handle(pose.Rig.Pieces[0][1]) is not int h || (uint)h>=(uint)skin.Length) return;
        Vector3 left=Vector3.Transform(BridleVisual.Eyelet(pose.Rig,0,rig,skin,skin[h]),world);
        Vector3 right=Vector3.Transform(BridleVisual.Eyelet(pose.Rig,1,rig,skin,skin[h]),world);
        var mid=(left+right)*.5f;
        float half=Vector3.Distance(left,right)*.5f;
        var lead=anchor-mid;
        float distance=lead.Length();
        if(!(distance>.01f)) return;
        var knot=mid-Vector3.UnitY*Math.Min(half*1.1f,Math.Max(0,mid.Y-world.M42-.3f))
            +lead*Math.Min(.25f,half*.6f/distance);
        var across=Vector3.UnitX;
        spans[0]=BridleVisual.Strip(left,knot,ref across,1.3f)*local;
        spans[1]=BridleVisual.Strip(right,knot,ref across,1.3f)*local;
        float drop=Math.Min(2.4f,Vector3.Distance(knot,anchor)*.085f);
        drop=Math.Min(drop,Math.Max(0,Math.Min(knot.Y,anchor.Y)-world.M42-.25f));
        var prev=knot;
        for(int i=2;i<spans.Length;i++)
        {
            float t=(i-1f)/(spans.Length-2);
            var next=Vector3.Lerp(knot,anchor,t)-Vector3.UnitY*(4*t*(1-t)*drop);
            spans[i]=BridleVisual.Strip(prev,next,ref across,1.6f)*local;
            prev=next;
        }
    }
}
