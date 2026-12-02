# Octopus skills

The open catalog of skills for [Octopus](https://mohamdazab.com/octopus/), the model brain for Revit.

A skill is a job Octopus can do again: a short C# script, a manifest and a page that explains it. You can read the code of every skill here before you run it. To see what Octopus itself does, start with [octopus-revit](https://github.com/mohamd3azab/octopus-revit).

## Install a skill

In Revit, open **My skills** in Octopus, choose **Browse catalog**, pick a skill and install it. Octopus checks the package and its signature. Running a skill still follows your approval setting.

## Propose a skill

Open a pull request with your skill under `skills/<id>/<version>/`. [CONTRIBUTING.md](CONTRIBUTING.md) explains the files and the rules. I read the code and check it in Revit before I merge it. A published version never changes; a fix is a new version.

## How a skill is checked and signed

1. The pull request check validates the package and refuses edits to published versions.
2. After the merge, the publishing workflow signs the package's identity and content hash with ECDSA P-256 and SHA-256, in IEEE P1363 format.
3. Octopus verifies the signature with the public key built into it. The same key is in `keys/octopus-review-public.pem`.

Anyone can verify a package:

    octoskill verify <package> --signature <base64> --public-key keys/octopus-review-public.pem

## Build the tool

You need the .NET 8 SDK or later.

    dotnet build tools/OctopusSkill/OctopusSkill.csproj -c Release
    dotnet tools/OctopusSkill/bin/Release/net8.0/octoskill.dll validate skills/example.hello-octopus/1.0.0

Without the Revit API, validation covers syntax and the general script policy. Add `--revit-api "C:\Program Files\Autodesk\Revit 2025"` for a full compile. Octopus repeats the full check before it runs a skill.

## For the maintainer

Publishing needs GitHub Pages set to GitHub Actions and the secret `OCTOPUS_SIGNING_KEY`, a PKCS#8 P-256 private key in PEM form.

## Licence

MIT, see [LICENSE](LICENSE). By opening a pull request you agree that your skill is published under it. Octopus itself is a separate product with its own licence.
