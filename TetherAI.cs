using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Meitou.Data.Gameplay.Ai;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Carriers;
using Meitou.Simulation.Carrying;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Items;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Movement;

namespace AshenRiders;

internal static class TetherAI
{
    // Rider links use positive carrier numbers. A tether is not a rider,
    // prisoner or faction transfer, and never needs a dummy character.
    static readonly CarrierId Post=CarrierId.Of(Entry.Key,-1);
    static bool Held(CharacterCold c)=>c?.ModHold?.By==Post;
    static readonly ConditionalWeakTable<ItemInstance,CharacterCold> secured=new();
    static readonly ConditionalWeakTable<MedicalState,CharacterCold> sheltered=new();
    static readonly Action<CombatSystem,World,int> Disengage=
        AccessTools.Method(typeof(CombatSystem),"Disengage",new[]{typeof(World),typeof(int)})
            .CreateDelegate<Action<CombatSystem,World,int>>();

    internal static bool Awake(CharacterCold animal)=>
        animal?.Medical is {Dead:false,Unconscious:false,Coma:false};
    internal static bool Bridled(CharacterCold animal)=>BridleItem.Equipped(animal);

    static ItemInstance Bridle(CharacterCold animal)=>animal?.Inventory?.Items.Find(
        item=>item.Section==BridleItem.Section && BridleItem.IsControl(item.Record));

    // Link is reached after a successful lift, before KeepLinks tracks the
    // carrier. Save the original spot, not the carrier's later drop point.
    [HarmonyPatch(typeof(CarrySystem),"Link")]
    static class Capture
    {
        static void Prefix(World world,int carrier,int body,out Vector3? __state)
        {
            var t=world.Characters;
            __state=t.Cold(carrier) is {IsPlayer:true} &&
                t.Cold(body) is {IsPlayer:false,Animal:not null,Medical.Dead:false} beast &&
                BridleItem.SupportedAnimal(beast) ? t.Next[body].Position:null;
        }

        static void Postfix(World world,int carrier,int body,Vector3? __state)
        {
            if(__state is not {} origin)return;
            var t=world.Characters;
            var animal=t.IdOf(body);
            if(t.Cold(carrier).Carrying==animal && t.Cold(body).CarriedBy==t.IdOf(carrier))
                world.SystemOf<Seats>()?.RememberCapture(world,animal,origin);
        }
    }

    internal static bool Uncarry(World w,CharacterId actor,CharacterId animal)
    {
        var t=w.Characters;
        if(!t.TryResolveNext(animal,out int a) || t.Cold(a) is not {Animal:not null} beast ||
           beast.InSomething!=HeldState.None || beast.IsImprisoned || beast.Medical?.Dead==true ||
           beast.ModHold!=null || !beast.Carrying.IsNone)return false;
        if(beast.CarriedBy.IsNone)return true;
        if(beast.CarriedBy!=actor || !t.TryResolveNext(actor,out int i) ||
           t.Cold(i) is not {IsPlayer:true} carrier || carrier.Carrying!=animal)return false;
        // LetGo clears both carry links and the kidnapping relationship.
        // Unlike a normal forced put-down it does not knock the animal out.
        if(w.SystemOf<CarrySystem>()?.LetGo(w,i)!=true)return false;
        beast.CarryAttach=null;
        return beast.CarriedBy.IsNone && carrier.Carrying.IsNone;
    }

    internal static void Hold(World w,CharacterId animal,Vector3 rail)
    {
        var t=w.Characters;
        if(!t.TryResolveNext(animal,out int i) || t.Cold(i) is not {Animal:not null} c ||
           !c.CarriedBy.IsNone || c.InSomething!=HeldState.None || c.IsImprisoned ||
           c.ModHold!=null && !Held(c))return;
        ref var hot=ref t.Next[i];
        if(!Held(c) || hot.Task!=(byte)CharacterTask.Idle || c.Running!=null)
        {
            if(c.Running!=null)TaskStart.End(w,i,TaskEnd.Stopped);
            MovementSystem.Stop(t,i);
            c.Fleeing=c.FleesAlone=false;
        }
        if(c.InCombat && w.SystemOf<CombatSystem>() is {} combat)Disengage(combat,w,i);
        c.ModHold??=new CharacterHold(Post);
        if(Bridle(c) is {} item && !secured.TryGetValue(item,out _))secured.Add(item,c);
        if(c.Medical is {} medical && !sheltered.TryGetValue(medical,out _))sheltered.Add(medical,c);
        hot.Position=rail;
        hot.Velocity=Vector3.Zero;
        c.AgentSpeed=0;
    }

    internal static void Free(World w,CharacterId animal)
    {
        if(!w.Characters.TryResolveNext(animal,out int i) || w.Characters.Cold(i) is not {} c)return;
        if(Bridle(c) is {} item)secured.Remove(item);
        if(c.Medical is {} medical)sheltered.Remove(medical);
        if(!Held(c))return;
        c.ModHold=null;
        c.Replan=true;
    }

    internal static void ReturnBridle(World w,CharacterId actor,CharacterId animal)
    {
        var t=w.Characters;
        if(!t.TryResolveNext(animal,out int i) || t.Cold(i) is not {} beast ||
           Bridle(beast) is not {} item || !beast.Inventory.Remove(item))return;
        secured.Remove(item);
        item.Section="main";
        if(!actor.IsNone && t.TryResolveNext(actor,out int a) && t.Cold(a) is {IsPlayer:true} person &&
           person.Inventory?.Add(item,false)==true)return;
        var body=t.Next[i];
        w.GroundItems.Place(item,body.Position,body.Yaw,null,item.Mark.Faction,null);
    }

    // False means keep the saved destination until the animal can move.
    // Native AI retains its faction, squad, hostility and despawn rules.
    internal static bool Release(World w,CharacterId animal,Vector3 origin)
    {
        Free(w,animal);
        var t=w.Characters;
        if(!t.TryResolveNext(animal,out int i))return false;
        var c=t.Cold(i);
        if(c==null || c.IsPlayer || c.Medical?.Dead==true)return true;
        if(!Awake(c) || !c.CarriedBy.IsNone || c.IsImprisoned || c.InSomething!=HeldState.None ||
           c.ModHold!=null)return false;
        var here=t.Next[i].Position;
        float nearest=float.PositiveInfinity;
        var away=Vector3.UnitX;
        foreach(var squad in w.Squads.All)
            if(squad.Faction==w.Player.Faction)
                foreach(var member in squad.Members)
                {
                    if(!t.TryResolveNext(member,out int slot) || t.Cold(slot).Medical?.Dead==true)continue;
                    if(w.RegardsEnemy(animal,member))return true;
                    var delta=here-t.Next[slot].Position;
                    delta.Y=0;
                    float d=delta.LengthSquared();
                    if(d>.01f && d<nearest){nearest=d;away=Vector3.Normalize(delta);}
                }
        if(c.InCombat)return false;
        if(Vector3.DistanceSquared(origin,here)<100)
        {
            if(w.Squads.Find(c.SquadId) is {} former)
                foreach(var mate in former.Members)
                {
                    if(mate==animal || !t.TryResolveNext(mate,out int m) ||
                       t.Cold(m).Medical?.Dead==true || t.Next[m].Dormant ||
                       Vector3.DistanceSquared(t.Next[m].Position,here)<100)continue;
                    origin=t.Next[m].Position;
                    break;
                }
            // A lone animal can be tied exactly where it was caught. Run
            // away from the party within this area, never back to the post.
            if(Vector3.DistanceSquared(origin,here)<100)
            {
                for(int j=0;j<8;j++)
                {
                    float angle=((j+1)/2)*(j%2==0?1:-1)*MathF.PI/4;
                    var candidate=here+Vector3.Transform(away,Quaternion.CreateFromAxisAngle(Vector3.UnitY,angle))*200;
                    candidate.Y=w.Walkability.GroundHeight(candidate.X,candidate.Z,here.Y);
                    if(!float.IsFinite(candidate.Y) || !w.Walkability.IsWalkable(candidate.X,candidate.Z,candidate.Y) ||
                       w.Walkability.InteriorNear(candidate,10)!=null)continue;
                    origin=candidate;
                    break;
                }
            }
            if(Vector3.DistanceSquared(origin,here)<100)return true;
        }
        return TaskStart.Walk(w,i,origin,2,TaskType.RunAway,TaskSource.Npc)==StartResult.Started;
    }

    // Use the same switch as the engine for a suspension of hunger only.
    // Wounds, blood loss, unconsciousness and first aid continue to tick.
    [HarmonyPatch(typeof(BodySystem),"ContextOf")]
    static class Hunger
    {
        static void Postfix(CharacterCold cold,ref MedicalContext __result)
        {
            if(Held(cold))__result=__result with {HungerStopped=true};
        }
    }

    // Starvation is checked separately from TickHunger, even when hunger is
    // stopped. Do not extend an existing knockout because of a low food bar.
    [HarmonyPatch(typeof(MedicalState),"HungerKo")]
    static class Starvation
    {
        static bool Prefix(MedicalState __instance,in MedicalContext ctx)=>
            !ctx.HungerStopped || !sheltered.TryGetValue(__instance,out var beast) || !Held(beast);
    }

    [HarmonyPatch(typeof(FeedSystem),"WantsFood")]
    static class Appetite
    {
        static bool Prefix(CharacterCold c)=>!Held(c);
    }

    [HarmonyPatch(typeof(FeedSystem),"Look")]
    static class Meals
    {
        static bool Prefix(World world,int i)=>!Held(world.Characters.Cold(i));
    }

    // This path removes the food from the world before it calls Eat().
    [HarmonyPatch(typeof(FeedSystem),nameof(FeedSystem.EatOffGround))]
    static class GroundMeal
    {
        static bool Prefix(CharacterCold cold)=>!Held(cold);
    }

    [HarmonyPatch(typeof(AiSystem),"ThinkOne")]
    static class Mind
    {
        static bool Prefix(CharacterCold cold)=>!Held(cold);
    }

    [HarmonyPatch(typeof(CombatSystem),"CanEngage")]
    static class Attack
    {
        static bool Prefix(World world,int a)=>!Held(world.Characters.Cold(a));
    }

    [HarmonyPatch(typeof(CarrySystem),nameof(CarrySystem.BeginPickUp))]
    static class Pickup
    {
        static bool Prefix(World world,CharacterId body)=>!Seats.Tethered(world,body);
    }

    [HarmonyPatch(typeof(CarrySystem),"Liftable")]
    static class Lift
    {
        static bool Prefix(World world,int body)=>!Held(world.Characters.Cold(body));
    }

    // Both loot and held-item swaps check LockedOn before removing equipment.
    // Rebuilt by Hold on load, without writing a permanent lock to the item.
    [HarmonyPatch(typeof(ItemInstance),nameof(ItemInstance.LockedOn),MethodType.Getter)]
    static class BridleLock
    {
        static void Postfix(ItemInstance __instance,ref bool __result)
        {
            if(!__result && __instance.Section==BridleItem.Section &&
               secured.TryGetValue(__instance,out var beast) && Held(beast))__result=true;
        }
    }
}
