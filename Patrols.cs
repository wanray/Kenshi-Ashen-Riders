using System;
using System.Reflection;
using Meitou.Simulation;
using Meitou.Simulation.Population;

namespace AshenRiders;

// Stage 2 entry point. The caller must explicitly select an eligible wild
// squad. Never claim encounters automatically or transfer them to the player.
internal static class Patrols
{
    static readonly Func<PopulationSystem,World,CharacterId,int> draft=
        typeof(PopulationSystem).GetMethod("DraftSquad",BindingFlags.Public|BindingFlags.Instance,
            null,new[]{typeof(World),typeof(CharacterId)},null)
            ?.CreateDelegate<Func<PopulationSystem,World,CharacterId,int>>();

    internal static int Draft(World world,CharacterId member)
    {
        if(draft==null || !world.Characters.TryResolveNext(member,out var slot))return -1;
        var c=world.Characters.Cold(slot);
        if(c.IsPlayer || c.Medical?.Dead==true || c.IsImprisoned ||
            world.Squads.Find(c.SquadId) is not {} team || team.Faction==world.Player.Faction ||
            team.Shop!=null || team.SlaveCreated)return -1;
        return draft(world.SystemOf<PopulationSystem>(),world,member);
    }
}
