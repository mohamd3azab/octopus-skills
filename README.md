# Octopus marketplace

The marketplace of Octopus, the Engineering Intelligence & Execution Layer. It holds four kinds of work that people
build with Octopus and share:

- **Skills and tools** (`skills/<id>/<version>/`): C# scripts with their manifest, guidance and example inputs.
- **Flows** (`flows/<id>/<version>/flow.json`): chains of steps across Revit, Rhino, Grasshopper and AutoCAD.
- **Agents** (`agents/<id>/<version>/agent.json`): standing agents that read a model on a schedule or after each Sync
  and report what changed. They only read.

Published versions are immutable. The owner reviews and merges contributions; GitHub Pages then publishes them and
signs each one. Octopus installs only what carries a valid signature, after checking the content's hash.

In Octopus: **Marketplace** in Octopus Flow lists all four kinds; **My skills → Browse catalog** in Revit lists skills
and tools; an AI app finds them with `search_catalog` and installs them with `install_skill`. An installed agent is off
until the person turns it on; a flow runs only when the person presses Run; a skill or tool follows the person's
approval setting.

To contribute, see CONTRIBUTING.md. In Octopus Flow, **Marketplace → Share yours** prepares the folder of your own flow
or agent, without your project, your words or its history.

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
