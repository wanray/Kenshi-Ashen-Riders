using System;
using System.Linq;
using System.Numerics;
using Meitou.Data.Characters;
using Meitou.Simulation;
using Meitou.Simulation.Movement;

namespace AshenRiders;

internal static class Anchor
{
    // Neutral mesh dimensions in model space. Body and pack share the bull's
    // skeleton. At z=-2.3 their upper surfaces are at y=18.8 and y=22.8.
    internal static bool Bull(CharacterCold c) => c.Race?.StringId=="3985-gamedata.base" ||
        c.Appearance?.BodyMesh?.EndsWith("bull.mesh",StringComparison.OrdinalIgnoreCase)==true ||
        c.Appearance?.BodyMesh?.EndsWith("bull_nohorns.mesh",StringComparison.OrdinalIgnoreCase)==true;

    internal static float Width(CharacterCold c,bool pack)
    {
        float half=Bull(c)?(pack?7.3f:5.9f):Math.Max(1f,(c.Race?.HullX??0)*.5f);
        return (half+(pack && !Bull(c)?.8f:0))*Math.Max(.1f,c.Animal.Scale(c.Age));
    }

    // Calibrate in the animal's neutral pose. Meitou then resolves the same
    // bone against the animated skeleton for every rendered frame.
    public static DrawAnchor? Fit(World w,CharacterId animal,CharacterCold beast,CharacterCold rider,out MountedPose pose)
    {
        pose=default;
        var rigs=w.SystemOf<AnimationSystem>()?.Rigs;
        if(rigs==null || beast.Appearance==null || rider.Appearance==null) return null;
        var body=rigs.For(beast.Appearance);
        var person=rigs.For(rider.Appearance);
        if(body?.Rig==null || person?.Rig==null) return null;
        bool bull=Bull(beast),pack=beast.Inventory?.Backpack!=null;
        float centre=bull?-2.3f:0;
        var bone=body.Rig.ByHandle.Where(b=>b!=null && b.Name.Contains("spine",StringComparison.OrdinalIgnoreCase))
            .OrderBy(b=>Math.Abs(body.Rig.BindPosition[b.Handle].Z-centre)).FirstOrDefault();
        if(bone==null) return null;
        int index=bone.Handle;
        var (spine,orientation)=Rest(body,body.Idle,index);
        var hip=person.Rig.Handle("Bip01 Pelvis") ?? person.Rig.Handle("Bip01");
        if(!hip.HasValue) return null;
        var (pelvis,_)=Rest(person,"sitting chair",hip.Value);
        float scale=MathF.Max(.1f,beast.Animal.Scale(beast.Age));
        float top=bull?(pack?22.8f:18.85f):spine.Y+Math.Clamp(spine.Y*.20f,.75f,5f)+(pack?1.5f:0f);
        float clearance=bull?1.25f:.95f;
        var seat=new Vector3(-spine.X,top-spine.Y+clearance/scale,bull?centre-spine.Z:0);
        var relative=seat-(pelvis-Vector3.UnitY*person.GroundOffset)/scale;
        var rotation=Quaternion.Inverse(orientation);
        if(!float.IsFinite(relative.LengthSquared()) || !float.IsFinite(rotation.LengthSquared())) return null;
        pose=new MountedPose(pelvis,top*scale+clearance-body.GroundOffset-pelvis.Y+person.GroundOffset,
            Width(beast,pack),pack,scale);
        return new DrawAnchor(animal,bone.Name,Vector3.Transform(relative,rotation),rotation);
    }

    static (Vector3,Quaternion) Rest(CharacterPoseSetup setup,string clip,int index)
    {
        var rig=setup.Rig;
        var anim=string.IsNullOrEmpty(clip)?null:rig.Clip(clip);
        if(anim==null) return (rig.BindPosition[index],Quaternion.Conjugate(rig.BindRotationInverse[index]));
        var scratch=rig.Rent();
        try
        {
            var def=new LayerDef(anim,new bool[rig.BoneCount],Array.Empty<int>(),clip);
            scratch.PoseDerived(setup.Shape,new[]{new ActiveLayer(def,0,1)},new BonePose(rig.BoneCount),default);
            return (scratch.DerivedPosition[index],scratch.DerivedRotation[index]);
        }
        finally { rig.Return(scratch); }
    }
}
