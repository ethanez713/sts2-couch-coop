using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Rooms;

namespace CouchCoop;

// An "End Turn for All" button beside Ping. Each couch window is its own game process and the
// game only lets a player end their own turn, so the button asks the other windows over
// localhost UDP to press their own End Turn.
static class EndTurnForAll
{
    const string Message = "end-turn";
    const int BasePort = 33790;
    const int MaxSeats = 4;

    static int SeatPort(int seat) => BasePort + seat;

    static int OwnSeat => CouchMod.Seat ?? 0;

    public static void StartListening()
    {
        int port = SeatPort(OwnSeat);
        var thread = new Thread(() => Listen(port)) { IsBackground = true, Name = "CouchCoop end-turn listener" };
        thread.Start();
    }

    // A window from the previous launch can still hold the port for a few seconds while it exits.
    const int BindAttempts = 30;
    static readonly TimeSpan BindRetry = TimeSpan.FromSeconds(2);

    static UdpClient Bind(int port)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return new UdpClient(new IPEndPoint(IPAddress.Loopback, port));
            }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.AddressAlreadyInUse && attempt < BindAttempts)
            {
                Thread.Sleep(BindRetry);
            }
        }
    }

    static void Listen(int port)
    {
        try
        {
            using var udp = Bind(port);
            while (true)
            {
                IPEndPoint? from = null;
                string text = Encoding.UTF8.GetString(udp.Receive(ref from));
                try
                {
                    Handle(text);
                }
                catch (Exception e)
                {
                    Log.Error($"[CouchCoop] seat message: {e.Message}");
                }
            }
        }
        catch (Exception e)
        {
            Log.Error($"[CouchCoop] end-turn listener on port {port} stopped: {e.GetType().Name} {(e as SocketException)?.SocketErrorCode} {e.Message}");
        }
    }

    public static void AskOthersToEndTurn() => SendToOthers(Message);

    internal static void SendToOthers(string text)
    {
        using var udp = new UdpClient();
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        foreach (int seat in Enumerable.Range(0, MaxSeats).Where(s => s != OwnSeat))
        {
            udp.Send(bytes, bytes.Length, new IPEndPoint(IPAddress.Loopback, SeatPort(seat)));
        }
    }

    static void Handle(string text)
    {
        if (text == Message)
        {
            Callable.From(EndOwnTurn).CallDeferred();
            return;
        }
        if (text.StartsWith(CouchNames.MessagePrefix, StringComparison.Ordinal))
            CouchNames.Merge(text[CouchNames.MessagePrefix.Length..]);
    }

    static readonly AccessTools.FieldRef<NEndTurnButton, CombatState?> ButtonCombatState =
        AccessTools.FieldRefAccess<NEndTurnButton, CombatState?>("_combatState");

    static void EndOwnTurn()
    {
        NEndTurnButton? button = NCombatRoom.Instance?.Ui?.EndTurnButton;
        if (button == null || !CombatManager.Instance.IsInProgress)
        {
            return;
        }
        Player? me = LocalContext.GetMe(ButtonCombatState(button));
        // CallReleaseLogic toggles, so only press it while this player's turn is still open.
        if (me != null && !CombatManager.Instance.IsPlayerReadyToEndTurn(me))
        {
            Log.Info("[CouchCoop] ending turn on request from another window");
            button.CallReleaseLogic();
        }
    }
}

[HarmonyPatch(typeof(NPingButton))]
static class EndTurnForAllButton
{
    const string Label = "End Turn for All";
    // Ping's art is 150 px wide; the longer label needs a wider banner beside it.
    const float Width = 240;
    const float Gap = 8;
    static readonly Dictionary<NPingButton, Control> Clones = new();
    static readonly FieldInfo? PingState = AccessTools.Field(typeof(NPingButton), "_state");

    // A script-less copy of the Ping button's scene keeps its art and font, and as its child
    // it rides the same slide-in and slide-out animations.
    [HarmonyPostfix, HarmonyPatch(nameof(NPingButton._Ready))]
    static void AfterReady(NPingButton __instance)
    {
        var clone = (Control)__instance.Duplicate((int)Node.DuplicateFlags.Groups);
        clone.Name = "EndTurnForAll";
        clone.UniqueNameInOwner = false;
        clone.MouseFilter = Control.MouseFilterEnum.Stop;
        foreach (Control child in clone.FindChildren("*", owned: false).OfType<Control>())
        {
            child.MouseFilter = Control.MouseFilterEnum.Ignore;
        }
        clone.GetNodeOrNull<Control>("Visuals/ControllerIcon")?.Hide();
        // The copy starts with the disabled tint Ping applies to itself in _Ready.
        ShaderMaterial? shader = null;
        if (clone.GetNodeOrNull<TextureRect>("Visuals/Image") is { } image)
        {
            image.StretchMode = TextureRect.StretchModeEnum.Scale;
            image.Modulate = Colors.White;
            if (image.Material is ShaderMaterial original)
            {
                image.Material = shader = (ShaderMaterial)original.Duplicate();
                shader.SetShaderParameter("v", 1f);
            }
        }
        if (clone.GetNodeOrNull<Label>("Visuals/Label") is { } label)
        {
            label.Text = Label;
            label.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
            label.VerticalAlignment = VerticalAlignment.Center;
            label.Modulate = StsColors.cream;
        }
        clone.MouseEntered += () => shader?.SetShaderParameter("v", 1.5f);
        clone.MouseExited += () => shader?.SetShaderParameter("v", 1f);
        clone.GuiInput += e =>
        {
            if (e is InputEventMouseButton { ButtonIndex: MouseButton.Left, Pressed: false })
            {
                EndTurnForAll.AskOthersToEndTurn();
                clone.Visible = false;
            }
        };
        clone.Visible = false;
        __instance.AddChild(clone);
        // Ping's root is anchored to its parent's bottom-right; the copy is placed by its parent's top-left.
        clone.SetAnchorsPreset(Control.LayoutPreset.TopLeft);
        clone.Size = new Vector2(Width, __instance.Size.Y);
        clone.Position = new Vector2(-Width - Gap, 0);
        Clones[__instance] = clone;
        __instance.TreeExiting += () => Clones.Remove(__instance);
    }

    [HarmonyPostfix, HarmonyPatch("SetState")]
    static void AfterSetState(NPingButton __instance)
    {
        if (Clones.TryGetValue(__instance, out Control? clone))
        {
            clone.Visible = PingState?.GetValue(__instance)?.ToString() == "Enabled";
        }
    }
}
