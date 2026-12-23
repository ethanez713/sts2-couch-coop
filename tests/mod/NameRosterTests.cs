using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using static CouchCoop.Tests.Program;

namespace CouchCoop.Tests;

static class NameRosterTests
{
    const ulong SteamHost = 76561190000000001;
    const ulong CouchClient = 1000;

    public static void Run()
    {
        var sent = new NameRoster(7, new Dictionary<ulong, string> { [SteamHost] = "Zo\u00eb \"Z\" \ud83c\udfae", [CouchClient] = "Mom" }, [CouchClient]);
        NameRoster received = NameRoster.Parse(sent.ToJson());
        Check("a roster survives the trip to another window",
            received.Seq == sent.Seq && received.Names.OrderBy(n => n.Key).SequenceEqual(sent.Names.OrderBy(n => n.Key))
            && received.CouchPeers.SequenceEqual(sent.CouchPeers));
        Check("an incomplete roster is refused", Throws(() => NameRoster.Parse("{\"Seq\": 1}")));
        Check("the launcher's names file is read, skipping blank names",
            LauncherName.ParseFile("""[{"net_id": 1, "name": "Ann"}, {"name": "", "net_id": 1000}, {"net_id": 2000}]""")
                .SequenceEqual([(1UL, "Ann")]));
    }

    static bool Throws(Action action)
    {
        try
        {
            action();
            return false;
        }
        catch (JsonException)
        {
            return true;
        }
    }
}
