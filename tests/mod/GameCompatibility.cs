using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Multiplayer.Transport.ENet;
using static CouchCoop.Tests.Program;

namespace CouchCoop.Tests;

static class GameCompatibility
{
    public static void Run()
    {
        var harmony = new Harmony("couchcoop.tests");
        foreach (Type patch in typeof(CouchMod).Assembly.GetTypes().Where(t => t.GetCustomAttributes<HarmonyPatch>().Any()))
        {
            Check($"{patch.Name} applies", Succeeds(() => harmony.CreateClassProcessor(patch).Patch(), out string error), error);
        }
        MethodInfo startHost = AccessTools.Method(typeof(ENetHost), nameof(ENetHost.StartHost));
        List<object?> operands = PatchProcessor.GetCurrentInstructions(startHost).Select(i => (object?)i.operand).ToList();
        Check("the couch host listens on loopback only",
            operands.Contains(LoopbackOnly.Loopback) && !operands.Contains(LoopbackOnly.EveryInterface));
    }

    static bool Succeeds(Action action, out string error)
    {
        try
        {
            action();
            error = "";
            return true;
        }
        catch (Exception e)
        {
            error = (e.InnerException ?? e).Message;
            return false;
        }
    }
}
