using System.Globalization;
using CUE4Parse.UE4.Assets.Exports.Texture;
using CUE4Parse.UE4.Objects.Core.Misc;
using CUE4Parse.UE4.Versions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace FModel.Mcp;

public sealed partial class FModelService
{
    private const string UnsupportedEngineProfileError =
        "A saved engine profile is unsupported by this parser. Select a supported profile in FModel or use fmodel_open_game with explicit options.";
    private const string UnsupportedTexturePlatformError =
        "A saved texture platform is unsupported by this parser. Select a supported profile in FModel or use fmodel_open_game with explicit options.";
    private const string MalformedSavedEntryError =
        "A saved game entry contains malformed settings fields. Re-save the directory profile in FModel.";

    private sealed record SavedGame(string Name, bool Selected, OpenGameOptions Options, string[] MappingCandidates,
        bool ExplicitMapping, bool Allowed, bool Supported = true, bool ProfileFallback = false,
        bool MappingOverflow = false, int MappingCandidateCount = 0, string? Warning = null, string? Error = null,
        bool SavedKeysValid = true)
    {
        public object Summary(string[]? inlineCandidates = null, bool candidatesOmitted = false, int? nextCandidateOffset = null, bool candidateBudgetExceeded = false) => new
        {
            name = Name, selected = Selected, directory = Options.Directory, game = Options.Game,
            texturePlatform = Options.TexturePlatform, allowed = Allowed,
            directoryExists = Allowed && IsValidAbsolutePath(Options.Directory) && !PathPolicy.HasReparsePoint(Options.Directory) && Directory.Exists(Options.Directory),
            mappingsPath = Options.MappingsPath,
            mappingCandidates = inlineCandidates ?? MappingCandidates,
            mappingCandidatesOmitted = candidatesOmitted,
            nextCandidateOffset,
            candidateBudgetExceeded,
            mappingCandidateCount = MappingCandidateCount,
            mappingOverflow = MappingOverflow,
            savedKeyCount = Options.AesKeys?.Count ?? 0,
            savedKeysValid = SavedKeysValid,
            supported = Supported, profileFallback = ProfileFallback, warning = Warning, error = Error
        };
    }

    private sealed class SavedGameSummaryState(
        SavedGame game, List<string> included, bool omitted, int? nextCandidateOffset, bool budgetExceeded, bool truncated)
    {
        public SavedGame Game { get; } = game;
        public List<string> Included { get; } = included;
        public bool Omitted { get; set; } = omitted;
        public int? NextCandidateOffset { get; set; } = nextCandidateOffset;
        public bool BudgetExceeded { get; set; } = budgetExceeded;
        public bool Truncated { get; set; } = truncated;
    }

    public object ListSavedGames(string? selector = null, int candidateOffset = 0, int candidateLimit = 200, int offset = 0, int limit = 100)
    {
        ValidatePage(candidateOffset, candidateLimit);
        ValidatePage(offset, limit);
        var allGames = ReadSavedGames();
        var filtered = string.IsNullOrWhiteSpace(selector)
            ? allGames
            : allGames.Where(g =>
                string.Equals(g.Name, selector, StringComparison.OrdinalIgnoreCase) ||
                SameDirectoryPath(g.Options.Directory, selector)).ToArray();

        var pageGames = filtered.Skip(offset).Take(limit).ToArray();
        var initialBudget = Math.Max(0, _options.MaxResponseChars - 512);
        var usedCandidateChars = 0;
        var states = new SavedGameSummaryState[pageGames.Length];
        for (var i = 0; i < pageGames.Length; i++)
        {
            var game = pageGames[i];
            if (game.MappingOverflow)
            {
                states[i] = new(game, [], omitted: true, nextCandidateOffset: null, budgetExceeded: false, truncated: false);
                continue;
            }
            if (game.MappingCandidates.Length == 0)
            {
                states[i] = new(game, [], omitted: false, nextCandidateOffset: null, budgetExceeded: false, truncated: false);
                continue;
            }

            var page = game.MappingCandidates.Skip(candidateOffset).Take(candidateLimit).ToArray();
            var included = new List<string>(page.Length);
            foreach (var candidate in page)
            {
                var est = candidate.Length + 4;
                foreach (var ch in candidate)
                    if (ch is '\\' or '"') est++;
                if (usedCandidateChars + est > initialBudget)
                    break;
                usedCandidateChars += est;
                included.Add(candidate);
            }

            var budgetExceeded = included.Count == 0 && page.Length > 0;
            var nextCandOffset = included.Count > 0 && candidateOffset + included.Count < game.MappingCandidates.Length
                ? (int?)(candidateOffset + included.Count)
                : null;
            var omitted = candidateOffset > 0 || included.Count < game.MappingCandidates.Length;
            var candTruncated = included.Count < page.Length;
            states[i] = new(game, included, omitted, nextCandOffset, budgetExceeded, candTruncated);
        }

        object BuildResponse(int activeCount, bool compactMetadata, bool compactSingleStub)
        {
            var responseTruncated = activeCount < pageGames.Length || compactMetadata || compactSingleStub;
            var nextGameOffset = offset + activeCount < filtered.Length ? (int?)(offset + activeCount) : null;
            var anyCandidatesTruncated = states.Take(activeCount).Any(s => s.Truncated);
            object[] gameSummaries;
            if (compactSingleStub && activeCount == 1)
            {
                var g = states[0].Game;
                var shortName = g.Name.Length <= 80 ? g.Name : g.Name[..80];
                gameSummaries = [new
                {
                    name = shortName,
                    selected = g.Selected,
                    allowed = g.Allowed,
                    supported = g.Supported,
                    savedKeysValid = g.SavedKeysValid,
                    mappingCandidateCount = g.MappingCandidateCount,
                    mappingOverflow = g.MappingOverflow,
                    mappingCandidatesOmitted = g.MappingOverflow || g.MappingCandidates.Length > 0,
                    summaryOmittedForBudget = true
                }];
            }
            else
            {
                gameSummaries = states.Take(activeCount)
                    .Select(s => s.Game.Summary(s.Included.ToArray(), s.Omitted, s.NextCandidateOffset, s.BudgetExceeded))
                    .ToArray();
            }

            return new
            {
                configured = _options.FModelSettingsPath is not null,
                settingsPath = compactMetadata ? null : _options.FModelSettingsPath,
                metadataOmitted = compactMetadata,
                totalGames = filtered.Length,
                offset,
                nextOffset = nextGameOffset,
                responseTruncated,
                mappingCandidatesTruncated = anyCandidatesTruncated,
                games = gameSummaries
            };
        }

        var activeCount = pageGames.Length;
        var compactMetadata = false;
        var compactSingleStub = false;
        var response = BuildResponse(activeCount, compactMetadata, compactSingleStub);
        while (ProtocolJson.Serialize(response).Length > _options.MaxResponseChars)
        {
            var trimmedCandidate = false;
            for (var i = activeCount - 1; i >= 0; i--)
            {
                if (states[i].Included.Count > 0)
                {
                    var dropCount = Math.Max(1, states[i].Included.Count / 2);
                    states[i].Included.RemoveRange(states[i].Included.Count - dropCount, dropCount);
                    states[i].Truncated = true;
                    states[i].Omitted = true;
                    if (states[i].Included.Count > 0)
                    {
                        states[i].NextCandidateOffset = candidateOffset + states[i].Included.Count < states[i].Game.MappingCandidates.Length
                            ? candidateOffset + states[i].Included.Count
                            : null;
                        states[i].BudgetExceeded = false;
                    }
                    else
                    {
                        states[i].NextCandidateOffset = null;
                        states[i].BudgetExceeded = candidateOffset < states[i].Game.MappingCandidates.Length;
                    }
                    trimmedCandidate = true;
                    break;
                }
            }
            if (trimmedCandidate)
            {
                response = BuildResponse(activeCount, compactMetadata, compactSingleStub);
                continue;
            }
            if (activeCount > 1)
            {
                activeCount = Math.Max(1, activeCount / 2);
                response = BuildResponse(activeCount, compactMetadata, compactSingleStub);
                continue;
            }
            if (!compactMetadata)
            {
                compactMetadata = true;
                response = BuildResponse(activeCount, compactMetadata, compactSingleStub);
                continue;
            }
            if (activeCount == 1 && !compactSingleStub)
            {
                compactSingleStub = true;
                response = BuildResponse(activeCount, compactMetadata, compactSingleStub);
                continue;
            }
            break;
        }
        return response;
    }

    public async Task<object> OpenSavedGame(string selector, string? mappingsPath, bool readScriptData, CancellationToken ct)
    {
        var games = ReadSavedGames();
        var matches = games.Where(g => string.IsNullOrWhiteSpace(selector) ? g.Selected :
            string.Equals(g.Name, selector, StringComparison.OrdinalIgnoreCase) ||
            SameDirectoryPath(g.Options.Directory, selector)).ToArray();
        if (matches.Length != 1)
            throw new InvalidOperationException("Select exactly one saved game by name or directory using fmodel_list_saved_games. An empty selector uses FModel's last saved selection.");
        var saved = matches[0];
        if (!saved.Supported)
            throw new ArgumentException(saved.Error ?? "A saved game entry is unsupported by this parser. Select a supported profile in FModel or use fmodel_open_game with explicit options.");
        if (!saved.SavedKeysValid)
            throw new ArgumentException("Saved AES keys for this game contain an invalid GUID or 64-hex-digit key format. Update the keys in FModel or use fmodel_open_game with explicit keys.");
        var request = saved.Options;
        // A settings file cannot grant filesystem access. The installer/user must configure roots separately.
        _paths.Input(request.Directory, true);
        if (mappingsPath is not null) request.MappingsPath = mappingsPath;
        else if (!saved.ExplicitMapping && saved.MappingOverflow)
            throw new InvalidOperationException("Too many cached mapping candidates match this game. Pass mappingsPath explicitly or configure a mapping override in FModel.");
        else if (!saved.ExplicitMapping && saved.MappingCandidates.Length > 1)
            throw new InvalidOperationException("Several cached mappings match this game. Choose the correct build from mappingCandidates and pass mappingsPath; the server will not guess.");
        request.ReadScriptData = readScriptData;
        return await OpenGameInternal(request, saved.ProfileFallback, saved.Warning, ct);
    }

    private SavedGame[] ReadSavedGames()
    {
        if (_options.FModelSettingsPath is null) return [];
        var settingsPath = _options.FModelSettingsPath;
        PathPolicy.RejectLinks(settingsPath);
        if (!System.IO.File.Exists(settingsPath)) throw new FileNotFoundException("Configured FModel settings file was not found.");
        const int maxSettingsBytes = 16 * 1024 * 1024;
        JObject settings;
        try
        {
            if (new FileInfo(settingsPath).Length > maxSettingsBytes) throw new ArgumentException("FModel settings exceed the 16 MiB limit.");
            var json = System.IO.File.ReadAllText(settingsPath);
            if (json.Length > maxSettingsBytes) throw new ArgumentException("FModel settings exceed the size limit.");
            settings = JObject.Parse(json);
        }
        catch (JsonException) { throw new ArgumentException("FModel settings contain invalid JSON. Save the settings in FModel and retry."); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException("Unable to read the configured FModel settings file.");
        }
        var current = settings["GameDirectory"]?.Type == JTokenType.String ? (string?)settings["GameDirectory"] : null;
        var output = settings["OutputDirectory"]?.Type == JTokenType.String ? (string?)settings["OutputDirectory"] : null;
        var cache = IsValidAbsolutePath(output) ? Path.Combine(output!, ".data", "mappings") : null;
        var directories = settings["PerDirectory"] as JObject;
        if (directories is null) return [];
        if (directories.Count > 100) throw new ArgumentException("FModel has more than 100 saved directories; narrow the settings file.");
        string[]? cachedMappingFiles = null;
        var cacheLoaded = false;
        string[] GetCachedMappingFiles()
        {
            if (cacheLoaded) return cachedMappingFiles ?? [];
            if (cache is not null && _options.InputRoots.Any(root => PathPolicy.IsWithin(root, cache)))
            {
                PathPolicy.RejectLinks(cache);
                if (Directory.Exists(cache))
                {
                    try
                    {
                        cachedMappingFiles = Directory.EnumerateFiles(cache)
                            .Where(path => path.EndsWith(".usmap", StringComparison.OrdinalIgnoreCase) ||
                                path.EndsWith(".jmap", StringComparison.OrdinalIgnoreCase) ||
                                path.EndsWith(".jmap.gz", StringComparison.OrdinalIgnoreCase))
                            .Order(StringComparer.OrdinalIgnoreCase).ToArray();
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        throw new IOException("Unable to enumerate the configured FModel mapping cache directory.");
                    }
                }
            }
            cacheLoaded = true;
            return cachedMappingFiles ?? [];
        }
        return directories.Properties().Select(entry => ParseSavedDirectoryEntry(entry, current, GetCachedMappingFiles)).ToArray();
    }

    private SavedGame ParseSavedDirectoryEntry(JProperty entry, string? current, Func<string[]> getCachedMappingFiles)
    {
        if (entry.Value is not JObject value)
        {
            var fallbackDir = entry.Name;
            var fallbackName = string.IsNullOrWhiteSpace(fallbackDir) ? "(invalid)" : fallbackDir;
            var fallbackSelected = SameDirectoryPath(current, fallbackDir);
            return new SavedGame(fallbackName, fallbackSelected, new() { Directory = fallbackDir, Game = string.Empty, TexturePlatform = string.Empty },
                [], false, false, Supported: false, Error: "A saved game entry in FModel settings is malformed. Re-save the directory profile in FModel.",
                SavedKeysValid: false);
        }

        var directory = (value["GameDirectory"]?.Type == JTokenType.String ? (string?)value["GameDirectory"] : null) ?? entry.Name;
        var rawGameName = value["GameName"]?.Type == JTokenType.String ? (string?)value["GameName"] : null;
        var name = !string.IsNullOrWhiteSpace(rawGameName) ? rawGameName! : (string.IsNullOrWhiteSpace(directory) ? "(invalid)" : directory);
        var selected = SameDirectoryPath(current, directory);

        if (!IsValidAbsolutePath(directory))
        {
            return new SavedGame(name, selected, new() { Directory = directory, Game = string.Empty, TexturePlatform = string.Empty },
                [], false, false, Supported: false, Error: "A saved game directory is not absolute. Update it in FModel.",
                SavedKeysValid: false);
        }

        var allowed = _options.InputRoots.Any(root => PathPolicy.IsWithin(root, directory)) && !PathPolicy.HasReparsePoint(directory);
        var engineResolved = TryResolveSavedEngineProfile(value["UeVersion"], out var game, out var profileFallback, out var engineWarning, out var engineError);
        var platformResolved = TryResolveSavedTexturePlatform(value["TexturePlatform"], out var platform, out var platformError);

        var explicitMapping = false;
        string? mappingPath = null;
        var keys = new Dictionary<string, string>();
        var savedKeysValid = true;
        var customVersions = new Dictionary<string, int>();
        Dictionary<string, bool>? versionOptions = null;
        Dictionary<string, KeyValuePair<string, string>>? mapStructTypes = null;
        var endpointsParsed = false;
        var keysParsed = false;
        try
        {
            ParseSavedEndpoints(value["Endpoints"], out explicitMapping, out mappingPath);
            endpointsParsed = true;
            ParseSavedAesKeys(value["AesKeys"], keys, out savedKeysValid);
            keysParsed = true;
            ParseSavedVersioning(value["Versioning"], customVersions, out versionOptions, out mapStructTypes);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidCastException or OverflowException or ArgumentException)
        {
            var effectiveKeysValid = keysParsed && savedKeysValid;
            var effectiveAllowed = allowed && endpointsParsed &&
                (mappingPath is null || (_options.InputRoots.Any(root => PathPolicy.IsWithin(root, mappingPath)) && !PathPolicy.HasReparsePoint(mappingPath)));
            return new SavedGame(name, selected, new() { Directory = directory, Game = game, TexturePlatform = platform },
                [], false, effectiveAllowed, Supported: false, ProfileFallback: profileFallback, Warning: engineWarning, Error: MalformedSavedEntryError,
                SavedKeysValid: effectiveKeysValid);
        }

        string[] candidates = [];
        var mappingOverflow = false;
        var mappingCandidateCount = 0;
        string? overflowWarning = null;
        if (!explicitMapping)
        {
            // Cache link rejection must propagate as a security failure rather than being swallowed as a malformed entry.
            var matching = getCachedMappingFiles()
                .Where(path => Path.GetFileName(path).Contains(name, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            mappingCandidateCount = matching.Length;
            if (matching.Length > 200)
            {
                mappingOverflow = true;
                overflowWarning = $"Matched {matching.Length} cached mapping candidates (exceeding the 200-candidate inline discovery cap). Pass mappingsPath explicitly or configure a mapping override in FModel.";
            }
            else
            {
                candidates = matching;
                if (candidates.Length == 1) mappingPath = candidates[0];
            }
        }

        var supported = engineResolved && platformResolved;
        var keyFormatWarning = savedKeysValid ? null : "One or more saved AES keys have an invalid GUID or 64-hex-digit key format.";
        var warningParts = new[] { engineWarning, overflowWarning, keyFormatWarning }.Where(w => !string.IsNullOrWhiteSpace(w)).ToArray();
        var warning = warningParts.Length > 0 ? string.Join(" ", warningParts) : null;
        var error = engineError ?? platformError;
        return new SavedGame(name, selected, new()
        {
            Directory = directory, Game = game, TexturePlatform = platform, MappingsPath = mappingPath,
            AesKeys = keys, CustomVersions = customVersions,
            VersionOptions = versionOptions, MapStructTypes = mapStructTypes
        }, candidates, explicitMapping, allowed, supported, profileFallback, mappingOverflow, mappingCandidateCount, warning, error, savedKeysValid);
    }

    private static void ParseSavedEndpoints(JToken? endpointsToken, out bool explicitMapping, out string? mappingPath)
    {
        explicitMapping = false;
        mappingPath = null;
        if (endpointsToken is null || endpointsToken.Type == JTokenType.Null) return;
        if (endpointsToken is not JArray endpointsArray)
            throw new JsonException("Invalid Endpoints array.");

        var endpoint = endpointsArray.ElementAtOrDefault(1);
        if (endpoint is null || endpoint.Type == JTokenType.Null) return;
        if (endpoint is not JObject endpointObj)
            throw new JsonException("Invalid mapping endpoint object.");

        var overwriteToken = endpointObj["Overwrite"];
        if (overwriteToken is not null && overwriteToken.Type != JTokenType.Null)
        {
            if (overwriteToken.Type != JTokenType.Boolean)
                throw new JsonException("Invalid mapping Overwrite flag.");
            explicitMapping = (bool)overwriteToken;
        }

        var filePathToken = endpointObj["FilePath"];
        if (filePathToken is not null && filePathToken.Type != JTokenType.Null && filePathToken.Type != JTokenType.String)
            throw new JsonException("Invalid mapping FilePath token.");

        if (explicitMapping)
        {
            var rawPath = filePathToken?.Type == JTokenType.String ? (string?)filePathToken : null;
            if (!IsValidAbsolutePath(rawPath))
                throw new JsonException("Mapping override requires a valid absolute FilePath.");
            mappingPath = rawPath;
        }
    }

    internal static bool TryNormalizeAesKeyHex(string? raw, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var trimmed = raw.Trim();
        if (trimmed.Length == 66 && trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            var digits = trimmed.AsSpan(2);
            foreach (var ch in digits)
                if (!char.IsAsciiHexDigit(ch)) return false;
            normalized = "0x" + trimmed[2..];
            return true;
        }
        if (trimmed.Length == 64)
        {
            foreach (var ch in trimmed)
                if (!char.IsAsciiHexDigit(ch)) return false;
            normalized = trimmed;
            return true;
        }
        return false;
    }

    private static void ParseSavedAesKeys(JToken? aesToken, Dictionary<string, string> keys, out bool savedKeysValid)
    {
        savedKeysValid = true;
        if (aesToken is null || aesToken.Type == JTokenType.Null) return;
        if (aesToken is not JObject aesKeys)
            throw new JsonException("Invalid AesKeys object.");

        var mainKeyToken = aesKeys["MainKey"] ?? aesKeys["mainKey"];
        if (mainKeyToken is not null && mainKeyToken.Type != JTokenType.Null)
        {
            if (mainKeyToken.Type != JTokenType.String)
                throw new JsonException("Invalid MainKey token.");
            var mainKey = (string?)mainKeyToken;
            if (!string.IsNullOrWhiteSpace(mainKey))
            {
                if (TryNormalizeAesKeyHex(mainKey, out var normMain))
                    keys[new string('0', 32)] = normMain;
                else
                {
                    savedKeysValid = false;
                    keys[new string('0', 32)] = mainKey;
                }
            }
        }

        var dynamicKeysToken = aesKeys["DynamicKeys"] ?? aesKeys["dynamicKeys"];
        if (dynamicKeysToken is null || dynamicKeysToken.Type == JTokenType.Null) return;
        if (dynamicKeysToken is not JArray dynamicArray)
            throw new JsonException("Invalid DynamicKeys array.");

        foreach (var key in dynamicArray)
        {
            if (key is not JObject keyObj) throw new JsonException("Invalid dynamic key entry.");
            var guidToken = keyObj["Guid"] ?? keyObj["guid"];
            var hexToken = keyObj["Key"] ?? keyObj["key"];
            if (guidToken?.Type != JTokenType.String || hexToken?.Type != JTokenType.String)
                throw new JsonException("Dynamic key entry must contain string Guid and Key fields.");
            var guid = (string?)guidToken;
            var hex = (string?)hexToken;
            if (string.IsNullOrWhiteSpace(guid) || string.IsNullOrWhiteSpace(hex))
                throw new JsonException("Dynamic key entry must contain non-empty Guid and Key values.");
            if (TryReadSavedFGuid(guidToken, out var parsedGuid) && TryNormalizeAesKeyHex(hex, out var normHex))
            {
                keys[parsedGuid.ToString()] = normHex;
            }
            else
            {
                savedKeysValid = false;
                keys[guid!] = hex!;
            }
        }
    }

    private static void ParseSavedVersioning(
        JToken? versioningToken,
        Dictionary<string, int> customVersions,
        out Dictionary<string, bool>? versionOptions,
        out Dictionary<string, KeyValuePair<string, string>>? mapStructTypes)
    {
        versionOptions = null;
        mapStructTypes = null;
        if (versioningToken is null || versioningToken.Type == JTokenType.Null) return;
        if (versioningToken is not JObject versioningObj)
            throw new JsonException("Invalid Versioning object.");

        var customToken = versioningObj["CustomVersions"];
        if (customToken is not null && customToken.Type != JTokenType.Null)
        {
            if (customToken is not JArray customArray)
                throw new JsonException("Invalid CustomVersions token.");
            foreach (var version in customArray)
            {
                if (version is not JObject versionObj) throw new JsonException("Invalid CustomVersions entry.");
                if (!TryReadSavedFGuid(versionObj["Key"], out var guid))
                    throw new JsonException("Invalid CustomVersions Key.");
                if (!TryReadStrictInt32(versionObj["Version"], out var ver))
                    throw new JsonException("Invalid CustomVersions Version.");
                customVersions[guid.ToString()] = ver;
            }
        }

        var optionsToken = versioningObj["Options"];
        if (optionsToken is not null && optionsToken.Type != JTokenType.Null)
        {
            if (optionsToken is not JObject optionsObj)
                throw new JsonException("Invalid Versioning.Options object.");
            var parsedOptions = new Dictionary<string, bool>(optionsObj.Count, StringComparer.Ordinal);
            foreach (var prop in optionsObj.Properties())
            {
                if (prop.Value.Type != JTokenType.Boolean)
                    throw new JsonException("Invalid Versioning.Options value.");
                parsedOptions[prop.Name] = (bool)prop.Value;
            }
            versionOptions = parsedOptions;
        }

        var mapToken = versioningObj["MapStructTypes"];
        if (mapToken is not null && mapToken.Type != JTokenType.Null)
        {
            if (mapToken is not JObject mapObj)
                throw new JsonException("Invalid Versioning.MapStructTypes object.");
            var parsedMaps = new Dictionary<string, KeyValuePair<string, string>>(mapObj.Count, StringComparer.Ordinal);
            foreach (var prop in mapObj.Properties())
            {
                if (prop.Value is not JObject pairObj)
                    throw new JsonException("Invalid Versioning.MapStructTypes entry.");
                var keyProp = pairObj.Property("Key", StringComparison.OrdinalIgnoreCase);
                var valueProp = pairObj.Property("Value", StringComparison.OrdinalIgnoreCase);
                if (keyProp is null && valueProp is null)
                    throw new JsonException("Invalid Versioning.MapStructTypes key/value pair.");
                if (keyProp is not null && keyProp.Value.Type is not (JTokenType.String or JTokenType.Null))
                    throw new JsonException("Invalid Versioning.MapStructTypes Key token.");
                if (valueProp is not null && valueProp.Value.Type is not (JTokenType.String or JTokenType.Null))
                    throw new JsonException("Invalid Versioning.MapStructTypes Value token.");
                var mappedKey = keyProp?.Value.Type == JTokenType.String ? (string?)keyProp.Value : null;
                var mappedValue = valueProp?.Value.Type == JTokenType.String ? (string?)valueProp.Value : null;
                if (string.IsNullOrEmpty(mappedKey) && string.IsNullOrEmpty(mappedValue))
                    throw new JsonException("Invalid Versioning.MapStructTypes empty key/value pair.");
                parsedMaps[prop.Name] = new KeyValuePair<string, string>(mappedKey!, mappedValue!);
            }
            mapStructTypes = parsedMaps;
        }
    }

    private static bool TryReadStrictInt32(JToken? token, out int value)
    {
        value = 0;
        if (token is null || token.Type != JTokenType.Integer) return false;
        try
        {
            var raw = token.Value<long>();
            if (raw is < int.MinValue or > int.MaxValue) return false;
            value = (int)raw;
            return true;
        }
        catch (Exception ex) when (ex is OverflowException or FormatException or InvalidCastException)
        {
            return false;
        }
    }

    private static bool TryReadSavedFGuid(JToken? token, out FGuid guid)
    {
        guid = default;
        if (token is null || token.Type == JTokenType.Null) return false;

        if (token.Type == JTokenType.String)
        {
            var raw = ((string?)token)?.Trim();
            if (string.IsNullOrEmpty(raw)) return false;
            if (Guid.TryParse(raw, out var systemGuid))
            {
                guid = (FGuid)systemGuid;
                return true;
            }

            if (raw.Length == 32 && raw.All(char.IsAsciiHexDigit))
            {
                guid = new FGuid(raw);
                return true;
            }
            if (raw.Length == 35 && raw[8] == '-' && raw[17] == '-' && raw[26] == '-')
            {
                var hex = string.Concat(raw.AsSpan(0, 8), raw.AsSpan(9, 8), raw.AsSpan(18, 8), raw.AsSpan(27, 8));
                if (hex.All(char.IsAsciiHexDigit))
                {
                    guid = new FGuid(hex);
                    return true;
                }
            }
            return false;
        }

        if (token is JObject obj)
        {
            var aTok = obj.Property("A", StringComparison.OrdinalIgnoreCase)?.Value;
            var bTok = obj.Property("B", StringComparison.OrdinalIgnoreCase)?.Value;
            var cTok = obj.Property("C", StringComparison.OrdinalIgnoreCase)?.Value;
            var dTok = obj.Property("D", StringComparison.OrdinalIgnoreCase)?.Value;
            if (TryReadStrictUInt32(aTok, out var a) &&
                TryReadStrictUInt32(bTok, out var b) &&
                TryReadStrictUInt32(cTok, out var c) &&
                TryReadStrictUInt32(dTok, out var d))
            {
                guid = new FGuid(a, b, c, d);
                return true;
            }
        }

        return false;
    }

    private static bool TryReadStrictUInt32(JToken? token, out uint value)
    {
        value = 0;
        if (token is null || token.Type != JTokenType.Integer) return false;
        try
        {
            var raw = token.Value<long>();
            if (raw is < 0 or > uint.MaxValue) return false;
            value = (uint)raw;
            return true;
        }
        catch (Exception ex) when (ex is OverflowException or FormatException or InvalidCastException)
        {
            return false;
        }
    }

    internal static bool IsValidAbsolutePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0') || !Path.IsPathFullyQualified(path)) return false;
        try { _ = Path.GetFullPath(path); return true; }
        catch { return false; }
    }

    internal static bool SameDirectoryPath(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (IsValidAbsolutePath(a) && IsValidAbsolutePath(b))
            return string.Equals(NormalizeDirectoryForCompare(a!), NormalizeDirectoryForCompare(b!), comparison);
        return string.Equals(a.TrimEnd('/', '\\'), b.TrimEnd('/', '\\'), comparison);
    }

    private static string NormalizeDirectoryForCompare(string path)
    {
        var full = Path.GetFullPath(path);
        var trimmed = Path.TrimEndingDirectorySeparator(full);
        return trimmed.Length > 0 ? trimmed : full;
    }

    private static bool TryParseExactEnumName<T>(string? text, out T value) where T : struct, Enum
    {
        value = default;
        if (string.IsNullOrEmpty(text)) return false;
        var exact = Enum.GetNames<T>().FirstOrDefault(n => n.Equals(text, StringComparison.OrdinalIgnoreCase));
        if (exact is null) return false;
        value = Enum.Parse<T>(exact, false);
        return true;
    }

    private static bool TryResolveSavedEngineProfile(JToken? token, out string game, out bool profileFallback, out string? warning, out string? error)
    {
        game = string.Empty;
        profileFallback = false;
        warning = null;
        error = null;

        if (token is null || token.Type == JTokenType.Null)
        {
            error = UnsupportedEngineProfileError;
            return false;
        }

        if (TryReadSavedUInt32(token, out var rawUint, out var isNumericToken))
        {
            if (rawUint > 0x0FFFFFFFu)
                rawUint = (((rawUint >> 28) + 3u) << 24) | (((rawUint >> 4) & 0xFFu) << 16) | (rawUint & 0xFu);

            var candidate = (EGame)rawUint;
            if (Enum.IsDefined(candidate))
            {
                game = FormatCanonicalGameName(candidate);
                return true;
            }

            if (rawUint >= (uint)GameUtils.GameUe3Base && (rawUint & 0xFFFFu) != 0u)
            {
                var baseGame = (EGame)(rawUint & ~0xFFFFu);
                if (Enum.IsDefined(baseGame))
                {
                    game = FormatCanonicalGameName(baseGame);
                    profileFallback = true;
                    warning = $"Saved engine profile 0x{rawUint:X8} is not recognized by this parser; falling back to base profile {game}.";
                    return true;
                }
            }

            error = UnsupportedEngineProfileError;
            return false;
        }

        if (!isNumericToken && token.Type == JTokenType.String)
        {
            var text = ((string?)token)?.Trim();
            if (TryParseExactEnumName<EGame>(text, out var named) && Enum.IsDefined(named))
            {
                game = FormatCanonicalGameName(named);
                return true;
            }
        }

        error = UnsupportedEngineProfileError;
        return false;
    }

    private static bool TryReadSavedUInt32(JToken token, out uint value, out bool isNumericToken)
    {
        value = 0;
        isNumericToken = false;
        if (token.Type == JTokenType.Integer)
        {
            isNumericToken = true;
            try
            {
                var raw = token.Value<long>();
                if (raw is < 0 or > uint.MaxValue) return false;
                value = (uint)raw;
                return true;
            }
            catch (Exception ex) when (ex is OverflowException or FormatException or InvalidCastException)
            {
                return false;
            }
        }

        if (token.Type == JTokenType.String)
        {
            var text = ((string?)token)?.Trim();
            if (string.IsNullOrEmpty(text)) return false;
            if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                isNumericToken = true;
                return uint.TryParse(text.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value);
            }
            if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            {
                isNumericToken = true;
                if (parsed is < 0 or > uint.MaxValue) return false;
                value = (uint)parsed;
                return true;
            }
        }

        return false;
    }

    private static string FormatCanonicalGameName(EGame value)
    {
        var raw = (uint)value;
        if ((raw & 0xFFFFu) == 0u)
        {
            var preferred = $"GAME_UE{(raw >> 24) & 0xFFu}_{(raw >> 16) & 0xFFu}";
            if (Enum.TryParse<EGame>(preferred, false, out var canonical) && canonical == value)
                return preferred;
        }
        return value.ToString();
    }

    private static bool TryResolveSavedTexturePlatform(JToken? token, out string platform, out string? error)
    {
        error = null;
        if (token is null || token.Type == JTokenType.Null ||
            (token.Type == JTokenType.String && string.IsNullOrWhiteSpace((string?)token)))
        {
            platform = ETexturePlatform.DesktopMobile.ToString();
            return true;
        }

        if (token.Type == JTokenType.Integer)
        {
            if (TryReadStrictInt32(token, out var raw) && Enum.IsDefined((ETexturePlatform)raw))
            {
                platform = ((ETexturePlatform)raw).ToString();
                return true;
            }
        }
        else if (token.Type == JTokenType.String)
        {
            var text = ((string?)token)?.Trim();
            if (!string.IsNullOrEmpty(text))
            {
                if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numeric))
                {
                    if (Enum.IsDefined((ETexturePlatform)numeric))
                    {
                        platform = ((ETexturePlatform)numeric).ToString();
                        return true;
                    }
                }
                else if (TryParseExactEnumName<ETexturePlatform>(text, out var parsed) && Enum.IsDefined(parsed))
                {
                    platform = parsed.ToString();
                    return true;
                }
            }
        }

        platform = string.Empty;
        error = UnsupportedTexturePlatformError;
        return false;
    }
}
