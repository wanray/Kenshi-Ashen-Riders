using System;
using System.Collections.Generic;
using HarmonyLib;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Simulation;
using Meitou.Simulation.Bodies;

namespace AshenRiders;

public sealed partial class Seats
{
    internal sealed class Progress
    {
        internal double Athletics,Dexterity;
    }

    readonly SortedDictionary<ulong,Progress> credit=new();
    readonly Dictionary<CharacterCold,(CharacterCold animal,int slot,Progress progress)> training=new();

    Progress ProgressFor(CharacterCold rider)
    {
        ulong key=rider.LastingId.Value;
        if(!credit.TryGetValue(key,out var result)) credit.Add(key,result=new());
        return result;
    }

    internal static float Rate(float low,float high,float speed,float walk,float run)
    {
        if(!(speed>0)) return 0;
        float q=run>walk?Math.Clamp((speed-walk)/(run-walk),0,1):0;
        return (low+(high-low)*q)*.01f;
    }

    [HarmonyPatch(typeof(BodySystem),"MovementXp")]
    static class Training
    {
        // Meitou 0.57 test02, KatanaDuel: 13 direct and 26 glancing hits
        // in 30 seconds for two equal fighters. Normalize before race and level.
        const float EquivalentHitsPerSecond=(13f+26f*.5f)/(2*30);

        static void Prefix(BodySystem __instance,World world,CharacterCold cold,CharacterStats stats,RaceData race,
            MedicalState medical,ref CharacterHot n,float dt,XpService ____xp)
        {
            if(!cold.IsPlayer || cold.Animal!=null || world.SystemOf<Seats>() is not {} seats ||
               !seats.training.TryGetValue(cold,out var pair)) return;
            // Keep the game's periodic timer and all other movement checks.
            n.Velocity=default;
            if(!cold.PeriodicDue || medical.Incapacitated || !Available(pair.animal) ||
                pair.animal.Stats==null || pair.animal.Race==null) return;
            var animal=pair.animal;
            var velocity=world.Characters.Next[pair.slot].Velocity;
            float speed=MathF.Sqrt(velocity.X*velocity.X+velocity.Z*velocity.Z);
            float seconds=cold.PeriodicSeconds+dt;
            if(!(speed>0 && seconds>0)) return;
            var cfg=Settings.Current;
            float walk=animal.Race.WalkSpeed;
            float run=Speed.RunValue(animal.Race,animal.Stats);
            // Accumulate equivalent seconds, not rounded character levels. At 1%
            // training individual float additions can be smaller than one ULP.
            if(cfg.Get("Ath")>0)
            {
                float rate=Rate(cfg.Get("AthLow"),cfg.Get("AthHigh"),speed,walk,run);
                pair.progress.Athletics+=seconds*rate;
                if(pair.progress.Athletics>=.25)
                {
                    float full=Speed.RunValue(race,stats);
                    ____xp.AthleticsFromRunning(stats,race,1,full,full,(float)pair.progress.Athletics);
                    pair.progress.Athletics=0;
                }
            }
            if(cfg.Get("Dex")>0)
            {
                float rate=Rate(cfg.Get("DexLow"),cfg.Get("DexHigh"),speed,walk,run);
                pair.progress.Dexterity+=seconds*rate;
                if(pair.progress.Dexterity<.1) return;
                float skill=stats.Stored(StatsEnumerated.MeleeAttack);
                float events=EquivalentHitsPerSecond*(float)pair.progress.Dexterity;
                float scale=__instance.Options.GlobalDamageMultiplier*____xp.SkillDifferenceFactor(skill,skill,1);
                ____xp.PerEvent(stats,race,StatsEnumerated.Dexterity,events*scale,ExperienceSource.Movement);
                pair.progress.Dexterity=0;
            }
        }
    }
}
