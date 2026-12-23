using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace RevitProjectBrain;

/// <summary>
/// One tool of an outside server as the person agreed to it. <see cref="ReadOnly"/> is the server's own claim;
/// <see cref="Print"/> is taken from everything the server said of the tool, so any later change of it is seen.
/// </summary>
public sealed record OutsideTool
{
    public const int LongestDescription = 1000;
    private const int LongestSchema = 30_000;
    private static readonly Regex GoodName = new(@"^[A-Za-z0-9_][A-Za-z0-9_./-]{0,127}\z", RegexOptions.CultureInvariant);

    public string Name { get; init; } = "";
    public string Description { get; init; } = "";
    public bool ReadOnly { get; init; }
    public string Schema { get; init; } = """{"type":"object"}""";
    public string Print { get; init; } = "";

    /// <summary>
    /// A tool from a server's tools/list, or null when Octopus does not take it: a name with other characters, or an input
    /// schema that is not an object or is too long to read.
    /// </summary>
    public static OutsideTool? From(JsonNode? node)
    {
        if (node is not JsonObject tool || Text(tool, "name") is not { } name || !GoodName.IsMatch(name))
            return null;
        if (tool["inputSchema"] is not JsonObject schema || schema.ToJsonString().Length > LongestSchema)
            return null;
        var notes = tool["annotations"] as JsonObject;
        return new OutsideTool
        {
            Name = name,
            Description = OutsideServerRules.Clean(Text(tool, "description") ?? Text(tool, "title"), LongestDescription),
            // Only a plain "it reads" counts, and only when nothing else it says takes that back.
            ReadOnly = Flag(notes, "readOnlyHint") == true && Flag(notes, "destructiveHint") != true,
            Schema = schema.ToJsonString(),
            Print = PrintOf(tool),
        };
    }

    /// <summary>The same for the same words in any order of fields; another for any change.</summary>
    private static string PrintOf(JsonObject tool)
    {
        var text = new StringBuilder();
        foreach (var field in new[] { "name", "title", "description", "inputSchema", "annotations" })
        {
            text.Append(field).Append('=');
            Write(tool[field], text);
            text.Append('\n');
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()))).ToLowerInvariant();
    }

    private static void Write(JsonNode? node, StringBuilder text)
    {
        switch (node)
        {
            case JsonObject item:
                text.Append('{');
                foreach (var pair in item.OrderBy(p => p.Key, StringComparer.Ordinal))
                {
                    text.Append(JsonSerializer.Serialize(pair.Key)).Append(':');
                    Write(pair.Value, text);
                    text.Append(',');
                }
                text.Append('}');
                break;
            case JsonArray list:
                text.Append('[');
                foreach (var value in list)
                {
                    Write(value, text);
                    text.Append(',');
                }
                text.Append(']');
                break;
            default:
                text.Append(node?.ToJsonString() ?? "null");
                break;
        }
    }

    private static string? Text(JsonObject from, string key) =>
        from[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static bool? Flag(JsonObject? from, string key) =>
        from?[key] is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : null;
}

/// <summary>
/// How an outside server and its tools are named everywhere in Octopus: a program "server:weather", a tool
/// "weather/forecast". No tool, skill or program of Octopus has a slash or that prefix, so none can be taken for another.
/// </summary>
public static class OutsideNames
{
    /// <summary>The one Octopus tool that finds, calls and connects them.</summary>
    public const string ToolName = "outside_tools";

    /// <summary>A connected server among the programs (EnginePrograms), and one in the marketplace (install_skill).</summary>
    public const string Prefix = "server:";

    public static string ProgramOf(string server) => Prefix + server;

    public static string ToolOf(string server, string tool) => server + "/" + tool;

    /// <summary>The server and its own tool from "weather/forecast"; null for any other name.</summary>
    public static (string Server, string Tool)? Split(string? name)
    {
        var slash = name?.IndexOf('/') ?? -1;
        if (slash <= 0 || slash == name!.Length - 1)
            return null;
        var server = name.Substring(0, slash);
        return OutsideServerRules.IsId(server) ? (server, name.Substring(slash + 1)) : null;
    }

    public static bool IsTool(string? name) => Split(name) is not null;

    /// <summary>The server's id from a program's, or "" for any other program.</summary>
    public static string ServerOf(string program) =>
        program.StartsWith(Prefix, StringComparison.Ordinal) ? program.Substring(Prefix.Length) : "";

    /// <summary>Whether Octopus's own program answers this call: outside_tools, or install_skill of a server from the marketplace.</summary>
    public static bool IsHere(string tool, string input)
    {
        if (tool == ToolName)
            return true;
        if (tool != "install_skill")
            return false;
        try
        {
            return (JsonNode.Parse(input) as JsonObject)?["id"] is JsonValue id && id.TryGetValue<string>(out var text) && ServerOf(text.Trim()).Length > 0;
        }
        catch (JsonException)
        {
            return false; // the installer says what is wrong with the input
        }
    }

    /// <summary>What an agent, a flow and the Hub say when a server is not connected on this computer.</summary>
    public static string NotConnected(string server) =>
        $"The outside server {server} is not connected on this computer. The person connects it in Octopus Hub › Apps, from the marketplace " +
        "(Octopus Flow › Marketplace), or an agent prepares it with outside_tools action=connect and the person says yes.";

    /// <summary>The call inside an outside_tools input, for the queue: the server's tool and its own input.</summary>
    public static (string Tool, string Input) CallOf(string input)
    {
        var asked = JsonNode.Parse(input) as JsonObject;
        var tool = asked?["tool"] is JsonValue value && value.TryGetValue<string>(out var text) ? text.Trim() : "";
        if (asked?["action"]?.ToString() != "call" || !IsTool(tool))
        {
            throw new InvalidOperationException(
                "From outside_tools only a call goes in the queue: tool \"<server>/<tool>\" with its input. Nothing was queued.");
        }
        return (tool, (asked["input"] as JsonObject)?.ToJsonString() ?? "{}");
    }
}
