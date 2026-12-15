# Build the documentation

Use Python 3.12, the repository .NET SDK and DocFX 2.82.0. From the repository root run the following in PowerShell, using a new staging path each time.

```powershell
$stage = Join-Path ([IO.Path]::GetTempPath()) ("orca-docs-" + [guid]::NewGuid())
dotnet build OrcaCore.slnx -c Release -warnaserror
dotnet tool install docfx --version 2.82.0 --tool-path "$stage-tools"
python eng/pages/build.py $stage "$stage-tools/docfx"
python -m http.server 8080 --bind 127.0.0.1 --directory "$stage/_site"
```

Open http://127.0.0.1:8080/ and check the homepage, API navigation and search. Edit the original Markdown under [developers](../../docs/developers), [wiki](../../docs/wiki) and [RC1](../../docs/releases/1.0.0-rc.1). Only the selected guides and twelve assemblies enter the site build. Relative links outside the selected pages point to the exact GitHub revision.

[Documentation CI](../../.github/workflows/documentation.yml) builds pull requests. Pushes to master affecting the selected inputs and manual runs on master deploy the generated site to [GitHub Pages](https://dekrevedko.github.io/Workflow-orca/).
