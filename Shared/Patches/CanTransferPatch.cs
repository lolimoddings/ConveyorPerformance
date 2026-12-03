using System.Linq;
using HarmonyLib;
using Sandbox.Game.GameSystems;
using Sandbox.Game.GameSystems.Conveyors;
using VRage.Game;

namespace Shared.Patches;

// MyGridConveyorSystem.ComputeCanTransfer answers whether an item can go from one block to another. It is behind the
// transfer checks the game redoes after every conveyor network recomputation, and behind IsConnectedTo, CanTransferItemTo
// and the transfers through conveyors made by scripts and mods. It walks the whole network collecting the blocks equal to
// the destination, then answers whether it found one. This stops at the destination: the walk is the same up to there,
// so the answer is the same.
[HarmonyPatch(typeof(MyGridConveyorSystem), nameof(MyGridConveyorSystem.ComputeCanTransfer))]
public static class CanTransferPatch
{
    [HarmonyPrefix]
    private static bool Prefix(IMyConveyorEndpointBlock start, IMyConveyorEndpointBlock end, MyDefinitionId? itemId, ref bool __result)
    {
        var pathfinding = MyGridConveyorSystem.Pathfinding;
        lock (pathfinding)
        {
            MyGridConveyorSystem.SetTraversalPlayerId(start.ConveyorEndpoint.CubeBlock.OwnerId);
            if (itemId.HasValue)
                MyGridConveyorSystem.SetTraversalInventoryItemDefinitionId(itemId.Value);
            else
                MyGridConveyorSystem.SetTraversalInventoryItemDefinitionId();

            var edges = itemId.HasValue && MyGridConveyorSystem.NeedsLargeTube(itemId.Value) ? MyGridConveyorSystem.IsConveyorLargePredicate : null;
            pathfinding.PrepareTraversal(start.ConveyorEndpoint, b => b != null && b.CubeBlock == end.ConveyorEndpoint.CubeBlock, MyGridConveyorSystem.IsAccessAllowedPredicate, edges);

            // Only the destination passes the filter, the first block found is the answer
            __result = pathfinding.Any();
        }

        return false;
    }
}
