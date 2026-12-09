# Third-Party Notices

RDPDeck itself is licensed under the MIT License (see `LICENSE`) and is built with zero third-party runtime NuGet packages. It relies exclusively on the Microsoft .NET 10 runtime and Windows Presentation Foundation (WPF) libraries.

## Self-Contained Distributions

Self-contained portable packages (`RDPDeck-win-x64-self-contained.zip` and `RDPDeck-win-arm64-self-contained.zip`) redistribute binaries from the **.NET 10 Runtime** (`Microsoft.NETCore.App`) and **Windows Desktop Runtime / WPF** (`Microsoft.WindowsDesktop.App`) by Microsoft Corporation / .NET Foundation and Contributors.

The exact license texts and third-party notices from the redistributed runtime packs are bundled directly inside each self-contained package under the `licenses/` directory:

- `licenses/dotnet-runtime-LICENSE.TXT` — License text for the exact redistributed `Microsoft.NETCore.App` runtime pack.
- `licenses/dotnet-runtime-THIRD-PARTY-NOTICES.TXT` — Complete third-party notices and license texts for components bundled inside the redistributed .NET runtime (including native/runtime third-party libraries).
- `licenses/windowsdesktop-LICENSE.TXT` — License text for the exact redistributed `Microsoft.WindowsDesktop.App` (WPF / Windows Desktop) runtime pack.

Framework-dependent portable packages (`RDPDeck-win-x64.zip` and `RDPDeck-win-arm64.zip`) do not redistribute .NET runtime binaries; they use the .NET Desktop Runtime installed separately on the user's machine.

## Development and Test Dependencies (Not Redistributed)

The automated test projects (`RDPDeck.Core.Tests` and `RDPDeck.Windows.Tests`) use the following development-only packages which are not included in release packages:

- **xUnit.net** (`xunit`, `xunit.runner.visualstudio`) — Apache License 2.0
- **Microsoft.NET.Test.Sdk** — MIT License
