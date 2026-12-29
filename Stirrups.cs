using System;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using Meitou.Data.Ogre;
using Meitou.Simulation;
using Meitou.Simulation.Movement;

namespace AshenRiders;

// Both saddles share the same blanket and tread geometry. Keep only the
// neutral triangles, once per world, and resolve contact when fitting tack.
internal sealed class CrabPad
{
    static readonly ConditionalWeakTable<World,CrabPad> pads=new();
    internal static CrabPad For(World world)=>pads.GetValue(world,w=>new CrabPad(w));
    readonly Vector3[] pad,edge;

    CrabPad(World w)
    {
        var rigs=w.SystemOf<AnimationSystem>().Rigs;
        Vector3[] Read(string part)
        {
            using var mesh=OgreMeshReader.ReadFile(rigs.FindMesh(@".\mods\AshenRiders\saddles\"+part+".mesh"));
            return mesh.TriangleCorners().ToArray();
        }
        pad=Read("crab_base");
        edge=Read("iron").Where(v=>v.Y<-.1f).Distinct().ToArray();
    }

    // Measure the highest support under any bottom corner, in pad space.
    // The inside edge of a horizontal tread rests on the sloping blanket.
    internal float Contact(Matrix4x4 tread)
    {
        float rise=float.NegativeInfinity;
        foreach(var corner in edge)
        {
            var p=Vector3.Transform(corner,tread);
            for(int i=0;i<pad.Length;i+=3)
            {
                var a=pad[i];var b=pad[i+1]-a;var c=pad[i+2]-a;
                float det=b.X*c.Z-b.Z*c.X;
                if(Math.Abs(det)<1e-6f)continue;
                float x=p.X-a.X,z=p.Z-a.Z;
                float u=(x*c.Z-z*c.X)/det,v=(b.X*z-b.Z*x)/det;
                if(u>=0 && v>=0 && u+v<=1)rise=Math.Max(rise,a.Y+b.Y*u+c.Y*v-p.Y);
            }
        }
        return rise;
    }
}

// Coordinates relative to the rider's pelvis, in game units. All targets for
// the two legs and the tack come from the same sitting pose.
internal readonly record struct RidingLeg(Vector3 Knee,Vector3 Ankle,Vector3 Toe,Matrix4x4 Iron,Matrix4x4 Strap)
{
    internal static RidingLeg Fit(LegSize leg,int sign,float size,float clearance,SaddleFrame frame,float forward)
    {
        if(frame.Crab)return OnShell(frame,sign,size,leg,clearance,forward);
        float a=leg.Thigh,b=leg.Shin,length=a+b;
        // Put the knee forward and out, then fold the shin back. Preserve
        // both lengths even for very short legs on a mature bull.
        // The garru has a narrow crest above wide ribs. Fit the knee at
        // the crest and let the shin follow the slope down to the tread.
        float reach=frame.Garru ? Math.Clamp(5.12f*size,4.62f,5.72f) : 6.42f*frame.Breadth*size;
        float span=Math.Clamp(reach-sign*(leg.Hip.X+.03f*size),.24f*length,.71f*length);
        float thighOut=frame.Garru ? Math.Min(span*.54f,a*.44f) : Math.Min(span*.69f,a*.755f);
        float shinOut=Math.Min(span-thighOut,b*(frame.Garru?.48f:.67f));
        float upper=MathF.Sqrt(a*a-thighOut*thighOut);
        float lower=MathF.Sqrt(b*b-shinOut*shinOut);
        float bend=frame.Garru ? .75f : Math.Clamp(.69f+.2f*(span/length-.45f),.61f,.78f);
        var knee=leg.Hip+new Vector3(sign*thighOut,-upper*MathF.Cos(bend),upper*MathF.Sin(bend));
        // Place the heel forward of the broadest rib while retaining a
        // backwards knee bend. The stirrup follows the resulting sole.
        float heel=frame.Garru ? 1.47f*size : -length*.086f;
        float sweep=Math.Clamp((knee.Z-heel)/lower,.38f,.71f);
        var ankle=knee+new Vector3(sign*shinOut,-lower*MathF.Sqrt(1-sweep*sweep),-lower*sweep);
        // The Foot -> Toe0 bone already slopes down in a flat boot. Rotate
        // the sole by a further fraction of the shin sweep, not to world level.
        float pitch=Math.Clamp(MathF.Asin(sweep)*.73f,.29f,.56f);
        float yaw=sign*.10f;
        var turn=Matrix4x4.CreateRotationX(pitch)*Matrix4x4.CreateRotationY(yaw);
        var toe=Vector3.TransformNormal(Vector3.Normalize(new Vector3(0,-.36f,1)),turn);
        float foot=leg.Toe>.01f?Math.Clamp(leg.Toe,length*.11f,length*.205f):length*.15f;
        var sole=ankle+Vector3.TransformNormal(new Vector3(0,-length*.111f,foot*.72f),turn);
        // Convert from rider space to neutral mount space exactly once. The
        // mount scales all of its parts when the scene is drawn.
        var bar=frame.Seat+(sole+Vector3.UnitY*clearance)/size;
        float metal=frame.Split?Math.Clamp(foot/1.52f,.9f,1.24f)/size:Math.Clamp(foot/(size*1.52f),.94f,1.22f);
        var iron=Matrix4x4.CreateScale(metal)*Matrix4x4.CreateRotationX(pitch*.32f)*
            Matrix4x4.CreateRotationY(yaw)*Matrix4x4.CreateTranslation(bar);
        var eye=Vector3.Transform(new Vector3(0,2.095f,0),iron);
        var top=frame.Strap(sign);
        return new(knee,ankle,toe,iron,Leather(top,eye));
    }

    // Let short thighs pass over the pommel, not through the knee rolls.
    internal static float ShellOffset(LegSize leg)=>
        leg.Valid?1.27f*Math.Clamp((7.5f-leg.Thigh-leg.Shin)/1.25f,0,1):0;

    static RidingLeg OnShell(SaddleFrame frame,int sign,float size,LegSize leg=default,float clearance=0,float shift=0)
    {
        float a=leg.Thigh,b=leg.Shin,length=a+b;
        float foot=leg.Toe>.01f?Math.Clamp(leg.Toe,length*.11f,length*.205f):length*.15f;
        float metal=leg.Valid?Math.Clamp(foot/1.52f,.9f,1.24f):1;
        float pitch=.30f,yaw=sign*.10f;
        // Clear the front of the knee roll. Short riders use the narrower
        // contact area directly ahead of the roll.
        float x=Math.Min(5.45f*size+.67f,Math.Max(4.75f,3.8f*size+metal));
        x+=(2.94f-x)*(shift/1.27f);
        float z=Math.Min(4.5f*size,3.62f)+shift*.37f;
        float outward=.36f*a;
        if(leg.Valid)x=Math.Min(x,sign*leg.Hip.X+outward+.77f*b+.09f);
        var iron=Matrix4x4.CreateScale(metal/size)*Matrix4x4.CreateRotationX(pitch*.32f)*
            Matrix4x4.CreateRotationY(yaw);
        iron.Translation=new Vector3(SaddleFrame.Cushion.X+sign*x/size,0,z/size);
        float rise=frame.Pad.Contact(iron);
        iron.M42=float.IsFinite(rise)?rise:-2.3f;
        iron*=frame.Foundation;
        Vector3 knee=default,ankle=default,toe=default;
        if(leg.Valid)
        {
            var turn=Matrix4x4.CreateRotationX(pitch)*Matrix4x4.CreateRotationY(yaw);
            toe=Vector3.TransformNormal(Vector3.Normalize(new Vector3(0,-.36f,1)),turn);
            var sole=Vector3.TransformNormal(new Vector3(0,-length*.111f,foot*.72f),turn);
            ankle=(iron.Translation-frame.Seat)*size-Vector3.UnitY*clearance-sole-Vector3.UnitZ*shift;
            if(shift>0)
            {
                // Lift a tread only if reaching the pad would force the knee
                // down through the raised front edge of the seat.
                float liftTread=Math.Max(0,leg.Hip.Y-.42f*length-ankle.Y);
                ankle.Y+=liftTread;
                iron.M42+=liftTread/size;
            }
            // Fix a modest thigh spread, then intersect the two projected
            // leg circles in the sagittal plane. Longer legs lift the knee.
            var offset=ankle-leg.Hip;
            float lateral=sign*offset.X-outward;
            float upper=MathF.Sqrt(a*a-outward*outward);
            float lower=MathF.Sqrt(Math.Max(0,b*b-lateral*lateral));
            var direction=new Vector2(offset.Y,offset.Z);
            float distance=Math.Max(.001f,direction.Length());
            direction/=distance;
            float reach=Math.Clamp(distance,Math.Abs(upper-lower),upper+lower);
            if(reach!=distance)
            {
                var delta=new Vector3(0,direction.X,direction.Y)*(reach-distance);
                ankle+=delta;
                iron.Translation+=delta/size;
            }
            float along=(upper*upper-lower*lower+reach*reach)/(2*reach);
            float lift=MathF.Sqrt(Math.Max(0,upper*upper-along*along));
            var joint=direction*along+new Vector2(direction.Y,-direction.X)*lift;
            knee=leg.Hip+new Vector3(sign*outward,joint.X,joint.Y);
        }
        var eye=Vector3.Transform(new Vector3(0,2.095f,0),iron);
        return new(knee,ankle,toe,iron,Leather(frame.Strap(sign),eye));
    }

    internal static RidingLeg Hanging(SaddleFrame frame,int sign)
    {
        if(frame.Crab)return OnShell(frame,sign,1/frame.Transform.M11);
        var top=frame.Strap(sign);
        float s=frame.Split?frame.Transform.M11:Math.Clamp(frame.Breadth,.6f,1.2f);
        var bar=frame.Garru
            ? top+new Vector3(sign*(3.25f+.54f*s),-4.45f*s,.88f)
            : top+new Vector3(sign*(frame.Raised?2.12f:.95f),frame.Raised?-7.7f:-4.92f,0)*s;
        var iron=Matrix4x4.CreateScale(s)*Matrix4x4.CreateTranslation(bar);
        return new(default,default,default,iron,Leather(top,bar+Vector3.UnitY*2.095f*s));
    }

    // Local Y runs from 0 to -1. Stretch this axis only. Extend slightly
    // inside both connections to avoid a daylight gap when the strap tilts.
    static Matrix4x4 Leather(Vector3 top,Vector3 eye)
    {
        var up=Vector3.DistanceSquared(top,eye)<1e-6f?Vector3.UnitY:Vector3.Normalize(top-eye);
        var x=Vector3.Cross(up,Vector3.UnitZ);
        if(x.LengthSquared()<1e-5f)x=Vector3.UnitX;
        else x=Vector3.Normalize(x);
        var z=Vector3.Cross(x,up);
        var y=top-eye+up*.13f;
        var p=top+up*.065f;
        return new(x.X,x.Y,x.Z,0,y.X,y.Y,y.Z,0,z.X,z.Y,z.Z,0,p.X,p.Y,p.Z,1);
    }
}

internal readonly record struct Stirrups(RidingLeg Left,RidingLeg Right);
