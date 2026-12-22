# 0019 Pin YamlDotNet in AppHost
Status: accepted
Date: 2026-12-22
Context: GHSA-r5w3-c3gf-w53h affects YamlDotNet versions before 18.1.2; before this change, only the AppHost lockfile resolved YamlDotNet.
Decision: Keep Aspire 17.0.0 and pin YamlDotNet 18.1.2 directly in AppHost.
Consequences: This is an AppHost dependency override, not an Aspire upgrade. When updating Aspire, check the AppHost graph with `dotnet list src/Asterly.AppHost/Asterly.AppHost.csproj package --vulnerable --include-transitive` and keep the full-solution vulnerability gate green.
