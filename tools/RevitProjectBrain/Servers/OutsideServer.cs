using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace RevitProjectBrain;

/// <summary>
/// A key an outside server needs, by name only: the variable a program reads it from, or the header a web address takes
/// it in. Its value is typed by the person into Octopus's window and lives in <see cref="OutsideKeys"/>, nowhere else.
/// </summary>
public sealed record OutsideKey(string Name, string Description = "", string Format = "", bool Optional = false);

/// <summary>
/// An MCP server someone else made, as Octopus connects it (docs/OUTSIDE_SERVERS.md): a program on this computer
/// (<see cref="Command"/> with its <see cref="Arguments"/>) or a web address. Never a key's value.
/// </summary>
public sealed record OutsideServer
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Description { get; init; } = "";
    public string Command { get; init; } = "";
    public IReadOnlyList<string> Arguments { get; init; } = [];
    public string Address { get; init; } = "";
    public IReadOnlyList<OutsideKey> Keys { get; init; } = [];

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsWeb => Address.Length > 0;
}

/// <summary>What a command that downloads a package runs: who gives the package, its name and its exact version.</summary>
public sealed record OutsidePackage(string Runner, string Store, string Name, string Version);

/// <summary>
/// The rules of an outside server's definition, for one prepared by an agent, by the person or by the marketplace. Its
/// names and words are someone else's: they are cleaned, kept short and never followed. Plain code.
/// </summary>
public static class OutsideServerRules
{
    public const int MostArguments = 40;
    public const int MostKeys = 10;
    private const int LongestArgument = 1000;
    private const RegexOptions Plain = RegexOptions.CultureInvariant;
    private static readonly Regex GoodId = new(@"^[a-z][a-z0-9.-]{1,63}\z", Plain);
    private static readonly Regex GoodName = new(@"^[\p{L}\p{N}][\p{L}\p{M}\p{N} .,'()&+_-]{0,59}\z", Plain);
    private static readonly Regex GoodVariable = new(@"^[A-Za-z_][A-Za-z0-9_]{0,63}\z", Plain);
    private static readonly Regex GoodHeader = new(@"^[A-Za-z][A-Za-z0-9-]{0,63}\z", Plain);
    private static readonly Regex NpmPackage =
        new(@"^((?:@[a-z0-9][a-z0-9._-]*/)?[a-z0-9][a-z0-9._-]*)@([0-9]+\.[0-9]+\.[0-9]+(?:[-+][0-9A-Za-z.+-]+)?)\z", Plain);
    private static readonly Regex PythonPackage = new(@"^([A-Za-z0-9][A-Za-z0-9._-]*)(?:==|@)([0-9]+(?:\.[0-9]+)+(?:[A-Za-z0-9.+-]*)?)\z", Plain);
    private static readonly Regex NugetPackage = new(@"^([A-Za-z0-9][A-Za-z0-9._-]*)@([0-9]+\.[0-9]+\.[0-9]+(?:[-+][0-9A-Za-z.+-]+)?)\z", Plain);
    private static readonly Regex Secret = new("(api[-_]?key|access[-_]?key|token|secret|password|passwd|credential|authorization|bearer)",
        Plain | RegexOptions.IgnoreCase);
    private static readonly Regex ComputerPath = new(@"(^|[=\s""'])[A-Za-z]:[\\/]|\\\\[^\\]", Plain);
    private static readonly string[] Reserved =
        ["octopus", "revit", "rhino", "grasshopper", "autocad", "server", "flow", "agent", "catalog", "project"];

    /// <summary>Programs that run whatever text they are given: the server's own program is named instead.</summary>
    private static readonly string[] Shells =
        ["cmd", "powershell", "pwsh", "bash", "sh", "wsl", "wscript", "cscript", "mshta", "rundll32", "regsvr32", "msiexec", "curl", "certutil"];

    /// <summary>
    /// Programs that run a script or the text after an option (python -c, node -e), with the options that may stand before
    /// the script. Only these, because any other one could carry code or load some.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string[]> Interpreters = new Dictionary<string, string[]>
    {
        ["python"] = PythonOptions,
        ["pythonw"] = PythonOptions,
        ["python3"] = PythonOptions,
        ["py"] = PythonOptions,
        ["node"] = ["--no-warnings", "--enable-source-maps"],
        ["ruby"] = [],
        ["perl"] = [],
        ["php"] = [],
    };

    private static string[] PythonOptions => ["-u", "-I", "-s", "-S", "-E", "-B", "-O", "-3", "-m"];

    /// <summary>Other ways to download and run, which do not say an exact version in one place.</summary>
    private static readonly string[] OtherRunners = ["bunx", "bun", "pnpm", "pnpx", "yarn", "pipx", "npm", "pip", "uv", "deno"];

    /// <summary>What a program gets of Windows' own variables, and nothing else of the person's; a key may not take one of these names.</summary>
    public static readonly IReadOnlyList<string> WindowsVariables =
    [
        "PATH", "PATHEXT", "SYSTEMROOT", "WINDIR", "SYSTEMDRIVE", "COMSPEC", "TEMP", "TMP", "USERNAME", "USERDOMAIN", "USERPROFILE",
        "HOMEDRIVE", "HOMEPATH", "APPDATA", "LOCALAPPDATA", "PROGRAMDATA", "ALLUSERSPROFILE", "PUBLIC", "PROGRAMFILES", "PROGRAMFILES(X86)",
        "PROGRAMW6432", "COMMONPROGRAMFILES", "COMMONPROGRAMFILES(X86)", "NUMBER_OF_PROCESSORS", "PROCESSOR_ARCHITECTURE", "OS",
        "COMPUTERNAME", "HTTP_PROXY", "HTTPS_PROXY", "NO_PROXY",
    ];

    private static readonly string[] OwnHeaders =
    [
        "Host", "Content-Length", "Content-Type", "Accept", "Connection", "Transfer-Encoding", "Cookie", "Origin",
        "Mcp-Session-Id", "MCP-Protocol-Version",
    ];

    public static bool IsId(string? id) =>
        id is not null && GoodId.IsMatch(id) && !id.Contains("..") && !id.EndsWith(".", StringComparison.Ordinal);

    /// <summary>Whether a server may have this id: not one Octopus uses itself.</summary>
    public static bool IsFree(string id) => !Reserved.Contains(id);

    /// <summary>What is wrong with a definition, in plain words; empty when it can be shown to the person.</summary>
    public static IReadOnlyList<string> Problems(OutsideServer server)
    {
        var problems = new List<string>();
        if (!IsId(server.Id))
            problems.Add("server: a short id of 2 to 64 lowercase letters, digits, - and ., starting with a letter.");
        else if (Reserved.Contains(server.Id))
            problems.Add($"server: {server.Id} is a name Octopus uses itself. Choose another id.");
        if (!GoodName.IsMatch(server.Name))
            problems.Add("name: 1 to 60 letters, digits and spaces: what the person calls it.");
        else if (server.Name.IndexOf("octopus", StringComparison.OrdinalIgnoreCase) >= 0)
            problems.Add("name: an outside server may not carry Octopus's name.");
        if (server.Description.Length > 600)
            problems.Add("description: at most 600 characters.");
        if (server.IsWeb == server.Command.Length > 0)
            problems.Add("Give either command (a program on this computer, with its arguments) or address (a web address), one of the two.");
        else if (server.IsWeb)
            problems.AddRange(AddressProblems(server));
        else
            problems.AddRange(CommandProblems(server));
        problems.AddRange(KeyProblems(server));
        return problems;
    }

    /// <summary>
    /// What more the marketplace asks: everyone gets the same program, so it is a package with an exact version, or a web
    /// address others can reach; a path on the maker's computer is nothing to anyone else.
    /// </summary>
    public static IReadOnlyList<string> MarketProblems(OutsideServer server)
    {
        var problems = Problems(server).ToList();
        if (problems.Count > 0)
            return problems;
        if (server.Description.Trim().Length == 0)
            problems.Add("description: what the server does, 1 to 600 characters.");
        if (server.IsWeb && IsThisComputer(new Uri(server.Address)))
            problems.Add("address: one everyone can reach, not this computer.");
        if (!server.IsWeb && (Package(server) is null || server.Command != ProgramName(server.Command)))
        {
            problems.Add("command: in the marketplace a program is a published package with an exact version: npx with name@1.2.3 (npm), " +
                "uvx with name==1.2.3 (PyPI) or dnx with name@1.2.3 (NuGet). Publish it there first, then share it.");
        }
        if (server.Arguments.Any(a => ComputerPath.IsMatch(a)))
            problems.Add("arguments: no path of your own computer.");
        return problems;
    }

    private static IEnumerable<string> AddressProblems(OutsideServer server)
    {
        if (server.Arguments.Count > 0)
            yield return "arguments go with command, not with address.";
        if (!Uri.TryCreate(server.Address, UriKind.Absolute, out var address) || server.Address.Length > 500 || server.Address.Any(char.IsWhiteSpace))
        {
            yield return "address: a full web address such as https://example.com/mcp.";
            yield break;
        }
        if (address.Scheme != Uri.UriSchemeHttps && !(address.Scheme == Uri.UriSchemeHttp && IsThisComputer(address)))
            yield return "address: https only. http is taken for this computer alone (localhost).";
        if (address.UserInfo.Length > 0 || address.Fragment.Length > 0 || Secret.IsMatch(address.Query))
            yield return "address: no name, password or key inside it. Name the key in keys; the person types it into Octopus's window.";
    }

    private static IEnumerable<string> CommandProblems(OutsideServer server)
    {
        if (server.Command.Length > 400 || server.Command.Any(c => char.IsControl(c) || "\"<>|&^%*?".IndexOf(c) >= 0))
        {
            yield return "command: the program alone, such as npx, python or C:\\Tools\\server.exe; what follows it goes in arguments.";
            yield break;
        }
        if (server.Command.StartsWith(@"\\", StringComparison.Ordinal) || server.Command.StartsWith("//", StringComparison.Ordinal))
            yield return "command: a program on this computer, not on a network folder.";
        else if (server.Command.IndexOfAny(['\\', '/']) >= 0 && !IsFullPath(server.Command))
            yield return "command: the program's full path, or its name alone when Windows finds it.";
        if (server.Arguments.Count > MostArguments || server.Arguments.Any(a => a is null || a.Length > LongestArgument || a.Any(char.IsControl)))
        {
            yield return $"arguments: at most {MostArguments}, each one line.";
            yield break;
        }
        if (CarriesSecret(server.Arguments))
        {
            yield return "arguments: no key, token or password. Name it in keys; the person types it into Octopus's window " +
                "and the program reads it from that variable.";
        }
        var program = ProgramName(server.Command);
        if (Shells.Contains(program))
        {
            yield return $"command: {program} runs any text it is given. Name the server's own program instead.";
        }
        else if (Interpreters.TryGetValue(program, out var options) && !NamesItsScript(server.Arguments, options))
        {
            yield return $"arguments: after {program} name the server's own script or module. Code written in the arguments, and options " +
                "that load other code, are not taken: the person could not see what runs.";
        }
        else if (OtherRunners.Contains(program))
        {
            yield return $"command: use npx, uvx or dnx with the package's exact version instead of {program}, so the person sees what is downloaded.";
        }
        else if (program is "npx" or "uvx" or "dnx" && Package(server) is null)
        {
            yield return $"arguments: {program} downloads a package, so name it first, with its exact version, such as " +
                (program == "uvx" ? "example-server==1.2.3" : "example-server@1.2.3") + ". The latest, or a range, would change after the person's yes.";
        }
    }

    private static bool NamesItsScript(IReadOnlyList<string> arguments, string[] options)
    {
        var script = arguments.FirstOrDefault(a => !options.Contains(a));
        return script is { Length: > 0 } && !script.StartsWith("-", StringComparison.Ordinal);
    }

    private static IEnumerable<string> KeyProblems(OutsideServer server)
    {
        if (server.Keys.Count > MostKeys)
            yield return $"keys: at most {MostKeys}.";
        if (server.Keys.Select(k => k.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != server.Keys.Count)
            yield return "keys: each name once.";
        foreach (var key in server.Keys)
        {
            var name = Clean(key.Name, 40);
            if (server.IsWeb && (!GoodHeader.IsMatch(key.Name) || OwnHeaders.Contains(key.Name, StringComparer.OrdinalIgnoreCase)))
                yield return $"keys: \"{name}\" is not a header a key can go in; use Authorization or the service's own, such as X-Api-Key.";
            if (!server.IsWeb && (!GoodVariable.IsMatch(key.Name) || WindowsVariables.Contains(key.Name, StringComparer.OrdinalIgnoreCase)))
                yield return $"keys: \"{name}\" is not a variable a key can go in; use the name the program reads, such as EXAMPLE_API_KEY.";
            if (key.Description.Length > 200)
                yield return "keys: a description of at most 200 characters.";
            if (key.Format.Length > 0 && (key.Format.Length > 60 || key.Format.Any(char.IsControl) || key.Format.Split(["{key}"], StringSplitOptions.None).Length != 2))
                yield return "keys: format is the words around the key, with {key} once, such as \"Bearer {key}\".";
        }
    }

    /// <summary>
    /// The package npx, uvx or dnx would download, when the arguments name it first and with an exact version; null for any
    /// other command, and for a package without one.
    /// </summary>
    public static OutsidePackage? Package(OutsideServer server)
    {
        var program = ProgramName(server.Command);
        var arguments = server.Arguments.ToList();
        string[] quiet = program switch
        {
            "npx" => ["-y", "--yes", "-q", "--quiet"],
            "dnx" => ["-y", "--yes"],
            _ => [],
        };
        while (arguments.Count > 0 && quiet.Contains(arguments[0]))
            arguments.RemoveAt(0);
        if (program == "uvx" && arguments.Count > 2 && arguments[0] == "--from")
            arguments.RemoveAt(0);
        if (arguments.Count == 0)
            return null;
        (Regex? Pattern, string Store) known = program switch
        {
            "npx" => (NpmPackage, "npm (registry.npmjs.org)"),
            "uvx" => (PythonPackage, "PyPI (pypi.org)"),
            "dnx" => (NugetPackage, "NuGet (nuget.org)"),
            _ => (null, ""),
        };
        return known.Pattern?.Match(arguments[0]) is { Success: true } named
            ? new(program, known.Store, named.Groups[1].Value, named.Groups[2].Value)
            : null;
    }

    /// <summary>Where it runs, in one line a person can read and compare: the command as given, or the address.</summary>
    public static string Where(OutsideServer server) =>
        server.IsWeb ? server.Address : string.Join(" ", new[] { server.Command }.Concat(server.Arguments).Select(Shown));

    /// <summary>The program's own name: npx for C:\Program Files\nodejs\npx.cmd.</summary>
    public static string ProgramName(string command)
    {
        var name = command.Split('\\', '/').Last().ToLowerInvariant();
        var dot = name.LastIndexOf('.');
        if (dot <= 0)
            return name;
        return name.Substring(dot) is ".exe" or ".cmd" or ".bat" or ".com" or ".ps1" ? name.Substring(0, dot) : name;
    }

    public static bool IsThisComputer(Uri address) =>
        address.IsLoopback || address.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Someone else's words for a person or an agent to read: one line, no control or invisible characters (they can hide or
    /// turn text around), at most <paramref name="most"/> characters.
    /// </summary>
    public static string Clean(string? text, int most)
    {
        var clean = new StringBuilder();
        foreach (var c in text ?? "")
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c))
            {
                if (clean.Length > 0 && clean[clean.Length - 1] != ' ')
                    clean.Append(' ');
            }
            else if (CharUnicodeInfo.GetUnicodeCategory(c) is not (UnicodeCategory.Format or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned))
            {
                clean.Append(c);
            }
            if (clean.Length > most)
                return clean.ToString(0, most - 1).TrimEnd() + "…";
        }
        return clean.ToString().Trim();
    }

    /// <summary>A definition from its JSON; a field Octopus does not know is refused, so a key's value has nowhere to go.</summary>
    public static OutsideServer FromJson(string id, JsonObject json)
    {
        string[] known = ["name", "description", "command", "arguments", "address", "keys"];
        if (json.Select(p => p.Key).FirstOrDefault(k => !known.Contains(k)) is { } unknown)
        {
            throw new InvalidOperationException($"\"{Clean(unknown, 40)}\" is not part of a server's description: only {string.Join(", ", known)}. " +
                "A key's value is never written here: the person types it into Octopus's window.");
        }
        return new OutsideServer
        {
            Id = id,
            Name = Text(json, "name").Trim(),
            Description = Clean(Text(json, "description"), 601),
            Command = Text(json, "command").Trim(),
            Arguments = Texts(json["arguments"]),
            Address = Text(json, "address").Trim(),
            Keys = ReadKeys(json["keys"]),
        };
    }

    /// <summary>The definition as its JSON, without its id: what a package and the marketplace's repository carry.</summary>
    public static JsonObject ToJson(OutsideServer server)
    {
        var json = new JsonObject { ["name"] = server.Name, ["description"] = server.Description };
        if (server.IsWeb)
        {
            json["address"] = server.Address;
        }
        else
        {
            json["command"] = server.Command;
            json["arguments"] = new JsonArray(server.Arguments.Select(a => (JsonNode)a).ToArray());
        }
        var keys = new JsonArray();
        foreach (var key in server.Keys)
        {
            var row = new JsonObject { ["name"] = key.Name, ["description"] = key.Description };
            if (key.Format.Length > 0)
                row["format"] = key.Format;
            if (key.Optional)
                row["optional"] = true;
            keys.Add(row);
        }
        json["keys"] = keys;
        return json;
    }

    private static IReadOnlyList<OutsideKey> ReadKeys(JsonNode? node)
    {
        const string NamesOnly = "Names only, never the key itself: the person types it into Octopus's window.";
        if (node is null)
            return [];
        if (node is not JsonArray list)
            throw new InvalidOperationException("keys: a list of {name, description}. " + NamesOnly);
        var keys = new List<OutsideKey>();
        foreach (var item in list)
        {
            if (item is JsonValue value && value.TryGetValue<string>(out var bare))
            {
                keys.Add(new(bare.Trim()));
                continue;
            }
            if (item is not JsonObject key || key.Any(p => p.Key is not ("name" or "description" or "format" or "optional")))
                throw new InvalidOperationException("keys: each is {name, description, format, optional}. " + NamesOnly);
            var optional = key["optional"] is JsonValue flag && flag.TryGetValue<bool>(out var yes) && yes;
            keys.Add(new(Text(key, "name").Trim(), Clean(Text(key, "description"), 201), Text(key, "format"), optional));
        }
        return keys;
    }

    private static IReadOnlyList<string> Texts(JsonNode? node)
    {
        if (node is null)
            return [];
        if (node is not JsonArray list || list.Any(i => i is not JsonValue v || !v.TryGetValue<string>(out _)))
            throw new InvalidOperationException("arguments: a list of texts, one for each argument.");
        return list.Select(i => i!.GetValue<string>()).ToArray();
    }

    private static string Text(JsonObject json, string name)
    {
        if (json[name] is null)
            return "";
        return json[name] is JsonValue value && value.TryGetValue<string>(out var text)
            ? text
            : throw new InvalidOperationException($"{name}: a text.");
    }

    /// <summary>--api-key=abc, API_TOKEN=abc, --token abc, "Authorization: Bearer abc": a key written where everyone reads it.</summary>
    private static bool CarriesSecret(IReadOnlyList<string> arguments)
    {
        for (var i = 0; i < arguments.Count; i++)
        {
            var argument = arguments[i];
            var split = argument.IndexOfAny(['=', ':']);
            if (split > 0 && argument.Length > split + 1 && argument.IndexOf('/') != split + 1 && Secret.IsMatch(argument.Substring(0, split)))
                return true;
            var option = argument.StartsWith("-", StringComparison.Ordinal) && split < 0 && Secret.IsMatch(argument);
            if (option && i + 1 < arguments.Count && !arguments[i + 1].StartsWith("-", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static bool IsFullPath(string path) =>
        path.Length > 3 && char.IsLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/';

    private static string Shown(string part) => part.Length == 0 || part.Any(char.IsWhiteSpace) ? "\"" + part + "\"" : part;
}
