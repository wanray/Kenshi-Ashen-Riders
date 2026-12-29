using System;
using System.Collections.Generic;
using System.Numerics;
using Meitou.Data.Characters;
using Meitou.Modding;
using Meitou.Simulation;

namespace AshenRiders;

// Shared by the render callback and the offline pose exporter.
public static class Grip
{
    // Bip01 has a rigid hand mesh. X follows the fingers, Z points
    // out through the back of the hand. The leather sits below the palm.
    public static Vector3 Palm(PosedSkeleton pose,int hand,int elbow)
    {
        var wrist=pose.Position(hand);
        float size=Vector3.Distance(wrist,pose.Position(elbow))/3.46f;
        return wrist+Vector3.Transform(new Vector3(1.06f,0,-.49f)*size,pose.Rotation(hand));
    }

    // Both halves share the same centre cross-section. The slight bow
    // runs back towards the rider and up, between the closed palms.
    public static Vector3 Bridge(Vector3 left,Vector3 right,Vector3 vertex,int half)
    {
        var span=right-left;
        if(span.LengthSquared()<1e-6f)throw new ArgumentException("Overlapping grips.");
        var axis=Vector3.Normalize(span);
        var normal=Vector3.Normalize(Vector3.Cross(axis,Math.Abs(axis.Y)<.95f?Vector3.UnitY:Vector3.UnitZ));
        var up=Vector3.Cross(normal,axis);
        float t=(half+vertex.Z)*.5f;
        float rise=Math.Min(.135f,span.Length()*.05f)*(1-Math.Abs(2*t-1));
        return left+span*t+up*(vertex.X+rise)+normal*vertex.Y-Vector3.UnitZ*rise*.65f;
    }

    // Let the leather leave the shoulder in a smooth arc. Keep the two
    // endpoints and the first cheek guide fixed, including for short riders.
    public static void FairBullRein(List<Vector3> nodes,float scale,int sign,bool polled)
    {
        if(nodes.Count!=6)throw new ArgumentException("Expected five bull rein spans.");
        if(polled)nodes[2]+=new Vector3(.20f*sign,.78f,0)*scale;
        for(int pass=0;pass<2;pass++)
        {
            var a=nodes[2]; var b=nodes[3]; var c=nodes[4];
            nodes[2]=a*.8f+.1f*(nodes[1]+b);
            nodes[3]=b*.46f+.27f*(a+c);
            nodes[4]=c*.5f+.25f*(b+nodes[5]);
        }
        // The last fairing point only shapes the approach to the wrist.
        // Reuse that span for half of the continuous hand-to-hand return.
        nodes.RemoveAt(4);
    }

    public static void Solve(PosedSkeleton pose,bool joystick,bool occupied=false,bool polled=false)
    {
        if(occupied || pose.Bone("Bip01 Pelvis") is not int hip)return;
        void Side(string side,int sign)
        {
            if(pose.Bone("Bip01 "+side+" UpperArm") is not int a ||
               pose.Bone("Bip01 "+side+" Forearm") is not int e ||
               pose.Bone("Bip01 "+side+" Hand") is not int h)return;
            var u=pose.Position(e)-pose.Position(a);
            var v=pose.Position(h)-pose.Position(e);
            float l=u.Length(), r=v.Length();
            if(Math.Min(l,r)<.01f)return;
            float size=(l+r)/6.5f;
            // The crest of the hornless bull extends back under the fingers.
            var target=pose.Position(hip)+new Vector3(sign*(joystick?1.50f:1.38f),
                polled?3.36f:joystick?2.99f:2.64f,polled?3.35f:joystick?3.29f:3.98f)*size;
            var aim=target-pose.Position(a);
            if(aim.LengthSquared()<1e-6f)return;
            var direction=Vector3.Normalize(aim);
            float d=Math.Clamp(aim.Length(),Math.Abs(l-r)+.001f,l+r-.01f);
            var pole=new Vector3(.38f*sign,-1,-.38f);
            pole-=direction*Vector3.Dot(pole,direction);
            if(pole.LengthSquared()<1e-6f)return;
            float along=(d*d+l*l-r*r)/(2*d);
            var arm=direction*along+Vector3.Normalize(pole)*MathF.Sqrt(Math.Max(0,l*l-along*along));
            var lift=Align(u,arm);
            var fold=Align(Vector3.Transform(v,lift),direction*d-arm);
            pose.Turn(a,lift);
            pose.Turn(e,fold);
            // Both thumbs point inwards. Remove the asymmetric wrist twist
            // inherited from the game's sitting animation.
            var x=Vector3.Normalize(new Vector3(-.18f*sign,joystick?-.36f:-.22f,1));
            var y=Vector3.Normalize(Vector3.Cross(joystick?Vector3.UnitX:Vector3.UnitY,x));
            var z=Vector3.Cross(x,y);
            var basis=new Matrix4x4(x.X,x.Y,x.Z,0,y.X,y.Y,y.Z,0,z.X,z.Y,z.Z,0,0,0,0,1);
            pose.Turn(h,Quaternion.CreateFromRotationMatrix(basis)*Quaternion.Inverse(pose.Rotation(h)));
        }
        Side("L",1);
        if(!joystick)Side("R",-1);
    }

    static Quaternion Align(Vector3 a,Vector3 b)
    {
        a=Vector3.Normalize(a);b=Vector3.Normalize(b);
        var q=new Quaternion(Vector3.Cross(a,b),1+Vector3.Dot(a,b));
        if(q.LengthSquared()>1e-7f)return Quaternion.Normalize(q);
        var axis=Vector3.Cross(a,Math.Abs(a.Y)<.95f?Vector3.UnitY:Vector3.UnitX);
        return Quaternion.CreateFromAxisAngle(Vector3.Normalize(axis),MathF.PI);
    }
}
