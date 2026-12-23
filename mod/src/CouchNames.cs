using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Platform.Null;
using MegaCrit.Sts2.Core.Platform.Steam;
using Steamworks;

namespace CouchCoop;

// Relayed on the end-turn socket, not in game packets: couch clients have Steam switched off,
// and a name inside a game message would be a new byte on the wire to vanilla friends.
static class CouchNames
{
    internal const string MessagePrefix = "names ";

    static readonly object Gate = new();
    static readonly Dictionary<ulong, string> Names = new();
    static readonly HashSet<ulong> CouchPeers = new();
    static int _seq;
    static bool _missingFileLogged;

    internal static bool HidesEveryRemoteCursor => !CouchMod.IsCouchHost && CouchMod.CouchHostId == null;

    internal static bool IsCouchPeer(ulong id)
    {
        if (CouchMod.IsCouchHost)
            return HybridNetHost.Current?.IsEnet(id) == true;
        if (CouchMod.CouchHostId is ulong hostId)
        {
            if (id == hostId) return true;
            lock (Gate)
                return CouchPeers.Contains(id);
        }
        return false;
    }

    internal static bool TryGet(ulong id, out string name)
    {
        lock (Gate)
        {
            if (Names.TryGetValue(id, out string? found) && !string.IsNullOrEmpty(found))
            {
                name = found;
                return true;
            }
        }
        name = "";
        return false;
    }

    internal static void BroadcastFromHost()
    {
        HybridNetHost? host = HybridNetHost.Current;
        if (!CouchMod.IsCouchHost || host == null) return;
        try
        {
            IEnumerable<(ulong Id, string Name)> fromFile = ReadMpNames();
            var fromSteam = new List<(ulong Id, string Name)>();
            AddPersona(fromSteam, host.NetId);
            foreach (ulong id in host.SteamPeers())
                AddPersona(fromSteam, id);
            ulong[] couch = host.EnetPeers();
            string payload;
            lock (Gate)
            {
                foreach ((ulong id, string persona) in fromFile)
                    Names[id] = persona;
                foreach ((ulong id, string persona) in fromSteam)
                    Names[id] = persona;
                _seq++;
                payload = new NameRoster(_seq, Names, couch).ToJson();
            }
            EndTurnForAll.SendToOthers(MessagePrefix + payload);
        }
        catch (Exception e)
        {
            Log.Error($"[CouchCoop] name roster: {e.Message}");
        }
    }

    internal static void Merge(string json)
    {
        if (CouchMod.IsCouchHost) return;
        NameRoster roster = NameRoster.Parse(json);
        lock (Gate)
        {
            if (roster.Seq <= _seq) return;
            _seq = roster.Seq;
            foreach ((ulong id, string persona) in roster.Names)
                Names[id] = persona;
            CouchPeers.Clear();
            CouchPeers.UnionWith(roster.CouchPeers);
        }
    }

    static void AddPersona(List<(ulong Id, string Name)> into, ulong id)
    {
        ulong self = SteamUser.GetSteamID().m_SteamID;
        string persona = id == self
            ? SteamFriends.GetPersonaName()
            : SteamFriends.GetFriendPersonaName(new CSteamID(id));
        if (!string.IsNullOrEmpty(persona))
            into.Add((id, persona));
    }

    static IEnumerable<(ulong Id, string Name)> ReadMpNames()
    {
        string path = Path.Combine(Directory.GetCurrentDirectory(), "mp_names.json");
        if (File.Exists(path))
            return LauncherName.ParseFile(File.ReadAllText(path));
        if (!_missingFileLogged)
        {
            _missingFileLogged = true;
            Log.Warn($"[CouchCoop] no mp_names.json in {Directory.GetCurrentDirectory()}");
        }
        return [];
    }
}

[HarmonyPatch(typeof(SteamPlatformUtilStrategy), nameof(SteamPlatformUtilStrategy.GetPlayerName))]
static class SteamCouchNames
{
    static bool Prefix(ulong playerId, ref string __result)
    {
        if (!CouchNames.TryGet(playerId, out string name)) return true;
        __result = name;
        return false;
    }
}

[HarmonyPatch(typeof(NullPlatformUtilStrategy), nameof(NullPlatformUtilStrategy.GetPlayerName))]
static class NullCouchNames
{
    static bool Prefix(ulong playerId, ref string __result)
    {
        if (!CouchNames.TryGet(playerId, out string name)) return true;
        __result = name;
        return false;
    }
}

[HarmonyPatch(typeof(NetHostGameService), nameof(NetHostGameService.OnPeerConnected))]
static class CouchNamesOnConnect
{
    static void Postfix() => CouchNames.BroadcastFromHost();
}

[HarmonyPatch(typeof(NetHostGameService), nameof(NetHostGameService.OnPeerDisconnected))]
static class CouchNamesOnDisconnect
{
    static void Postfix() => CouchNames.BroadcastFromHost();
}
