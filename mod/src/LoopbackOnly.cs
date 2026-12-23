using System.Collections.Generic;
using HarmonyLib;
using MegaCrit.Sts2.Core.Multiplayer.Transport.ENet;

namespace CouchCoop;

// The game's developer-mode host listens on every network interface. Couch windows are all on
// this PC, so the port is opened to this PC only.
[HarmonyPatch(typeof(ENetHost), nameof(ENetHost.StartHost))]
static class LoopbackOnly
{
    internal const string EveryInterface = "0.0.0.0";
    internal const string Loopback = "127.0.0.1";

    static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        foreach (CodeInstruction instruction in instructions)
        {
            if (instruction.operand is EveryInterface)
                instruction.operand = Loopback;
            yield return instruction;
        }
    }
}
