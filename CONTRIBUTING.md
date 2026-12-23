# Contributing a skill

Octopus is a layer above engineering programs (Revit, AutoCAD, and Rhino with Grasshopper today). This repository takes
skills, flows and agents. **Skills are C# scripts that run in Revit**, and the Octopus beta can install them now. Flows
chain steps across the programs; flows and agents need Octopus Flow, which is not in the beta yet.

Use your AI app with Octopus MCP to develop a small C# method body against an open Revit model. Test it through Octopus's query or modify workflow, review its effects and approval preview, and keep its code and limitations. Domain counts, room associations and quantities continue to use programmed Octopus skills.

Add a new, unpacked version:

    skills/acme.example/1.0.0/
      skill.json
      script.cs
      README.md
      examples/default.json

The script is the body of static object? Run(ScriptContext ctx). Use ctx.Doc, ctx.UiDoc, ctx.View and ctx.Log; skill inputs use ctx.Input in the client integration. Return JSON-serializable values. Octopus owns the transaction. Scripts cannot create Revit transactions, start background work (threads, async, timers, Revit events, windows left open), invoke reflection or native code, or use dynamic. Saving, syncing, closing or opening a model goes through ctx.Save, ctx.Sync, ctx.Close and ctx.Open, and only when the person asks for it. Files, networks and other programs are allowed, but the review lists them: say in the README why the skill needs them. The policy is a best-effort check; review the source and test it in Revit.

The format-1 manifest contains format, id, name, version, author, description, family, changesModel, inputSchema, entry and revit. Use an id of 3–64 lowercase letters, digits, hyphens or dots, starting with a letter and containing no double dots. A publisher prefix is recommended. The folder id and version must match the manifest. Versions use digits in MAJOR.MINOR.PATCH. Families are Read, Annotation, Modeling and Generating. Name and author are nonblank and at most 80 characters; description is nonblank and at most 600. inputSchema is an object with type "object"; entry is script.cs; revit is a nonempty list of four-digit years.

Packages allow at most 50 files and 1 MB compressed; each entry is at most 256 KB. Only .json, .cs and .md files are allowed. Paths must be relative, without backslashes or double dots; nested archives are refused. Every example must be valid JSON, an object, and contain every top-level required input name. Format 1 does not validate further JSON Schema constraints. Write a README describing inputs, intended use, limitations and Revit testing.

Run validation before submitting:

    dotnet tools/OctopusSkill/bin/Release/net8.0/octoskill.dll validate skills/acme.example/1.0.0
    dotnet tools/OctopusSkill/bin/Release/net8.0/octoskill.dll validate skills/acme.example/1.0.0 --revit-api "/path/to/Revit"

Open a pull request with the unpacked files so the owner can read the script. Once a version is on main, create a new version to change it. The PR check refuses edits or removal of published versions. Validation without Revit is limited to syntax and System-level policy. The owner reviews the source and Revit behavior before merge. Publishing after merge signs the package hash and identity using the repository secret. Contributors never supply private keys or review flags. Every execution remains subject to Octopus approval and logging.

Pull requests may only add new skills/<id>/<version>/, flows/<id>/<version>/, agents/<id>/<version>/ or servers/<id>/<version>/ folders. Tool and workflow changes come only from maintainers on main.

# Contributing a flow

In Octopus Flow, open **Marketplace**, choose your flow under **Share yours** and press **Prepare to share**. Octopus
writes `Documents\Octopus Skills\marketplace\flows\<id>\<version>\flow.json` without your project, its files, your
words or the edit history. Read it: once merged it is public.

    flows/<id>/<version>/
      flow.json
      README.md        (optional)

The flow's `id` is its folder's name; the folder below it is the version (MAJOR.MINOR.PATCH). It needs an `author` and
a `description` (what it does, at most 600 characters). A published flow has no `project`, `request` or `history`. Its
C# steps get the same check as a skill; Python steps are read by the reviewer. Validate it:

    dotnet tools/OctopusSkill/bin/Release/net8.0/octoskill.dll validate flows/<id>/<version>

# Contributing an agent

In Octopus Flow, **Marketplace → Share yours**, choose your agent and press **Prepare to share**; or write the file:

    agents/<id>/<version>/
      agent.json
      README.md        (optional)

```json
{
  "name": "Warnings watch",
  "description": "After each Sync, counts Revit's warnings by kind and says which kinds grew.",
  "author": "Your name",
  "request": "Count the model's warnings by kind after each Sync and tell me which grew.",
  "schedule": "",
  "afterSync": true,
  "runsPerDay": 12,
  "calls": [{ "tool": "run_query", "input": { "title": "Warnings by kind", "code": "..." } }]
}
```

`request` is the goal in words. `schedule` is cron (`0 7 * * 1-5`) or empty; `afterSync` runs it after each Sync with
Central; `runsPerDay` is 1 to 48. `calls` are 1 to 20 reads, each a tool of Octopus and its input. An agent only reads:
when it is installed, Octopus refuses any tool that changes a model or waits for the person. The file may not choose
the model, the AI that explains reports or whether it is on: the person who installs it does. `run_query` code gets the
same check as a skill. Validate it:

    dotnet tools/OctopusSkill/bin/Release/net8.0/octoskill.dll validate agents/<id>/<version>

# Contributing an MCP server

This kind is not open in the public repository yet; it opens with the release that can connect servers.

A server gives Octopus the tools of a program or a service it does not have. The marketplace holds its description,
never the program:

1. Write the server with any MCP SDK. Mark every tool that only reads with `readOnlyHint: true`; Octopus treats any
   other tool as one that changes something and asks the person before it.
2. Publish it: a package on npm, PyPI or NuGet with an exact version, or a public https address.
3. Connect that published version in Octopus on your own computer and try its tools.
4. In Octopus Hub, **Marketplace > Share yours**, choose the server and press **Prepare to share**. Octopus writes
   `Documents\Octopus Skills\marketplace\servers\<id>\<version>\server.json`, with the names of its keys and never a value.

```json
{
  "name": "City weather",
  "description": "The forecast of a city, from the weather service's public data.",
  "command": "npx",
  "arguments": ["-y", "@acme/weather-server@1.2.3"],
  "keys": [{ "name": "WEATHER_API_KEY", "description": "From your account page at the weather service" }],
  "author": "Your name",
  "tools": [{ "name": "forecast", "description": "The forecast of a city.", "readOnly": true, "print": "..." }]
}
```

`command` is `npx` (npm, `name@1.2.3`), `uvx` (PyPI, `name==1.2.3`) or `dnx` (NuGet, `name@1.2.3`); a service has
`address` (https) instead of `command` and `arguments`. No key, password or path of your own computer anywhere. `tools`
is what Octopus read from the server when you prepared it: when the server answers with other tools, the person is told
so before it is connected. Validate it:

    dotnet tools/OctopusSkill/bin/Release/net8.0/octoskill.dll validate servers/<id>/<version>

The reviewer reads the description, opens the package's page and its source, and may decline a server whose source cannot
be read. The signature says the description was reviewed; it is not a promise about the program.
