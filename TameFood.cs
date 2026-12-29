using System;
using System.Collections.Generic;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Simulation;
using Meitou.Simulation.Items;

[assembly:System.Runtime.CompilerServices.InternalsVisibleTo("ARProbe")]
namespace AshenRiders;

internal static class TameFood
{
    internal static int Cost(CharacterCold animal) =>
        animal is {Animal:not null,Race:{} race} ? Cost(race.StringId,animal.Age) : 0;

    internal static int Cost(string race,float age)
    {
        int adult=race switch
        {
            "3992-gamedata.base"=>40,                     // goat
            "3976-gamedata.base"=>60,                     // bonedog
            "102-Symbiosis.mod"=>80,                      // mountain dog
            "66294-Newwworld.mod"=>100,                   // boneyard wolf
            "104-Symbiosis.mod"=>120,                     // horse dog
            "43947-rebirth.mod"=>160,                     // domesticated bull
            "3985-gamedata.base"=>200,                    // wild and pack bull
            "3998-gamedata.base"=>240,                    // garru
            "97570-Newwworld.mod"=>60,                    // land bat
            "44910-rebirth.mod"=>80,                      // river raptor
            "42071-small_changes_otto.mod"=>100,           // swamp raptor
            "43898-rebirth.mod"=>200,                     // gorillo
            "55668-rebirth.mod"=>300,                     // black gorillo
            "2860-gamedata.base"=>400,                    // beak thing
            "3987-gamedata.base"=>500,                    // swamp turtle
            "42068-small_changes_otto.mod"=>1000,          // colossotherium
            "3966-gamedata.base"=>2000,                   // leviathan
            "56089-Newwworld.mod"=>200,                   // crab
            "843-BehindEnemyLines.mod"=>300,              // ash coast crab
            "70-Minor Faction Overhaul - Crab Raiders.mod"=>400, // Titus
            "69-Minor Faction Overhaul - Crab Raiders.mod"=>600, // Crabinator
            "71-Minor Faction Overhaul - Crab Raiders.mod"=>800, // Mr Gigantus
            "50641-rebirth.mod"=>40,                      // blood spider
            "43870-rebirth.mod"=>120,                     // skin spider
            "56088-rebirth.mod"=>160,                     // skimmer
            "1535099-Grievewraiths.mod"=>200,              // grievewraith
            "1535109-Grievewraiths.mod"=>600,              // grievewraith matriarch
            _=>0
        };
        if(age>=AnimalData.GrowUntil) return adult*3/2;
        return AnimalData.AgeWord(age) switch
        {
            "Pup"=>adult/4,
            "Teen"=>adult/2,
            "Elder"=>adult*3/2,
            _=>adult
        };
    }

    sealed class Stack(Inventory grid,ItemInstance item)
    {
        internal readonly Inventory Grid=grid;
        internal readonly ItemInstance Item=item;
        internal readonly float Full=Positive(item.MaxCharges);
        internal int Units=item.Quantity;
        internal float Top=Positive(item.Charges);
        internal double Total=>Top+(Units-1)*(double)Full;
    }

    static float Positive(float value)=>float.IsFinite(value) && value>0 ? value : 0;

    static IEnumerable<Stack> Food(CharacterCold actor)
    {
        if(actor?.Inventory is not {} inventory) yield break;
        foreach(var stack in Food(inventory)) yield return stack;
        if(inventory.Backpack?.Contents is {} bag)
            foreach(var stack in Food(bag)) yield return stack;
    }

    static IEnumerable<Stack> Food(Inventory inventory)
    {
        foreach(var item in inventory.Items)
            if(item.IsFood && !item.Death && item.Quantity>0)
            {
                var stack=new Stack(inventory,item);
                if(stack.Total>0) yield return stack;
            }
    }

    internal static float Available(CharacterCold actor)
    {
        double total=0;
        foreach(var stack in Food(actor)) total+=stack.Total;
        return (float)total;
    }

    internal static bool Spend(CharacterCold actor,int cost)=>Spend(actor,cost,()=>true);

    // Called on the simulation thread. The join callback can update the target and
    // squads. The payer's inventory is owned by this transaction.
    internal static bool Spend(CharacterCold actor,int cost,Func<bool> commit)
    {
        if(cost<=0) return false;
        var queue=new PriorityQueue<Stack,(float nutrition,int position)>();
        var planned=new List<Stack>();
        double available=0;
        foreach(var stack in Food(actor))
        {
            queue.Enqueue(stack,(stack.Top,planned.Count));
            planned.Add(stack);
            available+=stack.Total;
        }
        if(available<cost) return false;

        double remaining=cost;
        while(remaining>0 && queue.TryDequeue(out var stack,out var priority))
        {
            if(remaining<stack.Top)
            {
                stack.Top=(float)(stack.Top-remaining);
                remaining=0;
                break;
            }
            remaining-=stack.Top;
            stack.Units--;
            stack.Top=stack.Full;
            // Meitou stores the current bite in Charges and all following units
            // at MaxCharges. Return the new top to the queue at its full value.
            if(stack.Units>0 && stack.Top>0) queue.Enqueue(stack,(stack.Top,priority.position));
        }
        if(remaining>0 || !commit()) return false;
        foreach(var stack in planned)
        {
            if(stack.Units==0) stack.Grid.Items.Remove(stack.Item);
            else if(stack.Units!=stack.Item.Quantity || stack.Top!=Positive(stack.Item.Charges))
            {
                stack.Item.Quantity=stack.Units;
                stack.Item.Charges=stack.Top;
            }
        }
        return true;
    }
}
