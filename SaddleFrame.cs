using System;
using System.Linq;
using System.Numerics;
using Meitou.Data.Characters;
using Meitou.Simulation;
using Meitou.Simulation.Movement;

namespace AshenRiders;

// Model space, before the animal's age scale. The seat, stirrup straps
// and pelvis must all use the same transform and the same spine bone.
internal readonly record struct SaddleFrame(string Bone,string Profile,Matrix4x4 Transform,Matrix4x4 Foundation=default,
    string BaseProfile=null,CrabPad Pad=null)
{
    internal static readonly Vector3 Cushion=new(-.22f,20.12f,-2.55f);
    internal const float CageStation=12f;
    internal const string CageBone="Bip01 Spine4";
    internal Vector3 Seat=>Vector3.Transform(Cushion,Transform);
    internal bool Bull=>Profile=="";
    internal bool Garru=>Profile=="garru_";
    internal bool Crab=>BaseProfile=="crab_";
    internal bool Raised=>Profile is "wide_" or "platform_";
    internal bool Split=>Foundation!=default;
    internal float Breadth=>Split?(Raised?.93f:.83f)*Transform.M11:Transform.M11;
    internal Vector3 Strap(int sign)=>Garru
        ? Vector3.Transform(sign>0 ? new Vector3(3.202f,15.885f,-2.55f) :
                                    new Vector3(-3.666f,15.926f,-2.55f),Foundation)
        : Vector3.Transform(
        Raised ? new Vector3(-.22f+3.65f*sign,18.60f,-2.55f) :
        sign>0 ?
        new Vector3(5.446f,14.979f,-2.544f) : new Vector3(-6.09f,15.019f,-2.544f),Transform);

    internal static SaddleFrame? For(CharacterCold beast,CharacterAppearance look,
        CharacterPoseSetup setup,Surfaces maps,World world)
    {
        if(setup?.Rig==null || look==null)return null;
        var rig=setup.Rig;
        // The polled bull's neutral back and belly are both about 1.15 dm
        // lower and centred at X=0. Move the complete rig, including irons.
        if(Anchor.Hornless(beast))return new("Bip01 Spine1","plain_",Matrix4x4.CreateTranslation(.22f,-1.15f,0));
        if(Anchor.Bull(beast))return new("Bip01 Spine1","",Matrix4x4.Identity);
        // Contact centre and dominant skin bone measured on the neutral torso.
        // The pad and girth follow that torso. The raised tree, seat and
        // luggage keep rider dimensions even on an elder leviathan.
        var (pad,y,z0,handle)=beast.Race?.StringId switch
        {
            "3987-gamedata.base"=>("shell_",48f,-4f,"Bip01 Spine1"),
            "56089-Newwworld.mod"=>("crab_",18.65f,1f,"Bip01 Spine"),
            "42068-small_changes_otto.mod"=>("cage_",48.15f,CageStation,CageBone),
            "56112-Newwworld.mod"=>("cleaner_",78.25f,-11f,"Bip01 Spine"),
            "3966-gamedata.base"=>("titan_",133.8f,0f,"Bip01 Spine"),
            _=>(null,0f,0f,null)
        };
        if(pad!=null)
        {
            if(!rig.Handle(handle).HasValue)return null;
            var origin=new Vector3(0,y,z0);
            float s=1f/Math.Max(.1f,beast.Animal.Scale(beast.Age));
            // The crab's fitted shell pad takes the unbraced seat directly.
            // The other four pads meet the feet of the elevated frame.
            bool crab=pad=="crab_";
            var root=new Vector3(Cushion.X,crab?18.79f:11.20f,Cushion.Z);
            return new(handle,crab?"wide_":"platform_",Matrix4x4.CreateScale(s)*Matrix4x4.CreateTranslation(origin-root*s),
                Matrix4x4.CreateTranslation(origin-Vector3.UnitX*Cushion.X),pad,crab?CrabPad.For(world):null);
        }
        var skin=maps.Get(world,look.BodyMesh);
        bool Model(string file)=>look.BodyMesh?.EndsWith(file,StringComparison.OrdinalIgnoreCase)==true;
        // Front is +Z. Position on the crest, clear of the moving neck.
        string profile=Model("pack_beast.mesh")?"garru":Model("Mammal_beak.mesh")?"beak":
            Model("dog.mesh")?"dog":"plain";
        float centre=profile switch{"garru"=>-2.7f,"beak"=>-2f,"dog"=>-1f,_=>0f};
        var bone=rig.ByHandle.Where(b=>b!=null && b.Name.Contains("spine",StringComparison.OrdinalIgnoreCase))
            .OrderBy(b=>Math.Abs(rig.BindPosition[b.Handle].Z-centre)).FirstOrDefault();
        if(bone==null)return null;
        var spine=rig.BindPosition[bone.Handle];
        float z=profile=="plain"?spine.Z:centre;
        float half=Math.Clamp((beast.Race?.HullX??8f)*.5f,1.3f,9f);
        float x=profile switch{"garru"=>-.55f,"dog" or "beak"=>0,_=>skin?.BackCentre(z,half)??0};
        var top=skin?.At(x,z)??float.NaN;
        if(!float.IsFinite(top))top=spine.Y+Math.Clamp(spine.Y*.20f,.75f,5f);
        // Hull widths can include outstretched legs. Measure the upper back
        // close to the midline for species without a dedicated fitting.
        float size=skin?.TorsoWidth(x,z,top,half)??half;
        float factor=Math.Clamp(size/5.2f,.33f,1.48f);
        // Keep the seat and luggage in rider units. Only the contoured
        // foundation and belly strap grow with the animal. Both matrices
        // meet at the same contact plane even between age thresholds.
        if(profile is "garru" or "beak")
        {
            bool garru=profile=="garru";
            var pivot=new Vector3(Cushion.X,garru?19.68f:18.79f,Cushion.Z);
            var contact=new Vector3(x,garru?27.72f:43.17f,z);
            var inverse=1f/Math.Max(.1f,beast.Animal.Scale(beast.Age));
            var upper=Matrix4x4.CreateScale(inverse)*Matrix4x4.CreateTranslation(contact-pivot*inverse);
            return new(bone.Name,garru?"garru_":"wide_",upper,Matrix4x4.CreateTranslation(contact-pivot));
        }
        var scale=profile switch {
            "dog"=>new Vector3(.50f,.59f,.62f),
            _=>new Vector3(factor,Math.Clamp(factor,.45f,1.4f),Math.Clamp(factor,.5f,1.2f))
        };
        float height=profile switch {
            "dog"=>12.78f,_=>top
        };
        var seat=new Vector3(x,height+1.55f*scale.Y,z);
        var transform=Matrix4x4.CreateScale(scale)*Matrix4x4.CreateTranslation(seat-Cushion*scale);
        return new(bone.Name,profile+"_",transform);
    }
}
