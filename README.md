# Edge Profile Monitor

Opens each Microsoft Edge profile's new windows on the monitor, and in the spot, where that profile's last window was, instead of on top of whichever Edge window was used last.

Windows 10/11, .NET Framework 4.8 (built in). A single portable `EdgeProfileMonitor.exe`, signed with Azure Artifact Signing.

## Download

Get `EdgeProfileMonitor.exe` from [Releases](../../releases).

## Build

Install the .NET SDK (`winget install Microsoft.DotNet.SDK.8`), then run `src/build.bat`.

## Release

In GitHub: **Actions → Release → Run workflow**, enter a version such as `1.0.1`. The workflow builds, signs and publishes `EdgeProfileMonitor.exe`.
