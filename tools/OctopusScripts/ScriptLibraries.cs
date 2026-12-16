using System.IO;
namespace RevitProjectBrain.Scripts;

/// <summary>
/// The libraries agents' scripts may use beside .NET, the Revit API and ctx (owner approved 2026-12-02;
/// docs/AI_SCRIPTS.md, "Libraries"): shipped beside Octopus.dll, given to the compiler, and loaded by each script in its
/// own context so another add-in's copy is never used or disturbed. FastNoiseLite is built into Octopus.dll itself.
/// Shared by the add-in and octoskill.
/// </summary>
public static class ScriptLibraries
{
    public static readonly IReadOnlyList<string> Names = new[] { "MathNet.Numerics", "NetTopologySuite", "Clipper2Lib" };

    /// <summary>Whether an assembly a script asks for is one of these libraries.</summary>
    public static bool Owns(string? name) => name is not null && Names.Contains(name, StringComparer.Ordinal);

    /// <summary>The libraries present in <paramref name="folder"/>.</summary>
    public static IEnumerable<string> Paths(string folder) =>
        Names.Select(n => Path.Combine(folder, n + ".dll")).Where(File.Exists);
}
