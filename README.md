# Addor

Addor is a Windows system tray application that monitors Azure DevOps for `@mention` notifications (in work items and pull request threads) and pull request review alerts, authenticating through your existing Azure CLI (`az login`) session.

## Prerequisites

- **Windows** (`net10.0-windows10.0.17763.0`)
- **.NET 10 Windows Desktop Runtime** (x64) when running the default framework-dependent `addor.exe`
- **Azure CLI (`az`)** installed and signed in via `az login`
- **.NET 10 SDK** (only needed to build, test, or publish from source)

## Building & Running Tests

Run the full unit test suite:

```powershell
dotnet test
```

## Publishing a Single-File `addor.exe`

### Default (Framework-Dependent, Compact)

Produces a compact single-file `addor.exe` (typically a few MB) that requires the .NET 10 Windows Desktop Runtime on the target machine:

```powershell
dotnet publish src/Addor/Addor.csproj -c Release -r win-x64
```

Expected output:

```text
src/Addor/bin/Release/net10.0-windows10.0.17763.0/win-x64/publish/addor.exe
```

### Publish Profiles

Two publish profiles are provided under `src/Addor/Properties/PublishProfiles/`:

1. **Framework-dependent** (compact executable, requires .NET 10 Windows Desktop Runtime):

   ```powershell
   dotnet publish src/Addor/Addor.csproj -p:PublishProfile=win-x64-framework-dependent
   ```

   Output:

   ```text
   src/Addor/bin/Release/net10.0-windows10.0.17763.0/win-x64/publish/framework-dependent/addor.exe
   ```

2. **Self-contained** (standalone executable with zero runtime dependencies, larger file size):

   ```powershell
   dotnet publish src/Addor/Addor.csproj -p:PublishProfile=win-x64-self-contained
   ```

   Output:

   ```text
   src/Addor/bin/Release/net10.0-windows10.0.17763.0/win-x64/publish/self-contained/addor.exe
   ```

## Local Data & Diagnostics

Addor stores its configuration, state, and structured logs under `%LOCALAPPDATA%\addor\`:

- Configuration: `%LOCALAPPDATA%\addor\config.json`
- Logs directory: `%LOCALAPPDATA%\addor\logs\`

You can also open the logs folder directly from the system tray context menu via **Open Logs**.
