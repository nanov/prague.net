---
title: Installation
description: Prague NuGet packages, supported target frameworks and the project settings a consumer needs before the source generator runs.
---

# Installation

## Requirements

- **.NET 10 or .NET 11 SDK.** Every Prague package multi-targets `net10.0` and `net11.0`; `net9.0` is no longer a target. The library itself is compiled as C# 14; set `LangVersion` to `latest` in consumer projects so the generated code (static-abstract interface members, `static` lambdas, `in` parameters) compiles.
- No `AllowUnsafeBlocks` is needed in consumer projects; the unsafe code lives inside `Prague.Core` and `Prague.Kafka`.

## Packages

| Package | Purpose |
| --- | --- |
| `Prague` | Top-level facade — references `Prague.Core`, `Prague.Attributes`, `Prague.Codegen` and `Prague.Kafka` (and through it `Prague.DependencyInjection`). Add this to consumer projects that talk to a broker. |
| `Prague.Core` | Runtime: `InMemoryDataCache`, indices, query engine, prepared/frozen queries, joins, `QueryResults<T>`, `DataCacheRegistry`. |
| `Prague.Attributes` | The user-facing attribute set (`[DataCache]`, `[DataCacheKey]`, `[DataCacheIndex]`, `[DataCacheForeignKey<T>]`, …). The attributes live in namespace `Prague.Core`. |
| `Prague.Primitives` | What a cached type is declared with: the read-only collections `PragueList<T>` and `PragueArray<T>`, and the contracts generated types implement. Comes with `Prague.Core`; its types live in namespace `Prague.Core`. |
| `Prague.Codegen` | Roslyn source generator (`netstandard2.0`). Referenced as an analyzer so its types do not appear in your output. |
| `Prague.DependencyInjection` | `services.AddPragueCaches(...)`: registers the `IDataCacheRegistry` and one singleton per added cache, plus `PragueCachesOptions` and `PragueFeedsStatistics`. Depends on `Prague.Core` and the `Microsoft.Extensions` DI and Options abstractions only. The extension method lives in namespace `Microsoft.Extensions.DependencyInjection`. |
| `Prague.Kafka` | Kafka consumer/producer on the `Nanov.Kafka` fork, SerDe, filters, change detection, health checks, OpenTelemetry. Adds `AddKafka(...)` to the `AddPragueCaches` builder. Pulled in by `Prague`; reference `Prague.Core` + `Prague.Attributes` + `Prague.Codegen` directly to stay broker-free. |
| `Prague.Api` / `Prague.Api.UI` | `MapPragueEndpoints()` HTTP inspection surface over live caches, and a MudBlazor UI for it. Depend on `Prague.Core` and `Prague.DependencyInjection`, not on Kafka. Optional. |

The version shown in the sidebar is the latest stable release on NuGet. Prerelease builds carry a `-pre.N` suffix and need `--prerelease` on `dotnet add package`.

## Install

```bash
dotnet add package Prague                # Core + Attributes + Codegen + Kafka + DependencyInjection
dotnet add package Prague.Api            # optional: HTTP inspection endpoints
dotnet add package Prague.Api.UI         # optional: Blazor UI over Prague.Api
```

Without a broker, reference the three building blocks instead, and `Prague.DependencyInjection` if you register the caches in a service container. `Prague.Codegen` ships as an analyzer package, so it runs at compile time and nothing of it lands in your output assembly:

```xml
<ItemGroup>
  <PackageReference Include="Prague.Core" Version="x.y.z"/>
  <PackageReference Include="Prague.Attributes" Version="x.y.z"/>
  <PackageReference Include="Prague.Codegen" Version="x.y.z"/>
  <PackageReference Include="Prague.DependencyInjection" Version="x.y.z"/>  <!-- optional: AddPragueCaches -->
</ItemGroup>
```

A single `using Prague.Core;` brings in the attributes, the cache types and the query extensions. `AddPragueCaches` and `AddKafka` are in `Microsoft.Extensions.DependencyInjection`, which the `Microsoft.NET.Sdk.Web` and `Microsoft.NET.Sdk.Worker` SDKs import implicitly when `ImplicitUsings` is on.

## Project hygiene

Prague generates a `partial` companion class per `[DataCache]` POCO (the `XxxCache` wrapper) plus `CacheEquals` / `Clone()` partials on the POCO itself. Generated files live under `obj/`; nothing is committed and nothing should be edited by hand.

```xml
<PropertyGroup>
  <TargetFrameworks>net10.0;net11.0</TargetFrameworks>
  <LangVersion>latest</LangVersion>
  <Nullable>enable</Nullable>
</PropertyGroup>
```

Source-generated files are visible under `Dependencies → Analyzers → Prague.Codegen` in your IDE. Trust `dotnet build` over the editor's language server, which can report stale errors on generated code.

## Next

- [Quick Start](quick-start.md) — define a cache, register it, run a query.
- [Upgrade from 0.14](upgrade-from-0.14.md) — the breaking changes since the last 0.x release, with the code to change.
