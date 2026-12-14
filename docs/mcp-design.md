# FModel MCP design and feature coverage

## Purpose and architecture

FModel's purpose is to explore Unreal Engine archives, understand cooked assets and their relationships,
and preview/export the supported content. The useful AI interface therefore exposes archive and asset
operations directly rather than describing mouse clicks in the desktop UI.

The implementation is a separate .NET executable sharing the parser/conversion projects used by FModel.
This avoids the WPF application, dispatcher, tabs, audio player, and OpenGL viewport dependencies embedded
in `CUE4ParseViewModel`. The same game-profile provider selection is reproduced for Ash Echoes, Honor of
Kings World, Lord of Mysteries, and the Theia-based games; other games use DefaultFileProvider. Extra
per-game directories that FModel implicitly loads from AppData are not accessed automatically.

```mermaid
flowchart LR
  AI[MCP host and AI] <-->|stdio JSON-RPC| SDK[Official C# MCP SDK]
  SDK --> Tools[34 typed tools]
  SDK --> Context[Resources and workflow prompts]
  Tools --> Sessions[Session registry and per-session locks]
  Sessions --> Parser[CUE4Parse providers and packages]
  Tools --> Jobs[Background jobs and cancellation]
  Jobs --> Exporters[CUE4Parse conversion ExportSession]
  Exporters --> Guard[Output path validation]
  Guard --> Files[Unique export folders and manifests]
```

`FModelTools` is the protocol boundary: bounded JSON/text or image results, error classification, and tool
annotations. `FModelService` owns session/provider lifetimes; its inspection, extra-format, and export
partials isolate the different workflows. `PathPolicy` handles local input and export constraints.
The official SDK implements JSON-RPC, protocol negotiation, tool schemas, cancellation notifications,
resources and prompts. Logs are isolated from protocol stdout.

## Coverage mapped to FModel

| FModel workflow / implementation | MCP implementation | Boundary |
| --- | --- | --- |
| Directory selection, `CUE4ParseViewModel` provider construction | Explicit `open_game`, version/profile options, multiple session IDs | Local directories only; no implicit AppData searches |
| `Initialize`, `LoadVfs`, AES Manager | Mount on open, archive metadata, missing GUIDs, submit keys | No remote AES lookup |
| `InitMappings` | Local USMAP/JMAP/GZip-JMAP | No mapping downloads |
| Asset folder/search views | Browse, filter search, extension statistics, metadata | Paginated; registry class search is separate |
| Package JSON tabs and metadata | Summary, exports/imports/names, selected properties, JSON pointer navigation | Cooked parser output, not recovered source |
| Reference search | Package imports and IoStore referencers | Explicitly incomplete soft-reference coverage |
| AssetRegistry.bin view | Registry load and class/tag search | One active registry per session |
| Localization and binary config readers | Culture loading, string search, locres/locmeta/binaryConfig inspection | Ordinary text uses bounded file reading |
| Texture tab | Inline PNG preview and converted export | No UI channel/layer manipulation |
| Blueprint decompiler | Paginated approximate pseudocode | No original C++ recovery; cooked data may be incomplete |
| Raw export | Package and payload extraction | Unique output directories |
| Export session and option view model | Background conversion and full export option model | Uses available upstream type/format combinations |
| Model/material/skeleton/animation/world pipeline | Native CUE4Parse exporters, dependency queue, USD worlds | Requires dependencies/codecs; no rendered 3D viewport |
| Sound decoding | SoundWave/SoundNodeWave/AkMediaAssetData output | External-bank tooling and interactive playback omitted |
| Backup/version comparison | Two-session metadata comparison, optional per-file hash verification | No unqualified claims of byte equality |
| Desktop-specific tools, live providers, creators | Advertised as unavailable | No fake success or stub tools |

All 34 tools are implemented; the unavailable features above are not placeholder tool registrations.
The command-by-command parameter reference and AI workflow examples are in [mcp.md](mcp.md).

## State, scale, and failure behavior

Each server process serves one stdio client and has an explicit bounded registry of sessions/jobs.
The model passes handles instead of relying on a hidden selected game. Provider operations are serialized
within each session to prevent concurrent mutation/disposal. Blueprint decompilation additionally holds a
process-wide lock because CUE4Parse uses static decompiler state. Jobs keep progress accessible during
long conversions and collect failures per requested asset so later assets can continue.

Search responses are paginated and bounded in character count; property navigation avoids requiring
entire package JSON in model context. Parsing still has intrinsic memory/native-code costs and is not
a resource sandbox. Jobs write a manifest before entering terminal state, and cancellation retains
partial outputs. A fresh GUID directory prevents new jobs from overwriting earlier exports.

The server distinguishes filesystem paths, virtual file paths, Unreal object paths, and JSON pointers.
It never guesses game versions, AES keys, mappings, or original asset source. It labels metadata diffs and
partial reference graphs with their evidence limits.

## Dependency integration

Saved-profile integration reads only the explicitly configured `fmodelSettingsPath` and optional
`additionalFModelSettingsPaths` (up to 16 files, stream-bounded to 16 MiB per file and 64 MiB cumulative).
A fresh installer can select FModel's standard local settings file and import the selected game's access
roots and cached Oodle path while keeping `trustSavedGameRoots=false` by default, so changing saved games
never expands static `inputRoots` (drive and UNC share roots are rejected across static and dynamic roots).
When a user explicitly opts into `trustSavedGameRoots=true`, `PathPolicy` dynamically authorizes valid
saved `PerDirectory` directories, `<OutputDirectory>/.data/mappings`, and single-file explicit
`.usmap`/`.jmap`/`.jmap.gz` overrides (rejecting relative paths and reparse points, and respecting
per-directory case sensitivity on Windows) and re-checks authorization at session and export checkpoints
so removed profiles are revoked unless the path is still covered by another active authorization rule
(such as static `inputRoots`, a remaining parent or mappings cache directory in the same settings file, or
another configured settings file).
The server never modifies FModel's settings or downloads keys/mappings. Saved key values stay out of
model-facing responses. Cache mapping selection is automatic only for one matching file; ambiguous builds
require an explicit choice. Unsaved UI selections are outside this integration.

The parser is bootstrapped into the ignored `CUE4Parse/` directory. Bootstrap uses upstream revision
`90b49aa7e6e350efc5cc031fff69d8d06fbf9592` with ZIP SHA-256
`6E7C70D6E6A608F4954D58169FC2211788D7D6770DC950C41AC004E609A33625` and records an explicit integration
profile stamp (`90b49aa7e6e350efc5cc031fff69d8d06fbf9592:upstream`) so branch integrations stay isolated.
It verifies every anchor in memory before writing and fails if expected integration points are absent or
unexpected non-upstream modifications are present.

Small, auditable integrations are applied by `scripts/Initialize-Mcp.ps1`:

1. `ExportSession.OutputPathValidator`: an optional callback applied before directory creation to every
   conversion output, including automatically queued dependencies. FModel's desktop behavior is unchanged
   when the callback is absent. The MCP server checks path containment, invalid/device names and links.
2. Offline, read-only and input-confined parser guards: disables `RocketLeagueAes` remote HTTP key lookup,
   keeps `HoKWDefaultFileProvider` / `HoKdbContainerStream` / `HoKdbFileReader` / `CoAPakFileReader` index
   generation strictly in memory with zero parent-directory writes, confines `AEDefaultFileProvider`
   `Store`/`repo6` reads to `_workingDirectory`, and disables `ProSpiEncryption` parent executable scanning
   and native DLL extraction.
3. Encrypted container lifecycle guards: defers encrypted `global.utoc` `IoGlobalData` initialization until
   matching keys are submitted, tracks and binds keys for plaintext-index / encrypted-content PAKs, and
   rebuilds `Files` when `PostMount()` unmounts archives.
4. `Microsoft.Bcl.Memory` 11.0.0: natively referenced by the pinned CUE4Parse revision (`CUE4Parse.csproj`
   and `Directory.Packages.props`, replacing the vulnerable transitive 9.0.0 version from
   [GHSA-73j8-2gch-69rq](https://github.com/advisories/GHSA-73j8-2gch-69rq)) and asserted during bootstrap.

MCP uses the official [C# SDK](https://github.com/modelcontextprotocol/csharp-sdk) NuGet package 2.2.0 and
its [stdio hosting pattern](https://github.com/modelcontextprotocol/csharp-sdk/blob/main/docs/concepts/getting-started.md).
Using the SDK keeps the protocol implementation separate from FModel's domain operations.

## Future extensions

Desktop viewport control needs an explicit opt-in IPC bridge inside FModel with dispatcher-safe methods.
Live/streamed providers need a separate network/credential design. Complete reverse-reference indexing
needs a persistent per-build index and broader soft-reference analysis. External audio banks, native Lua
decompilation and game-specific renderers need additional adapters and representative fixtures.
These are distinct extensions, not claims of implemented parity with every FModel UI feature.
