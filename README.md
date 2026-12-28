# Octopus Marketplace

Ready-made work for Revit, AutoCAD and Rhino, shared by the people who use [Octopus](https://mohamdazab.com/octopus/).

Octopus is the AI engineering environment: your AI agent works inside your engineering programs, joins them and remembers how
you work. When a job goes well, you can keep it and use it again with one press. Here you share that work and take what others made.

You need Octopus on your computer. It is a free beta for Windows: [get Octopus](https://mohamdazab.com/octopus/).

## What you find here

| Kind | What it is | Changes your model? |
|---|---|---|
| **Skill** | A job your AI agent does for you in Revit, such as tagging the doors that have no tag | Some do; each one says so |
| **Tool** | A button in Revit with a small form: fill it in and press Run | Some do; each one says so |
| **Flow** | A chain of steps across Revit, Rhino, Grasshopper and AutoCAD | Some do; each one says so |
| **Agent** | Watches a project on a schedule or after each Sync, and reports what changed | Never: agents only read |
| **MCP server** | Connects Octopus to a program or service it does not have. Only its description is kept here | Depends on the server |

A change to a Revit model follows your approval setting. By default you see it first, and it is written only when you press
Apply. One undo in Revit takes it back.

## Install something

1. Open **Octopus Flow** and choose **Marketplace**. For skills and tools you can also open **My skills** in Revit.
2. Search, or filter by kind, by program and by what it may do.
3. Open an item to read what it does and what it asks you for, then press **Install**.

To see what people published themselves, sign in to Octopus first.

Or ask your AI app, connected to Octopus: *"Find a skill that tags doors and install it."* Octopus asks you before it installs anything.

## What the labels mean

| Label | What it tells you |
|---|---|
| **Reviewed by Octopus** | We read it and signed it. Octopus checks the signature before it installs, so nobody can change the item on the way |
| **From people** | Someone published it, and we have **not** reviewed it. The code of a skill, tool or flow is reviewed on your computer before its first run |

No label is a promise that the result is right for your project. Look at the preview before you apply.

## Share your work

You do not need to know Git.

1. Make a skill, a tool, a flow or an agent with your AI agent in Octopus, and use it until it works well.
2. In Octopus Flow, open **Marketplace**, then **On this computer**, then **Share yours**.
3. Say in a sentence or two what it does, and publish it.

The first time, sign in with Google and link your GitHub account in Settings. Octopus gets no rights to that account.

- **It is public at once**, under **From people** and under your GitHub name. Look for a client's or a project's name before you publish.
- **Your project stays with you.** Octopus leaves out the project, your messages and the history.
- **You can take it back** while it is under **From people**. People who installed it before keep their copy.
- **Review needs nothing more from you.** When we have read your work and accepted it, it is signed and moves to **Reviewed by Octopus**.

**Made a tool for AutoCAD, for Rhino or for Octopus itself?** The marketplace takes skills and tools for Revit only, for now. Save yours as a
file and send it to your colleagues.

## Skill and tool files

A skill is saved as an `.octoskill` file and a tool as an `.octotool` file. To open one, use **My skills** in Revit, then **Open a skill or tool file…**. Each is a zip
file with readable text inside: the code, a description and examples. You can look before you install: make a copy, change its ending to `.zip`
and open it.

## For developers

Everything here is open to read. Each version has a folder of its own, and a published version never changes; a fix is a new version.

| Folder | Holds |
|---|---|
| `skills/<id>/<version>/` | Skills and tools: the C# script, its manifest, guidance and example inputs |
| `flows/<id>/<version>/` | `flow.json`: the steps and their code |
| `agents/<id>/<version>/` | `agent.json`: what it reads, and when |
| `servers/<id>/<version>/` | `server.json`: a description of the server, never the program |

You can also contribute with a pull request of your own: [CONTRIBUTING.md](CONTRIBUTING.md) has the files, the rules and the checks.

**Check a folder** with .NET 8:

    dotnet build tools/OctopusSkill/OctopusSkill.csproj -c Release -f net8.0
    dotnet tools/OctopusSkill/bin/Release/net8.0/octoskill.dll validate skills/example.hello-octopus/1.0.0

Without the Revit API, this checks the syntax and the general rules for scripts. Add `--revit-api "C:\Program Files\Autodesk\Revit 2025"`
to compile fully. Octopus does the full check again before it runs a script.

**Check a signature.** When an item is merged, the publishing workflow signs its id, version and content hash (ECDSA P-256, SHA-256, IEEE P1363).
The messages begin with `octoskill-v1:`, `octoflow-v1:`, `octoagent-v1:` or `octoserver-v1:`, followed by `<id>@<version>:<content hash>`.
The public key is built into Octopus and is also in `keys/octopus-review-public.pem`:

    octoskill verify <package> --signature <base64> --public-key keys/octopus-review-public.pem

**For the maintainer.** Publishing needs GitHub Pages set to GitHub Actions, and the secret `OCTOPUS_SIGNING_KEY`: a PKCS#8 P-256 private key
in PEM form.

## License

[MIT](LICENSE). What you publish here is shared under the same license. Octopus itself is a separate product with its own
[license](https://mohamdazab.com/octopus/license.html).

Autodesk, Revit and AutoCAD are trademarks of Autodesk, Inc. Rhino and Grasshopper are trademarks of Robert McNeel & Associates.
Octopus is an independent product and is not made or endorsed by them.
