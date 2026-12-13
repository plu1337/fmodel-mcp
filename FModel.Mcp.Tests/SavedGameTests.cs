using FModel.Mcp;
using ModelContextProtocol.Protocol;
using Newtonsoft.Json.Linq;
using Xunit;

namespace FModel.Mcp.Tests;

public sealed class SavedGameTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "fmodel-saved-tests-" + Guid.NewGuid().ToString("N"));
    public SavedGameTests() => Directory.CreateDirectory(_temp);
    public void Dispose()
    {
        Assert.True(PathPolicy.IsWithin(Path.GetTempPath(), _temp));
        Directory.Delete(_temp, true);
    }
    private static string Fixture(params string[] paths)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "FModel.Mcp", "FModel.Mcp.csproj")))
                return Path.Combine([directory.FullName, "CUE4Parse", "CUE4Parse.Tests", "Fixtures", "UE5_8", .. paths]);
        throw new DirectoryNotFoundException();
    }
    private (ServerOptions Options, JObject Settings, string Path) Setup(string directory, string name = "Fixture", string? mainKey = null)
    {
        var path = Path.Combine(_temp, "AppSettings.json");
        var settings = JObject.FromObject(new
        {
            GameDirectory = directory, OutputDirectory = _temp,
            PerDirectory = new Dictionary<string, object>
            {
                [directory] = new { GameName = name, GameDirectory = directory, UeVersion = (int)CUE4Parse.UE4.Versions.EGame.GAME_UE5_8,
                    TexturePlatform = 0, AesKeys = new { mainKey, dynamicKeys = Array.Empty<object>() },
                    Endpoints = new[] { new { Overwrite = false, FilePath = "" }, new { Overwrite = false, FilePath = "" } } }
            }
        });
        File.WriteAllText(path, settings.ToString());
        return (new ServerOptions { FModelSettingsPath = path, InputRoots = [_temp, Fixture()], OutputRoot = Path.Combine(_temp, "exports") }, settings, path);
    }
    private static JObject Data(CallToolResult response)
    {
        var text = response.Content.OfType<TextContentBlock>().First().Text;
        Assert.False(response.IsError, text);
        return JObject.Parse(text);
    }

    [Fact]
    public async Task SavedKeysMountEncryptedPakWithoutAppearingInResponses()
    {
        var directory = Directory.CreateDirectory(Path.Combine(_temp, "game")).FullName;
        var key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
        var hex = Convert.ToHexString(key);
        PakFixture.WriteEncryptedIndex(Path.Combine(directory, "encrypted.pak"), key);
        var setup = Setup(directory, mainKey: hex);
        await using var service = new FModelService(setup.Options, new(setup.Options));
        var tools = new FModelTools(service, setup.Options);
        var saved = Data(await tools.ListSavedGames());
        Assert.Equal(1, (int)saved["games"]![0]!["savedKeyCount"]!);
        Assert.DoesNotContain(hex, saved.ToString());
        Assert.Equal("GAME_UE5_8", (string)saved["games"]![0]!["game"]!);
        var opened = Data(await tools.OpenSavedGame(CancellationToken.None));
        Assert.True((int)opened["fileCount"]! > 0);
        Assert.Equal(1, (int)opened["suppliedKeyCount"]!);
        Assert.DoesNotContain(hex, opened.ToString());
        setup.Settings["PerDirectory"]![directory]!["GameName"] = "Renamed";
        File.WriteAllText(setup.Path, setup.Settings.ToString());
        Assert.Equal("Renamed", (string)Data(await tools.ListSavedGames())["games"]![0]!["name"]!);
    }

    [Fact]
    public async Task CachedMappingsRequireAnExplicitChoiceWhenAmbiguous()
    {
        var setup = Setup(Fixture("Pak", "Uncompressed"), "CUE4ParseFixtures");
        var cache = Directory.CreateDirectory(Path.Combine(_temp, ".data", "mappings")).FullName;
        var first = Path.Combine(cache, "CUE4ParseFixtures-first.usmap");
        File.Copy(Fixture("Mappings", "CUE4ParseFixtures-Uncompressed.usmap"), first);
        await using var service = new FModelService(setup.Options, new(setup.Options));
        var tools = new FModelTools(service, setup.Options);
        Assert.Equal(first, (string)Data(await tools.ListSavedGames())["games"]![0]!["mappingsPath"]!);
        File.Copy(first, Path.Combine(cache, "CUE4ParseFixtures-second.usmap"));
        Assert.True((await tools.OpenSavedGame(CancellationToken.None)).IsError);
        var opened = Data(await tools.OpenSavedGame(CancellationToken.None, mappingsPath: first));
        Assert.True((bool)opened["hasMappings"]!);
    }

    [Fact]
    public async Task SavedSettingsCannotExpandTheInputAllowlist()
    {
        var setup = Setup(Fixture("Pak", "Uncompressed"));
        setup.Options.InputRoots = [_temp];
        await using var service = new FModelService(setup.Options, new(setup.Options));
        var tools = new FModelTools(service, setup.Options);
        Assert.False((bool)Data(await tools.ListSavedGames())["games"]![0]!["allowed"]!);
        Assert.True((await tools.OpenSavedGame(CancellationToken.None)).IsError);
    }

    [Fact]
    public async Task InvalidSavedSettingsDoNotEchoTheirContents()
    {
        var setup = Setup(_temp);
        File.WriteAllText(setup.Path, "{private-content-that-must-not-be-echoed");
        await using var service = new FModelService(setup.Options, new(setup.Options));
        var result = await new FModelTools(service, setup.Options).ListSavedGames();
        Assert.True(result.IsError);
        Assert.DoesNotContain("private-content", result.Content.OfType<TextContentBlock>().First().Text);
    }

    [Fact]
    public async Task UnknownGameSpecificUeVersionFallsBackToBaseMajorMinorAndMountsEncryptedPak()
    {
        var ue5Dir = Directory.CreateDirectory(Path.Combine(_temp, "ue5-newer-game")).FullName;
        var ue4Dir = Directory.CreateDirectory(Path.Combine(_temp, "ue4-newer-game")).FullName;
        var key = Enumerable.Range(11, 32).Select(i => (byte)i).ToArray();
        var hex = Convert.ToHexString(key);
        PakFixture.WriteEncryptedIndex(Path.Combine(ue5Dir, "encrypted.pak"), key);

        var settingsPath = Path.Combine(_temp, "AppSettingsFallback.json");
        var settings = JObject.FromObject(new
        {
            GameDirectory = ue5Dir,
            OutputDirectory = _temp,
            PerDirectory = new Dictionary<string, object>
            {
                [ue5Dir] = new
                {
                    GameName = "NewerUe5Game",
                    GameDirectory = ue5Dir,
                    UeVersion = (uint)CUE4Parse.UE4.Versions.EGame.GAME_UE5_7 + 0x0FFEu,
                    TexturePlatform = 0,
                    AesKeys = new { mainKey = hex, dynamicKeys = Array.Empty<object>() },
                    Endpoints = new[] { new { Overwrite = false, FilePath = "" }, new { Overwrite = false, FilePath = "" } }
                },
                [ue4Dir] = new
                {
                    GameName = "NewerUe4Game",
                    GameDirectory = ue4Dir,
                    UeVersion = (uint)CUE4Parse.UE4.Versions.EGame.GAME_UE4_27 + 0x07FFu,
                    TexturePlatform = (string?)null,
                    AesKeys = new { mainKey = (string?)null, dynamicKeys = Array.Empty<object>() },
                    Endpoints = new[] { new { Overwrite = false, FilePath = "" }, new { Overwrite = false, FilePath = "" } }
                }
            }
        });
        File.WriteAllText(settingsPath, settings.ToString());

        var options = new ServerOptions { FModelSettingsPath = settingsPath, InputRoots = [_temp], OutputRoot = Path.Combine(_temp, "exports") };
        await using var service = new FModelService(options, new(options));
        var tools = new FModelTools(service, options);

        var listed = Data(await tools.ListSavedGames());
        Assert.DoesNotContain(hex, listed.ToString());
        var games = (JArray)listed["games"]!;
        var ue5 = games.Single(g => (string)g["name"]! == "NewerUe5Game");
        var ue4 = games.Single(g => (string)g["name"]! == "NewerUe4Game");

        Assert.True((bool)ue5["supported"]!);
        Assert.True((bool)ue5["profileFallback"]!);
        Assert.Equal("GAME_UE5_7", (string)ue5["game"]!);
        Assert.Equal("DesktopMobile", (string)ue5["texturePlatform"]!);
        Assert.False(string.IsNullOrWhiteSpace((string?)ue5["warning"]));
        Assert.Null((string?)ue5["error"]);

        Assert.True((bool)ue4["supported"]!);
        Assert.True((bool)ue4["profileFallback"]!);
        Assert.Equal("GAME_UE4_27", (string)ue4["game"]!);
        Assert.Equal("DesktopMobile", (string)ue4["texturePlatform"]!);
        Assert.False(string.IsNullOrWhiteSpace((string?)ue4["warning"]));
        Assert.Null((string?)ue4["error"]);

        var opened = Data(await tools.OpenSavedGame(CancellationToken.None, selector: "NewerUe5Game"));
        Assert.Equal("GAME_UE5_7", (string)opened["game"]!);
        Assert.True((bool)opened["profileFallback"]!);
        Assert.False(string.IsNullOrWhiteSpace((string?)opened["warning"]));
        Assert.True((int)opened["fileCount"]! > 0);
        Assert.Equal(1, (int)opened["suppliedKeyCount"]!);
        Assert.DoesNotContain(hex, opened.ToString());
    }

    [Fact]
    public async Task UnsupportedOrMalformedDirectoryEntriesAreIsolatedWithoutPoisoningHealthyGamesOrEchoingSecrets()
    {
        var healthyDir = Directory.CreateDirectory(Path.Combine(_temp, "healthy-game")).FullName;
        var badStringDir = Directory.CreateDirectory(Path.Combine(_temp, "bad-string-engine")).FullName;
        var badFamilyDir = Directory.CreateDirectory(Path.Combine(_temp, "bad-family-engine")).FullName;
        var badPlatformDir = Directory.CreateDirectory(Path.Combine(_temp, "bad-platform")).FullName;
        var badVersioningDir = Directory.CreateDirectory(Path.Combine(_temp, "bad-versioning")).FullName;

        var key = Enumerable.Range(21, 32).Select(i => (byte)i).ToArray();
        var hex = Convert.ToHexString(key);
        PakFixture.WriteEncryptedIndex(Path.Combine(healthyDir, "encrypted.pak"), key);

        var settingsPath = Path.Combine(_temp, "AppSettingsIsolated.json");
        var settings = JObject.FromObject(new
        {
            GameDirectory = healthyDir,
            OutputDirectory = _temp,
            PerDirectory = new Dictionary<string, object>
            {
                [healthyDir] = new
                {
                    GameName = "HealthyGame",
                    GameDirectory = healthyDir,
                    UeVersion = (int)CUE4Parse.UE4.Versions.EGame.GAME_UE5_8,
                    TexturePlatform = 0,
                    AesKeys = new { mainKey = hex, dynamicKeys = Array.Empty<object>() },
                    Endpoints = new[] { new { Overwrite = false, FilePath = "" }, new { Overwrite = false, FilePath = "" } }
                },
                [badStringDir] = new
                {
                    GameName = "BadStringEngine",
                    GameDirectory = badStringDir,
                    UeVersion = "secret-engine-token",
                    TexturePlatform = 0
                },
                [badFamilyDir] = new
                {
                    GameName = "BadFamilyEngine",
                    GameDirectory = badFamilyDir,
                    UeVersion = 0x09990001u,
                    TexturePlatform = 0
                },
                [badPlatformDir] = new
                {
                    GameName = "BadTexturePlatform",
                    GameDirectory = badPlatformDir,
                    UeVersion = (int)CUE4Parse.UE4.Versions.EGame.GAME_UE5_8,
                    TexturePlatform = "secret-platform-token"
                },
                ["relative/path"] = new
                {
                    GameName = "RelativeDirectoryGame",
                    GameDirectory = "relative/path",
                    UeVersion = (int)CUE4Parse.UE4.Versions.EGame.GAME_UE5_8,
                    TexturePlatform = 0
                },
                [badVersioningDir] = new
                {
                    GameName = "MalformedVersioning",
                    GameDirectory = badVersioningDir,
                    UeVersion = (int)CUE4Parse.UE4.Versions.EGame.GAME_UE5_8,
                    TexturePlatform = 0,
                    Versioning = new
                    {
                        CustomVersions = new[] { new { Key = "secret-bad-guid", Version = "not-an-int" } }
                    }
                }
            }
        });
        File.WriteAllText(settingsPath, settings.ToString());

        var options = new ServerOptions { FModelSettingsPath = settingsPath, InputRoots = [_temp], OutputRoot = Path.Combine(_temp, "exports") };
        await using var service = new FModelService(options, new(options));
        var tools = new FModelTools(service, options);

        var listed = Data(await tools.ListSavedGames());
        var listedText = listed.ToString();
        Assert.DoesNotContain("secret-", listedText);
        Assert.DoesNotContain(hex, listedText);

        var games = (JArray)listed["games"]!;
        Assert.Equal(6, games.Count);
        var healthy = games.Single(g => (string)g["name"]! == "HealthyGame");
        Assert.True((bool)healthy["supported"]!);
        Assert.Null((string?)healthy["error"]);

        foreach (var brokenName in new[] { "BadStringEngine", "BadFamilyEngine", "BadTexturePlatform", "RelativeDirectoryGame", "MalformedVersioning" })
        {
            var entry = games.Single(g => (string)g["name"]! == brokenName);
            Assert.False((bool)entry["supported"]!);
            Assert.False(string.IsNullOrWhiteSpace((string?)entry["error"]));
            var openBroken = await tools.OpenSavedGame(CancellationToken.None, selector: brokenName);
            Assert.True(openBroken.IsError);
            Assert.DoesNotContain("secret-", openBroken.Content.OfType<TextContentBlock>().First().Text);
        }

        var openedHealthy = Data(await tools.OpenSavedGame(CancellationToken.None, selector: "HealthyGame"));
        Assert.True((int)openedHealthy["fileCount"]! > 0);
        Assert.Equal(1, (int)openedHealthy["suppliedKeyCount"]!);
        Assert.DoesNotContain(hex, openedHealthy.ToString());
    }

    [Fact]
    public async Task SymlinkedMappingCacheDirectoryIsRejectedConsistently()
    {
        var gameA = Directory.CreateDirectory(Path.Combine(_temp, "link-cache-a")).FullName;
        var gameB = Directory.CreateDirectory(Path.Combine(_temp, "link-cache-b")).FullName;
        var realMappings = Directory.CreateDirectory(Path.Combine(_temp, "real-mappings")).FullName;
        var dotData = Directory.CreateDirectory(Path.Combine(_temp, ".data")).FullName;
        var linkedMappings = Path.Combine(dotData, "mappings");
        if (OperatingSystem.IsWindows())
        {
            using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{linkedMappings}\" \"{realMappings}\"")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            })!;
            proc.WaitForExit();
            Assert.Equal(0, proc.ExitCode);
        }
        else
        {
            Directory.CreateSymbolicLink(linkedMappings, realMappings);
        }

        try
        {
            var settingsPath = Path.Combine(_temp, "AppSettingsLinkedCache.json");
            var settings = JObject.FromObject(new
            {
                GameDirectory = gameA,
                OutputDirectory = _temp,
                PerDirectory = new Dictionary<string, object>
                {
                    [gameA] = new { GameName = "GameA", GameDirectory = gameA, UeVersion = (int)CUE4Parse.UE4.Versions.EGame.GAME_UE5_8, TexturePlatform = 0 },
                    [gameB] = new { GameName = "GameB", GameDirectory = gameB, UeVersion = (int)CUE4Parse.UE4.Versions.EGame.GAME_UE5_8, TexturePlatform = 0 }
                }
            });
            File.WriteAllText(settingsPath, settings.ToString());
            var options = new ServerOptions { FModelSettingsPath = settingsPath, InputRoots = [_temp], OutputRoot = Path.Combine(_temp, "exports") };
            await using var service = new FModelService(options, new(options));
            var result = await new FModelTools(service, options).ListSavedGames();
            Assert.True(result.IsError);
            Assert.Contains("links", result.Content.OfType<TextContentBlock>().First().Text, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(linkedMappings)) Directory.Delete(linkedMappings);
        }
    }

    [Fact]
    public async Task MalformedMetadataOptionsEndpointsEnumsAndSelectedNullAreIsolatedCleanly()
    {
        var healthyDir = Directory.CreateDirectory(Path.Combine(_temp, "healthy-meta")).FullName;
        var metadataDir = Directory.CreateDirectory(Path.Combine(_temp, "bad-metadata-type")).FullName;
        var badEndpointDir = Directory.CreateDirectory(Path.Combine(_temp, "bad-endpoint")).FullName;
        var badComboEnumDir = Directory.CreateDirectory(Path.Combine(_temp, "bad-combo-enum")).FullName;
        var badDynKeyDir = Directory.CreateDirectory(Path.Combine(_temp, "bad-dyn-key")).FullName;
        var badMapStructDir = Directory.CreateDirectory(Path.Combine(_temp, "bad-mapstruct")).FullName;
        var unauthDir = Directory.CreateDirectory(Path.Combine(_temp, "unauth-dir")).FullName;

        var key = Enumerable.Range(31, 32).Select(i => (byte)i).ToArray();
        var hex = Convert.ToHexString(key);
        PakFixture.WriteEncryptedIndex(Path.Combine(healthyDir, "encrypted.pak"), key);

        var settingsPath = Path.Combine(_temp, "AppSettingsMeta.json");
        var rawJson = new JObject
        {
            ["GameDirectory"] = healthyDir + Path.DirectorySeparatorChar,
            ["OutputDirectory"] = _temp,
            ["PerDirectory"] = new JObject
            {
                [healthyDir] = new JObject
                {
                    ["GameName"] = "HealthyMeta",
                    ["GameDirectory"] = healthyDir,
                    ["UeVersion"] = (int)CUE4Parse.UE4.Versions.EGame.GAME_UE5_8,
                    ["TexturePlatform"] = 0,
                    ["AesKeys"] = new JObject { ["mainKey"] = hex, ["dynamicKeys"] = new JArray() },
                    ["Endpoints"] = new JArray(new JObject { ["Overwrite"] = false, ["FilePath"] = "" }, new JObject { ["Overwrite"] = false, ["FilePath"] = "" })
                },
                [metadataDir] = new JObject
                {
                    ["GameName"] = "MetadataTypePoison",
                    ["GameDirectory"] = metadataDir,
                    ["UeVersion"] = (int)CUE4Parse.UE4.Versions.EGame.GAME_UE5_8,
                    ["TexturePlatform"] = 0,
                    ["Versioning"] = new JObject
                    {
                        ["Options"] = new JObject { ["$type"] = new JObject() }
                    }
                },
                [badEndpointDir] = new JObject
                {
                    ["GameName"] = "BadEndpointOverride",
                    ["GameDirectory"] = badEndpointDir,
                    ["UeVersion"] = (int)CUE4Parse.UE4.Versions.EGame.GAME_UE5_8,
                    ["TexturePlatform"] = 0,
                    ["Endpoints"] = new JArray(new JObject(), new JObject { ["Overwrite"] = true, ["FilePath"] = "relative.usmap" })
                },
                [badComboEnumDir] = new JObject
                {
                    ["GameName"] = "ComboEnumAttack",
                    ["GameDirectory"] = badComboEnumDir,
                    ["UeVersion"] = "GAME_UE5_1, GAME_UE5_2",
                    ["TexturePlatform"] = "XboxAndPlaystation4, NintendoSwitch"
                },
                [badDynKeyDir] = new JObject
                {
                    ["GameName"] = "HalfDynamicKey",
                    ["GameDirectory"] = badDynKeyDir,
                    ["UeVersion"] = (int)CUE4Parse.UE4.Versions.EGame.GAME_UE5_8,
                    ["TexturePlatform"] = 0,
                    ["AesKeys"] = new JObject
                    {
                        ["mainKey"] = null,
                        ["dynamicKeys"] = new JArray(new JObject { ["Guid"] = new string('0', 32), ["Key"] = "" })
                    }
                },
                [badMapStructDir] = new JObject
                {
                    ["GameName"] = "EmptyMapStruct",
                    ["GameDirectory"] = badMapStructDir,
                    ["UeVersion"] = (int)CUE4Parse.UE4.Versions.EGame.GAME_UE5_8,
                    ["TexturePlatform"] = 0,
                    ["Versioning"] = new JObject
                    {
                        ["MapStructTypes"] = new JObject { ["Bad"] = new JObject() }
                    }
                },
                [unauthDir] = new JObject
                {
                    ["GameName"] = "UnauthorizedGame",
                    ["GameDirectory"] = unauthDir,
                    ["UeVersion"] = (int)CUE4Parse.UE4.Versions.EGame.GAME_UE5_8,
                    ["TexturePlatform"] = 0
                }
            }
        };
        File.WriteAllText(settingsPath, rawJson.ToString());

        var options = new ServerOptions
        {
            FModelSettingsPath = settingsPath,
            InputRoots = [healthyDir, metadataDir, badEndpointDir, badComboEnumDir, badDynKeyDir, badMapStructDir],
            OutputRoot = Path.Combine(_temp, "exports")
        };
        await using var service = new FModelService(options, new(options));
        var tools = new FModelTools(service, options);

        var listed = Data(await tools.ListSavedGames());
        var games = (JArray)listed["games"]!;
        Assert.Equal(7, games.Count);

        var healthy = games.Single(g => (string)g["name"]! == "HealthyMeta");
        Assert.True((bool)healthy["supported"]!);
        Assert.True((bool)healthy["selected"]!);
        Assert.True((bool)healthy["allowed"]!);
        Assert.True((bool)healthy["directoryExists"]!);

        // Unauthorized directory must not be probed for existence.
        var unauth = games.Single(g => (string)g["name"]! == "UnauthorizedGame");
        Assert.False((bool)unauth["allowed"]!);
        Assert.False((bool)unauth["directoryExists"]!);

        foreach (var bad in new[] { "MetadataTypePoison", "BadEndpointOverride", "ComboEnumAttack", "HalfDynamicKey", "EmptyMapStruct" })
        {
            var item = games.Single(g => (string)g["name"]! == bad);
            Assert.False((bool)item["supported"]!);
            Assert.False(string.IsNullOrWhiteSpace((string?)item["error"]));
        }

        // Empty selector opens HealthyMeta even with trailing-slash mismatch and sibling malformed entries.
        var opened = Data(await tools.OpenSavedGame(CancellationToken.None));
        Assert.Equal("GAME_UE5_8", (string)opened["game"]!);
        Assert.True((int)opened["fileCount"]! > 0);
        Assert.DoesNotContain(hex, opened.ToString());

        // Selected null entry keeps selected=true and surfaces invalid_argument instead of invalid_state.
        var nullSelectedPath = Path.Combine(_temp, "AppSettingsNullSelected.json");
        var nullJson = new JObject
        {
            ["GameDirectory"] = healthyDir,
            ["PerDirectory"] = new JObject { [healthyDir + Path.DirectorySeparatorChar] = JValue.CreateNull() }
        };
        File.WriteAllText(nullSelectedPath, nullJson.ToString());
        var nullOptions = new ServerOptions { FModelSettingsPath = nullSelectedPath, InputRoots = [healthyDir], OutputRoot = Path.Combine(_temp, "exports") };
        await using var nullService = new FModelService(nullOptions, new(nullOptions));
        var nullTools = new FModelTools(nullService, nullOptions);
        var nullListed = Data(await nullTools.ListSavedGames());
        Assert.True((bool)nullListed["games"]![0]!["selected"]!);
        var nullOpen = await nullTools.OpenSavedGame(CancellationToken.None);
        Assert.True(nullOpen.IsError);
        var nullError = JObject.Parse(nullOpen.Content.OfType<TextContentBlock>().First().Text);
        Assert.Equal("invalid_argument", (string)nullError["error"]!);
    }

    [Fact]
    public async Task MappingCandidateOverflowBoundariesAndInlineBudgetWorkCleanly()
    {
        var gameDir = Directory.CreateDirectory(Path.Combine(_temp, "overflow-game")).FullName;
        var cache = Directory.CreateDirectory(Path.Combine(_temp, ".data", "mappings")).FullName;
        var validUsmap = Fixture("Mappings", "CUE4ParseFixtures-Uncompressed.usmap");

        var setup = Setup(Fixture("Pak", "Uncompressed"), "CandGame");
        await using var service = new FModelService(setup.Options, new(setup.Options));
        var tools = new FModelTools(service, setup.Options);

        for (var i = 1; i <= 199; i++)
            File.WriteAllBytes(Path.Combine(cache, $"CandGame-{i:D3}.usmap"), []);
        var listed199 = Data(await tools.ListSavedGames());
        Assert.False((bool)listed199["games"]![0]!["mappingOverflow"]!);
        Assert.Equal(199, (int)listed199["games"]![0]!["mappingCandidateCount"]!);
        Assert.Equal(199, ((JArray)listed199["games"]![0]!["mappingCandidates"]!).Count);

        File.WriteAllBytes(Path.Combine(cache, "CandGame-200.usmap"), []);
        var listed200 = Data(await tools.ListSavedGames());
        Assert.False((bool)listed200["games"]![0]!["mappingOverflow"]!);
        Assert.Equal(200, (int)listed200["games"]![0]!["mappingCandidateCount"]!);
        Assert.Equal(200, ((JArray)listed200["games"]![0]!["mappingCandidates"]!).Count);

        var realCandidate = Path.Combine(cache, "CandGame-201.usmap");
        File.Copy(validUsmap, realCandidate);
        var listed201 = Data(await tools.ListSavedGames());
        Assert.True((bool)listed201["games"]![0]!["mappingOverflow"]!);
        Assert.Equal(201, (int)listed201["games"]![0]!["mappingCandidateCount"]!);
        Assert.Empty((JArray)listed201["games"]![0]!["mappingCandidates"]!);
        Assert.True((await tools.OpenSavedGame(CancellationToken.None)).IsError);
        var openedExplicit = Data(await tools.OpenSavedGame(CancellationToken.None, mappingsPath: realCandidate));
        Assert.True((bool)openedExplicit["hasMappings"]!);

        // Multi-game inline candidate budget prevents response_too_large and selector retrieves full list.
        var budgetCache = Directory.CreateDirectory(Path.Combine(_temp, "budget-out", ".data", "mappings")).FullName;
        var perDir = new JObject();
        for (var g = 1; g <= 5; g++)
        {
            var dir = Directory.CreateDirectory(Path.Combine(_temp, $"budget-game-{g}")).FullName;
            perDir[dir] = new JObject
            {
                ["GameName"] = $"BudgetGame{g}",
                ["GameDirectory"] = dir,
                ["UeVersion"] = (int)CUE4Parse.UE4.Versions.EGame.GAME_UE5_8,
                ["TexturePlatform"] = 0
            };
            for (var c = 1; c <= 120; c++)
                File.WriteAllBytes(Path.Combine(budgetCache, $"BudgetGame{g}-long-build-identifier-{c:D3}-padding-0123456789.usmap"), []);
        }
        var budgetSettingsPath = Path.Combine(_temp, "AppSettingsBudget.json");
        File.WriteAllText(budgetSettingsPath, new JObject
        {
            ["OutputDirectory"] = Path.Combine(_temp, "budget-out"),
            ["PerDirectory"] = perDir
        }.ToString());
        var budgetOptions = new ServerOptions
        {
            FModelSettingsPath = budgetSettingsPath,
            InputRoots = [_temp],
            OutputRoot = Path.Combine(_temp, "exports"),
            MaxResponseChars = 20_000
        };
        await using var budgetService = new FModelService(budgetOptions, new(budgetOptions));
        var budgetTools = new FModelTools(budgetService, budgetOptions);
        var allBudget = Data(await budgetTools.ListSavedGames());
        Assert.True((bool)allBudget["mappingCandidatesTruncated"]!);
        Assert.Contains((JArray)allBudget["games"]!, x => (bool)x["mappingCandidatesOmitted"]!);
        var collected = new List<string>();
        int? nextOffset = 0;
        while (nextOffset is int offset)
        {
            var page = Data(await budgetTools.ListSavedGames(selector: "BudgetGame5", candidateOffset: offset, candidateLimit: 50));
            Assert.Single((JArray)page["games"]!);
            var item = page["games"]![0]!;
            Assert.Equal(120, (int)item["mappingCandidateCount"]!);
            collected.AddRange(((JArray)item["mappingCandidates"]!).Select(t => (string)t!));
            nextOffset = item["nextCandidateOffset"]!.Type == JTokenType.Null ? null : (int)item["nextCandidateOffset"]!;
        }
        Assert.Equal(120, collected.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        _ = gameDir;
    }

    [Fact]
    public async Task ParserOfflineReadOnlyAndInputConfinementSafeguardsHold()
    {
        // 1. RocketLeagueAes must have no HttpClient and fail fast offline.
        Assert.Null(typeof(CUE4Parse.GameTypes.RL.Encryption.Aes.RocketLeagueAes)
            .GetField("HttpClient", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public));
        Assert.Throws<CUE4Parse.UE4.Exceptions.InvalidAesKeyException>(() =>
            CUE4Parse.GameTypes.RL.Encryption.Aes.RocketLeagueAes.Decrypt(new byte[32], 0, 32, true, out _));

        // 2. Honor of Kings World must not create GeneratedIndex inside input dir or its parent.
        var hokParent = Directory.CreateDirectory(Path.Combine(_temp, "hok-parent")).FullName;
        var hokGame = Directory.CreateDirectory(Path.Combine(hokParent, "game")).FullName;
        var options = new ServerOptions { InputRoots = [_temp], OutputRoot = Path.Combine(_temp, "exports") };
        await using var service = new FModelService(options, new(options));
        var tools = new FModelTools(service, options);
        var hokOpened = Data(await tools.OpenGame(new() { Directory = hokGame, Game = "GAME_HonorofKingsWorld" }, CancellationToken.None));
        Assert.False(Directory.Exists(Path.Combine(hokGame, "GeneratedIndex")));
        Assert.False(Directory.Exists(Path.Combine(hokParent, "GeneratedIndex")));
        Data(await tools.CloseGame((string)hokOpened["sessionId"]!, CancellationToken.None));

        // 3. Ash Echoes must reject opening Content/Paks alone when Store lives outside.
        var aeRoot = Directory.CreateDirectory(Path.Combine(_temp, "ae-game")).FullName;
        var aePaks = Directory.CreateDirectory(Path.Combine(aeRoot, "Content", "Paks")).FullName;
        var aeRejected = await tools.OpenGame(new() { Directory = aePaks, Game = "GAME_AshEchoes" }, CancellationToken.None);
        Assert.True(aeRejected.IsError);
        var aeErr = JObject.Parse(aeRejected.Content.OfType<TextContentBlock>().First().Text);
        Assert.Equal("invalid_argument", (string)aeErr["error"]!);

        // 4. ProSpi native DLL/executable decryption is disabled.
        var dummyPak = Path.Combine(_temp, "prospi-dummy.pak");
        var key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
        PakFixture.WriteEncryptedIndex(dummyPak, key);
        using var reader = new CUE4Parse.UE4.Pak.PakFileReader(dummyPak);
        reader.AesKey = new CUE4Parse.Encryption.Aes.FAesKey(key);
        Assert.Throws<NotSupportedException>(() =>
            CUE4Parse.GameTypes.ProSpi.Encryption.Aes.ProSpiEncryption.ProSpiDecrypt(new byte[32], 0, 32, false, reader));
    }

    [Fact]
    public async Task PlaintextIndexEncryptedPayloadPakAcceptsInitialAndDeferredKeys()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_temp, "plain-index-enc-payload")).FullName;
        var key = Enumerable.Range(41, 32).Select(i => (byte)i).ToArray();
        var hex = Convert.ToHexString(key);
        PakFixture.WritePlainIndexEncryptedPayload(Path.Combine(dir, "content_enc.pak"), key, "[Fixture]\nDeferredOk=1\n");

        var options = new ServerOptions { InputRoots = [_temp], OutputRoot = Path.Combine(_temp, "exports") };
        await using var service = new FModelService(options, new(options));
        var tools = new FModelTools(service, options);

        // Deferred key path: mount without keys -> requiredKeyGuids lists main GUID -> SubmitKeys -> ReadFile succeeds.
        var openedNoKey = Data(await tools.OpenGame(new() { Directory = dir, Game = "GAME_UE5_8" }, CancellationToken.None));
        var sid1 = (string)openedNoKey["sessionId"]!;
        Assert.Single((JArray)openedNoKey["requiredKeyGuids"]!);
        var submitted = Data(await tools.SubmitKeys(sid1, new() { [new string('0', 32)] = hex }, CancellationToken.None));
        Assert.Empty((JArray)submitted["requiredKeyGuids"]!);
        var read1 = Data(await tools.ReadFile(sid1, "SyntheticGame/Config/Test.ini", CancellationToken.None));
        Assert.Contains("DeferredOk=1", (string)read1["text"]!);
        Data(await tools.CloseGame(sid1, CancellationToken.None));

        // Initial key path: pass key at OpenGame -> immediately readable.
        var openedWithKey = Data(await tools.OpenGame(new()
        {
            Directory = dir, Game = "GAME_UE5_8",
            AesKeys = new() { [new string('0', 32)] = hex }
        }, CancellationToken.None));
        var sid2 = (string)openedWithKey["sessionId"]!;
        Assert.Empty((JArray)openedWithKey["requiredKeyGuids"]!);
        var read2 = Data(await tools.ReadFile(sid2, "SyntheticGame/Config/Test.ini", CancellationToken.None));
        Assert.Contains("DeferredOk=1", (string)read2["text"]!);
        Data(await tools.CloseGame(sid2, CancellationToken.None));
    }

    [Fact]
    public async Task ExtremeSmallMaxResponseCharsAndOverflowSemanticsHold()
    {
        var outDir = Directory.CreateDirectory(Path.Combine(_temp, "tiny-out")).FullName;
        var cache = Directory.CreateDirectory(Path.Combine(outDir, ".data", "mappings")).FullName;
        var perDir = new JObject();
        for (var g = 1; g <= 8; g++)
        {
            var dir = Directory.CreateDirectory(Path.Combine(_temp, $"tiny-game-with-long-directory-name-{g:D2}")).FullName;
            perDir[dir] = new JObject
            {
                ["GameName"] = $"TinyGame{g}",
                ["GameDirectory"] = dir,
                ["UeVersion"] = (int)CUE4Parse.UE4.Versions.EGame.GAME_UE5_8,
                ["TexturePlatform"] = 0
            };
        }
        for (var c = 1; c <= 250; c++)
            File.WriteAllBytes(Path.Combine(cache, $"TinyGame1-build-{c:D3}.usmap"), []);
        for (var c = 1; c <= 5; c++)
            File.WriteAllBytes(Path.Combine(cache, $"TinyGame2-very-long-mapping-candidate-identifier-{c:D3}-" + new string('x', 80) + ".usmap"), []);

        var settingsPath = Path.Combine(_temp, "AppSettingsTiny.json");
        File.WriteAllText(settingsPath, new JObject { ["OutputDirectory"] = outDir, ["PerDirectory"] = perDir }.ToString());
        var options = new ServerOptions
        {
            FModelSettingsPath = settingsPath,
            InputRoots = [_temp],
            OutputRoot = Path.Combine(_temp, "exports"),
            MaxResponseChars = 1024
        };
        await using var service = new FModelService(options, new(options));
        var tools = new FModelTools(service, options);

        // Full game pagination under MaxResponseChars = 1024 must never return response_too_large and must strictly advance nextOffset.
        var seenNames = new List<string>();
        int? nextOffset = 0;
        var guard = 0;
        while (nextOffset is int curOffset)
        {
            Assert.True(++guard <= 16, "Game pagination failed to converge.");
            var raw = await tools.ListSavedGames(offset: curOffset, limit: 100);
            var text = raw.Content.OfType<TextContentBlock>().First().Text;
            Assert.False(raw.IsError, text);
            Assert.True(text.Length <= 1024, $"Response length {text.Length} exceeded 1024.");
            var page = JObject.Parse(text);
            Assert.Equal(8, (int)page["totalGames"]!);
            var items = (JArray)page["games"]!;
            Assert.NotEmpty(items);
            seenNames.AddRange(items.Select(x => (string)x["name"]!));
            nextOffset = page["nextOffset"]!.Type == JTokenType.Null ? null : (int)page["nextOffset"]!;
            if (nextOffset is int nxt) Assert.True(nxt > curOffset);
        }
        Assert.Equal(8, seenNames.Distinct(StringComparer.OrdinalIgnoreCase).Count());

        // 250 matching candidates reports true count=250, mappingOverflow=true, and mappingCandidatesOmitted=true.
        var overflowResp = await tools.ListSavedGames(selector: "TinyGame1");
        var overflowText = overflowResp.Content.OfType<TextContentBlock>().First().Text;
        Assert.False(overflowResp.IsError, overflowText);
        Assert.True(overflowText.Length <= 1024);
        var overflowGame = JObject.Parse(overflowText)["games"]![0]!;
        Assert.Equal(250, (int)overflowGame["mappingCandidateCount"]!);
        Assert.True((bool)overflowGame["mappingOverflow"]!);
        Assert.True((bool)overflowGame["mappingCandidatesOmitted"]!);

        // Tiny budget candidate cursor must never stall at candidateOffset=0.
        var candResp = await tools.ListSavedGames(selector: "TinyGame2", candidateOffset: 0, candidateLimit: 50);
        var candText = candResp.Content.OfType<TextContentBlock>().First().Text;
        Assert.False(candResp.IsError, candText);
        Assert.True(candText.Length <= 1024);
        var candGame = JObject.Parse(candText)["games"]![0]!;
        var nextCand = candGame["nextCandidateOffset"];
        if (nextCand is not null && nextCand.Type != JTokenType.Null)
            Assert.True((int)nextCand > 0);
        else if (candGame["summaryOmittedForBudget"] is null)
            Assert.True((bool)candGame["candidateBudgetExceeded"]! || ((JArray)candGame["mappingCandidates"]!).Count == 5);
    }

    [Fact]
    public async Task OneSidedMapStructTypesStrictFGuidAndSavedKeyFormatValidationHold()
    {
        var goodDir = Directory.CreateDirectory(Path.Combine(_temp, "one-sided-good")).FullName;
        var badMapDir = Directory.CreateDirectory(Path.Combine(_temp, "bad-map-null")).FullName;
        var badGuidDir = Directory.CreateDirectory(Path.Combine(_temp, "bad-guid-hyphen")).FullName;
        var badKeyDir = Directory.CreateDirectory(Path.Combine(_temp, "bad-key-format")).FullName;
        var validKey = "0X" + new string('A', 64);

        var settingsPath = Path.Combine(_temp, "AppSettingsFormats.json");
        var settings = new JObject
        {
            ["PerDirectory"] = new JObject
            {
                [goodDir] = new JObject
                {
                    ["GameName"] = "GoodFormats",
                    ["GameDirectory"] = goodDir,
                    ["UeVersion"] = (int)CUE4Parse.UE4.Versions.EGame.GAME_UE5_8,
                    ["TexturePlatform"] = 0,
                    ["AesKeys"] = new JObject { ["MainKey"] = validKey },
                    ["Versioning"] = new JObject
                    {
                        ["CustomVersions"] = new JArray { new JObject { ["Key"] = "11111111-22222222-33333333-44444444", ["Version"] = 5 } },
                        ["MapStructTypes"] = new JObject
                        {
                            ["OnlyKey"] = new JObject { ["Key"] = "Guid", ["Value"] = JValue.CreateNull() },
                            ["OnlyVal"] = new JObject { ["Key"] = JValue.CreateNull(), ["Value"] = "Vector" }
                        }
                    }
                },
                [badMapDir] = new JObject
                {
                    ["GameName"] = "BadMapBothNull",
                    ["GameDirectory"] = badMapDir,
                    ["UeVersion"] = (int)CUE4Parse.UE4.Versions.EGame.GAME_UE5_8,
                    ["Versioning"] = new JObject
                    {
                        ["MapStructTypes"] = new JObject
                        {
                            ["BothNull"] = new JObject { ["Key"] = JValue.CreateNull(), ["Value"] = JValue.CreateNull() }
                        }
                    }
                },
                [badGuidDir] = new JObject
                {
                    ["GameName"] = "BadGuidHyphens",
                    ["GameDirectory"] = badGuidDir,
                    ["UeVersion"] = (int)CUE4Parse.UE4.Versions.EGame.GAME_UE5_8,
                    ["Versioning"] = new JObject
                    {
                        ["CustomVersions"] = new JArray { new JObject { ["Key"] = "1-23456789012345678901234567890123", ["Version"] = 1 } }
                    }
                },
                [badKeyDir] = new JObject
                {
                    ["GameName"] = "BadSavedKeyFormat",
                    ["GameDirectory"] = badKeyDir,
                    ["UeVersion"] = (int)CUE4Parse.UE4.Versions.EGame.GAME_UE5_8,
                    ["AesKeys"] = new JObject
                    {
                        ["MainKey"] = "not-a-valid-64-hex-key",
                        ["DynamicKeys"] = new JArray { new JObject { ["Guid"] = "not-a-guid", ["Key"] = "1234" } }
                    }
                }
            }
        };
        File.WriteAllText(settingsPath, settings.ToString());
        var options = new ServerOptions { FModelSettingsPath = settingsPath, InputRoots = [_temp], OutputRoot = Path.Combine(_temp, "exports") };
        await using var service = new FModelService(options, new(options));
        var tools = new FModelTools(service, options);

        var listed = Data(await tools.ListSavedGames());
        var games = ((JArray)listed["games"]!).ToDictionary(x => (string)x["name"]!);
        Assert.True((bool)games["GoodFormats"]["supported"]!);
        Assert.True((bool)games["GoodFormats"]["savedKeysValid"]!);
        Assert.False((bool)games["BadMapBothNull"]["supported"]!);
        Assert.False((bool)games["BadGuidHyphens"]["supported"]!);
        Assert.True((bool)games["BadSavedKeyFormat"]["supported"]!);
        Assert.False((bool)games["BadSavedKeyFormat"]["savedKeysValid"]!);

        // GoodFormats opens cleanly (verifying uppercase 0X prefix + one-sided MapStructTypes + 8-8-8-8 FGuid).
        var openedGood = Data(await tools.OpenSavedGame(CancellationToken.None, selector: "GoodFormats"));
        Data(await tools.CloseGame((string)openedGood["sessionId"]!, CancellationToken.None));

        // BadSavedKeyFormat fails fast with invalid_argument rather than leaking keys or treating as unsupported engine.
        var badOpen = await tools.OpenSavedGame(CancellationToken.None, selector: "BadSavedKeyFormat");
        Assert.True(badOpen.IsError);
        var badErr = JObject.Parse(badOpen.Content.OfType<TextContentBlock>().First().Text);
        Assert.Equal("invalid_argument", (string)badErr["error"]!);
    }

    [Fact]
    public async Task RawExportPrecheckEnforcesMaxReadBytesOnIoStoreCookedPayloads()
    {
        var ioDir = Directory.CreateDirectory(Path.Combine(_temp, "iostore-raw-precheck")).FullName;
        File.Copy(Fixture("IoStore", "Tagged", "global.utoc"), Path.Combine(ioDir, "global.utoc"));
        File.Copy(Fixture("IoStore", "Tagged", "global.ucas"), Path.Combine(ioDir, "global.ucas"));
        foreach (var file in Directory.GetFiles(Fixture("IoStore", "Tagged", "Uncompressed")))
            File.Copy(file, Path.Combine(ioDir, Path.GetFileName(file)));

        var probeOptions = new ServerOptions { InputRoots = [_temp], OutputRoot = Path.Combine(_temp, "exports-probe") };
        string? targetAsset = null;
        long assetSize = 0;
        long maxPayloadSize = 0;
        await using (var probeService = new FModelService(probeOptions, new(probeOptions)))
        {
            var probeTools = new FModelTools(probeService, probeOptions);
            var opened = Data(await probeTools.OpenGame(new() { Directory = ioDir, Game = "GAME_UE5_8" }, CancellationToken.None));
            var sid = (string)opened["sessionId"]!;
            var search = Data(await probeTools.Search(sid, CancellationToken.None, packagesOnly: true, limit: 200));
            foreach (var item in (JArray)search["items"]!)
            {
                var p = (string)item["path"]!;
                var info = Data(await probeTools.AssetInfo(sid, p, CancellationToken.None));
                var payloads = (JArray)info["payloads"]!;
                if (payloads.Count == 0) continue;
                var aSize = (long)info["asset"]!["size"]!;
                var pMax = payloads.Max(x => (long)x["size"]!);
                if (pMax > aSize)
                {
                    targetAsset = p;
                    assetSize = aSize;
                    maxPayloadSize = pMax;
                    break;
                }
            }
            Data(await probeTools.CloseGame(sid, CancellationToken.None));
        }

        Assert.NotNull(targetAsset);
        Assert.True(maxPayloadSize > assetSize);

        // Set MaxReadBytes strictly between main .uasset size and cooked payload size: StartExport(raw) must reject upfront!
        var tightLimit = Math.Max(1024, (int)(assetSize + (maxPayloadSize - assetSize) / 2));
        if (tightLimit <= assetSize || tightLimit >= maxPayloadSize) tightLimit = (int)maxPayloadSize - 1;
        var strictOptions = new ServerOptions
        {
            InputRoots = [_temp],
            OutputRoot = Path.Combine(_temp, "exports-strict"),
            MaxReadBytes = tightLimit
        };
        await using var strictService = new FModelService(strictOptions, new(strictOptions));
        var strictTools = new FModelTools(strictService, strictOptions);
        var strictOpen = Data(await strictTools.OpenGame(new() { Directory = ioDir, Game = "GAME_UE5_8" }, CancellationToken.None));
        var strictSid = (string)strictOpen["sessionId"]!;
        var rejected = await strictTools.StartExport(strictSid, new ExportRequest { Paths = [targetAsset!], Mode = "raw" }, CancellationToken.None);
        Assert.True(rejected.IsError);
        var errObj = JObject.Parse(rejected.Content.OfType<TextContentBlock>().First().Text);
        Assert.Equal("invalid_state", (string)errObj["error"]!);
        Assert.Contains("maxReadBytes", (string)errObj["message"]!, StringComparison.OrdinalIgnoreCase);
        Data(await strictTools.CloseGame(strictSid, CancellationToken.None));
    }

    [Fact]
    public async Task RequiredKeysStaysAccurateAcrossSameGuidMultiReaderSubmission()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_temp, "multi-reader-guid")).FullName;
        var keyA = Enumerable.Range(10, 32).Select(i => (byte)i).ToArray();
        var keyB = Enumerable.Range(90, 32).Select(i => (byte)i).ToArray();
        var wrongKey = Enumerable.Range(200, 32).Select(i => (byte)i).ToArray();
        // Both archives share the default all-zero GUID, with different keys: submitting keyA mounts archive A while archive B stays unloaded.
        PakFixture.WriteEncryptedIndex(Path.Combine(dir, "archive_a.pak"), keyA);
        PakFixture.WriteEncryptedIndex(Path.Combine(dir, "archive_b.pak"), keyB);

        var options = new ServerOptions { InputRoots = [_temp], OutputRoot = Path.Combine(_temp, "exports") };
        await using var service = new FModelService(options, new(options));
        var tools = new FModelTools(service, options);
        var opened = Data(await tools.OpenGame(new() { Directory = dir, Game = "GAME_UE5_8" }, CancellationToken.None));
        var sid = (string)opened["sessionId"]!;
        Assert.Single((JArray)opened["requiredKeyGuids"]!);

        // Wrong key leaves both unloaded and GUID still required.
        var afterWrong = Data(await tools.SubmitKeys(sid, new() { [new string('0', 32)] = Convert.ToHexString(wrongKey) }, CancellationToken.None));
        Assert.Equal(0, (int)afterWrong["mountedArchives"]!);
        Assert.Single((JArray)afterWrong["requiredKeyGuids"]!);

        // Submitting keyA mounts archive_a, but archive_b is STILL unloaded with the same GUID -> requiredKeyGuids MUST STILL contain that GUID!
        var afterA = Data(await tools.SubmitKeys(sid, new() { [new string('0', 32)] = Convert.ToHexString(keyA) }, CancellationToken.None));
        Assert.Equal(1, (int)afterA["mountedArchives"]!);
        Assert.Equal(1, (int)afterA["unloadedArchives"]!);
        Assert.Single((JArray)afterA["requiredKeyGuids"]!);

        // Submitting keyB mounts archive_b -> now requiredKeyGuids is empty!
        var afterB = Data(await tools.SubmitKeys(sid, new() { [new string('0', 32)] = Convert.ToHexString(keyB) }, CancellationToken.None));
        Assert.Equal(2, (int)afterB["mountedArchives"]!);
        Assert.Equal(0, (int)afterB["unloadedArchives"]!);
        Assert.Empty((JArray)afterB["requiredKeyGuids"]!);
        Data(await tools.CloseGame(sid, CancellationToken.None));
    }

    [Fact]
    public async Task SameGuidMixedPlainAndEncryptedPaksPreserveKeysInBothOrdersAndCustomEncryptionTracksRequiredKeys()
    {
        var keyA = Enumerable.Range(21, 32).Select(i => (byte)i).ToArray();
        var keyB = Enumerable.Range(101, 32).Select(i => (byte)i).ToArray();
        var wrongKey = Enumerable.Range(211, 32).Select(i => (byte)i).ToArray();
        var zeroGuid = new string('0', 32);

        foreach (var submitAFirst in new[] { true, false })
        {
            var dir = Directory.CreateDirectory(Path.Combine(_temp, submitAFirst ? "mixed-ab" : "mixed-ba")).FullName;
            PakFixture.WritePlainIndexEncryptedPayload(
                Path.Combine(dir, "plain_a.pak"),
                keyA,
                content: "[PlainA]\nSecret=Alpha42\n",
                relativePath: "Config/PlainA.ini");
            PakFixture.WriteEncryptedIndex(
                Path.Combine(dir, "enc_b.pak"),
                keyB,
                relativePath: "Config/EncB.ini",
                content: "[EncB]\nValue=Beta99\n");

            var options = new ServerOptions { InputRoots = [_temp], OutputRoot = Path.Combine(_temp, "exports-mixed") };
            await using var service = new FModelService(options, new(options));
            var tools = new FModelTools(service, options);
            var opened = Data(await tools.OpenGame(new() { Directory = dir, Game = "GAME_UE5_8" }, CancellationToken.None));
            var sid = (string)opened["sessionId"]!;
            Assert.Equal(1, (int)opened["mountedArchives"]!);
            Assert.Equal(1, (int)opened["unloadedArchives"]!);
            Assert.Single((JArray)opened["requiredKeyGuids"]!);

            // Wrong key must neither mount enc_b nor falsely bind plain_a.
            var afterWrong = Data(await tools.SubmitKeys(sid, new() { [zeroGuid] = Convert.ToHexString(wrongKey) }, CancellationToken.None));
            Assert.Single((JArray)afterWrong["requiredKeyGuids"]!);
            var wrongRead = await tools.ReadFile(sid, "SyntheticGame/Config/PlainA.ini", CancellationToken.None);
            Assert.True(wrongRead.IsError);

            if (submitAFirst)
            {
                var afterA = Data(await tools.SubmitKeys(sid, new() { [zeroGuid] = Convert.ToHexString(keyA) }, CancellationToken.None));
                Assert.Equal(1, (int)afterA["mountedArchives"]!);
                Assert.Equal(1, (int)afterA["unloadedArchives"]!);
                Assert.Single((JArray)afterA["requiredKeyGuids"]!);
                var readA1 = Data(await tools.ReadFile(sid, "SyntheticGame/Config/PlainA.ini", CancellationToken.None));
                Assert.Contains("Alpha42", (string)readA1["text"]!);

                var afterB = Data(await tools.SubmitKeys(sid, new() { [zeroGuid] = Convert.ToHexString(keyB) }, CancellationToken.None));
                Assert.Equal(2, (int)afterB["mountedArchives"]!);
                Assert.Equal(0, (int)afterB["unloadedArchives"]!);
                Assert.Empty((JArray)afterB["requiredKeyGuids"]!);
                // Key B must NOT clobber Key A on plain_a.pak!
                var readA2 = Data(await tools.ReadFile(sid, "SyntheticGame/Config/PlainA.ini", CancellationToken.None));
                Assert.Contains("Alpha42", (string)readA2["text"]!);
                var readB = Data(await tools.ReadFile(sid, "SyntheticGame/Config/EncB.ini", CancellationToken.None));
                Assert.Contains("Beta99", (string)readB["text"]!);
            }
            else
            {
                // Submit Key B first: enc_b mounts, plain_a rejects wrong Key B so GUID stays required.
                var afterB = Data(await tools.SubmitKeys(sid, new() { [zeroGuid] = Convert.ToHexString(keyB) }, CancellationToken.None));
                Assert.Equal(2, (int)afterB["mountedArchives"]!);
                Assert.Equal(0, (int)afterB["unloadedArchives"]!);
                Assert.Single((JArray)afterB["requiredKeyGuids"]!);
                var readB = Data(await tools.ReadFile(sid, "SyntheticGame/Config/EncB.ini", CancellationToken.None));
                Assert.Contains("Beta99", (string)readB["text"]!);

                var afterA = Data(await tools.SubmitKeys(sid, new() { [zeroGuid] = Convert.ToHexString(keyA) }, CancellationToken.None));
                Assert.Empty((JArray)afterA["requiredKeyGuids"]!);
                var readA = Data(await tools.ReadFile(sid, "SyntheticGame/Config/PlainA.ini", CancellationToken.None));
                Assert.Contains("Alpha42", (string)readA["text"]!);
            }

            Data(await tools.CloseGame(sid, CancellationToken.None));
        }

        // Custom-encryption games that still require external reader.AesKey (e.g. ProSpi / Marvel Rivals) must still report requiredKeyGuids.
        var customDir = Directory.CreateDirectory(Path.Combine(_temp, "custom-enc-required")).FullName;
        PakFixture.WriteEncryptedIndex(Path.Combine(customDir, "prospi_enc.pak"), keyA);
        var customOptions = new ServerOptions { InputRoots = [_temp], OutputRoot = Path.Combine(_temp, "exports-custom") };
        await using var customService = new FModelService(customOptions, new(customOptions));
        var customTools = new FModelTools(customService, customOptions);
        var proSpiOpened = Data(await customTools.OpenGame(new() { Directory = customDir, Game = "GAME_eBaseballProSpirit" }, CancellationToken.None));
        Assert.Single((JArray)proSpiOpened["requiredKeyGuids"]!);
        Data(await customTools.CloseGame((string)proSpiOpened["sessionId"]!, CancellationToken.None));

        var mrOpened = Data(await customTools.OpenGame(new() { Directory = customDir, Game = "GAME_MarvelRivals" }, CancellationToken.None));
        Assert.Single((JArray)mrOpened["requiredKeyGuids"]!);
        Data(await customTools.CloseGame((string)mrOpened["sessionId"]!, CancellationToken.None));

        // R4-P2-04: Shared ABIDecryption delegate requires external key for GAME_ArenaBreakoutInfinite index, but is self-contained for GAME_ArenaBreakoutMobile.
        var abiInfDir = Directory.CreateDirectory(Path.Combine(_temp, "abi-infinite-enc")).FullName;
        PakFixture.WriteAbiInfiniteEncryptedIndex(Path.Combine(abiInfDir, "abi_inf.pak"));
        var abiInfOpened = Data(await customTools.OpenGame(new() { Directory = abiInfDir, Game = "GAME_ArenaBreakoutInfinite" }, CancellationToken.None));
        Assert.Equal(1, (int)abiInfOpened["unloadedArchives"]!);
        Assert.Single((JArray)abiInfOpened["requiredKeyGuids"]!);
        Data(await customTools.CloseGame((string)abiInfOpened["sessionId"]!, CancellationToken.None));

        var abiMobDir = Directory.CreateDirectory(Path.Combine(_temp, "abi-mobile-enc")).FullName;
        PakFixture.WriteAbiMobileEncryptedIndex(Path.Combine(abiMobDir, "abi_mob.pak"));
        var abiMobOpened = Data(await customTools.OpenGame(new() { Directory = abiMobDir, Game = "GAME_ArenaBreakoutMobile" }, CancellationToken.None));
        Assert.Equal(1, (int)abiMobOpened["mountedArchives"]! + (int)abiMobOpened["unloadedArchives"]!);
        Assert.Empty((JArray)abiMobOpened["requiredKeyGuids"]!);
        Data(await customTools.CloseGame((string)abiMobOpened["sessionId"]!, CancellationToken.None));

        // Malformed saved entries (catch path, non-object entry, and non-absolute directory) must report savedKeysValid = false (not default true).
        var malformedSettingsPath = Path.Combine(_temp, "malformed-keys-flag.json");
        var malformedJson = new JObject
        {
            ["PerDirectory"] = new JObject
            {
                [customDir] = new JObject
                {
                    ["GameName"] = "BadEndpointsAndKeys",
                    ["GameDirectory"] = customDir,
                    ["UeVersion"] = (int)CUE4Parse.UE4.Versions.EGame.GAME_UE5_8,
                    ["TexturePlatform"] = (int)CUE4Parse.UE4.Assets.Exports.Texture.ETexturePlatform.DesktopMobile,
                    ["Endpoints"] = "not-an-array",
                    ["AesKeys"] = new JObject { ["DynamicKeys"] = new JArray { new JObject { ["Guid"] = zeroGuid, ["Key"] = "" } } }
                },
                ["NonObjectProfile"] = "not-a-json-object",
                ["relative/non-absolute/dir"] = new JObject
                {
                    ["GameName"] = "RelativeDirProfile",
                    ["GameDirectory"] = "relative/non-absolute/dir",
                    ["UeVersion"] = (int)CUE4Parse.UE4.Versions.EGame.GAME_UE5_8,
                    ["TexturePlatform"] = (int)CUE4Parse.UE4.Assets.Exports.Texture.ETexturePlatform.DesktopMobile
                }
            }
        };
        File.WriteAllText(malformedSettingsPath, malformedJson.ToString());
        var malformedOptions = new ServerOptions { FModelSettingsPath = malformedSettingsPath, InputRoots = [_temp], OutputRoot = Path.Combine(_temp, "exports-mal") };
        await using var malformedService = new FModelService(malformedOptions, new(malformedOptions));
        var malformedTools = new FModelTools(malformedService, malformedOptions);
        var listedMalformed = Data(await malformedTools.ListSavedGames());
        var malformedGames = (JArray)listedMalformed["games"]!;
        Assert.Equal(3, malformedGames.Count);
        foreach (var item in malformedGames)
        {
            Assert.False((bool)item["supported"]!);
            Assert.False((bool)item["savedKeysValid"]!);
            Assert.False((bool)item["allowed"]!);
        }
    }

    [Fact]
    public async Task MinimumMaxResponseCharsSupportsCapabilitiesAndPrePublishSessionBudget()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_temp, "min-budget-game")).FullName;
        var key = Enumerable.Range(33, 32).Select(i => (byte)i).ToArray();
        for (var i = 0; i < 40; i++)
        {
            var g = new Guid(i + 1, 0x1234, 0x5678, 1, 2, 3, 4, 5, 6, 7, 8);
            PakFixture.WriteEncryptedIndex(Path.Combine(dir, $"enc_{i:D2}.pak"), key, keyGuid: g);
        }

        var options = new ServerOptions
        {
            InputRoots = [_temp],
            OutputRoot = Path.Combine(_temp, "exports-min-budget"),
            MaxResponseChars = 1024
        };
        await using var service = new FModelService(options, new(options));
        var tools = new FModelTools(service, options);

        var capResult = await tools.Capabilities();
        Assert.False(capResult.IsError);
        var capText = capResult.Content.OfType<TextContentBlock>().First().Text;
        Assert.True(capText.Length <= 1024, $"Capabilities exceeded 1024 chars ({capText.Length}).");
        var capData = JObject.Parse(capText);
        Assert.Equal("FModel MCP", (string)capData["name"]!);
        Assert.True((bool)capData["detailsOmittedForBudget"]!);

        var openResult = await tools.OpenGame(new() { Directory = dir, Game = "GAME_UE5_8" }, CancellationToken.None);
        Assert.False(openResult.IsError);
        var openText = openResult.Content.OfType<TextContentBlock>().First().Text;
        Assert.True(openText.Length <= 1024, $"OpenGame exceeded 1024 chars ({openText.Length}).");
        var openData = JObject.Parse(openText);
        var sid = (string)openData["sessionId"]!;
        Assert.Equal(40, (int)openData["requiredKeyCount"]!);
        Assert.True((bool)openData["requiredKeyGuidsOmittedForBudget"]!);

        var getResult = await tools.SessionInfo(sid, CancellationToken.None);
        Assert.False(getResult.IsError);
        Assert.True(getResult.Content.OfType<TextContentBlock>().First().Text.Length <= 1024);
        Data(await tools.CloseGame(sid, CancellationToken.None));
        Assert.Empty((JArray)Data(await tools.Sessions())["sessions"]!);
    }

    [Fact]
    public async Task RawExportPrecheckCatchesGrownLooseFilesAndPreservesDistinctObjects()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_temp, "loose-grow-game")).FullName;
        var contentDir = Directory.CreateDirectory(Path.Combine(dir, "Content")).FullName;
        var loosePath = Path.Combine(contentDir, "Growing.ini");
        File.WriteAllText(loosePath, new string('A', 200));

        var options = new ServerOptions
        {
            InputRoots = [_temp],
            OutputRoot = Path.Combine(_temp, "exports-grow"),
            MaxReadBytes = 512
        };
        await using var service = new FModelService(options, new(options));
        var tools = new FModelTools(service, options);
        var opened = Data(await tools.OpenGame(new() { Directory = dir, Game = "GAME_UE5_8" }, CancellationToken.None));
        var sid = (string)opened["sessionId"]!;

        // Grow the loose file on disk AFTER session open so OsGameFile.Size (200) is now stale.
        File.WriteAllText(loosePath, new string('B', 2048));

        var readErr = await tools.ReadFile(sid, "loose-grow-game/Content/Growing.ini", CancellationToken.None);
        Assert.True(readErr.IsError);
        Assert.Contains("maxReadBytes", readErr.Content.OfType<TextContentBlock>().First().Text, StringComparison.OrdinalIgnoreCase);

        var hashErr = await tools.AssetInfo(sid, "loose-grow-game/Content/Growing.ini", CancellationToken.None, hash: true);
        Assert.True(hashErr.IsError);
        Assert.Contains("maxReadBytes", hashErr.Content.OfType<TextContentBlock>().First().Text, StringComparison.OrdinalIgnoreCase);

        var exportErr = await tools.StartExport(sid, new ExportRequest { Paths = ["loose-grow-game/Content/Growing.ini"], Mode = "raw" }, CancellationToken.None);
        Assert.True(exportErr.IsError);
        Assert.Contains("maxReadBytes", exportErr.Content.OfType<TextContentBlock>().First().Text, StringComparison.OrdinalIgnoreCase);

        // Also verify pre-publish session cleanup: when even ultra-compact SessionInfo cannot fit maxResponseChars, no session leaks.
        var tightOptions = new ServerOptions { InputRoots = [_temp], OutputRoot = Path.Combine(_temp, "exports-tight"), MaxResponseChars = 128 };
        await using (var tightService = new FModelService(tightOptions, new(tightOptions)))
        {
            var tightTools = new FModelTools(tightService, tightOptions);
            var tightOpen = await tightTools.OpenGame(new() { Directory = dir, Game = "GAME_UE5_8" }, CancellationToken.None);
            Assert.True(tightOpen.IsError);
            var tightSessions = (JObject)JObject.FromObject(tightService.ListSessions());
            Assert.Empty((JArray)tightSessions["sessions"]!);
        }

        // Directly verify ResolveRawExportFiles preserves two distinct GameFile objects even when they share the exact same virtual Path.
        var ioDir = Directory.CreateDirectory(Path.Combine(_temp, "iostore-same-path-objects")).FullName;
        File.Copy(Fixture("IoStore", "Tagged", "global.utoc"), Path.Combine(ioDir, "global.utoc"));
        File.Copy(Fixture("IoStore", "Tagged", "global.ucas"), Path.Combine(ioDir, "global.ucas"));
        foreach (var file in Directory.GetFiles(Fixture("IoStore", "Tagged", "Uncompressed")))
            File.Copy(file, Path.Combine(ioDir, Path.GetFileName(file)));
        var ioCloneDir = Directory.CreateDirectory(Path.Combine(_temp, "iostore-same-path-clone")).FullName;
        File.Copy(Fixture("IoStore", "Tagged", "global.utoc"), Path.Combine(ioCloneDir, "global.utoc"));
        File.Copy(Fixture("IoStore", "Tagged", "global.ucas"), Path.Combine(ioCloneDir, "global.ucas"));
        foreach (var file in Directory.GetFiles(Fixture("IoStore", "Tagged", "Uncompressed")))
            File.Copy(file, Path.Combine(ioCloneDir, Path.GetFileName(file)));

        using (var primaryProv = new CUE4Parse.FileProvider.DefaultFileProvider(ioDir, SearchOption.AllDirectories, new CUE4Parse.UE4.Versions.VersionContainer(CUE4Parse.UE4.Versions.EGame.GAME_UE5_8), StringComparer.OrdinalIgnoreCase))
        using (var secondaryProv = new CUE4Parse.FileProvider.DefaultFileProvider(ioCloneDir, SearchOption.AllDirectories, new CUE4Parse.UE4.Versions.VersionContainer(CUE4Parse.UE4.Versions.EGame.GAME_UE5_8), StringComparer.OrdinalIgnoreCase))
        {
            primaryProv.Initialize(); primaryProv.Mount();
            secondaryProv.Initialize(); secondaryProv.Mount();
            var mainPkg = primaryProv.Files.Values.OfType<CUE4Parse.UE4.IO.Objects.FIoStoreEntry>().First(e => e.IsUePackage && !e.IsOptionalSegmentPackage);
            var distinctSamePathPkg = secondaryProv.Files.Values.OfType<CUE4Parse.UE4.IO.Objects.FIoStoreEntry>().First(e => e.Path.Equals(mainPkg.Path, StringComparison.OrdinalIgnoreCase));
            Assert.NotSame(mainPkg, distinctSamePathPkg);
            Assert.Equal(mainPkg.Path, distinctSamePathPkg.Path);

            primaryProv.Files.AddFiles(
                new Dictionary<string, CUE4Parse.FileProvider.Objects.GameFile>(StringComparer.OrdinalIgnoreCase),
                0,
                null,
                new Dictionary<CUE4Parse.UE4.IO.Objects.FPackageId, CUE4Parse.FileProvider.Objects.GameFile>
                {
                    [mainPkg.ChunkId.AsPackageId()] = distinctSamePathPkg
                });
            var directSession = new GameSession("raw-distinct-session", ioDir, primaryProv);
            var resolvedFiles = FModelService.ResolveRawExportFiles(directSession, mainPkg);
            Assert.Contains(resolvedFiles, x => ReferenceEquals(x, mainPkg));
            Assert.Contains(resolvedFiles, x => ReferenceEquals(x, distinctSamePathPkg));
        }

        Data(await tools.CloseGame(sid, CancellationToken.None));
    }

    [Fact]
    public async Task IoStoreOrphanedRegistrationAndSessionCloseReleaseTocFileHandlesImmediately()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_temp, "iostore-handles")).FullName;
        File.Copy(Fixture("IoStore", "Tagged", "global.utoc"), Path.Combine(dir, "global.utoc"));
        File.Copy(Fixture("IoStore", "Tagged", "global.ucas"), Path.Combine(dir, "global.ucas"));
        var validTocFiles = new List<string> { Path.Combine(dir, "global.utoc") };
        foreach (var file in Directory.GetFiles(Fixture("IoStore", "Tagged", "Uncompressed")))
        {
            var dst = Path.Combine(dir, Path.GetFileName(file));
            File.Copy(file, dst);
            if (dst.EndsWith(".utoc", StringComparison.OrdinalIgnoreCase))
                validTocFiles.Add(dst);
        }
        // Orphaned .utoc without companion .ucas: registration fails, and its file handle MUST be released immediately.
        var orphanUtoc = Path.Combine(dir, "orphan_no_ucas.utoc");
        File.Copy(validTocFiles.Last(), orphanUtoc);

        var options = new ServerOptions { InputRoots = [_temp], OutputRoot = Path.Combine(_temp, "exports-handles") };
        await using var service = new FModelService(options, new(options));
        var tools = new FModelTools(service, options);
        var opened = Data(await tools.OpenGame(new() { Directory = dir, Game = "GAME_UE5_8" }, CancellationToken.None));
        var sid = (string)opened["sessionId"]!;

        // Orphaned .utoc must be deletable right away while the session is still open (no GC required).
        File.Delete(orphanUtoc);
        Assert.False(File.Exists(orphanUtoc));

        Data(await tools.CloseGame(sid, CancellationToken.None));

        // Valid .utoc files must also be deletable immediately after CloseGame without waiting for GC.
        foreach (var toc in validTocFiles)
        {
            File.Delete(toc);
            Assert.False(File.Exists(toc));
        }
    }

    [Fact]
    public void InitializeMcpRejectsCrossProfilePendingAndRecoversSameProfilePending()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        var realCue = Path.Combine(repoRoot, "CUE4Parse");
        var realInitScript = Path.Combine(repoRoot, "scripts", "Initialize-Mcp.ps1");
        Assert.True(File.Exists(realInitScript));
        Assert.True(Directory.Exists(realCue));

        var sandboxRepo = Directory.CreateDirectory(Path.Combine(_temp, "init-recovery-sandbox")).FullName;
        Directory.CreateDirectory(Path.Combine(sandboxRepo, "scripts"));
        var sandboxInit = Path.Combine(sandboxRepo, "scripts", "Initialize-Mcp.ps1");
        File.Copy(realInitScript, sandboxInit);

        var relFiles = new[]
        {
            "Directory.Packages.props",
            "CUE4Parse/CUE4Parse.csproj",
            "CUE4Parse-Conversion/ExportSession.cs",
            "CUE4Parse/GameTypes/RL/Encryption/Aes/RLAes.cs",
            "CUE4Parse/GameTypes/HonorOfKings/FileProvider/HoKWorldDefaultFileProvider.cs",
            "CUE4Parse/GameTypes/HonorOfKings/Vfs/HoKdbContainerStream.cs",
            "CUE4Parse/GameTypes/HonorOfKings/Vfs/HoKdbFileReader.cs",
            "CUE4Parse/GameTypes/CrystalOfAtlan/Pak/CoAPakFileReader.cs",
            "CUE4Parse/GameTypes/AshEchoes/FileProvider/AshEchoesDefaultFileProvider.cs",
            "CUE4Parse/GameTypes/ProSpi/Encryption/Aes/ProSpiEncryption.cs",
            "CUE4Parse/UE4/IO/Objects/FIoStoreTocResource.cs",
            "CUE4Parse/UE4/Localization/FTextLocalizationResource.cs",
            "CUE4Parse/UE4/Localization/FTextLocalizationMetaDataResource.cs",
            "CUE4Parse/UE4/IO/IoStoreReader.cs",
            "CUE4Parse/UE4/VirtualFileSystem/AbstractAesVfsReader.cs",
            "CUE4Parse/FileProvider/Vfs/AbstractVfsFileProvider.cs",
            "CUE4Parse/FileProvider/AbstractFileProvider.cs",
            "CUE4Parse/FileProvider/Vfs/FileProviderDictionary.cs",
            "CUE4Parse/UE4/VirtualFileSystem/AbstractVfsReader.cs",
            "CUE4Parse/UE4/VirtualFileSystem/AesVfsReaderForProvider.cs",
            "CUE4Parse/FileProvider/InternationalizationDictionary.cs",
            "CUE4Parse/UE4/Assets/IoPackage.cs",
            "CUE4Parse/FileProvider/ApkFileProvider.cs"
        };
        foreach (var rel in relFiles)
        {
            var dst = Path.Combine(sandboxRepo, "CUE4Parse", rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            File.Copy(Path.Combine(realCue, rel), dst);
        }

        const string rev = "90b49aa7e6e350efc5cc031fff69d8d06fbf9592";
        var initText = File.ReadAllText(realInitScript);
        var profileMatch = System.Text.RegularExpressions.Regex.Match(initText, @"\$integrationProfile\s*=\s*'([^']+)'");
        Assert.True(profileMatch.Success);
        var activeProfile = profileMatch.Groups[1].Value;
        var stampPath = Path.Combine(sandboxRepo, "CUE4Parse", ".cue4parse-revision");

        (int Code, string Output) RunInit()
        {
            var psi = new System.Diagnostics.ProcessStartInfo("pwsh", $"-NoProfile -File \"{sandboxInit}\"")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            using var p = System.Diagnostics.Process.Start(psi)!;
            var outText = p.StandardOutput.ReadToEnd() + "\n" + p.StandardError.ReadToEnd();
            p.WaitForExit();
            return (p.ExitCode, outText);
        }

        // 1. Cross-profile pending and legacy shared :pending stamps must be rejected.
        File.WriteAllText(stampPath, $"{rev}:other-profile:pending\n");
        var crossRes = RunInit();
        Assert.NotEqual(0, crossRes.Code);
        Assert.Contains("mismatch", crossRes.Output, StringComparison.OrdinalIgnoreCase);

        File.WriteAllText(stampPath, $"{rev}:pending\n");
        var legacyRes = RunInit();
        Assert.NotEqual(0, legacyRes.Code);

        // 2. Partial/corrupted replacement keeping only marker comment must be rejected even under same-profile :pending.
        var exportSessionPath = Path.Combine(sandboxRepo, "CUE4Parse", "CUE4Parse-Conversion", "ExportSession.cs");
        var goodExportSession = File.ReadAllText(exportSessionPath);
        File.WriteAllText(stampPath, $"{rev}:{activeProfile}:pending\n");
        File.WriteAllText(exportSessionPath, goodExportSession.Replace("OutputPathValidator?.Invoke(fullPath) ?? fullPath;", "OutputPathValidator?.Invoke(fullPath); // CORRUPTED"));
        var corruptRes = RunInit();
        Assert.NotEqual(0, corruptRes.Code);

        // 3. Same-profile recovery from reverted upstream anchor succeeds and writes final profile stamp.
        File.WriteAllText(exportSessionPath, goodExportSession
            .Replace("\n\n    // Hosts can constrain every output, including automatically queued dependencies.\n    public Func<string, string>? OutputPathValidator { get; init; }", "")
            .Replace("\n        fullPath = OutputPathValidator?.Invoke(fullPath) ?? fullPath;", ""));
        var recoverRes = RunInit();
        Assert.Equal(0, recoverRes.Code);
        Assert.Equal($"{rev}:{activeProfile}", File.ReadAllText(stampPath).Trim());

        // 4. Unexpected modification to an unmodified upstream file must be rejected on the upstream profile.
        if (activeProfile == "upstream")
        {
            var readerPath = Path.Combine(sandboxRepo, "CUE4Parse", "CUE4Parse", "UE4", "VirtualFileSystem", "AbstractVfsReader.cs");
            File.AppendAllText(readerPath, "\n// unexpected foreign integration\n");
            var contaminatedRes = RunInit();
            Assert.NotEqual(0, contaminatedRes.Code);
            Assert.Contains("SHA-256", contaminatedRes.Output, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static void WriteUnrealFString(BinaryWriter w, string value)
    {
        if (string.IsNullOrEmpty(value)) { w.Write(0); return; }
        var bytes = System.Text.Encoding.UTF8.GetBytes(value);
        w.Write(bytes.Length + 1);
        w.Write(bytes);
        w.Write((byte)0);
    }

    private static byte[] BuildModernLocResPayload()
    {
        using var bodyStream = new MemoryStream();
        using (var bw = new BinaryWriter(bodyStream, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            bw.Write(1u); // namespaceCount
            WriteUnrealFString(bw, "UI");
            bw.Write(1u); // keyCount
            WriteUnrealFString(bw, "Title");
            bw.Write(0x12345678u); // SourceStringHash
            bw.Write(0); // localizedStringIndex
        }
        var body = bodyStream.ToArray();

        using var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            var magic = CUE4Parse.UE4.Localization.FTextLocalizationResource.LocResMagic;
            w.Write(magic.A); w.Write(magic.B); w.Write(magic.C); w.Write(magic.D);
            w.Write((byte)CUE4Parse.UE4.Objects.Core.i18N.ELocResVersion.Compact);
            var lutOffset = 16L + 1L + 8L + body.Length;
            w.Write(lutOffset);
            w.Write(body);
            w.Write(1); // string LUT count
            WriteUnrealFString(w, "HelloModernLocRes");
        }
        return ms.ToArray();
    }

    private static byte[] BuildLegacyLocResPayload()
    {
        using var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            w.Write(1u); // namespaceCount
            WriteUnrealFString(w, "UI");
            w.Write(1u); // keyCount
            WriteUnrealFString(w, "Greeting");
            w.Write(0x11223344u); // SourceStringHash
            WriteUnrealFString(w, "HelloLegacyLocRes");
        }
        return ms.ToArray();
    }

    private static byte[] BuildModernLocMetaPayload()
    {
        using var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            var magic = CUE4Parse.UE4.Localization.FTextLocalizationMetaDataResource.LocMetaMagic;
            w.Write(magic.A); w.Write(magic.B); w.Write(magic.C); w.Write(magic.D);
            w.Write((byte)CUE4Parse.UE4.Objects.Core.i18N.ELocMetaVersion.AddedIsUGC);
            WriteUnrealFString(w, "en");
            WriteUnrealFString(w, "en/Game.locres");
            w.Write(2);
            WriteUnrealFString(w, "en");
            WriteUnrealFString(w, "zh-Hans");
            w.Write(0); // bIsUGC = false
        }
        return ms.ToArray();
    }

    [Fact]
    public async Task LocalizationProbesValidateModernLegacyLocResAndLocMetaAndCoexistingText()
    {
        var versions = new CUE4Parse.UE4.Versions.VersionContainer(CUE4Parse.UE4.Versions.EGame.GAME_UE5_8);
        var modernLocRes = BuildModernLocResPayload();
        var legacyLocRes = BuildLegacyLocResPayload();
        var modernLocMeta = BuildModernLocMetaPayload();

        // Confirm CUE4Parse's own parsers accept all three fixture payloads cleanly.
        var parsedModern = new CUE4Parse.UE4.Localization.FTextLocalizationResource(new CUE4Parse.UE4.Readers.FByteArchive("Game.locres", modernLocRes, versions));
        Assert.Equal("HelloModernLocRes", parsedModern.Entries.Values.Single().Values.Single().LocalizedString);
        var parsedLegacy = new CUE4Parse.UE4.Localization.FTextLocalizationResource(new CUE4Parse.UE4.Readers.FByteArchive("Legacy.locres", legacyLocRes, versions));
        Assert.Equal("HelloLegacyLocRes", parsedLegacy.Entries.Values.Single().Values.Single().LocalizedString);
        var parsedMeta = new CUE4Parse.UE4.Localization.FTextLocalizationMetaDataResource(new CUE4Parse.UE4.Readers.FByteArchive("Game.locmeta", modernLocMeta, versions));
        Assert.Equal("en", parsedMeta.NativeCulture);

        var rightKey = Enumerable.Range(41, 32).Select(i => (byte)i).ToArray();
        var wrongKey = Enumerable.Range(141, 32).Select(i => (byte)i).ToArray();
        var zeroGuid = new string('0', 32);

        var cases = new (string Name, (string RelPath, byte[] Data)[] Entries, string CheckPath, byte[] ExpectedBytes)[]
        {
            ("modern-locres", [("Localization/Game/en/Game.locres", modernLocRes)], "SyntheticGame/Localization/Game/en/Game.locres", modernLocRes),
            ("legacy-locres", [("Localization/Game/en/Legacy.locres", legacyLocRes)], "SyntheticGame/Localization/Game/en/Legacy.locres", legacyLocRes),
            ("modern-locmeta", [("Localization/Game/Game.locmeta", modernLocMeta)], "SyntheticGame/Localization/Game/Game.locmeta", modernLocMeta),
            ("coexisting-ini-locres-locmeta",
                [
                    ("Config/Coexist.ini", System.Text.Encoding.UTF8.GetBytes("[Coexist]\nOk=1\n")),
                    ("Localization/Game/en/Game.locres", modernLocRes),
                    ("Localization/Game/Game.locmeta", modernLocMeta)
                ],
                "SyntheticGame/Localization/Game/en/Game.locres",
                modernLocRes)
        };

        foreach (var c in cases)
        {
            var dir = Directory.CreateDirectory(Path.Combine(_temp, "loc-probe-" + c.Name)).FullName;
            PakFixture.WritePlainIndexEncryptedEntries(Path.Combine(dir, c.Name + ".pak"), rightKey, c.Entries);

            var options = new ServerOptions { InputRoots = [_temp], OutputRoot = Path.Combine(_temp, "exports-loc-" + c.Name) };
            await using var service = new FModelService(options, new(options));
            var tools = new FModelTools(service, options);
            var opened = Data(await tools.OpenGame(new() { Directory = dir, Game = "GAME_UE5_8" }, CancellationToken.None));
            var sid = (string)opened["sessionId"]!;
            Assert.Single((JArray)opened["requiredKeyGuids"]!);

            var afterWrong = Data(await tools.SubmitKeys(sid, new() { [zeroGuid] = Convert.ToHexString(wrongKey) }, CancellationToken.None));
            Assert.Single((JArray)afterWrong["requiredKeyGuids"]!);
            var wrongRead = await tools.ReadFile(sid, c.CheckPath, CancellationToken.None, encoding: "hex");
            Assert.True(wrongRead.IsError);

            var afterRight = Data(await tools.SubmitKeys(sid, new() { [zeroGuid] = Convert.ToHexString(rightKey) }, CancellationToken.None));
            Assert.Empty((JArray)afterRight["requiredKeyGuids"]!);
            var rightRead = Data(await tools.ReadFile(sid, c.CheckPath, CancellationToken.None, encoding: "hex"));
            Assert.Equal(Convert.ToHexString(c.ExpectedBytes), ((string)rightRead["text"]!).ToUpperInvariant());
            Data(await tools.CloseGame(sid, CancellationToken.None));
        }
    }

    [Fact]
    public async Task UnverifiableOpaqueBinPlainIndexPakRecoversFromWrongKeyAndPostMountRemountVerifiesContentKeys()
    {
        var keyA = Enumerable.Range(51, 32).Select(i => (byte)i).ToArray();
        var keyB = Enumerable.Range(111, 32).Select(i => (byte)i).ToArray();
        var wrongKey = Enumerable.Range(201, 32).Select(i => (byte)i).ToArray();
        var zeroGuid = new string('0', 32);

        // Part A: Plaintext-index PAK with ONLY an uncompressed opaque .bin payload (no verifiable probe).
        // Submitting a wrong key first must NOT permanently lock it; submitting the right key afterwards must replace it cleanly.
        var opaqueBytes = Enumerable.Range(0, 32).Select(i => (byte)(0xDE ^ (i * 7))).ToArray();
        var binDir = Directory.CreateDirectory(Path.Combine(_temp, "opaque-bin-pak")).FullName;
        PakFixture.WritePlainIndexEncryptedEntries(Path.Combine(binDir, "opaque_only.pak"), keyA, [("Data/Opaque.bin", opaqueBytes)]);

        var binOptions = new ServerOptions { InputRoots = [_temp], OutputRoot = Path.Combine(_temp, "exports-bin") };
        await using (var binService = new FModelService(binOptions, new(binOptions)))
        {
            var binTools = new FModelTools(binService, binOptions);
            var opened = Data(await binTools.OpenGame(new() { Directory = binDir, Game = "GAME_UE5_8" }, CancellationToken.None));
            var sid = (string)opened["sessionId"]!;
            Assert.Single((JArray)opened["requiredKeyGuids"]!);

            var afterWrong = Data(await binTools.SubmitKeys(sid, new() { [zeroGuid] = Convert.ToHexString(wrongKey) }, CancellationToken.None));
            var wrongRead = Data(await binTools.ReadFile(sid, "SyntheticGame/Data/Opaque.bin", CancellationToken.None, encoding: "hex"));
            Assert.NotEqual(Convert.ToHexString(opaqueBytes), ((string)wrongRead["text"]!).ToUpperInvariant());

            // Now submit the real key: it MUST replace the unverified wrong key!
            var afterRight = Data(await binTools.SubmitKeys(sid, new() { [zeroGuid] = Convert.ToHexString(keyA) }, CancellationToken.None));
            Assert.Empty((JArray)afterRight["requiredKeyGuids"]!);
            var rightRead = Data(await binTools.ReadFile(sid, "SyntheticGame/Data/Opaque.bin", CancellationToken.None, encoding: "hex"));
            Assert.Equal(Convert.ToHexString(opaqueBytes), ((string)rightRead["text"]!).ToUpperInvariant());
            Data(await binTools.CloseGame(sid, CancellationToken.None));
        }

        // Also directly assert UnverifiedContentKeyVfs tracks unverified readers on DefaultFileProvider.
        using (var directBinProv = new CUE4Parse.FileProvider.DefaultFileProvider(binDir, SearchOption.AllDirectories, new CUE4Parse.UE4.Versions.VersionContainer(CUE4Parse.UE4.Versions.EGame.GAME_UE5_8), StringComparer.OrdinalIgnoreCase))
        {
            directBinProv.Initialize();
            directBinProv.Mount();
            Assert.Empty(directBinProv.UnverifiedContentKeyVfs);
            directBinProv.SubmitKey(new CUE4Parse.UE4.Objects.Core.Misc.FGuid(), new CUE4Parse.Encryption.Aes.FAesKey(wrongKey));
            Assert.Single(directBinProv.UnverifiedContentKeyVfs);
            directBinProv.SubmitKey(new CUE4Parse.UE4.Objects.Core.Misc.FGuid(), new CUE4Parse.Encryption.Aes.FAesKey(keyA));
            Assert.Single(directBinProv.UnverifiedContentKeyVfs);
            Assert.Equal(opaqueBytes, directBinProv.SaveAsset("SyntheticGame/Data/Opaque.bin"));
        }

        // Part B: Same-GUID plaintext-index PAKs unmounted by PostMount() (because Config/DefaultGame.ini cannot decrypt without a key).
        // Re-mounting via SubmitKeys Phase 2 must verify content keys so wrong keys do not remount them and mixed keys mount each archive accurately.
        var pmDir = Directory.CreateDirectory(Path.Combine(_temp, "postmount-mixed-plain")).FullName;
        PakFixture.WritePlainIndexEncryptedPayload(
            Path.Combine(pmDir, "a_default.pak"),
            keyA,
            content: "[/Script/EngineSettings.GeneralProjectSettings]\nProjectName=PostMountA\n",
            relativePath: "Config/DefaultGame.ini");
        PakFixture.WritePlainIndexEncryptedPayload(
            Path.Combine(pmDir, "b_extra.pak"),
            keyB,
            content: "[Extra]\nMarker=PostMountB\n",
            relativePath: "Config/Extra.ini");

        var pmOptions = new ServerOptions { InputRoots = [_temp], OutputRoot = Path.Combine(_temp, "exports-pm") };
        await using (var pmService = new FModelService(pmOptions, new(pmOptions)))
        {
            var pmTools = new FModelTools(pmService, pmOptions);
            var opened = Data(await pmTools.OpenGame(new() { Directory = pmDir, Game = "GAME_UE5_8" }, CancellationToken.None));
            var sid = (string)opened["sessionId"]!;
            // PostMount() unmounted both plaintext-index PAKs when Config/DefaultGame.ini could not decrypt.
            Assert.Equal(0, (int)opened["mountedArchives"]!);
            Assert.Equal(2, (int)opened["unloadedArchives"]!);
            Assert.Single((JArray)opened["requiredKeyGuids"]!);

            // Wrong key must NOT remount either archive.
            var afterWrong = Data(await pmTools.SubmitKeys(sid, new() { [zeroGuid] = Convert.ToHexString(wrongKey) }, CancellationToken.None));
            Assert.Equal(0, (int)afterWrong["mountedArchives"]!);
            Assert.Equal(2, (int)afterWrong["unloadedArchives"]!);
            Assert.Single((JArray)afterWrong["requiredKeyGuids"]!);

            // Key A mounts ONLY a_default.pak; b_extra.pak stays unloaded and GUID stays required.
            var afterA = Data(await pmTools.SubmitKeys(sid, new() { [zeroGuid] = Convert.ToHexString(keyA) }, CancellationToken.None));
            Assert.Equal(1, (int)afterA["mountedArchives"]!);
            Assert.Equal(1, (int)afterA["unloadedArchives"]!);
            Assert.Single((JArray)afterA["requiredKeyGuids"]!);
            var readA1 = Data(await pmTools.ReadFile(sid, "SyntheticGame/Config/DefaultGame.ini", CancellationToken.None));
            Assert.Contains("PostMountA", (string)readA1["text"]!);

            // Key B mounts b_extra.pak without clobbering Key A on a_default.pak!
            var afterB = Data(await pmTools.SubmitKeys(sid, new() { [zeroGuid] = Convert.ToHexString(keyB) }, CancellationToken.None));
            Assert.Equal(2, (int)afterB["mountedArchives"]!);
            Assert.Equal(0, (int)afterB["unloadedArchives"]!);
            Assert.Empty((JArray)afterB["requiredKeyGuids"]!);
            var readA2 = Data(await pmTools.ReadFile(sid, "SyntheticGame/Config/DefaultGame.ini", CancellationToken.None));
            Assert.Contains("PostMountA", (string)readA2["text"]!);
            var readB = Data(await pmTools.ReadFile(sid, "SyntheticGame/Config/Extra.ini", CancellationToken.None));
            Assert.Contains("PostMountB", (string)readB["text"]!);
            Data(await pmTools.CloseGame(sid, CancellationToken.None));

            // R5-P2-01 Sub-case B2: Reverse order (B -> A) after no-key PostMount unmount!
            // Submitting Key B first must remount b_extra.pak and NOT be evicted by stale DefaultGame.EncryptionKeyGuid during PostMount().
            var openedBA = Data(await pmTools.OpenGame(new() { Directory = pmDir, Game = "GAME_UE5_8" }, CancellationToken.None));
            var sidBA = (string)openedBA["sessionId"]!;
            Assert.Equal(0, (int)openedBA["mountedArchives"]!);
            Assert.Equal(2, (int)openedBA["unloadedArchives"]!);
            Assert.Single((JArray)openedBA["requiredKeyGuids"]!);

            var baAfterWrong = Data(await pmTools.SubmitKeys(sidBA, new() { [zeroGuid] = Convert.ToHexString(wrongKey) }, CancellationToken.None));
            Assert.Equal(0, (int)baAfterWrong["mountedArchives"]!);
            Assert.Equal(2, (int)baAfterWrong["unloadedArchives"]!);

            var baAfterB = Data(await pmTools.SubmitKeys(sidBA, new() { [zeroGuid] = Convert.ToHexString(keyB) }, CancellationToken.None));
            Assert.Equal(1, (int)baAfterB["mountedArchives"]!);
            Assert.Equal(1, (int)baAfterB["unloadedArchives"]!);
            Assert.Single((JArray)baAfterB["requiredKeyGuids"]!);
            var baReadB1 = Data(await pmTools.ReadFile(sidBA, "SyntheticGame/Config/Extra.ini", CancellationToken.None));
            Assert.Contains("PostMountB", (string)baReadB1["text"]!);

            // Submitting Key A next (without re-submitting Key B!) mounts a_default.pak and keeps b_extra.pak readable.
            var baAfterA = Data(await pmTools.SubmitKeys(sidBA, new() { [zeroGuid] = Convert.ToHexString(keyA) }, CancellationToken.None));
            Assert.Equal(2, (int)baAfterA["mountedArchives"]!);
            Assert.Equal(0, (int)baAfterA["unloadedArchives"]!);
            Assert.Empty((JArray)baAfterA["requiredKeyGuids"]!);
            Assert.Contains("PostMountA", (string)Data(await pmTools.ReadFile(sidBA, "SyntheticGame/Config/DefaultGame.ini", CancellationToken.None))["text"]!);
            Assert.Contains("PostMountB", (string)Data(await pmTools.ReadFile(sidBA, "SyntheticGame/Config/Extra.ini", CancellationToken.None))["text"]!);
            Data(await pmTools.CloseGame(sidBA, CancellationToken.None));

            // R5-P2-01 Sub-case B3: OpenGame initially supplying ONLY Key B!
            // PostMount() must unmount only a_default.pak while preserving verified b_extra.pak; later submitting Key A completes both without re-submitting B.
            var openedWithB = Data(await pmTools.OpenGame(new()
            {
                Directory = pmDir,
                Game = "GAME_UE5_8",
                AesKeys = new() { [zeroGuid] = Convert.ToHexString(keyB) }
            }, CancellationToken.None));
            var sidWithB = (string)openedWithB["sessionId"]!;
            Assert.Equal(1, (int)openedWithB["mountedArchives"]!);
            Assert.Equal(1, (int)openedWithB["unloadedArchives"]!);
            Assert.Single((JArray)openedWithB["requiredKeyGuids"]!);
            Assert.Contains("PostMountB", (string)Data(await pmTools.ReadFile(sidWithB, "SyntheticGame/Config/Extra.ini", CancellationToken.None))["text"]!);

            var withBAfterA = Data(await pmTools.SubmitKeys(sidWithB, new() { [zeroGuid] = Convert.ToHexString(keyA) }, CancellationToken.None));
            Assert.Equal(2, (int)withBAfterA["mountedArchives"]!);
            Assert.Equal(0, (int)withBAfterA["unloadedArchives"]!);
            Assert.Empty((JArray)withBAfterA["requiredKeyGuids"]!);
            Assert.Contains("PostMountA", (string)Data(await pmTools.ReadFile(sidWithB, "SyntheticGame/Config/DefaultGame.ini", CancellationToken.None))["text"]!);
            Assert.Contains("PostMountB", (string)Data(await pmTools.ReadFile(sidWithB, "SyntheticGame/Config/Extra.ini", CancellationToken.None))["text"]!);
            Data(await pmTools.CloseGame(sidWithB, CancellationToken.None));
        }
    }
}
