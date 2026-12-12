# Offline TeamBuilder 2.4.15 source

The FMM source archive contains the adapter built with SDK 0.1.726 and tested with FMM 0.1.752, the detached host and native helper source for game build 4343401, the artwork templates, and the editable base mod project.

## Build the FMM adapter

Install the .NET 10 SDK on Windows and obtain the Football Asset Editor Plugin SDK 0.1.726. Pass the directory that contains `FootballEditor.PluginSdk.targets`.

```powershell
dotnet build runtime/Fmm/OfflineTeamBuilderRuntime.csproj -c Release "-p:FbaeSdk=C:/path/to/extracted/sdk"
```

The packaged `OfflineTeamBuilder.Host.exe` is the verified embedded build. The resulting DLL and `runtime/Fmm/plugin.json` form the FMM plugin.

## Rebuild the host

Use MSVC x64 Build Tools and the .NET Framework 4.8 targeting pack. Run `runtime/Native/BuildNative.ps1`, which builds and checks the native helper. Build `runtime/Host/OfflineTeamBuilder.Host.csproj` in Release. Copy its `OfflineTeamBuilder.Host.exe` to `runtime/Fmm` and update `HostHash` in `FbaeRuntimePlugin.cs` to the SHA-256 of that executable before building the adapter.

Open `OfflineTeamBuilder-2.4.15.faproj` in Football Asset Editor to edit the base mod. Choose **Legacy → Modified only → Flat view** to list the six edited files.
