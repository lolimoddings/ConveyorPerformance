using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Sandbox.Game;
using Sandbox.Game.GameSystems;
using Sandbox.Game.GameSystems.Conveyors;
using VRage;
using VRage.Game;

namespace Shared.Patches;

// GetInventory returns null for an inventory which is not a MyInventory, which a mod can add. Of the loops over the
// inventories of a block in MyGridConveyorSystem three check for it, these six do not. AddReachableEndpoints throws while
// the game computes the targets, so the blocks whose turn comes later get none. The others push, pull or count, mostly on
// the main thread, where throwing is a crash.
//
// They belong together: what AddReachableEndpoints lets into the targets, the others look at.
[HarmonyPatch]
public static class NullInventoryPatch
{
    private static IEnumerable<MethodBase> TargetMethods() =>
    [
        AccessTools.Method(typeof(MyGridConveyorSystem), nameof(MyGridConveyorSystem.AddReachableEndpoints)),
        AccessTools.Method(typeof(MyGridConveyorSystem), nameof(MyGridConveyorSystem.ConveyorSystemItemAmount)),
        AccessTools.Method(typeof(MyGridConveyorSystem), nameof(MyGridConveyorSystem.ItemPushRequest)),
        AccessTools.Method(typeof(MyGridConveyorSystem), nameof(MyGridConveyorSystem.PullAllItemsForConnector)),
        AccessTools.Method(typeof(MyGridConveyorSystem), nameof(MyGridConveyorSystem.PullAllRequestForSorter)),
        AccessTools.Method(typeof(MyGridConveyorSystem), nameof(MyGridConveyorSystem.PushGenerateItem),
            [typeof(MyDefinitionId), typeof(MyFixedPoint?), typeof(IMyConveyorEndpointBlock), typeof(MyFixedPoint).MakeByRefType(), typeof(bool), typeof(bool)]),
    ];

    // if ((inventory.GetFlags() & MyInventoryFlags.CanReceive) == 0 || inventory == srcInventory) continue;
    // Each loop asks for the flags first and skips an inventory without the one it needs
    [HarmonyTranspiler]
    private static List<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        var getFlags = AccessTools.Method(typeof(MyInventory), nameof(MyInventory.GetFlags));
        var il = instructions.ToList();
        var hits = 0;
        foreach (var ci in il.Where(ci => ci.Calls(getFlags)))
        {
            ci.opcode = OpCodes.Call;
            ci.operand = AccessTools.Method(typeof(NullInventoryPatch), nameof(FlagsOf));
            hits++;
        }

        return hits == 0 ? throw new InvalidOperationException($"{nameof(MyGridConveyorSystem)}.{original.Name}: no call to {nameof(MyInventory)}.{nameof(MyInventory.GetFlags)}") : il;
    }

    public static MyInventoryFlags FlagsOf(MyInventory inventory) => inventory?.GetFlags() ?? default;
}
