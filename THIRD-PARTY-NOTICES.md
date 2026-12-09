# Third-Party Notices

RDPDeck is written with zero third-party runtime NuGet packages. It builds exclusively on the Microsoft .NET 10 runtime and Windows Presentation Foundation (WPF) libraries.

## Self-Contained Distributions

Self-contained portable packages (`RDPDeck-win-x64-self-contained.zip` and `RDPDeck-win-arm64-self-contained.zip`) redistribute components of the **.NET 10 Runtime** and **Windows Desktop Runtime (WPF)** by Microsoft Corporation.

- **Component:** .NET Runtime (`dotnet/runtime`) and WPF (`dotnet/wpf`)
- **License:** MIT License
- **Copyright:** Copyright (c) .NET Foundation and Contributors
- **Source & License Text:** https://github.com/dotnet/runtime/blob/main/LICENSE.TXT and https://github.com/dotnet/wpf/blob/main/LICENSE.TXT
- **Third-Party Notices (upstream):** https://github.com/dotnet/runtime/blob/main/THIRD-PARTY-NOTICES.TXT

## Development and Test Dependencies (Not Redistributed)

The automated test projects (`RDPDeck.Core.Tests` and `RDPDeck.Windows.Tests`) use the following development-only packages which are not included in release packages:

- **xUnit.net** (`xunit`, `xunit.runner.visualstudio`) — Apache License 2.0 (https://github.com/xunit/xunit/blob/main/LICENSE)
- **Microsoft.NET.Test.Sdk** — MIT License (https://github.com/microsoft/vstest/blob/main/LICENSE)
