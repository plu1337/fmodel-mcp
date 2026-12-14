using FModel.Mcp;
using ModelContextProtocol.Protocol;
using Newtonsoft.Json.Linq;
using Xunit;

namespace FModel.Mcp.Tests;

public sealed class SavedRootTrustTests : IAsyncLifetime
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private readonly string _repo = FindRepo();
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "fmodel-saved-root-trust-" + Guid.NewGuid().ToString("N"));
    private FModelService? _service;

    private string Fixture(params string[] paths) => Path.Combine([_repo, "CUE4Parse", "CUE4Parse.Tests", "Fixtures", "UE5_8", .. paths]);

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_temp);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (_service is not null) await _service.DisposeAsync();
        Assert.True(PathPolicy.IsWithin(Path.GetTempPath(), _temp));
        Directory.Delete(_temp, true);
    }

    private static string FindRepo()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "FModel.Mcp", "FModel.Mcp.csproj"))) return dir.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static JObject Data(CallToolResult result)
    {
        Assert.False(result.IsError, string.Join("\n", result.Content.OfType<TextContentBlock>().Select(x => x.Text)));
        return JObject.Parse(result.Content.OfType<TextContentBlock>().First().Text);
    }

    private FModelTools CreateTools(ServerOptions options)
    {
        _service = new(options, new(options));
        return new(_service, options);
    }

    private string CopyDirectory(string source, string targetName)
    {
        var dest = Path.Combine(_temp, targetName);
        Directory.CreateDirectory(dest);
        foreach (var file in Directory.GetFiles(source))
            File.Copy(file, Path.Combine(dest, Path.GetFileName(file)), overwrite: true);
        return dest;
    }

    private string CopyIoStore(string targetName, string serialization = "Unversioned")
    {
        var dest = Path.Combine(_temp, targetName);
        Directory.CreateDirectory(dest);
        foreach (var file in Directory.GetFiles(Fixture("IoStore", serialization, "Uncompressed")))
            File.Copy(file, Path.Combine(dest, Path.GetFileName(file)), overwrite: true);
        foreach (var file in Directory.GetFiles(Fixture("IoStore", serialization), "global.*"))
            File.Copy(file, Path.Combine(dest, Path.GetFileName(file)), overwrite: true);
        return dest;
    }

    private async Task<JObject> WaitForTerminalJob(FModelTools tools, string jobId)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        while (true)
        {
            timeout.Token.ThrowIfCancellationRequested();
            var state = Data(await tools.JobStatus(jobId));
            if ((string)state["state"]! is "completed" or "completed_with_errors" or "cancelled" or "failed")
                return state;
            await Task.Delay(20, timeout.Token);
        }
    }

    [Fact]
    public async Task DefaultTrustSavedGameRootsFalseNeverExpandsStaticInputRoots()
    {
        var staticRoot = Path.Combine(_temp, "static-only");
        Directory.CreateDirectory(staticRoot);
        var outsideGame = CopyDirectory(Fixture("Pak", "Uncompressed"), "outside-game");
        var settingsPath = Path.Combine(_temp, "default-false-settings.json");

        File.WriteAllText(settingsPath, new JObject
        {
            ["GameDirectory"] = outsideGame,
            ["PerDirectory"] = new JObject
            {
                [outsideGame] = new JObject
                {
                    ["GameName"] = "OutsideGame",
                    ["GameDirectory"] = outsideGame,
                    ["UeVersion"] = "GAME_UE5_8",
                    ["TexturePlatform"] = 0
                }
            }
        }.ToString());

        var opts = new ServerOptions
        {
            InputRoots = [staticRoot],
            OutputRoot = Path.Combine(_temp, "out-default"),
            FModelSettingsPath = settingsPath
        };
        Assert.False(opts.TrustSavedGameRoots);

        var tools = CreateTools(opts);
        var caps = Data(await tools.Capabilities());
        Assert.False((bool)caps["trustSavedGameRoots"]!);
        Assert.Equal("1.1.1", (string)caps["version"]!);
        Assert.Equal(1, (int)caps["configuredSettingsCount"]!);
        Assert.Null(caps["settingsPaths"]);
        Assert.Single((JArray)caps["effectiveInputRoots"]!);

        var listed = Data(await tools.ListSavedGames());
        Assert.False((bool)listed["trustSavedGameRoots"]!);
        var entry = Assert.Single((JArray)listed["games"]!);
        Assert.False((bool)entry["allowed"]!);
        Assert.False((bool)entry["directoryAllowed"]!);
        Assert.False((bool)entry["directoryExists"]!);

        var openRes = await tools.OpenSavedGame(Ct, "OutsideGame");
        Assert.True(openRes.IsError);
    }

    [Fact]
    public async Task OptInTrustAllowsMultipleSettingsSingleFileMappingAndBlocksSiblingFiles()
    {
        var staticRoot = Path.Combine(_temp, "empty-static");
        Directory.CreateDirectory(staticRoot);
        var primaryGame = CopyIoStore("primary-iostore");
        var secondaryGame = CopyDirectory(Fixture("Pak", "Uncompressed"), "secondary-pak");
        var externalMapDir = Path.Combine(_temp, "external-maps");
        Directory.CreateDirectory(externalMapDir);
        var explicitMap = Path.Combine(externalMapDir, "primary.usmap");
        var siblingSecret = Path.Combine(externalMapDir, "sibling-note.txt");
        var siblingMap = Path.Combine(externalMapDir, "other.usmap");
        File.Copy(Fixture("Mappings", "CUE4ParseFixtures-Uncompressed.usmap"), explicitMap);
        File.WriteAllText(siblingSecret, "do-not-allow");
        File.Copy(Fixture("Mappings", "CUE4ParseFixtures-Zstandard.usmap"), siblingMap);

        var outputBase = Path.Combine(_temp, "fmodel-output");
        var cacheDir = Path.Combine(outputBase, ".data", "mappings");
        Directory.CreateDirectory(cacheDir);
        var cachedMap = Path.Combine(cacheDir, "SecondaryPak_1.usmap");
        File.Copy(Fixture("Mappings", "CUE4ParseFixtures-Uncompressed.usmap"), cachedMap);

        var primarySettings = Path.Combine(_temp, "primary-settings.json");
        var secondarySettings = Path.Combine(_temp, "secondary-settings.json");
        File.WriteAllText(primarySettings, new JObject
        {
            ["GameDirectory"] = primaryGame,
            ["OutputDirectory"] = outputBase,
            ["PerDirectory"] = new JObject
            {
                [primaryGame] = new JObject
                {
                    ["GameName"] = "PrimaryGame",
                    ["GameDirectory"] = primaryGame,
                    ["UeVersion"] = "GAME_UE5_8",
                    ["TexturePlatform"] = 0,
                    ["Endpoints"] = new JArray
                    {
                        new JObject(),
                        new JObject { ["Overwrite"] = true, ["FilePath"] = explicitMap }
                    }
                }
            }
        }.ToString());
        File.WriteAllText(secondarySettings, new JObject
        {
            ["GameDirectory"] = secondaryGame,
            ["OutputDirectory"] = outputBase,
            ["PerDirectory"] = new JObject
            {
                [secondaryGame] = new JObject
                {
                    ["GameName"] = "SecondaryPak",
                    ["GameDirectory"] = secondaryGame,
                    ["UeVersion"] = "GAME_UE5_8",
                    ["TexturePlatform"] = 0
                }
            }
        }.ToString());

        var opts = new ServerOptions
        {
            InputRoots = [staticRoot],
            OutputRoot = Path.Combine(_temp, "out-optin"),
            FModelSettingsPath = primarySettings,
            AdditionalFModelSettingsPaths = [secondarySettings],
            TrustSavedGameRoots = true
        };
        var policy = new PathPolicy(opts);
        Assert.True(policy.IsAllowed(primaryGame, directory: true));
        Assert.True(policy.IsAllowed(secondaryGame, directory: true));
        Assert.True(policy.IsAllowed(cacheDir, directory: true));
        Assert.True(policy.IsAllowed(explicitMap, directory: false));
        Assert.False(policy.IsAllowed(siblingSecret, directory: false));
        Assert.False(policy.IsAllowed(siblingMap, directory: false));
        Assert.False(policy.IsAllowed(externalMapDir, directory: true));
        Assert.False(policy.IsAllowed(Path.GetPathRoot(_temp)!, directory: true));

        var tools = CreateTools(opts);
        var listed = Data(await tools.ListSavedGames());
        Assert.True((bool)listed["trustSavedGameRoots"]!);
        Assert.Equal(2, ((JArray)listed["settingsPaths"]!).Count);
        Assert.Equal(2, ((JArray)listed["games"]!).Count);
        Assert.All((JArray)listed["games"]!, g =>
        {
            Assert.True((bool)g["allowed"]!);
            Assert.True((bool)g["directoryAllowed"]!);
            Assert.True((bool)g["mappingAllowed"]!);
        });

        var openPrimary = Data(await tools.OpenSavedGame(Ct, "PrimaryGame"));
        Assert.True((bool)openPrimary["hasMappings"]!);
        var sidPrimary = (string)openPrimary["sessionId"]!;
        Assert.True((await tools.SetMappings(sidPrimary, siblingMap, Ct)).IsError);
        Data(await tools.CloseGame(sidPrimary, Ct));

        var openSecondary = Data(await tools.OpenSavedGame(Ct, "SecondaryPak"));
        var sidSecondary = (string)openSecondary["sessionId"]!;
        Assert.True((int)openSecondary["fileCount"]! > 0);
        Data(await tools.CloseGame(sidSecondary, Ct));
    }

    [Fact]
    public async Task RejectsNonMappingExplicitEndpointDriveRootsAndMalformedEntries()
    {
        var staticRoot = Path.Combine(_temp, "static-guard");
        Directory.CreateDirectory(staticRoot);
        var gameDir = CopyDirectory(Fixture("Pak", "Uncompressed"), "guard-game");
        var nonMappingFile = Path.Combine(_temp, "not-a-mapping.txt");
        File.WriteAllText(nonMappingFile, "secret");

        var regularFileAsGameDir = Path.Combine(_temp, "secret-as-game-dir.txt");
        File.WriteAllText(regularFileAsGameDir, "do-not-authorize-as-directory");

        var settingsPath = Path.Combine(_temp, "guard-settings.json");
        File.WriteAllText(settingsPath, new JObject
        {
            ["GameDirectory"] = gameDir,
            ["PerDirectory"] = new JObject
            {
                ["NonObjectEntry"] = 12345,
                ["relative/path/game"] = new JObject
                {
                    ["GameName"] = "RelativeGame",
                    ["GameDirectory"] = "relative/path/game",
                    ["UeVersion"] = "GAME_UE5_8",
                    ["TexturePlatform"] = 0
                },
                [Path.GetPathRoot(_temp)!] = new JObject
                {
                    ["GameName"] = "DriveRootGame",
                    ["GameDirectory"] = Path.GetPathRoot(_temp)!,
                    ["UeVersion"] = "GAME_UE5_8",
                    ["TexturePlatform"] = 0
                },
                [regularFileAsGameDir] = new JObject
                {
                    ["GameName"] = "FileAsGameDir",
                    ["GameDirectory"] = regularFileAsGameDir,
                    ["UeVersion"] = "GAME_UE5_8",
                    ["TexturePlatform"] = 0
                },
                [gameDir] = new JObject
                {
                    ["GameName"] = "NonMappingEndpointGame",
                    ["GameDirectory"] = gameDir,
                    ["UeVersion"] = "GAME_UE5_8",
                    ["TexturePlatform"] = 0,
                    ["Endpoints"] = new JArray
                    {
                        new JObject(),
                        new JObject { ["Overwrite"] = true, ["FilePath"] = nonMappingFile }
                    }
                }
            }
        }.ToString());

        var opts = new ServerOptions
        {
            InputRoots = [staticRoot],
            OutputRoot = Path.Combine(_temp, "out-guard"),
            FModelSettingsPath = settingsPath,
            TrustSavedGameRoots = true
        };
        var policy = new PathPolicy(opts);
        Assert.False(policy.IsAllowed(nonMappingFile, directory: false));
        Assert.False(policy.IsAllowed(regularFileAsGameDir, directory: false));
        Assert.False(policy.IsAllowed(regularFileAsGameDir, directory: true));
        Assert.False(policy.IsAllowed(Path.GetPathRoot(_temp)!, directory: true));
        if (OperatingSystem.IsWindows())
        {
            Assert.True(PathPolicy.IsDriveRoot(@"\\server\share"));
            Assert.True(PathPolicy.IsDriveRoot(@"\\server\share\"));
            Assert.False(policy.IsAllowed(@"\\server\share", directory: true));
            Assert.False(policy.IsAllowed(@"\\server\share\", directory: true));
        }

        var tools = CreateTools(opts);
        var games = (JArray)Data(await tools.ListSavedGames())["games"]!;
        var nonObj = games.Single(g => (string)g["directory"]! == "NonObjectEntry");
        Assert.False((bool)nonObj["supported"]!);
        Assert.False((bool)nonObj["savedKeysValid"]!);
        Assert.False((bool)nonObj["directoryAllowed"]!);
        Assert.False((bool)nonObj["mappingAllowed"]!);

        var rel = games.Single(g => (string)g["name"]! == "RelativeGame");
        Assert.False((bool)rel["supported"]!);
        Assert.False((bool)rel["savedKeysValid"]!);
        Assert.False((bool)rel["directoryAllowed"]!);
        Assert.False((bool)rel["mappingAllowed"]!);

        var drive = games.Single(g => (string)g["name"]! == "DriveRootGame");
        Assert.False((bool)drive["allowed"]!);
        Assert.False((bool)drive["directoryAllowed"]!);

        var nonMap = games.Single(g => (string)g["name"]! == "NonMappingEndpointGame");
        Assert.True((bool)nonMap["directoryAllowed"]!);
        Assert.False((bool)nonMap["mappingAllowed"]!);
        Assert.False((bool)nonMap["allowed"]!);
    }

    [Fact]
    public async Task SecondarySettingsCapCumulativeBudgetAndFaultIsolationWork()
    {
        var staticRoot = Path.Combine(_temp, "static-budget");
        Directory.CreateDirectory(staticRoot);

        // > 16 additionalFModelSettingsPaths is rejected during ServerOptions.Load.
        var tooManyConfig = Path.Combine(_temp, "too-many-config.json");
        var seventeenPaths = Enumerable.Range(0, 17).Select(i => Path.Combine(_temp, $"s{i}.json")).ToArray();
        File.WriteAllText(tooManyConfig, new JObject
        {
            ["inputRoots"] = new JArray(staticRoot),
            ["outputRoot"] = Path.Combine(_temp, "out-too-many"),
            ["additionalFModelSettingsPaths"] = new JArray(seventeenPaths)
        }.ToString());
        Assert.Throws<ArgumentException>(() => ServerOptions.Load(["--config", tooManyConfig]));

        // Cumulative 64 MiB budget: 3x15 MiB valid empty + 1x15 MiB corrupt = 60 MiB -> 5th 15 MiB valid skipped with warning.
        var gameDir = CopyDirectory(Fixture("Pak", "Uncompressed"), "budget-fifth-game");
        var pad = new string('p', 15 * 1024 * 1024);
        var sources = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            var p = Path.Combine(_temp, $"valid-empty-{i}.json");
            File.WriteAllText(p, $"{{\"Padding\":\"{pad}\",\"PerDirectory\":{{}}}}");
            sources.Add(p);
        }
        var corrupt4 = Path.Combine(_temp, "corrupt-4.json");
        File.WriteAllText(corrupt4, $"{{\"Padding\":\"{pad}\",\"Broken\": ");
        sources.Add(corrupt4);

        var valid5 = Path.Combine(_temp, "valid-5.json");
        var escapedDir = gameDir.Replace("\\", "\\\\");
        File.WriteAllText(valid5, $"{{\"Padding\":\"{pad}\",\"PerDirectory\":{{\"{escapedDir}\":{{\"GameName\":\"FifthGame\",\"GameDirectory\":\"{escapedDir}\",\"UeVersion\":\"GAME_UE5_8\",\"TexturePlatform\":0}}}}}}");
        sources.Add(valid5);

        var opts = new ServerOptions
        {
            InputRoots = [staticRoot],
            OutputRoot = Path.Combine(_temp, "out-budget"),
            FModelSettingsPath = sources[0],
            AdditionalFModelSettingsPaths = [sources[1], sources[2], sources[3], sources[4]],
            TrustSavedGameRoots = true
        };
        var tools = CreateTools(opts);
        var listed = Data(await tools.ListSavedGames());
        Assert.Empty((JArray)listed["games"]!);
        var warnings = ((JArray)listed["settingsWarnings"]!).Select(x => (string)x!).ToArray();
        Assert.Contains(warnings, w => w.Contains("#4", StringComparison.Ordinal));
        Assert.Contains(warnings, w => w.Contains("64 MiB", StringComparison.OrdinalIgnoreCase));
        Assert.False(new PathPolicy(opts).IsAllowed(gameDir, directory: true));
    }

    private sealed class ThrowingAfterBytesStream(int bytesBeforeThrow) : Stream
    {
        private int _remaining = bytesBeforeThrow;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_remaining <= 0) throw new IOException("Simulated mid-stream disk failure.");
            var toCopy = Math.Min(count, _remaining);
            Array.Fill(buffer, (byte)' ', offset, toCopy);
            _remaining -= toCopy;
            return toCopy;
        }
    }

    [Fact]
    public async Task PartialStreamIoFailureStillChargesCumulative64MiBBudget()
    {
        var staticRoot = Path.Combine(_temp, "static-partial-io");
        Directory.CreateDirectory(staticRoot);
        var gameDir = CopyDirectory(Fixture("Pak", "Uncompressed"), "partial-io-fifth-game");

        var pad = new string('p', 15 * 1024 * 1024);
        var sources = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            var p = Path.Combine(_temp, $"partial-valid-{i}.json");
            File.WriteAllText(p, $"{{\"Padding\":\"{pad}\",\"PerDirectory\":{{}}}}");
            sources.Add(p);
        }
        var failing4 = Path.Combine(_temp, "partial-io-fail-4.json");
        File.WriteAllText(failing4, "{}");
        sources.Add(failing4);

        var valid5 = Path.Combine(_temp, "partial-valid-5.json");
        var escapedDir = gameDir.Replace("\\", "\\\\");
        File.WriteAllText(valid5, $"{{\"Padding\":\"{pad}\",\"PerDirectory\":{{\"{escapedDir}\":{{\"GameName\":\"FifthAfterIoFail\",\"GameDirectory\":\"{escapedDir}\",\"UeVersion\":\"GAME_UE5_8\",\"TexturePlatform\":0}}}}}}");
        sources.Add(valid5);

        var opts = new ServerOptions
        {
            InputRoots = [staticRoot],
            OutputRoot = Path.Combine(_temp, "out-partial-io"),
            FModelSettingsPath = sources[0],
            AdditionalFModelSettingsPaths = [sources[1], sources[2], sources[3], sources[4]],
            TrustSavedGameRoots = true
        };
        var policy = new PathPolicy(opts)
        {
            OpenSettingsStreamForTest = path => string.Equals(Path.GetFullPath(path), Path.GetFullPath(failing4), StringComparison.OrdinalIgnoreCase)
                ? new ThrowingAfterBytesStream(15 * 1024 * 1024)
                : PathPolicy.OpenSettingsFileStreamNoLinks(path)
        };
        _service = new FModelService(opts, policy);
        var tools = new FModelTools(_service, opts);

        var listed = Data(await tools.ListSavedGames());
        Assert.Empty((JArray)listed["games"]!);
        var warnings = ((JArray)listed["settingsWarnings"]!).Select(x => (string)x!).ToArray();
        Assert.Contains(warnings, w => w.Contains("#4", StringComparison.Ordinal));
        Assert.Contains(warnings, w => w.Contains("64 MiB", StringComparison.OrdinalIgnoreCase));
        Assert.False(policy.IsAllowed(gameDir, directory: true));
    }

    [Fact]
    public async Task LiveRevocationClosesActiveSessionBlocksQueuedCreationAndHaltsQueuedOrActiveExports()
    {
        var staticRoot = Path.Combine(_temp, "static-revoke");
        Directory.CreateDirectory(staticRoot);
        var gameDir = CopyDirectory(Fixture("Pak", "Uncompressed"), "revoke-game");
        var settingsPath = Path.Combine(_temp, "revoke-settings.json");

        void WriteSettings(bool includeGame)
        {
            var perDir = new JObject();
            if (includeGame)
            {
                perDir[gameDir] = new JObject
                {
                    ["GameName"] = "RevokeGame",
                    ["GameDirectory"] = gameDir,
                    ["UeVersion"] = "GAME_UE5_8",
                    ["TexturePlatform"] = 0
                };
            }
            File.WriteAllText(settingsPath, new JObject
            {
                ["GameDirectory"] = includeGame ? gameDir : string.Empty,
                ["PerDirectory"] = perDir
            }.ToString());
        }

        WriteSettings(includeGame: true);
        var opts = new ServerOptions
        {
            InputRoots = [staticRoot],
            OutputRoot = Path.Combine(_temp, "out-revoke"),
            FModelSettingsPath = settingsPath,
            TrustSavedGameRoots = true
        };
        var tools = CreateTools(opts);

        // 1. Active session revoked at the next session checkpoint when removed from AppSettings.json.
        var open1 = Data(await tools.OpenSavedGame(Ct, "RevokeGame"));
        var sid1 = (string)open1["sessionId"]!;
        Data(await tools.Browse(sid1, Ct));

        WriteSettings(includeGame: false);
        Assert.True((await tools.Browse(sid1, Ct)).IsError);
        Assert.Empty((JArray)Data(await tools.Sessions())["sessions"]!);

        // 2. Queued session creation revoked at AfterSessionCreationLockHook & BeforeSessionPublishHook leaks zero sessions.
        WriteSettings(includeGame: true);
        _service!.AfterSessionCreationLockHook = () => WriteSettings(includeGame: false);
        try
        {
            Assert.True((await tools.OpenSavedGame(Ct, "RevokeGame")).IsError);
            Assert.Empty((JArray)Data(await tools.Sessions())["sessions"]!);
        }
        finally { _service.AfterSessionCreationLockHook = null; }

        WriteSettings(includeGame: true);
        _service.BeforeSessionPublishHook = () => WriteSettings(includeGame: false);
        try
        {
            Assert.True((await tools.OpenSavedGame(Ct, "RevokeGame")).IsError);
            Assert.Empty((JArray)Data(await tools.Sessions())["sessions"]!);
        }
        finally { _service.BeforeSessionPublishHook = null; }

        // 3. Queued background export revoked while genuinely waiting on session.Gate (deterministic signal, no Task.Delay).
        WriteSettings(includeGame: true);
        var open2 = Data(await tools.OpenSavedGame(Ct, "RevokeGame"));
        var sid2 = (string)open2["sessionId"]!;
        var allPaths = ((JArray)Data(await tools.Search(sid2, Ct, limit: 20))["items"]!).Select(x => (string)x["path"]!).ToArray();
        Assert.True(allPaths.Length >= 2);

        var gate = _service.GetSessionGateForTest(sid2)!;
        var reachedBeforeGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowEnterGateWait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateWaitCreated = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        var exportItemHookCalls = 0;
        _service.BeforeExportGateHook = _ =>
        {
            reachedBeforeGate.TrySetResult();
            allowEnterGateWait.Task.GetAwaiter().GetResult();
        };
        _service.OnExportGateWaitTaskCreated = (_, waitTask) => gateWaitCreated.TrySetResult(waitTask);
        _service.BeforeExportItemHook = _ => Interlocked.Increment(ref exportItemHookCalls);

        var queuedJobId = (string)Data(await tools.StartExport(sid2, new() { Paths = allPaths[..2], Mode = "raw" }, Ct))["jobId"]!;
        await reachedBeforeGate.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        await gate.WaitAsync(Ct);
        try
        {
            allowEnterGateWait.TrySetResult();
            var activeGateWait = await gateWaitCreated.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
            Assert.False(activeGateWait.IsCompleted);
            Assert.Equal("queued", (string)Data(await tools.JobStatus(queuedJobId))["state"]!);
            WriteSettings(includeGame: false);
        }
        finally
        {
            allowEnterGateWait.TrySetResult();
            gate.Release();
            _service.BeforeExportGateHook = null;
            _service.OnExportGateWaitTaskCreated = null;
        }
        var queuedFinal = await WaitForTerminalJob(tools, queuedJobId);
        Assert.Equal("failed", (string)queuedFinal["state"]!);
        Assert.Equal(0, exportItemHookCalls);
        Assert.Empty((JArray)Data(await tools.JobResults(queuedJobId))["results"]!["items"]!);
        Assert.Empty((JArray)Data(await tools.Sessions())["sessions"]!);
        _service.BeforeExportItemHook = null;

        // 4. Mid-export revocation stops before second asset item.
        WriteSettings(includeGame: true);
        var open3 = Data(await tools.OpenSavedGame(Ct, "RevokeGame"));
        var sid3 = (string)open3["sessionId"]!;
        var itemCount = 0;
        _service.BeforeExportItemHook = _ =>
        {
            if (Interlocked.Increment(ref itemCount) == 2)
                WriteSettings(includeGame: false);
        };
        try
        {
            var midJobId = (string)Data(await tools.StartExport(sid3, new() { Paths = allPaths[..2], Mode = "raw" }, Ct))["jobId"]!;
            var midFinal = await WaitForTerminalJob(tools, midJobId);
            Assert.Equal("failed", (string)midFinal["state"]!);
            Assert.Single((JArray)Data(await tools.JobResults(midJobId))["results"]!["items"]!);
            Assert.Empty((JArray)Data(await tools.Sessions())["sessions"]!);
        }
        finally { _service.BeforeExportItemHook = null; }
    }

    [Fact]
    public async Task RejectsJunctionReparsePointsAndRevokesActiveSessionWhenExplicitMappingRemoved()
    {
        var staticRoot = Path.Combine(_temp, "static-link-map");
        Directory.CreateDirectory(staticRoot);
        var realTarget = CopyDirectory(Fixture("Pak", "Uncompressed"), "real-target");
        var junctionDir = Path.Combine(_temp, "junction-game");

        if (OperatingSystem.IsWindows())
        {
            using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c mklink /J \"{junctionDir}\" \"{realTarget}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            })!;
            proc.WaitForExit();
            Assert.Equal(0, proc.ExitCode);
        }

        try
        {
            var gameDir = CopyIoStore("map-revoke-game");
            var extMapDir = Path.Combine(_temp, "map-revoke-dir");
            Directory.CreateDirectory(extMapDir);
            var explicitMap = Path.Combine(extMapDir, "active.usmap");
            File.Copy(Fixture("Mappings", "CUE4ParseFixtures-Uncompressed.usmap"), explicitMap);

            var settingsPath = Path.Combine(_temp, "link-map-settings.json");
            void WriteSettings(bool includeExplicitMapping)
            {
                var perDir = new JObject
                {
                    [gameDir] = new JObject
                    {
                        ["GameName"] = "MapRevokeGame",
                        ["GameDirectory"] = gameDir,
                        ["UeVersion"] = "GAME_UE5_8",
                        ["TexturePlatform"] = 0,
                        ["Endpoints"] = includeExplicitMapping
                            ? new JArray(new JObject(), new JObject { ["Overwrite"] = true, ["FilePath"] = explicitMap })
                            : new JArray(new JObject(), new JObject())
                    }
                };
                if (OperatingSystem.IsWindows())
                {
                    perDir[junctionDir] = new JObject
                    {
                        ["GameName"] = "JunctionGame",
                        ["GameDirectory"] = junctionDir,
                        ["UeVersion"] = "GAME_UE5_8",
                        ["TexturePlatform"] = 0
                    };
                }
                File.WriteAllText(settingsPath, new JObject
                {
                    ["GameDirectory"] = gameDir,
                    ["PerDirectory"] = perDir
                }.ToString());
            }

            WriteSettings(includeExplicitMapping: true);
            var opts = new ServerOptions
            {
                InputRoots = [staticRoot],
                OutputRoot = Path.Combine(_temp, "out-link-map"),
                FModelSettingsPath = settingsPath,
                TrustSavedGameRoots = true
            };
            var policy = new PathPolicy(opts);
            if (OperatingSystem.IsWindows())
            {
                Assert.False(policy.IsAllowed(junctionDir, directory: true));
                Assert.Throws<ArgumentException>(() => policy.Input(junctionDir, directory: true));

                // Handle-bound settings open must reject a file reached via a junction ancestor (both pre-open and post-open handle verification paths).
                var realLinkedSettings = Path.Combine(realTarget, "linked-settings.json");
                File.WriteAllText(realLinkedSettings, "{}");
                var junctionSettings = Path.Combine(junctionDir, "linked-settings.json");
                var linkEx = Assert.Throws<ArgumentException>(() => PathPolicy.OpenSettingsFileStreamNoLinks(junctionSettings));
                Assert.Contains("Symbolic links and junctions are not allowed", linkEx.Message, StringComparison.OrdinalIgnoreCase);
                var postOpenLinkEx = Assert.Throws<ArgumentException>(() => PathPolicy.OpenSettingsFileStreamNoLinks(junctionSettings, skipPreOpenLinkCheckForTest: true));
                Assert.Contains("Symbolic links and junctions are not allowed", postOpenLinkEx.Message, StringComparison.OrdinalIgnoreCase);
                Assert.Throws<IOException>(() => PathPolicy.OpenSettingsFileStreamNoLinks(realTarget, skipPreOpenLinkCheckForTest: true));
            }

            // Duplicate JSON properties in config.json (both exact and case-variant) must be rejected by ServerOptions.Load.
            var dupExactCfg = Path.Combine(_temp, "dup-exact-config.json");
            var dupCaseCfg = Path.Combine(_temp, "dup-case-config.json");
            var escapedStatic = staticRoot.Replace("\\", "\\\\");
            var escapedOut = Path.Combine(_temp, "out-dup").Replace("\\", "\\\\");
            File.WriteAllText(dupExactCfg, $"{{\"inputRoots\":[\"{escapedStatic}\"],\"outputRoot\":\"{escapedOut}\",\"trustSavedGameRoots\":true,\"trustSavedGameRoots\":false}}");
            File.WriteAllText(dupCaseCfg, $"{{\"inputRoots\":[\"{escapedStatic}\"],\"outputRoot\":\"{escapedOut}\",\"trustSavedGameRoots\":false,\"TrustSavedGameRoots\":true}}");
            var dupExactEx = Assert.Throws<ArgumentException>(() => ServerOptions.Load(["--config", dupExactCfg]));
            Assert.Contains("duplicate property", dupExactEx.Message, StringComparison.OrdinalIgnoreCase);
            var dupCaseEx = Assert.Throws<ArgumentException>(() => ServerOptions.Load(["--config", dupCaseCfg]));
            Assert.Contains("duplicate property", dupCaseEx.Message, StringComparison.OrdinalIgnoreCase);

            var tools = CreateTools(opts);
            var open = Data(await tools.OpenSavedGame(Ct, "MapRevokeGame"));
            var sid = (string)open["sessionId"]!;
            Assert.True((bool)open["hasMappings"]!);

            // Keep the game directory saved, but remove only its explicit mapping override: active session must be revoked!
            WriteSettings(includeExplicitMapping: false);
            Assert.True((await tools.SessionInfo(sid, Ct)).IsError);
            Assert.Empty((JArray)Data(await tools.Sessions())["sessions"]!);

            // Windows per-directory case-sensitivity checks for both single-file mappings and directory roots.
            Assert.True(PathPolicy.MatchesAuthorizedFile(explicitMap, explicitMap));
            if (OperatingSystem.IsWindows())
            {
                Assert.Equal(52, System.Runtime.InteropServices.Marshal.SizeOf<PathPolicy.ByHandleFileInformation>());
                Assert.Equal(24, System.Runtime.InteropServices.Marshal.SizeOf<PathPolicy.FileIdInfo>());
                Assert.False(PathPolicy.IsValidVerifiedFileId(new PathPolicy.FileIdInfo { VolumeSerialNumber = 0, FileIdLow = 1, FileIdHigh = 0 }));
                Assert.False(PathPolicy.IsValidVerifiedFileId(new PathPolicy.FileIdInfo { VolumeSerialNumber = 1, FileIdLow = 0, FileIdHigh = 0 }));
                Assert.False(PathPolicy.IsValidVerifiedFileId(new PathPolicy.FileIdInfo { VolumeSerialNumber = 1, FileIdLow = ulong.MaxValue, FileIdHigh = ulong.MaxValue }));
                Assert.False(PathPolicy.IsValidVerifiedFileId(new PathPolicy.FileIdInfo { VolumeSerialNumber = 1, FileIdLow = ulong.MaxValue, FileIdHigh = 0 }));
                Assert.True(PathPolicy.IsValidVerifiedFileId(new PathPolicy.FileIdInfo { VolumeSerialNumber = 1, FileIdLow = 42, FileIdHigh = 0 }));
                Assert.Null(PathPolicy.TryAreSameWindowsFileSystemEntry(@"\\server\share\a.usmap", @"\\server\share\A.usmap"));
                var caseDir = Path.Combine(_temp, "case-sensitive-map-dir");
                Directory.CreateDirectory(caseDir);
                var upperMap = Path.Combine(caseDir, "Primary.usmap");
                var lowerMap = Path.Combine(caseDir, "primary.usmap");
                var siblingCaseMap = Path.Combine(caseDir, "Sibling.usmap");
                var caseGameUpper = Path.Combine(caseDir, "GameA");
                var caseGameLower = Path.Combine(caseDir, "gamea");
                File.Copy(Fixture("Mappings", "CUE4ParseFixtures-Uncompressed.usmap"), upperMap);
                File.Copy(Fixture("Mappings", "CUE4ParseFixtures-Zstandard.usmap"), siblingCaseMap);

                // Deterministic seam check: when parent directory is flagged case-sensitive, case-variant file and directory paths are rejected.
                Func<string, bool?> simulatedCaseSensitive = dir =>
                    string.Equals(PathPolicy.NormalizeDirectoryPath(dir), PathPolicy.NormalizeDirectoryPath(caseDir), StringComparison.OrdinalIgnoreCase)
                        ? true
                        : false;
                Assert.True(PathPolicy.MatchesAuthorizedFile(upperMap, upperMap, simulatedCaseSensitive));
                Assert.False(PathPolicy.MatchesAuthorizedFile(upperMap, lowerMap, simulatedCaseSensitive));
                Assert.True(PathPolicy.IsWithinAuthorizedDirectory(caseGameUpper, Path.Combine(caseGameUpper, "Content", "Paks", "a.pak"), requireStrictDescendant: true, caseSensitivityProbe: simulatedCaseSensitive));
                Assert.False(PathPolicy.IsWithinAuthorizedDirectory(caseGameUpper, Path.Combine(caseGameLower, "Content", "Paks", "a.pak"), requireStrictDescendant: true, caseSensitivityProbe: simulatedCaseSensitive));
                Assert.False(PathPolicy.IsWithinAuthorizedDirectory(caseGameUpper, caseGameUpper, requireStrictDescendant: true, caseSensitivityProbe: simulatedCaseSensitive));
                Assert.True(PathPolicy.MatchesAuthorizedDirectory(caseGameUpper, caseGameUpper, simulatedCaseSensitive));
                Assert.False(PathPolicy.MatchesAuthorizedDirectory(caseGameUpper, caseGameLower, simulatedCaseSensitive));

                // Live Windows kernel query and null-probe BY_HANDLE_FILE_INFORMATION fallback on ordinary NTFS directory.
                Assert.Equal(false, PathPolicy.TryQueryWindowsDirectoryCaseSensitive(caseDir));
                Assert.Equal(true, PathPolicy.TryAreSameWindowsFileSystemEntry(upperMap, lowerMap));
                Assert.Equal(false, PathPolicy.TryAreSameWindowsFileSystemEntry(upperMap, siblingCaseMap));
                Assert.True(PathPolicy.MatchesAuthorizedFile(upperMap, lowerMap, _ => null));
                Assert.True(PathPolicy.MatchesAuthorizedFile(upperMap, lowerMap));

                // When elevated privileges allow enabling NTFS per-directory case sensitivity, also verify the live kernel query + dual-file path.
                var liveCaseDir = Path.Combine(_temp, "case-sensitive-live-dir");
                Directory.CreateDirectory(liveCaseDir);
                var enabledCaseSensitive = false;
                try
                {
                    using (var setProc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = "fsutil.exe",
                        Arguments = $"file setCaseSensitiveInfo \"{liveCaseDir}\" enable",
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false
                    }))
                    {
                        setProc?.StandardOutput.ReadToEnd();
                        setProc?.StandardError.ReadToEnd();
                        setProc?.WaitForExit();
                    }
                    using (var queryProc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = "fsutil.exe",
                        Arguments = $"file queryCaseSensitiveInfo \"{liveCaseDir}\"",
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false
                    }))
                    {
                        var queryOut = queryProc?.StandardOutput.ReadToEnd() ?? string.Empty;
                        queryProc?.WaitForExit();
                        enabledCaseSensitive = queryProc is { ExitCode: 0 } &&
                            queryOut.Contains("enabled", StringComparison.OrdinalIgnoreCase) &&
                            !queryOut.Contains("disabled", StringComparison.OrdinalIgnoreCase);
                    }
                }
                catch { }

                if (enabledCaseSensitive)
                {
                    var liveUpper = Path.Combine(liveCaseDir, "Primary.usmap");
                    var liveLower = Path.Combine(liveCaseDir, "primary.usmap");
                    File.Copy(Fixture("Mappings", "CUE4ParseFixtures-Uncompressed.usmap"), liveUpper);
                    File.Copy(Fixture("Mappings", "CUE4ParseFixtures-Zstandard.usmap"), liveLower);
                    Assert.Equal(true, PathPolicy.TryQueryWindowsDirectoryCaseSensitive(liveCaseDir));
                    Assert.True(PathPolicy.MatchesAuthorizedFile(liveUpper, liveUpper));
                    Assert.False(PathPolicy.MatchesAuthorizedFile(liveUpper, liveLower));
                }
            }
        }
        finally
        {
            if (OperatingSystem.IsWindows() && Directory.Exists(junctionDir))
                Directory.Delete(junctionDir, recursive: false);
        }
    }
}
