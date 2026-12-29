using System;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Items;
using Meitou.Simulation.Population;

namespace AshenRiders;

internal static class SaddleStacks
{
    internal static void Install(ModContext c) =>
        c.AddSystem("saddle-stacks", _ => new InitialEquipment(), SystemAnchor.End);

    // The FCS default for both regular saddles is five. Only the worn
    // container changes. Never split or discard items when the limit falls.
    static readonly ConditionalWeakTable<CharacterCold,Inventory> boosted = new();
    // Meitou exposes the multiplier with an init-only setter. Keep the
    // original container and all its item references, including held items.
    static readonly Action<Inventory,float> SetMultiplier =
        AccessTools.PropertySetter(typeof(Inventory), nameof(Inventory.StackBonusMult))
            .CreateDelegate<Action<Inventory,float>>();

    internal static void Apply(CharacterCold cold)
    {
        if (cold == null) return;
        var pack = cold.Inventory?.Backpack;
        var bag = pack?.Record is "2-AshenRiders.mod" or "4-AshenRiders.mod" ? pack.Contents : null;
        bool extra = cold.Race?.StringId is "3998-gamedata.base" or "56089-Newwworld.mod";
        if (boosted.TryGetValue(cold, out var previous) && (previous != bag || !extra))
        {
            SetMultiplier(previous, 5);
            boosted.Remove(cold);
        }
        if (bag == null) return;
        SetMultiplier(bag, extra ? 6 : 5);
        if (extra && previous != bag) boosted.Add(cold, bag);
    }

    // RefreshEquipment also runs for a swap between two copies of one
    // record. The equipment observer only compares section and record ID.
    [HarmonyPatch("Meitou.Simulation.Bodies.CharacterAssembly", "RefreshEquipment")]
    static class Changed
    {
        static void Postfix(CharacterCold cold) => Apply(cold);
    }

    sealed class InitialEquipment : ITickSystem, IWorldReady, ICharacterSpawnObserver
    {
        public void Ready(World world, bool fromSave)
        {
            var table = world.Characters;
            for (int i = 0; i < table.HighWater; i++) Apply(table.Cold(i));
        }

        public void CharacterSpawned(World world, in CharacterSpawned spawn)
        {
            if (world.Characters.TryResolveNext(spawn.Character, out int slot))
                Apply(world.Characters.Cold(slot));
        }
    }
}
