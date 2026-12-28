using System;
using System.Numerics;

namespace AshenRiders;

// Coordinates relative to the rider's pelvis, in game units. All targets for
// the two legs and the tack come from the same sitting pose.
internal readonly record struct RidingLeg(Vector3 Knee,Vector3 Ankle,Vector3 Toe,Matrix4x4 Iron,Matrix4x4 Strap)
{
    internal static RidingLeg Fit(LegSize leg,int sign,float size,float clearance,SaddleFrame frame)
    {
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

    internal static RidingLeg Hanging(SaddleFrame frame,int sign)
    {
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
