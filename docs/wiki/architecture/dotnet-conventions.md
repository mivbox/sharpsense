---
title: ".NET Build and Code Conventions"
type: architecture
tags: [csharp, build, testing]
created: 2026-09-27
updated: 2026-12-02
confidence: high
---

# .NET build and code conventions

SharpSense targets .NET 10. `global.json` selects a stable .NET 10 SDK, allowing installed feature-band updates. `Directory.Build.props` owns the target framework version, nullable references, implicit usings, language version, SDK analyzers, NuGet audit level, and warnings policy. XML documentation output enables the SDK unused-import check; missing XML comments are exempt, while invalid contract references are reported. `Directory.Common.props` owns test-project defaults and explicit test-only `InternalsVisibleTo` declarations. The SDK generates these assembly attributes once.

Projects use `$(NetCoreAppVersion)` and keep only their own build requirements. Copied integration fixtures explicitly target `net10.0` and retain any explicit package versions because they must build outside this checkout. Package versions remain centralized in `Directory.Packages.props`; the Mapperly integration fixture is the intentional exception.

MSBuild stays on the .NET 10-compatible 18.9.x line; ASP.NET Core 10 requires `Microsoft.OpenApi` 2.x. Upgrade those lines only with a compatible framework.

The shared props define this repository's backend build conventions. The TypeScript project keeps its own pnpm, TypeScript, lint, and formatting configuration.

## Formatting

- Use four spaces in C# and two in project/props/targets/slnx XML, JSON, YAML, and shell scripts. Target a 120-character line width. Put usings outside file-scoped namespaces, without a separate System group.
- Keep each top-level type in a file named after that type. Nested settings and private implementation records may stay with their owner.
- Keep simple auto-properties compact, such as `public string Name { get; init; }`. Use Allman braces for method and control-flow bodies, brace control flow, and put statements on separate lines. Separate completed blocks from following statements and separate setup, work, assertions, and the final return with meaningful blank lines.
- Split method and primary-constructor parameter lists with three or more parameters onto separate lines. Wrap call and attribute argument lists by line width (120 characters) or when already multiline so compact `[InlineData(...)]` and multi-argument attributes stay single-line. Expand object and collection initializers with two or more entries onto separate lines.
- Keep binary operators (`&&`, `||`, `and`, `or`) at the end of wrapped lines. Keep the subject and first fluent call on the same line, putting subsequent wrapped LINQ, EF, DI, and Moq calls on separate lines. Keep simple assertions such as `result.Should().BeTrue()` together; wrap longer assertions.
- Use `_camelCase` for private fields, `PascalCase` for constants, types, and members, `camelCase` for locals, and `T`-prefixed PascalCase for generic type parameters. Prefer `var`, pattern matching, `nameof`, and nullable annotations to redundant defensive code.
- Custom asynchronous methods omit the `Async` suffix. Framework overrides and interface implementations retain the required framework name. Avoid `DTO` and generic `Service` suffixes.
- Document public contracts and preserve comments that explain a decision or invariant. Use `FluentResults` with typed `ServiceError` values for expected application failures.

`.editorconfig`, built-in .NET SDK analyzers (`EnforceCodeStyleInBuild=true` with `TreatWarningsAsErrors=true`), and JetBrains ReSharper Global Tools (`jb`, pinned in `.config/dotnet-tools.json`) enforce these rules together. Generated files and timestamped EF migrations/snapshots are excluded declaratively via `generated_code = true`, `disable_formatter = true`, and `resharper_substitution_for_cleanup_profile = * => skip` so migration history is never rewritten.

## Static Analysis

- `SonarAnalyzer.CSharp` runs on all maintained production, testkit, and test projects (excluding the ported `SharpSense.TypeScript` library and standalone non-CPM fixtures). Root `SonarLint.xml` configures production and testkit thresholds (`S3776` cognitive complexity `15`/property `3`, `S1541` cyclomatic complexity `15`, `S104` max file lines `500`, `S138` max method lines `80`, `S107` max parameters `7`, `S134` max nesting depth `3`, `S1200` max class coupling `35`, `sonar.cs.analyzeGeneratedCode = false`); `tests/SonarLint.xml` applies the same thresholds to test projects with `S104` relaxed to `1000` lines.
- SonarAnalyzer's native Serilog structured-logging suite (`S2629`, `S6667`, `S6668`, `S6669`, `S6673`, `S6674`, `S6677`, `S6678`, `S1312`, `S3416`) plus built-in `CA2254` enforce constant structured templates, exception parameter placement, PascalCase placeholders, and `private static readonly` enclosing-type loggers without needing the legacy unmaintained `SerilogAnalyzer` package.
- `Philips.CodeAnalysis.DuplicateCodeAnalyzer` (`PH2071`, `dotnet_code_quality.PH2071.token_count = 100`) runs on maintained production and `SharpSense.Testkit` projects (excluding `SharpSense.TypeScript` and `*Tests`).
- `Microsoft.CodeAnalysis.BannedApiAnalyzers` (`RS0030`, `RS0031`, with `dotnet_banned_api_analyzer.exclude_generated_code = true`) enforces scoped symbol bans across maintained projects:
  - `BannedSymbols.txt` (all maintained `SharpSense.*` except `SharpSense.TypeScript`): `Microsoft.Extensions.Logging.ILogger`/`ILogger<T>`/`ILoggerFactory`/`LoggerExtensions`, `Thread.Sleep`, blocking `Task.Result`/`Task.Wait*`, `NotImplementedException`, machine-local `DateTime.Now`/`DateTimeOffset.Now`, `Newtonsoft.Json`, `WebClient`, and `BinaryFormatter`.
  - `src/BannedSymbols.Prod.txt` (production projects): static `System.IO.File`, `Directory`, `FileInfo`, and `DirectoryInfo` (requiring `IFileSystem` from `System.IO.Abstractions`).
  - `src/BannedSymbols.NonCli.txt` (non-CLI production layers): `System.Console`.
  - `tests/BannedSymbols.Tests.txt` (`*Tests`): `System.Reflection.BindingFlags` and `Type.GetField`/`GetMethod`/`GetProperty`/`GetConstructor`/`GetMember`.
- `Microsoft.VisualStudio.Threading.Analyzers` enforces async and concurrency guardrails (`VSTHRD002`, `VSTHRD100`, `VSTHRD101`, `VSTHRD103`, `VSTHRD105`, `VSTHRD107`, `VSTHRD110`, `VSTHRD114`, `VSTHRD116`, `VSTHRD117`) at `error` severity while explicitly disabling Visual Studio `JoinableTaskFactory` rules (`VSTHRD001`, `VSTHRD003`, `VSTHRD004`, `VSTHRD010`–`013`, `VSTHRD108`–`109`, `VSTHRD115`), `VSTHRD111` (`ConfigureAwait`), and `VSTHRD200` (`Async` suffix).
- Additional built-in SDK, Sonar, and xUnit v3 guardrails enforced at `error` severity include `S1309` (no `#pragma warning disable` or `[SuppressMessage]`), `S3717`, `S4462`, `S2931`, `S2952`, `S4058`, `CA1068`, `CA1852` (seal internal types), `CA2000`, `CA2016`, `CA2254`, and `xUnit1051`.
- All external analyzer packages are attached in `Directory.Common.props` with `PrivateAssets="all"` so they never ship in the `SharpSense.Cli` tool package, and timestamped EF Core migrations are exempted declaratively in `.editorconfig`.

## Visibility and tests

Public types are cross-assembly contracts, transport models, options, shared value/diagnostic APIs, or feature registration entry points. Application handlers, extractors, repositories, EF contexts/configuration, and workspace storage implementations are internal. Production assemblies do not use friend access; selected test assemblies and Moq can access internals through `InternalsVisibleTo`.

Use xUnit Core Framework v3 (package version 4.0.1), Moq, and AwesomeAssertions. The `xunit.v3.mtp-off` package keeps `dotnet test` on VSTest with the Coverlet collector. Integration tests use `[assembly: Parallelization(Mode = ParallelMode.None)]` because they share process state.

Name tests for their observable trigger and result with `When..._Then...`. Separate test phases with blank lines instead of Arrange/Act/Assert comments. Test behavior through supported public/internal boundaries, never reflection or private members. Preserve exact exception checks with `ThrowExactly`/`ThrowExactlyAsync` when required. Pass `TestContext.Current.CancellationToken` through async helpers to cancellable operations. Link test-owned timeouts and host lifetimes to it. Cleanup uses independent, bounded waits so cancellation cannot leave resources running; framework disposal and APIs without token overloads retain their signatures. Do not retain tests that only assert interface assignability, assembly names, or static repository file layouts. Keep plugin metadata checks out of the .NET integration suite; exercise the application through its supported entry points.

Keep expectations visible after the action rather than burying them in complex mock predicates. Assert identities and values when a count or status alone could pass with incorrect results. Ranking tests assert order; filtering tests include an excluded candidate; deletion tests establish that the target existed. Ensure setup and indexing succeeded before comparing snapshots. Share fixtures when they remove meaningful setup duplication, and let the fixture own cancellation and disposal. Keep transport tests at the real CLI, HTTP or MCP boundary; remove duplicate tests of handlers that only forward a call when that behavior is already exercised there.

Application tests mirror feature folders. CLI unit tests cover parsing, command policy, and presentation in isolation, including the shared analysis snapshot reducer. Infrastructure tests cover extraction and SQLite behavior; integration tests cover real hosts, HTTP, processes, and watch orchestration. SQLite fixtures use typed constructors and preserve migration/vector-extension coverage. Tests that mutate process state run without parallel peers.

## Validation

[CI](../../../.github/workflows/ci.yaml) runs the .NET build and tests, formatting, TypeScript checks, frontend unit tests and browser workflows in `build-and-test`. It runs for pull requests and pushes to main; `build-and-test` remains the required branch check.

The managed TypeScript parser builds as part of the solution without native artifact preparation.

```bash
dotnet restore SharpSense.sln
./format.sh --changed # Format current working-tree C# changes (or ./format.sh for all solutions)
./format.sh --check   # Clean-tree verification run by CI (dotnet format + jb cleanupcode)
dotnet build SharpSense.sln --no-restore -c Release -t:Rebuild -p:GeneratePackageOnBuild=false
dotnet test SharpSense.sln --no-build -c Release
```

For subsequent backend-only builds, `-p:FrontendBuildCompleted=true` reuses an already built `src/SharpSense.UI/dist`; build the UI first on a clean checkout. Tool packaging additionally requires a local pack/install smoke check, including workspace creation and analysis.

No validation command publishes a package. The manual release workflow runs only from `main`, serializes release runs,
and tags the exact commit used to build and test the package.

For EF design-time checks, explicitly select the graph context (the assembly also contains a transient execution-log context):

```bash
dotnet ef dbcontext info --project src/SharpSense.Infrastructure --startup-project src/SharpSense.Infrastructure.MigrationsHost --context SharpSenseDbContext
```

## Distribution assets

The TypeScript parser is delivered as a managed assembly. There are no TypeScript native grammar assets, platform-specific preparation steps or host-only package overrides. `TypeScriptPackageTests` creates and installs an isolated tool package to verify compatibility, actual embeddings and failure recovery.

The BERT embedder uses base ONNX Runtime; keep its native libraries and the connector's managed dependencies. Unused ONNX GenAI native assets remain excluded. Verify actual embedding generation and TypeScript analysis from an installed package after changing distribution filters.

The MIT project license is included in the tool package.

Inspect a fresh package staging directory when validating asset removal; an old publish directory may contain
files from earlier builds. The release version action uses its default conventional-commit patterns, including
scoped `feat(scope):` changes and breaking `!:` markers.
