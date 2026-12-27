using System;
using System.Numerics;
using Meitou.Data.Characters;
using Meitou.Modding;
using Meitou.Simulation;

namespace AshenRiders;

public sealed partial class Entry
{
    public bool NeedsRepose(long key,CharacterId? character)=>
        character is {} id && Current.Mounted.Contains(id);

    public void AdjustPose(in PoseModifierContext context,PosedSkeleton pose)
    {
        if(context.IsPortrait || context.IsRagdoll || context.Character is not {} id ||
           !Current.Poses.TryGetValue(id,out var seat)) return;
        if(seat.Combat && seat.Pelvis!=default && pose.Bone("Bip01 Pelvis") is int hip)
        {
            int root=pose.Bone("Bip01")??hip;
            pose.Move(root,seat.Pelvis-pose.Position(hip));
            pose.Turn(hip,Quaternion.CreateFromAxisAngle(Vector3.UnitY,seat.Yaw*.25f));
            if(pose.Bone("Bip01 Spine") is int spine)
                pose.Turn(spine,Quaternion.CreateFromAxisAngle(Vector3.UnitY,seat.Yaw*.35f));
            if(pose.Bone("Bip01 Spine1") is int upper)
            {
                var axis=new Vector3(MathF.Cos(seat.Yaw),0,-MathF.Sin(seat.Yaw));
                pose.Turn(upper,Quaternion.CreateFromAxisAngle(axis,seat.Lean)*
                    Quaternion.CreateFromAxisAngle(Vector3.UnitY,seat.Yaw*.40f));
            }
        }
        if(Settings.Current.Get("Straddle")==0 && !seat.Combat) return;
        if(pose.Bone("Bip01 L Thigh") is not int left || pose.Bone("Bip01 R Thigh") is not int right ||
            pose.Bone("Bip01 L Calf") is not int lk || pose.Bone("Bip01 R Calf") is not int rk ||
            pose.Bone("Bip01 L Foot") is not int lf || pose.Bone("Bip01 R Foot") is not int rf)return;
        var across=pose.Position(left)-pose.Position(right);
        across.Y=0;
        if(!(across.LengthSquared()>.0001f))return;
        var side=seat.Combat ? Vector3.UnitX : Vector3.Normalize(across);
        var forward=Vector3.Cross(side,Vector3.UnitY);
        // Keep the seat anchor and upper-body action. Rotate complete bone
        // chains in model space, then cancel the extra rotation at the ankle.
        float span=Math.Max(0,seat.HalfWidth+.45f-across.Length()*.5f);
        Leg(pose,left,lk,lf,side,forward,span);
        Leg(pose,right,rk,rf,-side,forward,span);
    }

    static void Leg(PosedSkeleton pose,int hip,int knee,int foot,Vector3 outwards,Vector3 forward,float span)
    {
        var thigh=pose.Position(knee)-pose.Position(hip);
        var shin=pose.Position(foot)-pose.Position(knee);
        if(!(thigh.LengthSquared()>.0001f && shin.LengthSquared()>.0001f))return;
        // Use the entire thigh before opening the lower leg on wide mounts.
        // Preserve both bone lengths and flex the knee even for oversized packs.
        float a=thigh.Length(),b=shin.Length();
        float x=Math.Clamp(span/a,.48f,.967f);
        float y=MathF.Sqrt(1-x*x);
        float footX=Math.Clamp((span-a*x)/b,-.1f,.88f);
        var upper=Align(thigh,outwards*x+(forward*.86f-Vector3.UnitY*.51f)*y);
        var lower=Align(Vector3.Transform(shin,upper),outwards*footX-
            (Vector3.UnitY+forward*.12f)*MathF.Sqrt(1-footX*footX));
        pose.Turn(hip,upper);
        pose.Turn(knee,lower);
        pose.Turn(foot,Quaternion.Conjugate(lower*upper));
    }

    static Quaternion Align(Vector3 from,Vector3 to)
    {
        from=Vector3.Normalize(from);
        to=Vector3.Normalize(to);
        var delta=new Quaternion(Vector3.Cross(from,to),1+Vector3.Dot(from,to));
        return delta.LengthSquared()>.00001f?Quaternion.Normalize(delta):Quaternion.Identity;
    }

}
