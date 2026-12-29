using System;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text.Json;
using HarmonyLib;
using Meitou.Data;
using Meitou.Data.Characters;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Movement;

namespace AshenRiders;

// A grip is expressed relative to the rider's draw anchor, never in last
// frame's world coordinates. It remains valid when the animal turns or runs.
internal sealed record TackRig(GameRecord Item,GameRecord Material,string[][] Pieces,string Guide,
    Vector3[][] Lines,Vector3[] Park,bool Bull,bool Polled,string SkinMesh,Dictionary<string,float>[][] Weights,
    Vector3[] Bend,Vector3[] Lever,bool Cage)
{
    internal bool Mechanical=>Lines.Length==0;
    internal int Segments=>Mechanical?0:Lines.Sum(l=>l.Length+(Bull?0:1))+(Bend==null?2:6);
    internal readonly ConditionalWeakTable<CharacterAppearance,CharacterAppearance> Looks=new();
    internal readonly ConditionalWeakTable<CharacterAppearance,CharacterAppearance> Halters=new();
    internal readonly ConditionalWeakTable<CharacterAppearance,CharacterAppearance> TiedLooks=new(),TiedHalters=new();
}

internal sealed class ReinPose(TackRig rig,float scale,bool saddled=false)
{
    internal readonly bool Saddled=saddled;
    internal readonly TackRig Rig=rig;
    internal readonly float Scale=Math.Max(.1f,scale);
    internal DrawAnchor? Anchor;
    internal Vector3? Rail;
    internal float Ground;
    internal sealed record Ends(Vector3 Left,Vector3 Right);
    internal volatile Ends Hands;
    internal SaddleFrame? Front;
    internal bool War;
    internal void Capture(PosedSkeleton pose)
    {
        if(pose.Bone("Bip01 L Hand") is not int l || pose.Bone("Bip01 R Hand") is not int r ||
           pose.Bone("Bip01 L Forearm") is not int a || pose.Bone("Bip01 R Forearm") is not int b)return;
        Vector3 End(int h,int e)=>Grip.Palm(pose,h,e)-Vector3.UnitY*Ground;
        var left=End(l,a);var right=End(r,b);
        if(Vector3.DistanceSquared(left,right)>.001f) Hands=new(left,right);
    }
}

internal static class BridleVisual
{
    const string Prefix="ar_rein_";
    const int ReinSlots=16,Capacity=ReinSlots+TameRope.Segments;
    static readonly Dictionary<string,TackRig> Rigs=new(),Seated=new();
    internal static TackRig For(string race,bool seat)=>seat && Seated.TryGetValue(race,out var mounted)?mounted:Rigs[race];
    static readonly Func<CharacterAppearance,CharacterAppearance> Clone=
        AccessTools.Method(typeof(CharacterAppearance),"CopyFull").CreateDelegate<Func<CharacterAppearance,CharacterAppearance>>();
    // Overlay the bridle last. Equipping one must not change the cache key for
    // the fitted saddle, including in paused snapshots before the next tick.
    static readonly ConditionalWeakTable<CharacterAppearance,CharacterAppearance> Sources=new();
    internal static CharacterAppearance Base(CharacterAppearance look)=>
        look!=null && Sources.TryGetValue(look,out var source)?source:look;
    static readonly ConditionalWeakTable<object,int[]> Parts=new();
    static System.Reflection.FieldInfo index,asset,attach;

    internal static void Install(ModContext c)
    {
        using var doc=JsonDocument.Parse(File.ReadAllText(Path.Combine(c.Folder,"bridles","rigs.json")));
        static Vector3 Point(JsonElement v)=>new(v[0].GetSingle(),v[1].GetSingle(),v[2].GetSingle());
        Rigs.Clear();
        Seated.Clear();
        foreach(var entry in doc.RootElement.EnumerateObject())
        {
            var j=entry.Value;
            int k=j.GetProperty("kind").GetInt32();
            var model=new TackRig(c.Data.Find($"{18+k}-AshenRiders.mod"),c.Data.Find($"{(k==2?42:43)}-AshenRiders.mod"),
                j.GetProperty("parts").Deserialize<string[][]>(), j.GetProperty("guideBone").GetString(),
                j.GetProperty("lines").EnumerateArray().Select(line=>line.EnumerateArray().Select(Point).ToArray()).ToArray(),
                j.TryGetProperty("park",out var park)?park.EnumerateArray().Select(Point).ToArray():null,
                k==2,j.TryGetProperty("polled",out var polled) && polled.GetBoolean(),
                j.TryGetProperty("skinMesh",out var mesh)?mesh.GetString():null,
                j.TryGetProperty("weights",out var weights)?weights.Deserialize<Dictionary<string,float>[][]>():null,
                j.TryGetProperty("bend",out var bend)?bend.EnumerateArray().Select(Point).ToArray():null,
                j.TryGetProperty("lever",out var lever)?lever.EnumerateArray().Select(Point).ToArray():null,k==9);
            if(model.Segments>ReinSlots)throw new InvalidDataException(entry.Name);
            (entry.Name.EndsWith("#seat")?Seated:Rigs).Add(j.GetProperty("race").GetString(),model);
        }
        Type Renderer(string name)=>typeof(ModContext).Assembly.GetType("Meitou.Game.Rendering.Characters."+name,true);
        index=AccessTools.Field(Renderer("AssetPart"),"AttachIndex");
        asset=AccessTools.Field(Renderer("CharacterRenderer+CharState"),"Asset");
        attach=AccessTools.Field(Renderer("CharacterRenderer+CharState"),"Attach");
        HarmonyMethod Hook(string name)=>new(typeof(BridleVisual),name);
        c.Harmony.Patch(AccessTools.Method(Renderer("CharacterContent"),"AttachToBone"),postfix:Hook(nameof(Remember)));
        c.Harmony.Patch(AccessTools.Method(Renderer("CharacterRenderer"),"Repose"),prefix:Hook(nameof(Begin)),postfix:Hook(nameof(Finish)));
    }

    internal static CharacterAppearance Dress(CharacterAppearance source,string race,bool seat,bool down=false,bool tied=false)
    {
        var model=For(race,seat);
        // A ragdoll does not run the live rein solver. Keep the fitted
        // headstall, never freeze the free straps in their standing pose.
        bool stow=down && !model.Mechanical;
        tied &= !model.Mechanical;
        var cache=tied?(stow?model.TiedHalters:model.TiedLooks):(stow?model.Halters:model.Looks);
        return cache.GetValue(source,look=>{
            var copy=Clone(look);
            var item=model.Item;
            string file=item.GetPath("mesh");
            string folder=file[..(Math.Max(file.LastIndexOf('/'),file.LastIndexOf('\\'))+1)];
            CharacterPart Part(string mesh,string field,string bone,Matrix4x4 offset)=>new(){
                Record=item,Material=model.Material,Mode=AttachMode.Bone,Field=field,
                Mesh=folder+mesh,BindPose=(bone,offset)};
            copy.Parts.RemoveAll(p=>p.Record==item);
            if(model.SkinMesh!=null)
                copy.Parts.Add(new CharacterPart {Record=item,Material=model.Material,Mode=AttachMode.SharedSkeleton,
                    Field="mesh",Mesh=folder+model.SkinMesh});
            for(int i=model.SkinMesh==null?0:1;i<model.Pieces.Length;i++)
            {
                var p=model.Pieces[i];
                copy.Parts.Add(Part(p[0],model.Mechanical && i>0?Prefix+(i-1):"mesh",p[1],Matrix4x4.Identity));
            }
            if(!model.Mechanical && !stow)
            {
                var parked=new Matrix4x4[model.Segments];
                Fit(new(model,1),Matrix4x4.Identity,Matrix4x4.Identity,null,parked,null,default);
                for(int i=0;i<parked.Length;i++)copy.Parts.Add(Part("ar_rein.mesh",Prefix+i,model.Guide,parked[i]));
            }
            if(tied)
                for(int i=0;i<TameRope.Segments;i++)
                    copy.Parts.Add(Part("ar_rein.mesh",Prefix+(ReinSlots+i),model.Guide,Matrix4x4.CreateScale(0)));
            Sources.Add(copy,look);
            return copy;
        });
    }

    // Only the indices belonging to our straps are written. An asset may
    // also contain armour, a saddle, lamps and attachments from other mods.
    static void Remember(object __0,object __1,CharacterPart __3)
    {
        if(__3.Field?.StartsWith(Prefix,StringComparison.Ordinal)!=true)return;
        if(int.TryParse(__3.Field[Prefix.Length..],out int i) && (uint)i<Capacity)
            Parts.GetValue(__0,_=>Enumerable.Repeat(-1,Capacity).ToArray())[i]=(int)index.GetValue(__1);
    }
    [ThreadStatic] static Matrix4x4[] frame;
    [ThreadStatic] static bool ready;
    static void Begin()=>ready=false;
    static void Finish(object __1)
    {
        if(!ready)return;
        ready=false;
        if(asset.GetValue(__1) is not {} model || !Parts.TryGetValue(model,out var slots) ||
           attach.GetValue(__1) is not Matrix4x4[] into)return;
        for(int i=0;i<slots.Length;i++)if((uint)slots[i]<(uint)into.Length)into[slots[i]]=frame[i];
    }

    // Cover the transition frame before the downed appearance is rebuilt.
    internal static void Stow(ReinPose link,SkeletonRig rig,Span<Matrix4x4> skin,Matrix4x4 world)
    {
        frame??=new Matrix4x4[Capacity];
        Array.Fill(frame,Matrix4x4.CreateScale(0f));
        if(link.Rail!=null && rig!=null)
            TameRope.Draw(link,rig,skin,world,frame.AsSpan(ReinSlots));
        ready=true;
    }

    internal static void Animate(ReinPose link,SkeletonRig rig,Span<Matrix4x4> skin,Matrix4x4 world)
    {
        if(rig?.Handle(link.Rig.Pieces[0][1]) is not int h || rig.Handle(link.Rig.Guide) is not int g ||
           h>=skin.Length || g>=skin.Length)return;
        Matrix4x4? anchor=null;
        if(link.Anchor is {} seat && rig.Handle(seat.Bone) is int spine && spine<skin.Length)
        {
            var rest=Matrix4x4.CreateFromQuaternion(Quaternion.Conjugate(rig.BindRotationInverse[spine]));
            rest.Translation=rig.BindPosition[spine];
            anchor=Matrix4x4.CreateFromQuaternion(seat.Rotation)*Matrix4x4.CreateTranslation(seat.Offset)*rest*skin[spine];
        }
        frame??=new Matrix4x4[Capacity];
        if(link.Rig.Mechanical)
        {
            if(link.Hands is not {} held || anchor is not {} mount)return;
            var pivot=Vector3.Transform(link.Rig.Lever[0],skin[h]);
            var tip=Vector3.Transform(link.Rig.Lever[1],skin[h]);
            var target=Vector3.Transform(held.Left/link.Scale,mount);
            var axis=tip-pivot;
            float span=axis.Length();
            float reach=(target-pivot).Length();
            if(!(span>.001f && reach>.001f))return;
            // Only the shaft telescopes along its own axis. The socket
            // stays on the rigid base and the switch retains its shape.
            var u=axis/span;
            var v=(target-pivot)/reach;
            var q=new Quaternion(Vector3.Cross(u,v),1+Vector3.Dot(u,v));
            if(q.LengthSquared()<1e-8f)return;
            var turn=Matrix4x4.CreateFromQuaternion(Quaternion.Normalize(q));
            float extra=reach/span-1;
            var x=Vector3.UnitX+extra*u.X*u;
            var y=Vector3.UnitY+extra*u.Y*u;
            var z=Vector3.UnitZ+extra*u.Z*u;
            var along=new Matrix4x4(x.X,x.Y,x.Z,0,y.X,y.Y,y.Z,0,z.X,z.Y,z.Z,0,0,0,0,1);
            frame[0]=skin[h]*Matrix4x4.CreateTranslation(-pivot)*along*turn*Matrix4x4.CreateTranslation(pivot);
            frame[1]=skin[h]*Matrix4x4.CreateTranslation(-tip)*turn*Matrix4x4.CreateTranslation(target);
        }
        else
        {
            Fit(link,skin[h],skin[g],anchor,frame,rig,skin);
            TameRope.Draw(link,rig,skin,world,frame.AsSpan(ReinSlots));
        }
        ready=true;
    }

    internal static Vector3 Eyelet(TackRig model,int side,SkeletonRig rig,ReadOnlySpan<Matrix4x4> skin,
        Matrix4x4 fallback,int node=0)
    {
        var p=model.Lines[side][node];
        var point=Vector3.Zero;
        float sum=0;
        if(rig!=null && model.Weights is {} weights)
            foreach(var (bone,weight) in weights[side][node])
                if(rig.Handle(bone) is int h && (uint)h<(uint)skin.Length)
                {
                    point+=Vector3.Transform(p,skin[h])*weight;
                    sum+=weight;
                }
        return sum>0?point/sum:Vector3.Transform(p,fallback);
    }

    [ThreadStatic] static List<Vector3> curve;
    static void Fit(ReinPose link,Matrix4x4 head,Matrix4x4 spine,Matrix4x4? anchor,Matrix4x4[] into,
                    SkeletonRig rig,ReadOnlySpan<Matrix4x4> skin)
    {
        var lines=link.Rig.Lines;
        int n=0;
        var hands=link.Hands;
        float width=1/link.Scale;
        Vector3 left=default,right=default;
        for(int side=0;side<2;side++)
        {
            int sign=side==0?1:-1;
            var path=curve??=new List<Vector3>(8);
            path.Clear();
            for(int j=0;j<lines[side].Length;j++)
                path.Add(Eyelet(link.Rig,side,rig,skin,j==0?head:spine,j));
            // Rest the loop over the crest when the rider lets go or dismounts.
            var end=hands!=null && anchor is {} carrier
                ? Vector3.Transform((side==0?hands.Left:hands.Right)*width,carrier)
                : Vector3.Transform(link.Rig.Bull?new Vector3(1.48f*sign-.21f,22.64f-(link.Rig.Polled?1.15f:0),4.15f):link.Rig.Park[side],spine);
            if(hands==null && link.Front is {} seat && rig?.Handle(seat.Bone) is int root && (uint)root<(uint)skin.Length)
            {
                // Crest measured on the two seat meshes. The fitted tree
                // can move independently of the neck or even the guide bone.
                var hook=new Vector3(-.22f+.72f*sign,link.War?22.14f:21.56f,.52f);
                end=Vector3.Transform(Vector3.Transform(hook,seat.Transform),skin[root]);
            }
            if(side==0)left=end;else right=end;
            if(link.Rig.Cage && link.Saddled && (hands!=null || link.Front!=null))
            {
                // Lift the last three spans progressively to the raised seat.
                var vertical=Vector3.TransformNormal(Vector3.UnitY,spine);
                var lift=vertical*Math.Max(0,Vector3.Dot(end-path[^1],vertical));
                path[2]+=.10f*lift;
                path[3]+=.31f*lift;
                path[4]+=.61f*lift;
            }
            float span=Vector3.Distance(path[^1],end);
            var middle=Vector3.Lerp(path[^1],end,.55f)-Vector3.UnitY*Math.Min(.38f*width,span*.045f);
            if(link.Rig.Bend is {} bend)
            {
                // A raised head leaves a deep loop beside each shoulder.
                // Pay out the slack continuously as the animal dives.
                var start=path[^1];
                var guide=Vector3.Transform(bend[side],spine);
                bool raised=link.Saddled && (hands!=null && anchor!=null || link.Front!=null);
                float t=Math.Clamp(raised?(span-12f)/5f:(span-6f)/7f,0f,1f);
                middle=Vector3.Lerp((start+end)*.5f-Vector3.UnitY*Math.Min(.68f*width,span*.085f),
                    guide,t*t*(3-2*t));
                float slack=Math.Clamp((path[0].Y-end.Y-5f)/12f,0f,1f);
                middle=Vector3.Lerp(middle,Vector3.Transform(bend[side+2],spine),slack*slack*(3-2*slack));
                var bow=middle-(start+end)*.5f;
                path.Add(Vector3.Lerp(start,end,.25f)+.75f*bow);
                path.Add(middle);
                path.Add(Vector3.Lerp(start,end,.75f)+.75f*bow);
            }
            else path.Add(middle);
            path.Add(end);
            if(link.Rig.Bend!=null)
            {
                // Fair the entire span from jaw to hand as the neck folds.
                // Retain shoulder clearance on both sides of the neck.
                float dive=Math.Clamp((end.Y-path[0].Y+15)/21,0,1);
                float weight=dive*dive*(3-2*dive);
                for(int pass=0;pass<5;pass++)
                {
                    var last=path[0];
                    for(int j=1;j<path.Count-1;j++)
                    {
                        var old=path[j];
                        path[j]=Vector3.Lerp(old,(last+path[j+1])*.5f,.64f*weight);
                        last=old;
                    }
                }
                var outward=Vector3.TransformNormal(Vector3.UnitX*sign,spine);
                for(int j=1;j<path.Count-1;j++)path[j]+=outward*(weight*.22f*j*(6-j));
            }
            if(link.Rig.Bull)Grip.FairBullRein(path,1,sign,link.Rig.Polled);
            SoftenCorners(path);
            var across=Vector3.UnitX;
            for(int j=0;j+1<path.Count;j++)into[n++]=Strip(path[j],path[j+1],ref across,width);
        }
        var mid=(left+right)*.5f+Vector3.TransformNormal(new Vector3(0,.13f,-.085f)*width,spine);
        var up=Vector3.UnitY;
        into[n++]=Strip(left,mid,ref up,width);
        into[n]=Strip(mid,right,ref up,width);
    }

    // A guide can double back over its neighbour in an extreme pose.
    // Only round sharp corners, preserving the eyelets and the grip.
    static void SoftenCorners(List<Vector3> p)
    {
        for(int pass=0;pass<4;pass++)
        {
            bool changed=false;
            var prev=p[0];
            for(int j=1;j<p.Count-1;j++)
            {
                var here=p[j];
                var a=here-prev;
                var b=p[j+1]-here;
                float dot=Vector3.Dot(a,b);
                float norms=a.LengthSquared()*b.LengthSquared();
                if(dot<=0 || dot*dot<.56f*.56f*norms)
                {
                    float cosine=dot/MathF.Sqrt(Math.Max(1e-12f,norms));
                    float weight=Math.Clamp((.56f-cosine)*.88f,0,.72f);
                    p[j]=Vector3.Lerp(here,(prev+p[j+1])*.5f,weight);
                    changed=true;
                }
                prev=here;
            }
            if(!changed)break;
        }
    }

    internal static Matrix4x4 Strip(Vector3 a,Vector3 b,ref Vector3 across,float width)
    {
        var z=b-a;
        if(z.LengthSquared()<1e-6f)z=.001f*Vector3.UnitZ;
        var dir=Vector3.Normalize(z);
        if(Math.Abs(Vector3.Dot(dir,across))>.998f)across=Math.Abs(dir.Y)<.95f?Vector3.UnitY:Vector3.UnitZ;
        var normal=Vector3.Normalize(Vector3.Cross(dir,across));
        across=Vector3.Cross(normal,dir);
        var x=across*width; var y=normal*width;
        // A tiny overlap masks the seam between consecutive rigid segments.
        a-=dir*.025f*width;
        z+=dir*.05f*width;
        return new(x.X,x.Y,x.Z,0,y.X,y.Y,y.Z,0,z.X,z.Y,z.Z,0,a.X,a.Y,a.Z,1);
    }
}
