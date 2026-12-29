using System;
using System.Numerics;
using Meitou.Data.Characters;
using Meitou.Modding;
using Meitou.Simulation;

namespace AshenRiders;

public sealed partial class Entry
{
    public bool NeedsRepose(long key,CharacterId? character)=>
        character is {} id && (Current.Mounted.Contains(id) || Current.Bridles.ContainsKey(id));

    public void ModifyPalette(in PoseModifierContext context,Span<Matrix4x4> palette)
    {
        if(context.IsPortrait || context.Character is not {} id || !Current.Bridles.TryGetValue(id,out var link)) return;
        if(context.IsRagdoll)
        {
            if(!link.Rig.Mechanical) BridleVisual.Stow(link,context.Rig,palette,context.World);
            return;
        }
        BridleVisual.Animate(link,context.Rig,palette,context.World);
    }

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
        if(!seat.Combat && Current.Grips.TryGetValue(id,out var link))
        {
            Grip.Solve(pose,link.Rig.Mechanical,polled:link.Rig.Polled);
            link.Capture(pose);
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
        Leg(pose,left,lk,lf,side,forward,span,seat.Legs.Left,"Bip01 L Toe0",seat,1);
        Leg(pose,right,rk,rf,-side,forward,span,seat.Legs.Right,"Bip01 R Toe0",seat,-1);
        if(!seat.Combat && !Current.Grips.ContainsKey(id) && seat.Legs.Left.Style!=RidingStyle.Astride)
        {
            ClearThigh(pose,left,lk,"Bip01 L UpperArm","Bip01 L Forearm","Bip01 L Hand");
            ClearThigh(pose,right,rk,"Bip01 R UpperArm","Bip01 R Forearm","Bip01 R Hand");
        }
    }

    // The chair clip can leave a wrist below the thigh even after lowering
    // the knee. Keep the elbow on its animated side and preserve both lengths.
    static void ClearThigh(PosedSkeleton pose,int hip,int knee,string arm,string forearm,string hand)
    {
        if(pose.Bone(arm) is not int a || pose.Bone(forearm) is not int e ||
           pose.Bone(hand) is not int h)return;
        var thigh=pose.Position(knee)-pose.Position(hip);
        var target=pose.Position(hip)+thigh*.57f+Vector3.UnitY*(thigh.Length()*.26f);
        var wrist=pose.Position(h);
        if(wrist.Y>=target.Y)return;
        var shoulder=pose.Position(a);
        var elbow=pose.Position(e);
        var reach=target-shoulder;
        float distance=reach.Length(),upper=Vector3.Distance(shoulder,elbow),lower=Vector3.Distance(elbow,wrist);
        if(Math.Min(distance,Math.Min(upper,lower))<.01f)return;
        var axis=reach/distance;
        var pole=elbow-shoulder;
        pole-=axis*Vector3.Dot(pole,axis);
        if(pole.LengthSquared()<.0001f)return;
        float d=Math.Clamp(distance,Math.Abs(upper-lower)+.001f,upper+lower-.001f);
        float along=(d*d+upper*upper-lower*lower)/(2*d);
        var bend=axis*along+Vector3.Normalize(pole)*MathF.Sqrt(Math.Max(0,upper*upper-along*along));
        var lift=Align(elbow-shoulder,bend);
        var fold=Align(Vector3.Transform(wrist-elbow,lift),axis*d-bend);
        pose.Turn(a,lift);
        pose.Turn(e,fold);
        pose.Turn(h,Quaternion.Conjugate(fold*lift));
    }

    static void Leg(PosedSkeleton pose,int hip,int knee,int foot,Vector3 outwards,Vector3 forward,float span,LegAngles angles,string toe,MountedPose seat,int sign)
    {
        var thigh=pose.Position(knee)-pose.Position(hip);
        var shin=pose.Position(foot)-pose.Position(knee);
        if(!(thigh.LengthSquared()>.0001f && shin.LengthSquared()>.0001f))return;
        // The hip sets the leg plane. The knee only flexes about its normal.
        // On wide backs cap hip abduction instead of reaching across the packs.
        if(angles==default)angles=LegAngles.Original(span,thigh.Length());
        var (wanted,lowerGoal)=angles.Directions(outwards,forward);
        var support=sign>0 ? seat.Irons.Left : seat.Irons.Right;
        bool iron=support!=default;
        if(iron)
        {
            // Keep the seat fixed even during torso turns. Re-solve only
            // the hinge angle if the animated hip has moved from its rest pose.
            float a=thigh.Length(),b=shin.Length();
            var reach=seat.Pelvis+support.Ankle-pose.Position(hip);
            float d=Math.Clamp(reach.Length(),Math.Abs(a-b)+.001f,a+b-.001f);
            var aim=Vector3.Normalize(reach);
            var pole=seat.Pelvis+support.Knee-pose.Position(hip);
            pole-=aim*Vector3.Dot(aim,pole);
            if(pole.LengthSquared()<1e-6f)return;
            float k=(a*a-b*b+d*d)/(2*d);
            var joint=aim*k+Vector3.Normalize(pole)*MathF.Sqrt(Math.Max(0,a*a-k*k));
            wanted=joint/a;
            lowerGoal=(aim*d-joint)/b;
        }
        var axis=Vector3.Normalize(Vector3.Cross(wanted,lowerGoal));
        var upper=Align(thigh,wanted);
        var normal=Vector3.Transform(Vector3.Cross(thigh,shin),upper);
        if(normal.LengthSquared()>.0001f)
        {
            normal=Vector3.Normalize(normal);
            float roll=MathF.Atan2(Vector3.Dot(Vector3.Cross(normal,axis),wanted),Vector3.Dot(normal,axis));
            upper=Quaternion.CreateFromAxisAngle(wanted,roll)*upper;
        }
        var bent=Vector3.Normalize(Vector3.Transform(shin,upper));
        var bend=MathF.Atan2(Vector3.Dot(Vector3.Cross(bent,lowerGoal),axis),Vector3.Dot(bent,lowerGoal));
        var lower=Quaternion.CreateFromAxisAngle(axis,bend);
        pose.Turn(hip,upper);
        pose.Turn(knee,lower);
        var ankle=Quaternion.Conjugate(lower*upper);
        if(iron)
        {
            pose.Turn(foot,ankle);
            if(pose.Bone(toe) is int end)
            {
                var axisToe=pose.Position(end)-pose.Position(foot);
                if(axisToe.LengthSquared()>.0001f)
                    pose.Turn(foot,Align(axisToe,support.Toe));
            }
            return;
        }
        if(angles.Style==RidingStyle.Extended)
            ankle=Quaternion.CreateFromAxisAngle(Vector3.Cross(forward,Vector3.UnitY),.85f)*ankle;
        var toeOut=Quaternion.CreateFromAxisAngle(Vector3.Cross(forward,outwards),angles.Turn-MathF.Atan(.30f));
        pose.Turn(foot,toeOut*ankle);
        if(angles.Style is RidingStyle.Tucked or RidingStyle.Compact)
        {
            var direction=pose.Bone(toe) is int tip?pose.Position(tip)-pose.Position(foot):forward;
            if(direction.LengthSquared()>.0001f)
                pose.Turn(foot,Align(direction,angles.Style==RidingStyle.Compact
                    ? forward+outwards*.15f-Vector3.UnitY*.39f
                    : LegAngles.ToeDirection(outwards,forward)));
        }
    }

    static Quaternion Align(Vector3 from,Vector3 to)
    {
        from=Vector3.Normalize(from);
        to=Vector3.Normalize(to);
        var delta=new Quaternion(Vector3.Cross(from,to),1+Vector3.Dot(from,to));
        if(delta.LengthSquared()>.00001f) return Quaternion.Normalize(delta);
        var other=Math.Abs(from.Y)<.9f?Vector3.UnitY:Vector3.UnitZ;
        return Quaternion.CreateFromAxisAngle(Vector3.Normalize(Vector3.Cross(from,other)),MathF.PI);
    }

}
