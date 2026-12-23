using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Multiplayer.Transport.ENet;
using MegaCrit.Sts2.Core.Nodes;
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
        MembersFoundByName();
        PointerCalls(harmony);
    }

    static void MembersFoundByName()
    {
        // CouchMod reads the command line from the engine, which isn't running here.
        foreach (FieldInfo field in typeof(CouchMod).Assembly.GetTypes().Where(t => t != typeof(CouchMod))
                     .SelectMany(t => t.GetFields(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly))
                     .Where(f => typeof(MemberInfo).IsAssignableFrom(f.FieldType) || IsFieldRef(f.FieldType)))
        {
            object? member = null;
            bool resolved = Succeeds(() => member = field.GetValue(null), out string error) && member != null;
            Check($"{field.DeclaringType!.Name}.{field.Name} resolves", resolved, error);
        }
    }

    static bool IsFieldRef(Type type) => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(AccessTools.FieldRef<,>);

    static void PointerCalls(Harmony harmony)
    {
        foreach (var (original, replacement) in WindowOwnPointer.Replacements)
        {
            Check($"{replacement.Name} can stand in for {original.DeclaringType!.Name}.{original.Name}", WindowOwnPointer.SameStackShape(original, replacement));
        }

        var rewrite = new HarmonyMethod(AccessTools.Method(typeof(WindowOwnPointer), "Rewrite"));
        foreach (MethodBase method in WindowOwnPointer.GameCallers.SelectMany(WindowOwnPointer.MethodsOf).Where(WindowOwnPointer.CallsPointerApi))
        {
            bool patched = Succeeds(() => harmony.Patch(method, transpiler: rewrite), out string error);
            Check($"{method.DeclaringType!.Name}.{method.Name} uses the window's own pointer", patched, error);
        }

        string[] missed = typeof(ENetHost).Assembly.GetTypes()
            .Where(t => !t.IsNested && t.Namespace?.StartsWith("MegaCrit.Sts2.Core.Debug") != true)
            .Except(WindowOwnPointer.GameCallers)
            .Where(t => WindowOwnPointer.MethodsOf(t).Any(WindowOwnPointer.CallsPointerApi))
            .Select(t => t.FullName!).ToArray();
        Check("no other game type reads or moves the system cursor", missed.Length == 0, string.Join(", ", missed));

        MethodInfo focused = AccessTools.Method(typeof(NGame), nameof(NGame.IsGameFocusedWindow));
        Check("hotkeys check for the focused window",
            WindowOwnPointer.HotkeyHandler != null && PatchProcessor.GetOriginalInstructions(WindowOwnPointer.HotkeyHandler).Any(i => i.Calls(focused)));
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
