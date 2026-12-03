using System;
using System.Collections.Generic;
using HarmonyLib;
using Sandbox.Definitions;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.Game.GameSystems;
using Sandbox.Game.GameSystems.Conveyors;
using VRage.Game;

namespace Shared.Patches;

// Whenever a conveyor network changes, the game recomputes into which inventories each block can push items.
// MyGridConveyorSystem.GetPushElementsForBlock walks the whole network once for every item the block may push: 78 walks
// for a vanilla assembler. Each walk visits every conveyor junction, sorter and inventory on the way, and then looks at
// every one of them to see whether it is an inventory taking the item.
//
// The walks of two items can only differ where the item decides whether the walk goes on: an item needing large tubes
// stays out of small ones, and a sorter lets only some items through. Nothing else on the way looks at the item. So two
// items needing the same tube size and getting the same answers from the sorters have the same walk: it asks the same
// blocks in the same order and gets the same answers. Without sorters on the way it is two walks instead of 78.
//
// The walks of one tube size form a tree. They are all the same up to the first sorter, so they all ask that one first.
// The ones it lets through ask the same sorter next, and so do the ones it does not. An item goes down the tree by the
// answers it gets. Where that ends is either the walk of an earlier item with the same answers, or where its own walk
// goes on to something new. That walk does not ask the sorters on the way down again, so an item never asks a sorter
// more often than in the game.
//
// A walk keeps the inventories able to receive anything, in the order it came across them, so what does not depend on
// the item is looked at once for all items. Only whether an inventory takes the item is left to check for each item, in
// the game's order, so the result is the same list in the same order. An inventory which has taken an item is not looked
// at again, its block is in the list.
//
// The game also searches the result list for each inventory it finds for each item, quadratic in the number of
// inventories. A set does the same.
[HarmonyPatch(typeof(MyGridConveyorSystem), nameof(MyGridConveyorSystem.GetPushElementsForBlock))]
public static class PushTraversalPatch
{
    // The game computes the push targets one block at a time, on its worker threads and sometimes on the main thread
    [ThreadStatic]
    private static Scratch scratch;

    [HarmonyPrefix]
    private static bool Prefix(IMyConveyorEndpointBlock processedBlock, ref List<IMyConveyorEndpointBlock> __result)
    {
        __result = PushTargets(processedBlock);
        return false;
    }

    private static List<IMyConveyorEndpointBlock> PushTargets(IMyConveyorEndpointBlock processedBlock)
    {
        var push = processedBlock.GetPushInformation();
        if (push == null)
            return null;

        var list = new List<IMyConveyorEndpointBlock>();
        var s = scratch ??= new Scratch();
        try
        {
            lock (MyGridConveyorSystem.Pathfinding)
            {
                MyGridConveyorSystem.SetTraversalPlayerId(push.OwnerID);

                var items = ItemsOf(push);
                foreach (var item in items)
                {
                    MyGridConveyorSystem.SetTraversalInventoryItemDefinitionId(item);
                    AddTargets(s.WalkFor(processedBlock, MyGridConveyorSystem.NeedsLargeTube(item)), item, list, s.Found);
                }

                // A block pushing anything: a single walk without an item
                if (items.Count == 0 && PushesAnything(push.Constraint))
                {
                    MyGridConveyorSystem.SetTraversalInventoryItemDefinitionId();
                    AddTargets(s.WalkFor(processedBlock, false), null, list, s.Found);
                }
            }
        }
        finally
        {
            // The walks belong to this block's network, the next call must not reuse them
            s.Clear();
        }

        return list;
    }

    // Built as in the game, so the items come in the same order
    private static HashSet<MyDefinitionId> ItemsOf(PullInformation push)
    {
        var items = new HashSet<MyDefinitionId>();
        if (push.ItemDefinition != default)
            items.Add(push.ItemDefinition);

        if (push.Constraint == null) return items;
        foreach (var id in push.Constraint.ConstrainedIds)
            items.Add(id);

        foreach (var type in push.Constraint.ConstrainedTypes)
            MyDefinitionManager.Static.TryGetDefinitionsByTypeId(type, items);

        return items;
    }

    // A constraint naming only types without any definitions pushes nothing
    private static bool PushesAnything(MyInventoryConstraint constraint) =>
        constraint == null
        || constraint.Description == "Empty constraint"
        || (constraint.ConstrainedIds.Count == 0 && constraint.ConstrainedTypes.Count == 0);

    // The part of the game's AddReachableEndpoints depending on the item
    private static void AddTargets(Walk walk, MyDefinitionId? item, List<IMyConveyorEndpointBlock> list, HashSet<IMyConveyorEndpointBlock> found)
    {
        // Only the inventories not taking this item are left for the next one, the blocks of the others are in the list
        var receivers = walk.Receivers;
        var left = 0;
        for (var i = 0; i < receivers.Count; i++)
        {
            var (endpoint, inventory) = receivers[i];
            if (item.HasValue && !inventory.CheckConstraint(item.Value))
                receivers[left++] = receivers[i];
            else if (found.Add(endpoint))
                list.Add(endpoint);
        }

        receivers.RemoveRange(left, receivers.Count - left);
    }

    private sealed class Scratch
    {
        public readonly HashSet<IMyConveyorEndpointBlock> Found = [];
        private readonly List<Walk> walks = [];
        private readonly List<(IMyConveyorEndpoint Sorter, bool Allowed)> answers = [];
        private int used;
        private Walk large, small;

        // The walk of an earlier item with the same answers, otherwise a new walk for the item set for the traversal
        public Walk WalkFor(IMyConveyorEndpointBlock processedBlock, bool largeTubes)
        {
            answers.Clear();

            // Where the walk with these answers is, or where it belongs
            ref var place = ref largeTubes ? ref large : ref small;
            while (place != null)
            {
                var branch = place.FirstOtherAnswer(answers);
                if (branch < 0)
                    return place;

                place = ref place.Steps[branch].Otherwise;
            }

            if (used == walks.Count)
                walks.Add(new Walk());

            var walk = walks[used++];

            // A walk asking other sorters, because the network changed meanwhile, stays out of the tree, so no other item
            // reuses it
            if (walk.Run(processedBlock, largeTubes, answers))
                place = walk;

            return walk;
        }

        // Lets go of the blocks, so a removed grid is not kept alive by a worker thread until its next call
        public void Clear()
        {
            for (var i = 0; i < used; i++)
                walks[i].Clear();

            used = 0;
            large = small = null;
            answers.Clear();
            Found.Clear();
        }
    }

    // A sorter a walk asked, its answer, and the walk of the items getting the other answer. Few sorters have one, so the
    // tree is kept in an array of each walk: as objects linked to each other it would be thousands of them for each block
    private struct Step
    {
        public IMyConveyorEndpoint Sorter;
        public bool Allowed;
        public Walk Otherwise;
    }

    // The inventories a walk of the network came across which have not taken an item yet, and the sorters it asked since it
    // left the walk it branches off
    private sealed class Walk
    {
        public readonly List<(IMyConveyorEndpointBlock Endpoint, MyInventory Inventory)> Receivers = [];
        public Step[] Steps = new Step[4];
        private int count;

        private readonly Predicate<IMyConveyorEndpoint> ask;

        // The answers on the way to where this walk branches off, and how many of them it has come to
        private List<(IMyConveyorEndpoint Sorter, bool Allowed)> answers;
        private int answered;
        private bool changed;

        public Walk() => ask = Ask;

        // The first sorter answering the item differently than it did here, -1 if there is none
        public int FirstOtherAnswer(List<(IMyConveyorEndpoint Sorter, bool Allowed)> itemAnswers)
        {
            for (var i = 0; i < count; i++)
            {
                var allowed = MyGridConveyorSystem.IsAccessAllowedPredicate(Steps[i].Sorter);
                itemAnswers.Add((Steps[i].Sorter, allowed));
                if (allowed != Steps[i].Allowed)
                    return i;
            }

            return -1;
        }

        // The game's walk for the item set for the traversal. False if it did not come to the sorters which have answered
        // already, one after the other
        public bool Run(IMyConveyorEndpointBlock processedBlock, bool largeTubes, List<(IMyConveyorEndpoint Sorter, bool Allowed)> itemAnswers)
        {
            answers = itemAnswers;
            answered = 0;
            changed = false;

            var pathfinding = MyGridConveyorSystem.Pathfinding;
            pathfinding.PrepareTraversal(processedBlock.ConveyorEndpoint, null, ask, largeTubes ? MyGridConveyorSystem.IsConveyorLargePredicate : null);
            foreach (var vertex in pathfinding)
                AddReceivers(processedBlock, vertex);

            return !changed && answered == answers.Count;
        }

        // The part of the game's AddReachableEndpoints not depending on the item
        private void AddReceivers(IMyConveyorEndpointBlock processedBlock, IMyConveyorEndpoint vertex)
        {
            if ((vertex == processedBlock.ConveyorEndpoint && !processedBlock.AllowSelfPulling()) || vertex.CubeBlock is not { HasInventory: true })
                return;

            var endpoint = MyGridConveyorSystem.GetEndpoint(vertex.CubeBlock);
            if (endpoint == null)
                return;

            var block = vertex.CubeBlock;
            for (var i = 0; i < block.InventoryCount; i++)
            {
                // Null if it is not a MyInventory, which a mod can add, see NullInventoryPatch
                var inventory = block.GetInventory(i);
                if (inventory != null && (inventory.GetFlags() & MyInventoryFlags.CanReceive) != 0)
                    Receivers.Add((endpoint, inventory));
            }
        }

        public void Clear()
        {
            Receivers.Clear();
            Array.Clear(Steps, 0, count);
            count = 0;
        }

        // The game's check of a block before entering it, only a sorter answers by the item
        private bool Ask(IMyConveyorEndpoint endpoint)
        {
            if (endpoint.CubeBlock is not MyConveyorSorter)
                return MyGridConveyorSystem.IsAccessAllowedPredicate(endpoint);

            if (!changed && answered < answers.Count)
            {
                var (sorter, answer) = answers[answered++];
                if (sorter == endpoint)
                    return answer;

                // The network changed after the tree was made
                changed = true;
            }

            if (count == Steps.Length)
                Array.Resize(ref Steps, count * 2);

            var allowed = MyGridConveyorSystem.IsAccessAllowedPredicate(endpoint);
            Steps[count++] = new Step { Sorter = endpoint, Allowed = allowed };
            return allowed;
        }
    }
}
