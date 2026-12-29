using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using Meitou.Data.Ogre;
using Meitou.Simulation;
using Meitou.Simulation.Movement;

namespace AshenRiders;

// Upper envelope in the neutral mesh's XZ plane. Only the small height grid
// survives loading. Animal age scales the query, never the source vertices.
internal sealed class Surface
{
    const int N=192;
    readonly float[] heights=new float[N*N];
    readonly float x0,z0,step;
    internal Vector2 Dimensions { get; }
    internal float Floor { get; }

    internal Surface(Vector3[] corners)
    {
        if(corners.Length<3 || corners.Length%3!=0) throw new InvalidDataException("Empty mesh");
        Vector3 min=corners[0],max=min;
        foreach(var v in corners){min=Vector3.Min(min,v);max=Vector3.Max(max,v);}
        Dimensions=new(max.X-min.X,max.Y-min.Y);
        step=Math.Max(max.X-min.X,max.Z-min.Z)/(N-1);
        if(!float.IsFinite(step) || step<=0) throw new InvalidDataException("Invalid dimensions");
        x0=min.X; z0=min.Z;
        Floor=min.Y;
        Array.Fill(heights,float.NegativeInfinity);
        for(int i=0;i<corners.Length;i+=3) Add(corners[i],corners[i+1],corners[i+2]);
    }

    Vector3 Grid(Vector3 v)=>new((v.X-x0)/step,v.Y,(v.Z-z0)/step);

    void Add(Vector3 p,Vector3 q,Vector3 r)
    {
        var a=Grid(p);var b=Grid(q);var c=Grid(r);
        var lo=Vector3.Min(a,Vector3.Min(b,c));
        var hi=Vector3.Max(a,Vector3.Max(b,c));
        b-=a;c-=a;
        float det=b.X*c.Z-b.Z*c.X;
        if(Math.Abs(det)<1e-7f)return;
        for(int z=Math.Max(0,(int)MathF.Ceiling(lo.Z));z<N && z<=hi.Z;z++)
        for(int x=Math.Max(0,(int)MathF.Ceiling(lo.X));x<N && x<=hi.X;x++)
        {
            float u=((x-a.X)*c.Z-(z-a.Z)*c.X)/det;
            float v=((z-a.Z)*b.X-(x-a.X)*b.Z)/det;
            if(u<-.0001f || v<-.0001f || u+v>1.0001f) continue;
            int k=z*N+x;
            heights[k]=Math.Max(heights[k],a.Y+u*b.Y+v*c.Y);
        }
    }

    internal float At(float x,float z)
    {
        int i=(int)MathF.Round((x-x0)/step),j=(int)MathF.Round((z-z0)/step);
        return (uint)i<N && (uint)j<N?heights[j*N+i]:float.NegativeInfinity;
    }

    internal float TorsoWidth(float x,float z,float top,float fallback)
    {
        float cut=top-Math.Clamp(fallback*.75f,1f,5f);
        if(At(x,z)<cut)return fallback;
        float Half(int sign)
        {
            float d=step;
            while(d<10 && At(x+sign*d,z)>=cut)d+=step;
            return d;
        }
        return (Half(1)+Half(-1))*.5f;
    }

    // Measure only the continuous trunk under the rider. The centre of the
    // entire mesh can be skewed by the head, horns or tail.
    internal float BackCentre(float z,float halfWidth)
    {
        int mid=(int)MathF.Round(-x0/step);
        if(mid<=0 || mid>=N-1 || !(halfWidth>0))return 0;
        Span<float> centres=stackalloc float[15];
        int count=0;
        for(int k=-2;k<=2;k++)
        {
            int row=(int)MathF.Round((z+k*.09f*halfWidth-z0)/step);
            if((uint)row>=N)continue;
            int start=row*N;
            float peak=heights[start+mid];
            if(!float.IsFinite(peak))continue;
            for(int level=1;level<=3;level++)
            {
                float cut=peak-level*.18f*halfWidth;
                int left=mid,right=mid;
                while(left>0 && heights[start+left-1]>=cut)left--;
                while(right<N-1 && heights[start+right+1]>=cut)right++;
                if(left==0 || right==N-1 || right-left<4)continue;
                float centre=x0+(left+right)*.5f*step;
                if(MathF.Abs(centre)<halfWidth*.3f)centres[count++]=centre;
            }
        }
        if(count<5)return 0;
        centres=centres[..count];
        centres.Sort();
        return centres[count/2];
    }
}

// One cache per world. Avoid retaining meshes or live animals in UI snapshots.
internal sealed class Surfaces(Action<string> log)
{
    readonly Dictionary<string,Surface> maps=new(StringComparer.Ordinal);

    internal Surface Get(World w,string name)
    {
        if(string.IsNullOrEmpty(name))return null;
        if(maps.TryGetValue(name,out var known))return known;
        Surface result=null;
        try
        {
            var file=w.SystemOf<AnimationSystem>().Rigs.FindMesh(name);
            if(File.Exists(file))
            {
                using var mesh=OgreMeshReader.ReadFile(file);
                result=new Surface(mesh.TriangleCorners());
            }
        }
        catch(Exception e) when(e is not OutOfMemoryException)
        {
            log($"AR skipped seat mesh {name}: {e.Message}");
        }
        return maps[name]=result;
    }
}
