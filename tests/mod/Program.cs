using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;

namespace CouchCoop.Tests;

// Checks the mod against the installed game's assemblies, without starting the game: a game
// update can rename or retype what the mod patches, which the compiler sees only in part.
static class Program
{
    static int _failures;

    static int Main()
    {
        string gameData = typeof(Program).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(a => a.Key == "GameData").Value!;
        AssemblyLoadContext.Default.Resolving += (context, name) =>
        {
            string path = Path.Combine(gameData, name.Name + ".dll");
            return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
        };
        NameRosterTests.Run();
        GameCompatibility.Run();
        Console.WriteLine(_failures == 0 ? "all passed" : $"{_failures} failed");
        return _failures == 0 ? 0 : 1;
    }

    internal static void Check(string what, bool ok, string detail = "")
    {
        Console.WriteLine($"  {(ok ? "ok   " : "FAIL ")} {what}{(ok || detail == "" ? "" : ": " + detail)}");
        if (!ok) _failures++;
    }
}
