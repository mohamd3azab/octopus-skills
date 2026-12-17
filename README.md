# Octopus marketplace

Octopus is a layer above engineering programs. It runs the work, the project's knowledge and the execution between them,
with the AI model the person chooses. Today it works in Revit, AutoCAD, and Rhino with Grasshopper:
[mohamdazab.com/octopus](https://mohamdazab.com/octopus/).

This repository is its open marketplace: work that people build with Octopus and share. Everyone can read the source of
everything in it.

| Kind | What it is | Where it works today |
|---|---|---|
| **Skills and tools** (`skills/<id>/<version>/`) | C# scripts for Revit, with their manifest, guidance and example inputs | In the Octopus beta: **My skills → Browse catalog** |
| **Flows** (`flows/<id>/<version>/flow.json`) | Chains of steps across Revit, Rhino, Grasshopper and AutoCAD | With Octopus Flow, which is not in the beta yet |
| **Agents** (`agents/<id>/<version>/agent.json`) | Standing agents that read a model on a schedule or after each Sync and report what changed; they only read | With Octopus Flow, which is not in the beta yet |

Published versions are immutable. The owner reviews and merges contributions; GitHub Pages then publishes them and
signs each one. Octopus installs only what carries a valid signature, after checking the content's hash.

A skill or tool follows the person's approval setting when it runs. AI apps find skills with `search_catalog` and install
them with `install_skill`. In Octopus Flow, an installed agent is off until the person turns it on, and a flow runs only
when the person presses Run.

To contribute, see [CONTRIBUTING.md](CONTRIBUTING.md). A skill can be written and shared today. Flows and agents are
prepared in Octopus Flow, with **Marketplace → Share yours**, without your project, your words or its history.

Build the tool with .NET 8:

    dotnet build tools/OctopusSkill/OctopusSkill.csproj -c Release -f net8.0
    dotnet tools/OctopusSkill/bin/Release/net8.0/octoskill.dll validate skills/example.hello-octopus/1.0.0
    dotnet tools/OctopusSkill/bin/Release/net8.0/octoskill.dll validate agents/example.warnings-watch/1.0.0

Without Revit API assemblies, validation checks syntax and System-level policy. Full compilation and Autodesk policy
require --revit-api and are repeated by Octopus before execution.

Publishing requires GitHub Pages configured for GitHub Actions and an owner-provided OCTOPUS_SIGNING_KEY secret
containing a PKCS#8 P-256 private PEM. The owner manages the key. The public key is `keys/octopus-review-public.pem`
and is also built into Octopus; anyone can check a skill's signature with
`octoskill verify <package> --signature <base64> --public-key keys/octopus-review-public.pem`. The publishing workflow
uses ECDSA P-256 / SHA-256 and IEEE P1363 signatures, over `octoskill-v1:`, `octoflow-v1:` or `octoagent-v1:`
followed by `<id>@<version>:<content hash>`.

License: MIT (see LICENSE). By opening a pull request you agree that your contribution is published under the MIT license.

Autodesk, Revit and AutoCAD are trademarks of Autodesk, Inc. Rhino and Grasshopper are trademarks of Robert McNeel &
Associates. Octopus is an independent product and is not made or endorsed by them.
