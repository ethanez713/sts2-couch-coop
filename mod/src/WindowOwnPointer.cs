using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Logging;

namespace CouchCoop;

// Gives each couch window its own pointer. Godot's root Viewport.GetMousePosition reads the
// one system cursor, and WarpMouse moves it, so with touch kept off that cursor the touch
// player's dragged card followed the mouse player, and Touch-STS2 parking its pointer yanked
// the mouse player's cursor. The call sites in the game and Touch-STS2 that read or move the
// pointer are rewritten to use the window's own last input position instead.
static class WindowOwnPointer
{
    // Every type in sts2.dll that makes the calls below, as tests/mod checks. Nested lambda and
    // async types are rewritten too.
    internal static readonly Type[] GameCallers =
    {
        typeof(MegaCrit.Sts2.Core.Nodes.Combat.NMouseCardPlay),
        typeof(MegaCrit.Sts2.Core.Nodes.Combat.NTargetingArrow),
        typeof(MegaCrit.Sts2.Core.Nodes.Potions.NPotionPopup),
        typeof(MegaCrit.Sts2.Core.Nodes.Screens.TreasureRoomRelic.NHandImageCollection),
        typeof(MegaCrit.Sts2.Core.Nodes.Reaction.NReactionWheel),
        typeof(MegaCrit.Sts2.Core.Nodes.Screens.Map.NMouseHeldMapDrawingInput),
        typeof(MegaCrit.Sts2.Core.Nodes.Vfx.NFollowCursor),
        typeof(MegaCrit.Sts2.Core.Nodes.CommonUi.NControllerManager),
        typeof(MegaCrit.Sts2.Core.Nodes.CommonUi.NCursorManager),
        typeof(MegaCrit.Sts2.Core.Nodes.CommonUi.NDropdownScrollbar),
    };

    // Optional mods, loaded only in some setups.
    static readonly string[] ModCallers = { "TouchSts2.TouchRuntime" };

    internal static readonly MethodInfo? HotkeyHandler =
        AccessTools.Method(typeof(MegaCrit.Sts2.Core.Nodes.CommonUi.NHotkeyManager), "_UnhandledInput");

    internal static readonly Dictionary<MethodInfo, MethodInfo> Replacements = new()
    {
        [AccessTools.Method(typeof(Viewport), nameof(Viewport.GetMousePosition))] =
            AccessTools.Method(typeof(WindowOwnPointer), nameof(MousePosition)),
        [AccessTools.Method(typeof(CanvasItem), nameof(CanvasItem.GetGlobalMousePosition))] =
            AccessTools.Method(typeof(WindowOwnPointer), nameof(GlobalMousePosition)),
        [AccessTools.Method(typeof(Viewport), nameof(Viewport.WarpMouse))] =
            AccessTools.Method(typeof(WindowOwnPointer), nameof(WarpViewportMouse)),
        [AccessTools.Method(typeof(Input), nameof(Input.WarpMouse))] =
            AccessTools.Method(typeof(WindowOwnPointer), nameof(WarpMouse)),
        [AccessTools.Method(typeof(DisplayServer), nameof(DisplayServer.MouseGetPosition))] =
            AccessTools.Method(typeof(WindowOwnPointer), nameof(ScreenMousePosition)),
        [AccessTools.PropertyGetter(typeof(Input), nameof(Input.MouseMode))] =
            AccessTools.Method(typeof(SoftwareCursor), nameof(SoftwareCursor.GetMouseMode)),
        [AccessTools.PropertySetter(typeof(Input), nameof(Input.MouseMode))] =
            AccessTools.Method(typeof(SoftwareCursor), nameof(SoftwareCursor.SetMouseMode)),
        [AccessTools.Method(typeof(Input), nameof(Input.SetCustomMouseCursor))] =
            AccessTools.Method(typeof(SoftwareCursor), nameof(SoftwareCursor.SetCustomMouseCursor)),
    };

    // In window pixels: the last real mouse or touch position this window received, or where
    // the game last warped it. Set by CouchWindow's hook.
    public static Vector2 Pointer;

    // Runs after every mod has loaded, so Touch-STS2's types resolve.
    public static void Install()
    {
        foreach (var (original, replacement) in Replacements.ToList().Where(r => !SameStackShape(r.Key, r.Value)))
        {
            Log.Error($"[CouchCoop] pointer: {replacement.Name} does not match {original.DeclaringType?.Name}.{original.Name}; left alone");
            Replacements.Remove(original);
        }
        var harmony = new Harmony("sts2-couch.CouchCoop.pointer");
        var transpiler = new HarmonyMethod(AccessTools.Method(typeof(WindowOwnPointer), nameof(Rewrite)));
        int patched = 0;
        IEnumerable<Type> callers = GameCallers.Concat(ModCallers.Select(AccessTools.TypeByName).OfType<Type>());
        foreach (MethodBase method in callers.SelectMany(MethodsOf).Where(CallsPointerApi))
        {
            try
            {
                harmony.Patch(method, transpiler: transpiler);
                patched++;
            }
            catch (Exception e)
            {
                Log.Error($"[CouchCoop] pointer: could not rewrite {method.DeclaringType?.Name}.{method.Name}: {e.Message}");
            }
        }
        // Hotkeys may be bound to mouse buttons, which here reach a window that isn't focused.
        try
        {
            harmony.Patch(HotkeyHandler, transpiler: new HarmonyMethod(AccessTools.Method(typeof(WindowOwnPointer), nameof(RewriteFocusCheck))));
        }
        catch (Exception e)
        {
            Log.Error($"[CouchCoop] pointer: could not rewrite the hotkey focus check: {e.Message}");
        }
        Log.Info($"[CouchCoop] each window keeps its own pointer ({patched} call sites rewritten)");
    }

    // A static replacement takes the original's instance (if any) as its first parameter.
    internal static bool SameStackShape(MethodInfo original, MethodInfo replacement)
    {
        IEnumerable<Type> takes = original.GetParameters().Select(p => p.ParameterType);
        if (!original.IsStatic)
        {
            takes = takes.Prepend(original.DeclaringType!);
        }
        return replacement.IsStatic && replacement.ReturnType == original.ReturnType
               && takes.SequenceEqual(replacement.GetParameters().Select(p => p.ParameterType));
    }

    internal static IEnumerable<MethodBase> MethodsOf(Type type)
    {
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance
                                 | BindingFlags.Static | BindingFlags.DeclaredOnly;
        IEnumerable<MethodBase> own = type.GetMethods(all).Where(m => !m.IsAbstract && !m.ContainsGenericParameters)
            .Concat<MethodBase>(type.GetConstructors(all));
        return own.Concat(type.GetNestedTypes(all).Where(t => !t.ContainsGenericParameters).SelectMany(MethodsOf));
    }

    internal static bool CallsPointerApi(MethodBase method)
    {
        try
        {
            return PatchProcessor.GetOriginalInstructions(method)
                .Any(i => i.operand is MethodInfo called && Replacements.ContainsKey(called));
        }
        catch (Exception)
        {
            return false;
        }
    }

    static IEnumerable<CodeInstruction> RewriteFocusCheck(IEnumerable<CodeInstruction> instructions)
    {
        MethodInfo focused = AccessTools.Method(typeof(MegaCrit.Sts2.Core.Nodes.NGame), nameof(MegaCrit.Sts2.Core.Nodes.NGame.IsGameFocusedWindow));
        foreach (CodeInstruction instruction in instructions)
        {
            if (instruction.operand is MethodInfo called && called == focused)
            {
                instruction.operand = AccessTools.Method(typeof(WindowOwnPointer), nameof(IsGameFocusedWindow));
            }
            yield return instruction;
        }
    }

    public static bool IsGameFocusedWindow() =>
        SeatPointer.Active ? SeatPointer.CouchWindowInFront() : MegaCrit.Sts2.Core.Nodes.NGame.IsGameFocusedWindow();

    static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions)
    {
        foreach (CodeInstruction instruction in instructions)
        {
            if (instruction.operand is MethodInfo called && Replacements.TryGetValue(called, out MethodInfo? replacement))
            {
                instruction.opcode = OpCodes.Call;
                instruction.operand = replacement;
            }
            yield return instruction;
        }
    }

    static bool IsRoot(Viewport viewport) => viewport.GetParent() == null;

    // Godot's own fallback when no system mouse exists.
    public static Vector2 MousePosition(Viewport viewport) => IsRoot(viewport)
        ? viewport.GetScreenTransform().AffineInverse() * Pointer
        : viewport.GetMousePosition();

    public static Vector2 GlobalMousePosition(CanvasItem item) =>
        item.GetCanvasTransform().AffineInverse() * MousePosition(item.GetViewport());

    public static void WarpViewportMouse(Viewport viewport, Vector2 position)
    {
        if (!IsRoot(viewport))
        {
            viewport.WarpMouse(position);
            return;
        }
        WarpMouse(viewport.GetScreenTransform() * position);
    }

    public static void WarpMouse(Vector2 windowPosition)
    {
        if (SeatPointer.Active)
        {
            SeatPointer.WarpTo(windowPosition);
        }
        else
        {
            Pointer = windowPosition;
        }
    }

    public static Vector2I ScreenMousePosition() => SeatPointer.Active
        ? DisplayServer.WindowGetPosition() + (Vector2I)Pointer
        : DisplayServer.MouseGetPosition();
}
