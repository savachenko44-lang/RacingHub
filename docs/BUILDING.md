# Building Racing Hub from source

Requirements:

- .NET SDK **10.0.405** (pinned by `global.json` in the repository root)
- Windows 10/11 x64 (the application is a Windows-only WPF app)

## Build and test

From the repository root:

```powershell
dotnet build RacingHub.slnx -c Release -warnaserror
dotnet test RacingHub.slnx -c Release
```

NuGet restore uses the single source configured in `nuget.config`
(nuget.org). No administrator rights are required at runtime; the app
stores its data under `%LOCALAPPDATA%\RacingHub`.

## Publish a self-contained release build

```powershell
dotnet publish src\RacingHub.App\RacingHub.App.csproj -c Release -r win-x64 --self-contained true -o .\publish\RacingHub
```

The resulting folder is fully self-contained (the .NET runtime is included)
and can be zipped for distribution together with `README.md`,
`README_RU.md`, `LICENSE` and `THIRD-PARTY-NOTICES.md`. The application
executable is not digitally signed.
