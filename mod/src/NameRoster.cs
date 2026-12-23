using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CouchCoop;

// What the host tells the other couch windows. Seq grows with every send, so a datagram that
// arrives late is ignored.
sealed record NameRoster(int Seq, Dictionary<ulong, string> Names, ulong[] CouchPeers)
{
    public string ToJson() => JsonSerializer.Serialize(this);

    public static NameRoster Parse(string json) =>
        JsonSerializer.Deserialize<NameRoster>(json) is { Names: not null, CouchPeers: not null } roster
            ? roster
            : throw new JsonException("incomplete name roster");
}

// An entry of mp_names.json, which launch.ps1 writes in the game's own format.
sealed record LauncherName([property: JsonPropertyName("net_id")] ulong NetId, [property: JsonPropertyName("name")] string? Name)
{
    public static IEnumerable<(ulong Id, string Name)> ParseFile(string json) =>
        from entry in JsonSerializer.Deserialize<LauncherName[]>(json) ?? []
        where !string.IsNullOrEmpty(entry.Name)
        select (entry.NetId, entry.Name);
}
