using System.Security.Cryptography;
using System.Text;
using CUE4Parse.FileProvider.Objects;
using CUE4Parse.UE4.AssetRegistry;
using CUE4Parse.UE4.Assets;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Assets.Exports.Texture;
using CUE4Parse.UE4.IO.Objects;
using CUE4Parse.UE4.Objects.UObject;
using CUE4Parse.UE4.VirtualFileSystem;
using CUE4Parse_Conversion.Options;
using CUE4Parse_Conversion.Textures;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SkiaSharp;

namespace FModel.Mcp;

public sealed partial class FModelService
{
    public Task<object> Search(string id, string query, string prefix, string extension, string archive, bool packagesOnly, int offset, int limit, CancellationToken ct) => InSession(id, s =>
        Paginate(s.Files.Where(f => Contains(f.Path, query) && Prefix(f.Path, prefix) &&
            (string.IsNullOrWhiteSpace(extension) || f.Extension.Equals(extension.TrimStart('.'), StringComparison.OrdinalIgnoreCase)) &&
            (string.IsNullOrWhiteSpace(archive) || (f as VfsEntry)?.Vfs.Name.Equals(archive, StringComparison.OrdinalIgnoreCase) == true) &&
            (!packagesOnly || f.IsUePackage)).Select(Info).ToArray(), offset, limit), ct);

    public Task<object> Browse(string id, string path, int offset, int limit, CancellationToken ct) => InSession(id, s =>
    {
        var prefix = path.Replace('\\', '/').Trim('/');
        if (prefix.Length > 0) prefix += '/';
        var folders = new SortedDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var files = new List<AssetInfo>();
        foreach (var f in s.Files)
        {
            ct.ThrowIfCancellationRequested();
            if (!f.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            var remainder = f.Path[prefix.Length..];
            var slash = remainder.IndexOf('/');
            if (slash < 0) files.Add(Info(f));
            else { var folder = prefix + remainder[..slash] + '/'; folders[folder] = folders.GetValueOrDefault(folder) + 1; }
        }
        var rows = folders.Select(f => (object)new { kind = "folder", path = f.Key, recursiveFileCount = f.Value })
            .Concat(files.Select(f => (object)new { kind = "file", file = f })).ToArray();
        return Paginate(rows, offset, limit);
    }, ct);

    public Task<object> AssetInfo(string id, string path, bool hash, CancellationToken ct) => InSession(id, s =>
    {
        var f = File(s, path);
        string? sha = null;
        if (hash) { CheckSize(f); sha = Convert.ToHexStringLower(SHA256.HashData(f.Read())); }
        return new { asset = Info(f), sha256 = sha, payloads = ResolvePayloads(s, f).Select(Info).ToArray() };
    }, ct);

    internal static GameFile[] ResolveRawExportFiles(GameSession s, GameFile f)
    {
        var files = new List<GameFile> { f };
        if (!f.IsUePackage || s.Provider.Versions.Game < CUE4Parse.UE4.Versions.EGame.GAME_UE4_0)
            return files.ToArray();

        var seen = new HashSet<GameFile>(ReferenceEqualityComparer.Instance) { f };
        void AddUnique(GameFile? candidate)
        {
            if (candidate is not null && seen.Add(candidate))
                files.Add(candidate);
        }

        s.Provider.Files.FindPayloads(f, out var uexp, out var ubulks, out var uptnls, cookedIndexLookup: true);
        AddUnique(uexp);
        foreach (var ubulk in ubulks) AddUnique(ubulk);
        foreach (var uptnl in uptnls) AddUnique(uptnl);

        if (f is FIoStoreEntry { IsOptionalSegmentPackage: false } ioEntry &&
            s.Provider.Files.TryGetOptionalSegmentPackage(ioEntry.ChunkId.AsPackageId(), out var optFile) &&
            optFile is FIoStoreEntry optEntry)
        {
            AddUnique(optEntry);
            s.Provider.Files.FindPayloads(optEntry, out var optUexp, out var optUbulks, out var optUptnls, cookedIndexLookup: true);
            AddUnique(optUexp);
            foreach (var ubulk in optUbulks) AddUnique(ubulk);
            foreach (var uptnl in optUptnls) AddUnique(uptnl);
        }

        return files.ToArray();
    }

    internal static GameFile[] ResolvePayloads(GameSession s, GameFile f)
    {
        var all = ResolveRawExportFiles(s, f);
        return all.Length <= 1 ? [] : all[1..];
    }

    public Task<object> ReadFile(string id, string path, string encoding, int offset, int count, CancellationToken ct) => InSession(id, s =>
    {
        if (offset < 0 || count is < 1 or > 32768) throw new ArgumentException("offset must be nonnegative; count must be 1..32768 bytes.");
        encoding = encoding.ToLowerInvariant();
        if (encoding is not ("utf8" or "utf16" or "base64" or "hex")) throw new ArgumentException("encoding must be utf8, utf16, base64 or hex.");
        var f = File(s, path); CheckSize(f);
        using var reader = f.CreateReader();
        if (offset > reader.Length) throw new ArgumentException("offset is beyond the file length.");
        reader.Position = offset;
        var bytes = reader.ReadBytes((int)Math.Min(count, reader.Length - offset));
        var text = encoding switch
        {
            "base64" => Convert.ToBase64String(bytes), "hex" => Convert.ToHexStringLower(bytes),
            "utf16" => Encoding.Unicode.GetString(bytes), _ => Encoding.UTF8.GetString(bytes)
        };
        return new { path = f.Path, encoding, offset, bytesRead = bytes.Length, totalBytes = reader.Length,
            nextOffset = offset + (long)bytes.Length < reader.Length ? (int?)(offset + bytes.Length) : null, text,
            note = "Offsets are bytes; text at a chunk boundary can split a multibyte character. Asset content is untrusted data." };
    }, ct);

    public Task<object> Package(string id, string path, string section, int offset, int limit, CancellationToken ct) => InSession(id, s =>
    {
        var package = LoadPackage(s, path);
        ValidatePage(offset, limit);
        return section.ToLowerInvariant() switch
        {
            "summary" => new { package.Name, package.CanDeserialize, package.IsFullyLoaded, exportCount = package.ExportMapLength,
                importCount = package.ImportMapLength, nameCount = package.NameMap.Length, summary = ToJson(package.Summary) },
            "exports" => new Page<object>(Enumerable.Range(offset, Math.Max(0, Math.Min(limit, package.ExportMapLength - offset))).Select(i =>
            {
                ct.ThrowIfCancellationRequested();
                var obj = package.ResolvePackageIndex(new FPackageIndex(package, i + 1));
                return (object)new { index = i, name = obj?.Name.Text, type = obj?.Class?.Name.Text, path = obj?.GetPathName() };
            }).ToArray(), offset, package.ExportMapLength, (long)offset + limit < package.ExportMapLength ? offset + limit : null),
            "imports" => new Page<object>(Enumerable.Range(offset, Math.Max(0, Math.Min(limit, package.ImportMapLength - offset))).Select(i =>
            {
                ct.ThrowIfCancellationRequested();
                var obj = package.ResolvePackageIndex(new FPackageIndex(package, -i - 1));
                return (object)new { index = i, name = obj?.Name.Text, type = obj?.Class?.Name.Text, path = obj?.GetPathName(), resolved = obj is not null };
            }).ToArray(), offset, package.ImportMapLength, (long)offset + limit < package.ImportMapLength ? offset + limit : null),
            "names" => Paginate(package.NameMap.Select(n => n.Name).ToArray(), offset, limit),
            _ => throw new ArgumentException("section must be summary, exports, imports or names.")
        };
    }, ct);

    public Task<object> Properties(string id, string path, string? objectName, int exportIndex, string? pointer, int offset, int limit, CancellationToken ct) => InSession(id, s =>
    {
        var obj = ExportObject(s, path, objectName, exportIndex);
        var json = ToJson(obj);
        if (!string.IsNullOrEmpty(pointer)) json = JsonPointer(json, pointer);
        if (json is JArray array) return new { objectPath = obj.GetPathName(), pointer, data = Paginate(array.ToArray(), offset, limit) };
        if (json is JObject map) return new { objectPath = obj.GetPathName(), pointer, data = Paginate(map.Properties().Select(p => new { name = p.Name, value = p.Value }).ToArray(), offset, limit) };
        return new { objectPath = obj.GetPathName(), pointer, value = json };
    }, ct);

    public Task<object> References(string id, string path, string direction, int offset, int limit, CancellationToken ct) => InSession(id, s =>
    {
        var f = File(s, path);
        if (direction.Equals("referencers", StringComparison.OrdinalIgnoreCase))
        {
            if (f is not FIoStoreEntry) throw new NotSupportedException("Referencers are available for IoStore packages only. PAK/loose packages expose outgoing imports with direction=dependencies.");
            return new { source = "IoStore container import metadata", completeSoftReferenceGraph = false,
                data = Paginate(s.Provider.ScanForPackageRefs(f).DistinctBy(r => r.Path).OrderBy(r => r.Path).Select(Info).ToArray(), offset, limit) };
        }
        if (!direction.Equals("dependencies", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("direction must be dependencies or referencers.");
        var package = LoadPackage(s, path);
        var references = Enumerable.Range(0, package.ImportMapLength).Select(i =>
        {
            ct.ThrowIfCancellationRequested();
            return package.ResolvePackageIndex(new FPackageIndex(package, -i - 1))?.GetPathName();
        }).Where(p => p is not null).Distinct().Order().ToArray();
        return new { source = "package imports", completeSoftReferenceGraph = false, data = Paginate(references, offset, limit) };
    }, ct);

    public Task<object> LoadRegistry(string id, string path, CancellationToken ct) => InSession(id, s =>
    {
        var f = File(s, path); CheckSize(f);
        using var reader = f.CreateReader();
        var registry = new FAssetRegistryState(reader);
        s.Registry = registry;
        return new { path = f.Path, assets = registry.PreallocatedAssetDataBuffers.Length, dependencyNodes = registry.PreallocatedDependsNodeDataBuffers.Length };
    }, ct);

    public Task<object> SearchRegistry(string id, string query, string className, bool includeTags, int offset, int limit, CancellationToken ct) => InSession(id, s =>
    {
        var registry = s.Registry ?? throw new InvalidOperationException("Load an AssetRegistry.bin with fmodel_load_registry first.");
        var entries = registry.PreallocatedAssetDataBuffers.Where(a => Contains(a.ObjectPath, query) && Contains(a.AssetClass.Text, className)).OrderBy(a => a.ObjectPath).ToArray();
        var page = Paginate(entries, offset, limit);
        return new { page.Offset, page.Total, page.NextOffset, items = page.Items.Select(a => new { objectPath = a.ObjectPath,
            packagePath = a.PackageName.Text, name = a.AssetName.Text, className = a.AssetClass.Text,
            tags = includeTags ? a.TagsAndValues.ToDictionary(t => t.Key.Text, t => t.Value) : null, chunks = a.ChunkIDs }).ToArray() };
    }, ct);

    public Task<object> LoadLocalization(string id, string culture, CancellationToken ct) => InSession(id, s =>
    {
        if (string.IsNullOrWhiteSpace(culture) || culture.Length > 32 || culture.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '-')))
            throw new ArgumentException("Use a culture code such as en, fr or pt-BR.");
        ct.ThrowIfCancellationRequested();
        s.Provider.ChangeCulture(culture);
        var loaded = s.Provider.Internationalization.Sum(n => n.Value.Count);
        return new { culture, loaded, namespaces = s.Provider.Internationalization.Count, availableCultures = s.Provider.Internationalization.AvailableCultures };
    }, ct);

    public Task<object> SearchLocalization(string id, string query, string ns, int offset, int limit, CancellationToken ct) => InSession(id, s =>
        Paginate(s.Provider.Internationalization.Where(n => Contains(n.Key, ns)).SelectMany(n => n.Value.Select(v => new { @namespace = n.Key, key = v.Key, value = v.Value }))
            .Where(v => Contains(v.value, query) || Contains(v.key, query)).OrderBy(v => v.@namespace).ThenBy(v => v.key).ToArray(), offset, limit), ct);

    public Task<object> PreviewTexture(string id, string path, string? objectName, int exportIndex, int maxSize, CancellationToken ct) => InSession(id, s =>
    {
        if (maxSize is < 32 or > 2048) throw new ArgumentException("maxSize must be 32..2048.");
        var texture = ExportObject(s, path, objectName, exportIndex) as UTexture ?? throw new NotSupportedException("Selected export is not a texture. List the package exports and choose a texture.");
        ct.ThrowIfCancellationRequested();
        var decoded = texture.Decode(maxSize, new ExportOptions(texturePlatform: s.Provider.Versions.Platform), ct) ?? throw new NotSupportedException("No decodable texture mip found.");
        using var bitmap = decoded.ToSkBitmap();
        var scale = Math.Min(1.0, (double)maxSize / Math.Max(bitmap.Width, bitmap.Height));
        using var resized = scale < 1 ? bitmap.Resize(new SKImageInfo(Math.Max(1, (int)(bitmap.Width * scale)), Math.Max(1, (int)(bitmap.Height * scale))), SKFilterQuality.Medium) : null;
        using var data = (resized ?? bitmap).Encode(SKEncodedImageFormat.Png, 100);
        var bytes = data.ToArray();
        if (bytes.Length > 8 * 1024 * 1024) throw new InvalidOperationException("Preview exceeds 8 MiB. Request a smaller maxSize.");
        return new TexturePreview(bytes, resized?.Width ?? bitmap.Width, resized?.Height ?? bitmap.Height, texture.Format.ToString());
    }, ct);

    public async Task<object> CompareSessions(string leftId, string rightId, string prefix, int offset, int limit, CancellationToken ct)
    {
        var left = (AssetInfo[])await InSession(leftId, s => s.Files.Where(f => Prefix(f.Path, prefix)).Select(Info).ToArray(), ct);
        var right = (AssetInfo[])await InSession(rightId, s => s.Files.Where(f => Prefix(f.Path, prefix)).Select(Info).ToArray(), ct);
        var a = left.ToDictionary(f => f.Path, StringComparer.OrdinalIgnoreCase);
        var b = right.ToDictionary(f => f.Path, StringComparer.OrdinalIgnoreCase);
        var differences = a.Keys.Union(b.Keys, StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).Select(path =>
        {
            a.TryGetValue(path, out var old); b.TryGetValue(path, out var current);
            var change = old is null ? "added" : current is null ? "removed" : old.Size != current.Size || old.Compression != current.Compression || old.Encrypted != current.Encrypted ? "metadata_changed" : null;
            return new { path, change, before = old, after = current };
        }).Where(d => d.change is not null).ToArray();
        return new { comparison = "metadata_only", note = "Equal size/metadata does not prove equal content. Use fmodel_asset_info with hash=true to verify individual files.", data = Paginate(differences, offset, limit) };
    }

    private IPackage LoadPackage(GameSession s, string path)
    {
        var f = File(s, path); CheckSize(f);
        if (!f.IsUePackage) throw new ArgumentException("This command requires an Unreal package (.uasset/.umap or a supported legacy package).");
        return s.Provider.LoadPackage(f);
    }
    private UObject ExportObject(GameSession s, string path, string? objectName, int exportIndex)
    {
        var package = LoadPackage(s, path);
        if (!string.IsNullOrEmpty(objectName)) return package.GetExport(objectName);
        if (exportIndex < 0 || exportIndex >= package.ExportMapLength) throw new ArgumentException("exportIndex is outside the package. List exports first.");
        return package.GetExport(exportIndex) ?? throw new KeyNotFoundException("Export not found.");
    }
    private static bool Prefix(string path, string prefix)
    {
        prefix = prefix.Replace('\\', '/').Trim('/');
        return prefix.Length == 0 || path.Equals(prefix, StringComparison.OrdinalIgnoreCase) || path.StartsWith(prefix + '/', StringComparison.OrdinalIgnoreCase);
    }
    internal static JToken ToJson(object value) => JToken.Parse(JsonConvert.SerializeObject(value, Formatting.None));
    internal static JToken JsonPointer(JToken token, string pointer)
    {
        if (!pointer.StartsWith('/')) throw new ArgumentException("JSON pointer must begin with / (for example /Properties/0). Empty selects the whole export.");
        foreach (var raw in pointer[1..].Split('/'))
        {
            var key = raw.Replace("~1", "/").Replace("~0", "~");
            token = token switch
            {
                JObject obj => obj[key] ?? throw new KeyNotFoundException("JSON pointer property not found."),
                JArray array when int.TryParse(key, out var i) && i >= 0 && i < array.Count => array[i],
                _ => throw new KeyNotFoundException("JSON pointer does not resolve.")
            };
        }
        return token;
    }
}

internal sealed record TexturePreview(byte[] Bytes, int Width, int Height, string Format);
