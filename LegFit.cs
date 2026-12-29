using System;
using System.Numerics;
using Meitou.Data.Characters;

namespace AshenRiders;

internal enum RidingStyle { Astride, Tucked, Extended, Compact }

// A common plane for thigh and shin. Positive pitch raises the knee.
// Components are local to the outward, up and forward axes of each leg.
internal readonly record struct LegAngles(float Turn,float Roll,float Pitch,float Lower,RidingStyle Style)
{
    internal static Vector3 ToeDirection(Vector3 side,Vector3 forward)=>
        Vector3.Normalize(forward*.51f+side*.37f-Vector3.UnitY*.8f);

    internal static LegAngles Original(float span,float thigh)=>
        new(MathF.Atan(.30f),MathF.Atan(Math.Clamp(.64f*span/thigh,.25f,.59f)),
            -MathF.Atan2(.65f,.76f),-MathF.PI/2-MathF.Atan(.16f),RidingStyle.Astride);

    internal (Vector3 Thigh,Vector3 Shin) Directions(Vector3 side,Vector3 forward)
    {
        if(Style==RidingStyle.Tucked)
        {
            // Both rays define one knee hinge. Turn is the knee's outward
            // heading. Roll sets the shin's outward angle from the rear.
            var knee=forward*MathF.Cos(Turn)+side*MathF.Sin(Turn);
            var heel=-forward*MathF.Cos(Roll)+side*MathF.Sin(Roll);
            return (knee*MathF.Cos(Pitch)+Vector3.UnitY*MathF.Sin(Pitch),
                    heel*MathF.Cos(Lower)+Vector3.UnitY*MathF.Sin(Lower));
        }
        var ahead=forward*MathF.Cos(Turn)+side*MathF.Sin(Turn);
        var lateral=side*MathF.Cos(Turn)-forward*MathF.Sin(Turn);
        var up=Vector3.UnitY*MathF.Cos(Roll)-lateral*MathF.Sin(Roll);
        return (ahead*MathF.Cos(Pitch)+up*MathF.Sin(Pitch),
                ahead*MathF.Cos(Lower)+up*MathF.Sin(Lower));
    }
}

internal readonly record struct LegSize(Vector3 Hip,float Thigh,float Shin,float Toe=0)
{
    internal static (Vector3 Pelvis,LegSize Left,LegSize Right) Measure(CharacterPoseSetup setup,int hip)
    {
        var rig=setup.Rig;
        if(rig.Clip("sitting chair") is not {} anim)return (rig.BindPosition[hip],default,default);
        var scratch=rig.Rent();
        try
        {
            var def=new LayerDef(anim,new bool[rig.BoneCount],Array.Empty<int>(),"sitting chair");
            scratch.PoseDerived(setup.Shape,new[]{new ActiveLayer(def,0,1)},new BonePose(rig.BoneCount),default);
            var p=scratch.DerivedPosition;
            LegSize Read(string prefix)
            {
                if(rig.Handle(prefix+"Thigh") is not int h || rig.Handle(prefix+"Calf") is not int k ||
                   rig.Handle(prefix+"Foot") is not int f)return default;
                float foot=rig.Handle(prefix+"Toe0") is int toe?Vector3.Distance(p[f],p[toe]):0;
                return new(p[h]-p[hip],Vector3.Distance(p[h],p[k]),Vector3.Distance(p[k],p[f]),foot);
            }
            return (p[hip],Read("Bip01 L "),Read("Bip01 R "));
        }
        finally {rig.Return(scratch);}
    }
    internal bool Valid=>Thigh>.01f && Shin>.01f && float.IsFinite(Thigh+Shin+Hip.LengthSquared());
}

internal readonly record struct LegFit(LegAngles Left,LegAngles Right,float Before,float After)
{
    // Use the surface of the animal and rigid armour. Soft panniers allow
    // legs in the gaps. The bag determines seat elevation separately.
    internal static LegFit Solve(Surface body,Surface armour,Vector3 seat,float scale,
        LegSize left,LegSize right,float halfWidth,bool broad=false,bool slim=false,bool machine=false,bool low=false)
    {
        if(body==null || !left.Valid || !right.Valid)return default;
        // The chair clip can rotate the pelvis slightly. Sample along the same
        // horizontal axes used by AdjustPose, including asymmetric skeletons.
        var across=left.Hip-right.Hip;
        across.Y=0;
        if(across.LengthSquared()<=.0001f)return default;
        var side=Vector3.Normalize(across);
        var forward=Vector3.Cross(side,Vector3.UnitY);
        float span=Math.Max(0,halfWidth+.45f-across.Length()*.5f);
        var l=LegAngles.Original(span,left.Thigh);
        var r=LegAngles.Original(span,right.Thigh);
        float Overlap(LegSize leg,LegAngles angles,int sign)
        {
            var (upper,lower)=angles.Directions(sign*side,forward);
            var hip=seat+leg.Hip;
            var knee=hip+upper*leg.Thigh;
            float radius=.115f*Math.Min(leg.Thigh,leg.Shin);
            float worst=0;
            // Sample the lower and inner faces of both segments, keeping
            // the part of the thigh under the pelvis in contact with the back.
            bool tucked=angles.Style==RidingStyle.Tucked && leg.Toe>0;
            var toe=tucked?LegAngles.ToeDirection(sign*side,forward)*leg.Toe:default;
            for(int i=2;i<=(tucked?20:16);i++)
            {
                var point=i<=8 ? hip+upper*(i*leg.Thigh/8) :
                    i<=16 ? knee+lower*((i-8)*leg.Shin/8) : knee+lower*leg.Shin+toe*((i-16)*.25f);
                float x=(point.X-sign*radius*.72f)/scale, z=point.Z/scale;
                float height=body.At(x,z);
                if(armour!=null)height=Math.Max(height,armour.At(x,z));
                worst=Math.Max(worst,height*scale+radius*.76f-point.Y);
            }
            return worst;
        }
        float Score(LegAngles a,LegAngles b)=>Math.Max(Overlap(left,a,1),Overlap(right,b,-1));
        float initial=Score(l,r);
        if(low)
        {
            // Fold both legs together. Reserve room below the toes for
            // footwear and the difference between the bind and idle poses.
            float cost=float.PositiveInfinity;
            LegFit bestSeat=default;
            float Clearance(LegSize leg,LegAngles option)
            {
                var (upper,lower)=option.Directions(side,forward);
                return seat.Y+leg.Hip.Y+upper.Y*leg.Thigh+lower.Y*leg.Shin
                    -.37f*leg.Toe-body.Floor*scale;
            }
            foreach(float turn in new[]{.12f,.2f,.28f,.36f,.44f})
            foreach(float pitch in new[]{-.54f,-.42f,-.30f,-.18f,-.06f,.06f,.18f})
            foreach(float lower in new[]{-2.10f,-2.24f,-2.38f,-2.52f})
            {
                if(pitch-lower>2.54f)continue;
                var option=new LegAngles(turn,.14f,pitch,lower,RidingStyle.Compact);
                float gap=Math.Min(Clearance(left,option),Clearance(right,option));
                float depth=Score(option,option);
                float price=8*Math.Max(0,1.55f-gap)+4*depth+Math.Abs(turn-.2f)
                    +Math.Abs(pitch+.42f)+.6f*Math.Abs(lower+2.24f);
                if(price>=cost)continue;
                cost=price;
                bestSeat=new(option,option,initial,depth);
            }
            return bestSeat;
        }
        if(machine)
        {
            // A flat chassis supports bent legs in front. Let the heels
            // hang beyond the rim instead of straddling the whole deck.
            float cost=float.PositiveInfinity;
            LegFit bestSeat=default;
            foreach(float turn in new[]{.17f,.24f,.32f,.4f})
            foreach(float pitch in new[]{-.45f,-.27f,-.12f,0f,.12f,.24f,.36f,.46f})
            foreach(float lower in new[]{-1.6f,-1.37f,-1.1f,-.90f,-.70f,-.52f,-.36f,-.24f,-.12f})
            {
                if(pitch-lower<.25f || pitch-lower>1.92f)continue;
                var style=lower< -1.05f?RidingStyle.Astride:RidingStyle.Extended;
                var option=new LegAngles(turn,0,pitch,lower,style);
                var depth=Score(option,option);
                float price=5*depth+Math.Abs(turn-.24f)*1.6f+
                    Math.Abs(pitch+.18f)*.7f+Math.Abs(lower+1.37f)*.33f;
                if(price>=cost)continue;
                cost=price;
                bestSeat=new(option,option,initial,depth);
            }
            return bestSeat;
        }
        // Start close to a narrow trunk. Measure clearance against the skin
        // instead of using the creature's full leg span to spread the rider.
        if(slim)
            foreach(float opening in new[]{.08f,.16f,.24f,.32f,.4f})
            {
                var close=new LegAngles(opening,.11f,-.87f,-1.86f,RidingStyle.Astride);
                var depth=Score(close,close);
                if(depth<=Math.Min(initial+.01f,.08f))return new(close,close,initial,depth);
            }
        var result=new LegFit(l,r,initial,initial);
        if(initial<=.12f)return result;
        float best=initial;
        void Try(LegAngles candidate,float cost)
        {
            float depth=Score(candidate,candidate);
            if(depth+cost>=best)return;
            result=new(candidate,candidate,initial,depth);
            best=depth+cost;
        }
        // Prefer the ordinary riding position where both shins can hang.
        ReadOnlySpan<float> pitches=[-.65f,-.5f,-.34f,-.28f];
        ReadOnlySpan<float> turns=[.38f,.51f,.64f,.77f,.84f];
        ReadOnlySpan<float> rolls=[.26f,.41f,.54f,.65f];
        ReadOnlySpan<float> lowers=[-1.73f,-1.56f,-1.39f,-1.25f];
        foreach(float pitch in pitches)
        foreach(float turn in turns)
        foreach(float roll in rolls)
        foreach(float lower in lowers)
        {
            var candidate=new LegAngles(turn,roll,pitch,lower,RidingStyle.Astride);
            var (thigh,shin)=candidate.Directions(Vector3.UnitX,Vector3.UnitZ);
            if(thigh.X>.74f || shin.X>.53f || thigh.Y>-.21f) continue;
            Try(candidate,.07f*(turn-.3f)+.14f*(pitch+.7f)+.04f*Math.Abs(roll-.4f)+.08f*(lower+1.73f));
        }
        if(result.After<=.12f)return result;
        // On a plateau rest both heels on the back. A gentle knee bend
        // keeps the thighs forward rather than pushing the ankles apart.
        if(broad)
        {
            float quality=float.MaxValue;
            LegFit supported=default;
            foreach(float turn in new[]{.22f,.36f,.51f,.64f})
            foreach(float pitch in new[]{.09f,.19f,.29f,.39f})
            foreach(float lower in new[]{-.16f,-.27f,-.39f,-.52f,-.66f,-.81f,-.94f,-1.11f})
            {
                var candidate=new LegAngles(turn,0,pitch,lower,RidingStyle.Extended);
                float Gap(LegSize leg,int sign)
                {
                    var (upper,shin)=candidate.Directions(sign*side,forward);
                    var ankle=seat+leg.Hip+upper*leg.Thigh+shin*leg.Shin;
                    return ankle.Y-body.At(ankle.X/scale,ankle.Z/scale)*scale;
                }
                float lGap=Gap(left,1),rGap=Gap(right,-1);
                float depth=Score(candidate,candidate);
                float error=Math.Abs(lGap-.65f)+Math.Abs(rGap-.65f)+depth*4+
                    Math.Abs(turn-.36f)*.7f+Math.Abs(pitch-.19f);
                if(depth>.16f || Math.Min(lGap,rGap)<.32f || Math.Max(lGap,rGap)>1.65f || error>=quality)continue;
                quality=error;
                supported=new(candidate,candidate,initial,depth);
            }
            if(quality<float.MaxValue)return supported;
        }
        // Short legs on a broad back: knees stay below the hips and the
        // heels sweep back along the ribs instead of hanging in front.
        ReadOnlySpan<float> knees=[.64f,.72f,.79f,.84f];
        ReadOnlySpan<float> drops=[-.42f,-.34f,-.27f,-.21f,-.16f];
        ReadOnlySpan<float> heels=[.18f,.3f,.42f,.54f,.66f,.78f];
        ReadOnlySpan<float> inclines=[-.48f,-.39f,-.32f,-.25f,-.18f];
        foreach(float turn in knees)
        foreach(float pitch in drops)
        foreach(float roll in heels)
        foreach(float lower in inclines)
        {
            var folded=new LegAngles(turn,roll,pitch,lower,RidingStyle.Tucked);
            var (upper,shin)=folded.Directions(Vector3.UnitX,Vector3.UnitZ);
            if(Vector3.Dot(upper,shin)<-.74f)continue;
            Try(folded,.13f+.1f*Math.Abs(turn-.75f)+.23f*Math.Abs(pitch+.36f)+
                .18f*Math.Abs(lower+.38f)+.11f*Math.Abs(roll-.33f));
        }
        if(result.After<=.12f)return result;
        // Extremely broad, flat backs only. Keep even extended knees low.
        ReadOnlySpan<float> topTurns=[.4f,.62f];
        ReadOnlySpan<float> slopes=[-.12f,-.08f,-.04f];
        bool HeelSupported(LegSize leg,LegAngles angles,int sign)
        {
            var (upper,lower)=angles.Directions(sign*side,forward);
            var ankle=seat+leg.Hip+upper*leg.Thigh+lower*leg.Shin;
            float support=body.At(ankle.X/scale,ankle.Z/scale);
            if(armour!=null)support=Math.Max(support,armour.At(ankle.X/scale,ankle.Z/scale));
            return ankle.Y-support*scale<=leg.Shin*.25f;
        }
        foreach(float turn in topTurns)
        foreach(float slope in slopes)
        {
            var extended=new LegAngles(turn,0,-.02f,slope,RidingStyle.Extended);
            if(HeelSupported(left,extended,1) && HeelSupported(right,extended,-1))
                Try(extended,.32f);
        }
        return result;
    }
}
