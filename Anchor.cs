using System;
using System.Linq;
using System.Numerics;
using Meitou.Data.Characters;
using Meitou.Simulation;
using Meitou.Simulation.Movement;

namespace AshenRiders;

internal readonly record struct SeatKey(CharacterAppearance Beast,CharacterAppearance Rider,
    string Bag,float Scale)
{
    internal static SeatKey For(CharacterCold beast,CharacterCold rider)=>
        new(BridleVisual.Base(beast.DrawnAppearance()??beast.Appearance),rider.Appearance,
            beast.Inventory?.Backpack?.Record,Math.Max(.1f,beast.Animal.Scale(beast.Age)));

    internal bool Matches(CharacterCold beast,CharacterCold rider)=>
        ReferenceEquals(Beast,BridleVisual.Base(beast.DrawnAppearance()??beast.Appearance)) &&
        ReferenceEquals(Rider,rider.Appearance) && Bag==beast.Inventory?.Backpack?.Record &&
        Math.Abs(Scale-beast.Animal.Scale(beast.Age))<=.01f;
}

internal static class Anchor
{
    internal static bool Hornless(CharacterCold c)=>
        c.Appearance?.BodyMesh?.EndsWith("bull_nohorns.mesh",StringComparison.OrdinalIgnoreCase)==true;
    // Neutral mesh dimensions in model space. Body and pack share the bull's
    // skeleton. At z=-2.3 their upper surfaces are at y=18.8 and y=22.8.
    internal static bool Bull(CharacterCold c) => c.Race?.StringId=="3985-gamedata.base" ||
        c.Appearance?.BodyMesh?.EndsWith("bull.mesh",StringComparison.OrdinalIgnoreCase)==true ||
        Hornless(c);

    internal static float Width(CharacterCold c,bool pack)
    {
        float half=Bull(c)?(pack?7.3f:5.9f):Math.Max(1f,(c.Race?.HullX??0)*.5f);
        return (half+(pack && !Bull(c)?.8f:0))*Math.Max(.1f,c.Animal.Scale(c.Age));
    }

    // Calibrate in the animal's neutral pose. Meitou then resolves the same
    // bone against the animated skeleton for every rendered frame.
    public static DrawAnchor? Fit(World w,CharacterId animal,CharacterCold beast,CharacterCold rider,
        Surfaces surfaces,SeatKey key,out MountedPose pose)
    {
        pose=default;
        var rigs=w.SystemOf<AnimationSystem>()?.Rigs;
        if(rigs==null || beast.Appearance==null || rider.Appearance==null) return null;
        var body=rigs.For(beast.Appearance);
        var person=rigs.For(rider.Appearance);
        if(body?.Rig==null || person?.Rig==null) return null;
        bool bull=Bull(beast),saddled=Saddle.Worn(beast);
        // Skeleton Rebirth fills backpack_attach with an internal Cargo
        // Hatch after spawning. Invisible storage cannot support a rider.
        bool pack=saddled || (key.Bag!=null && !Saddle.IsSaddle(key.Bag) &&
            key.Beast.Parts.Any(p=>p.Record?.StringId==key.Bag && !string.IsNullOrWhiteSpace(p.Mesh)));
        var frame=saddled?SaddleFrame.For(beast,key.Beast,body,surfaces,w):null;
        bool saddle=frame.HasValue;
        // The garru's hump is centred over Spine1 (bind z=-2.83, y=18.93).
        // Spine2 at z=+1.71 is already five units down the front slope.
        bool garru=!bull && key.Beast.BodyMesh?.EndsWith("pack_beast.mesh",StringComparison.OrdinalIgnoreCase)==true;
        // Load-bearing surfaces away from the origin. Bind to the bone
        // carrying the contacts.
        var (station,fixedBone)=pack ? (0f,null) : beast.Race?.StringId switch
        {
            "42068-small_changes_otto.mod"=>(SaddleFrame.CageStation,SaddleFrame.CageBone),
            "3987-gamedata.base"=>(-4f,"Bip01 Spine1"),
            "56112-Newwworld.mod"=>(-11f,"Bip01 Spine"),
            // The Crimper stands up to run. The thorax rotates through
            // 66 degrees, while the cranial shield stays under the rider.
            "65260-Newwworld.mod"=>(14.45f,"Bip01 Head"),
            "3966-gamedata.base"=>(0f,"Bip01 Spine"),
            "42070-small_changes_otto.mod" or "48689-rebirth.mod"=>(0f,"Bip01 Spine"),
            "5025066-Reactive World.mod"=>(-1.42f,"Bip01 Spine"),
            "56089-Newwworld.mod" or "70-Minor Faction Overhaul - Crab Raiders.mod" or
                "71-Minor Faction Overhaul - Crab Raiders.mod" or "69-Minor Faction Overhaul - Crab Raiders.mod" or
                "843-BehindEnemyLines.mod"=>(1.6f,"Bip01 Spine"),
            _=>(0f,null)
        };
        if(fixedBone!=null && !body.Rig.Handle(fixedBone).HasValue)fixedBone=null;
        float centre=frame?.Seat.Z??(bull?-2.3f:garru?-2.7f:station);
        string preferred=frame?.Bone??fixedBone;
        var bone=body.Rig.ByHandle.Where(b=>b!=null && (b.Name==preferred || b.Name.Contains("spine",StringComparison.OrdinalIgnoreCase)))
            .OrderBy(b=>b.Name==preferred?-1:Math.Abs(body.Rig.BindPosition[b.Handle].Z-centre)).FirstOrDefault();
        if(bone==null) return null;
        int index=bone.Handle;
        // The saddle and the garru's crest are measured in bind space.
        var (spine,orientation)=Rest(body,saddle || garru || fixedBone!=null?null:body.Idle,index);
        var hip=person.Rig.Handle("Bip01 Pelvis") ?? person.Rig.Handle("Bip01");
        if(!hip.HasValue) return null;
        var (pelvis,left,right)=LegSize.Measure(person,hip.Value);
        float scale=key.Scale;
        float top=bull?(pack?22.8f:18.85f):spine.Y+Math.Clamp(spine.Y*.20f,.75f,5f)+(pack?1.5f:0f);
        float clearance=bull?1.25f:.95f;
        var skin=saddle?null:surfaces.Get(w,key.Beast.BodyMesh);
        Surface armour=null,bag=null;
        var plate=beast.Inventory?.Items.Find(i=>i.Section=="armour")?.Record;
        foreach(var part in key.Beast.Parts)
        {
            if(plate!=null && part.Record?.StringId==plate) armour=surfaces.Get(w,part.Mesh);
            if(!saddle && pack && part.Record?.StringId==key.Bag) bag=surfaces.Get(w,part.Mesh);
        }
        bool dog=key.Beast.BodyMesh?.EndsWith("dog.mesh",StringComparison.OrdinalIgnoreCase)==true;
        if((!dog || saddle) && left.Valid && right.Valid)
            clearance=Math.Clamp((left.Thigh+right.Thigh)*.123f,.7f,1.55f);
        float z=bull || garru || fixedBone!=null?centre:spine.Z;
        // The stock luggage leaves the crest open between z=-3.8 and +0.9.
        // Keep room for the rider's hips ahead of the rear bundle, without
        // sliding onto the steep part of the neck on smaller animals.
        if(garru && pack && !saddle)z=Math.Clamp(-3.65f+1.25f*clearance/scale,centre,-1.85f);
        float width=garru?3.6f*scale:Width(beast,pack);
        // A pack has its own support point. On a bare back align the pelvis
        // and the collision samples to the same centre of the rib cage.
        float x=fixedBone=="Bip01 Head"?-.22f:garru?(skin?.BackCentre(z,width/scale)??-.46f):
            pack || dog || fixedBone!=null || skin==null?0:skin.BackCentre(z,Width(beast,false)/scale);
        float back=skin?.At(x,z)??float.NegativeInfinity;
        if(garru && !float.IsFinite(back))back=27.5f;
        // Keep calibrated seat heights for the stock bull and the dog's
        // low saddle. Custom backs can use the actual supporting surface.
        if(!dog && float.IsFinite(back) && back>0)
        {
            if(!bull || (!pack && Hornless(beast)))top=back+(pack && !garru?1.5f:0);
            top=Math.Max(top,back);
            if(armour!=null)top=Math.Max(top,armour.At(x,z));
            if(bag!=null)top=Math.Max(top,bag.At(x,z));
        }
        var origin=new Vector3(x*scale,top*scale+clearance,z*scale);
        bool low=!pack && beast.Race?.StringId is "3992-gamedata.base" or "50641-rebirth.mod";
        bool slim=!pack && beast.Race?.StringId is
            "43870-rebirth.mod" or "1535099-Grievewraiths.mod" or "1535109-Grievewraiths.mod";
        bool machine=beast.Race?.StringId is "42070-small_changes_otto.mod" or "48689-rebirth.mod"
            or "5025066-Reactive World.mod" or "56112-Newwworld.mod" or "65260-Newwworld.mod";
        var legs=LegFit.Solve(skin,armour??(garru?bag:null),origin,scale,left,right,width,
            fixedBone!=null,slim,machine,low);
        // On wide bulls the hump can force short legs up. Try the flatter
        // part of the back just behind the usual seat, on the same spine bone.
        if(bull && !pack && skin!=null && legs.Left.Style!=RidingStyle.Astride)
        {
            float rear=z-1.4f;
            float middle=skin.BackCentre(rear,width/scale);
            float support=skin.At(middle,rear);
            if(armour!=null)support=Math.Max(support,armour.At(middle,rear));
            if(Math.Abs(support-top)<.8f)
            {
                var alt=new Vector3(middle*scale,Math.Max(top,support)*scale+clearance,rear*scale);
                var fit=LegFit.Solve(skin,armour,alt,scale,left,right,width);
                if(fit.After<=Math.Max(.12f,legs.After) && fit.Left.Style==RidingStyle.Tucked &&
                   (legs.Left.Style!=RidingStyle.Tucked || fit.Left.Pitch<legs.Left.Pitch || fit.After<legs.After))
                {
                    x=middle;
                    z=rear;
                    top=Math.Max(top,support);
                    legs=fit;
                }
            }
        }
        Stirrups irons=default;
        if(saddle)
        {
            // The saddle mesh is rigid at the seat. Rest the pelvis on the
            // cushion, independently of the higher cantle and luggage.
            var mount=frame.Value;
            x=mount.Seat.X;
            z=mount.Seat.Z;
            width=7.3f*mount.Breadth*scale;
            top=mount.Seat.Y;
            if(left.Valid && right.Valid)
            {
                float forward=mount.Crab?Math.Max(RidingLeg.ShellOffset(left),RidingLeg.ShellOffset(right)):0;
                z+=forward/scale;
                clearance+=.24f*forward;
                irons=new(RidingLeg.Fit(left,1,scale,clearance,mount,forward),RidingLeg.Fit(right,-1,scale,clearance,mount,forward));
            }
        }
        Saddle.Fit(beast,key.Beast,irons,frame);
        // The skin under the pelvis on both swamp lizard variants follows
        // Spine. Spine1 nods with the neck by over 30 degrees on a walk.
        if(!pack && beast.Race?.StringId is ("42071-small_changes_otto.mod" or "44910-rebirth.mod")
            && body.Rig.Handle("Bip01 Spine") is int supportIndex)
        {
            bone=body.Rig.ByHandle[supportIndex];
            (spine,orientation)=Rest(body,null,supportIndex);
        }
        var seat=new Vector3(x-spine.X,top-spine.Y+clearance/scale,z-spine.Z);
        var relative=seat-(pelvis-Vector3.UnitY*person.GroundOffset)/scale;
        var rotation=Quaternion.Inverse(orientation);
        if(!float.IsFinite(relative.LengthSquared()) || !float.IsFinite(rotation.LengthSquared())) return null;
        pose=new MountedPose(pelvis,top*scale+clearance-body.GroundOffset-pelvis.Y+person.GroundOffset,
            width,pack,scale,Legs:legs,Irons:irons,Ground:person.GroundOffset);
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
