using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Newtonsoft.Json.Linq;

namespace FModel.Mcp;

public sealed partial class ServerOptions
{
    public const int MaxAdditionalSettingsPaths = 16;

    public string[] AdditionalFModelSettingsPaths { get; set; } = [];
    public bool TrustSavedGameRoots { get; set; }

    public string[] EffectiveSettingsPaths()
    {
        var result = new List<string>();
        if (!string.IsNullOrWhiteSpace(FModelSettingsPath)) result.Add(Path.GetFullPath(FModelSettingsPath));
        foreach (var path in AdditionalFModelSettingsPaths ?? [])
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            var full = Path.GetFullPath(path);
            if (!result.Any(existing => PathPolicy.MatchesAuthorizedFile(existing, full))) result.Add(full);
        }
        return result.ToArray();
    }

    internal void NormalizeSavedRootOptions(string basePath)
    {
        if (AdditionalFModelSettingsPaths is null || AdditionalFModelSettingsPaths.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("additionalFModelSettingsPaths entries must be nonempty.");
        if (AdditionalFModelSettingsPaths.Length > MaxAdditionalSettingsPaths)
            throw new ArgumentException($"At most {MaxAdditionalSettingsPaths} additionalFModelSettingsPaths are allowed.");
        AdditionalFModelSettingsPaths = AdditionalFModelSettingsPaths.Select(p => Path.GetFullPath(p, basePath)).ToArray();
    }
}

internal sealed record SettingsSourceSnapshot(
    int Index,
    string Path,
    bool IsPrimary,
    JObject? Settings,
    Exception? Error,
    bool SkippedForCumulativeBudget);

public sealed partial class PathPolicy
{
    private const int MaxTrustedSettingsBytes = 16 * 1024 * 1024;
    private const long MaxTotalTrustedSettingsBytes = 64L * 1024 * 1024;

    private sealed class AuthScopeBox
    {
        public SettingsSourceSnapshot[]? Sources;
        public (string[] Directories, string[] Files)? Trusted;
    }

    private sealed class AuthScopeDisposable(AsyncLocal<AuthScopeBox?> slot, AuthScopeBox? previous, bool noop) : IDisposable
    {
        public void Dispose()
        {
            if (!noop) slot.Value = previous;
        }
    }

    private readonly AsyncLocal<AuthScopeBox?> _authScope = new();

    public IDisposable BeginAuthorizationScope(bool reuseExisting = false)
    {
        var previous = _authScope.Value;
        if (reuseExisting && previous is not null)
            return new AuthScopeDisposable(_authScope, previous, noop: true);
        _authScope.Value = new AuthScopeBox();
        return new AuthScopeDisposable(_authScope, previous, noop: false);
    }

    public static string NormalizeDirectoryPath(string path)
    {
        var full = Path.GetFullPath(path);
        return IsDriveRoot(full) ? full : Path.TrimEndingDirectorySeparator(full);
    }

    private const uint GenericRead = 0x80000000;
    private const uint FileReadAttributes = 0x0080;
    private const uint FileShareAll = 0x00000007;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint FileAttributeDirectory = 0x00000010;
    private const uint FileAttributeReparsePoint = 0x00000400;
    private const uint FileNameNormalized = 0x0;
    private const int FileIdInfoClass = 0x12;
    private const int FileCaseSensitiveInformationClass = 71;
    private const uint FileCsFlagCaseSensitiveDir = 0x00000001;
    private const uint DriveRemovable = 2;
    private const uint DriveFixed = 3;
    private const uint DriveRamDisk = 6;

    internal Func<string, Stream>? OpenSettingsStreamForTest { get; set; }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock
    {
        public IntPtr Status;
        public IntPtr Information;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileCaseSensitiveInformation
    {
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public uint CreationTimeLow;
        public uint CreationTimeHigh;
        public uint LastAccessTimeLow;
        public uint LastAccessTimeHigh;
        public uint LastWriteTimeLow;
        public uint LastWriteTimeHigh;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct FileIdInfo
    {
        public ulong VolumeSerialNumber;
        public ulong FileIdLow;
        public ulong FileIdHigh;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(
        SafeFileHandle hFile,
        out ByHandleFileInformation lpFileInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(
        SafeFileHandle hFile,
        int fileInformationClass,
        out FileIdInfo lpFileInformation,
        uint dwBufferSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetDriveTypeW(string lpRootPathName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(
        SafeFileHandle hFile,
        [Out] char[] lpszFilePath,
        uint cchFilePath,
        uint dwFlags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetLongPathNameW(
        string lpszShortPath,
        [Out] char[] lpszLongPath,
        uint cchBuffer);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationFile(
        SafeFileHandle fileHandle,
        out IoStatusBlock ioStatusBlock,
        out FileCaseSensitiveInformation fileInformation,
        uint length,
        int fileInformationClass);

    private static string ToWindowsNativePath(string fullPath)
    {
        if (fullPath.Length < 248 || fullPath.StartsWith(@"\\?\", StringComparison.Ordinal))
            return fullPath;
        return fullPath.StartsWith(@"\\", StringComparison.Ordinal)
            ? @"\\?\UNC\" + fullPath[2..]
            : @"\\?\" + fullPath;
    }

    private static string StripWindowsDevicePrefix(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            return @"\\" + path[8..];
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
            return path[4..];
        return path;
    }

    private static string ExpandWindowsLongPath(string fullPath)
    {
        var nativePath = ToWindowsNativePath(fullPath);
        var buf = new char[Math.Max(512, nativePath.Length + 16)];
        var len = GetLongPathNameW(nativePath, buf, (uint)buf.Length);
        if (len >= buf.Length)
        {
            buf = new char[len + 1];
            len = GetLongPathNameW(nativePath, buf, (uint)buf.Length);
        }
        return len > 0 && len < buf.Length
            ? StripWindowsDevicePrefix(new string(buf, 0, (int)len))
            : fullPath;
    }

    private static string? TryGetFinalPathByHandleOnWindows(SafeFileHandle handle)
    {
        var buf = new char[512];
        var len = GetFinalPathNameByHandleW(handle, buf, (uint)buf.Length, FileNameNormalized);
        if (len == 0) return null;
        if (len >= buf.Length)
        {
            buf = new char[len + 1];
            len = GetFinalPathNameByHandleW(handle, buf, (uint)buf.Length, FileNameNormalized);
            if (len == 0 || len >= buf.Length) return null;
        }
        return StripWindowsDevicePrefix(new string(buf, 0, (int)len));
    }

    internal static Stream OpenSettingsFileStreamNoLinks(string settingsPath, bool skipPreOpenLinkCheckForTest = false)
    {
        var fullPath = Path.GetFullPath(settingsPath);
        if (!skipPreOpenLinkCheckForTest) RejectLinks(fullPath);
        if (!OperatingSystem.IsWindows())
        {
            if (File.Exists(fullPath) && File.ResolveLinkTarget(fullPath, returnFinalTarget: true) is not null)
                throw new ArgumentException("Symbolic links and junctions are not allowed in input/output paths.");
            var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            try
            {
                RejectLinks(fullPath);
                return stream;
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }

        var handle = CreateFileW(
            ToWindowsNativePath(fullPath),
            GenericRead,
            FileShareAll,
            IntPtr.Zero,
            OpenExisting,
            FileFlagBackupSemantics | FileFlagOpenReparsePoint,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var err = Marshal.GetLastWin32Error();
            handle.Dispose();
            if (err is 2 or 3) // ERROR_FILE_NOT_FOUND, ERROR_PATH_NOT_FOUND
                throw new FileNotFoundException("Configured FModel settings file was not found.");
            if (err == 5) // ERROR_ACCESS_DENIED
                throw new UnauthorizedAccessException("Unable to read the configured FModel settings file.");
            throw new IOException("Unable to read the configured FModel settings file.");
        }

        try
        {
            if (!GetFileInformationByHandle(handle, out var info))
                throw new IOException("Unable to verify the configured FModel settings file.");
            if ((info.FileAttributes & FileAttributeReparsePoint) != 0)
                throw new ArgumentException("Symbolic links and junctions are not allowed in input/output paths.");
            if ((info.FileAttributes & FileAttributeDirectory) != 0)
                throw new IOException("Configured FModel settings path is a directory.");

            var finalPath = TryGetFinalPathByHandleOnWindows(handle);
            var expectedPath = ExpandWindowsLongPath(fullPath);
            if (string.IsNullOrEmpty(finalPath) || !MatchesAuthorizedFile(finalPath, expectedPath) || HasReparsePoint(finalPath))
                throw new ArgumentException("Symbolic links and junctions are not allowed in input/output paths.");

            return new FileStream(handle, FileAccess.Read);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    internal static bool? TryQueryWindowsDirectoryCaseSensitive(string directoryPath)
    {
        if (!OperatingSystem.IsWindows()) return true;
        if (string.IsNullOrEmpty(directoryPath) || !Directory.Exists(directoryPath))
            return null;
        try
        {
            using var handle = CreateFileW(
                ToWindowsNativePath(directoryPath),
                FileReadAttributes,
                FileShareAll,
                IntPtr.Zero,
                OpenExisting,
                FileFlagBackupSemantics | FileFlagOpenReparsePoint,
                IntPtr.Zero);
            if (handle.IsInvalid) return null;
            var status = NtQueryInformationFile(
                handle,
                out _,
                out var info,
                (uint)Marshal.SizeOf<FileCaseSensitiveInformation>(),
                FileCaseSensitiveInformationClass);
            if (status != 0) return null;
            return (info.Flags & FileCsFlagCaseSensitiveDir) != 0;
        }
        catch
        {
            return null;
        }
    }

    internal static bool IsValidVerifiedFileId(FileIdInfo info)
    {
        if (info.VolumeSerialNumber == 0) return false;
        if (info.FileIdLow == 0 && info.FileIdHigh == 0) return false;
        if (info.FileIdLow == ulong.MaxValue && info.FileIdHigh == ulong.MaxValue) return false;
        if (info.FileIdLow == ulong.MaxValue && info.FileIdHigh == 0) return false;
        return true;
    }

    private static bool IsLocalNonRemoteDriveOnWindows(string fullPath)
    {
        if (string.IsNullOrEmpty(fullPath) || fullPath.StartsWith(@"\\", StringComparison.Ordinal))
            return false;
        var root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\", StringComparison.Ordinal))
            return false;
        var driveType = GetDriveTypeW(root);
        return driveType is DriveFixed or DriveRemovable or DriveRamDisk;
    }

    internal static bool? TryAreSameWindowsFileSystemEntry(string firstPath, string secondPath)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            var fullFirst = Path.GetFullPath(firstPath);
            var fullSecond = Path.GetFullPath(secondPath);
            if (!IsLocalNonRemoteDriveOnWindows(fullFirst) || !IsLocalNonRemoteDriveOnWindows(fullSecond))
                return null;

            using var h1 = CreateFileW(
                ToWindowsNativePath(fullFirst),
                FileReadAttributes,
                FileShareAll,
                IntPtr.Zero,
                OpenExisting,
                FileFlagBackupSemantics | FileFlagOpenReparsePoint,
                IntPtr.Zero);
            if (h1.IsInvalid || !GetFileInformationByHandle(h1, out var info1)) return null;
            if ((info1.FileAttributes & FileAttributeReparsePoint) != 0) return null;
            var final1 = TryGetFinalPathByHandleOnWindows(h1);
            if (string.IsNullOrEmpty(final1) || !IsLocalNonRemoteDriveOnWindows(final1) || HasReparsePoint(final1)) return null;
            if (!GetFileInformationByHandleEx(h1, FileIdInfoClass, out var id1, (uint)Marshal.SizeOf<FileIdInfo>())) return null;
            if (!IsValidVerifiedFileId(id1)) return null;

            using var h2 = CreateFileW(
                ToWindowsNativePath(fullSecond),
                FileReadAttributes,
                FileShareAll,
                IntPtr.Zero,
                OpenExisting,
                FileFlagBackupSemantics | FileFlagOpenReparsePoint,
                IntPtr.Zero);
            if (h2.IsInvalid || !GetFileInformationByHandle(h2, out var info2)) return null;
            if ((info2.FileAttributes & FileAttributeReparsePoint) != 0) return null;
            if ((info1.FileAttributes & FileAttributeDirectory) != (info2.FileAttributes & FileAttributeDirectory)) return false;
            var final2 = TryGetFinalPathByHandleOnWindows(h2);
            if (string.IsNullOrEmpty(final2) || !IsLocalNonRemoteDriveOnWindows(final2) || HasReparsePoint(final2)) return null;
            if (!GetFileInformationByHandleEx(h2, FileIdInfoClass, out var id2, (uint)Marshal.SizeOf<FileIdInfo>())) return null;
            if (!IsValidVerifiedFileId(id2)) return null;

            return id1.VolumeSerialNumber == id2.VolumeSerialNumber &&
                id1.FileIdLow == id2.FileIdLow &&
                id1.FileIdHigh == id2.FileIdHigh;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsSegmentCaseMatchOnWindows(
        string parentDir,
        string trustedSegment,
        string candidateSegment,
        bool isDirectory,
        Func<string, bool?>? caseSensitivityProbe)
    {
        if (string.Equals(trustedSegment, candidateSegment, StringComparison.Ordinal)) return true;
        if (!string.Equals(trustedSegment, candidateSegment, StringComparison.OrdinalIgnoreCase)) return false;

        var isCaseSensitive = (caseSensitivityProbe ?? TryQueryWindowsDirectoryCaseSensitive)(parentDir);
        if (isCaseSensitive == true) return false;
        if (isCaseSensitive == false) return true;

        var tPath = Path.Combine(parentDir, trustedSegment);
        var cPath = Path.Combine(parentDir, candidateSegment);
        var tExists = isDirectory ? Directory.Exists(tPath) : File.Exists(tPath);
        var cExists = isDirectory ? Directory.Exists(cPath) : File.Exists(cPath);
        if (tExists && cExists)
            return TryAreSameWindowsFileSystemEntry(tPath, cPath) == true;
        return false;
    }

    private static (string Root, string[] Segments) SplitNormalizedPath(string fullPath)
    {
        var normalized = IsDriveRoot(fullPath) ? fullPath : Path.TrimEndingDirectorySeparator(fullPath);
        var root = Path.GetPathRoot(normalized) ?? string.Empty;
        var remainder = normalized.Length > root.Length
            ? normalized[root.Length..].TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            : string.Empty;
        var segments = string.IsNullOrEmpty(remainder)
            ? []
            : remainder.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        return (root, segments);
    }

    internal static bool MatchesAuthorizedFile(
        string trustedFile,
        string candidateFile,
        Func<string, bool?>? caseSensitivityProbe = null)
    {
        var fullTrusted = Path.GetFullPath(trustedFile);
        var fullCandidate = Path.GetFullPath(candidateFile);
        if (string.Equals(fullTrusted, fullCandidate, StringComparison.Ordinal)) return true;
        if (!OperatingSystem.IsWindows()) return false;
        if (!string.Equals(fullTrusted, fullCandidate, StringComparison.OrdinalIgnoreCase)) return false;

        var (trustedRoot, trustedSegs) = SplitNormalizedPath(fullTrusted);
        var (candRoot, candSegs) = SplitNormalizedPath(fullCandidate);
        if (!string.Equals(trustedRoot, candRoot, StringComparison.OrdinalIgnoreCase) || trustedSegs.Length != candSegs.Length)
            return false;

        var parentDir = trustedRoot;
        for (var i = 0; i < trustedSegs.Length; i++)
        {
            var tSeg = trustedSegs[i];
            var cSeg = candSegs[i];
            var isDir = i < trustedSegs.Length - 1;
            if (!IsSegmentCaseMatchOnWindows(parentDir, tSeg, cSeg, isDir, caseSensitivityProbe))
                return false;
            parentDir = Path.Combine(parentDir, tSeg);
        }
        return true;
    }

    internal static bool IsWithinAuthorizedDirectory(
        string trustedRoot,
        string candidatePath,
        bool requireStrictDescendant = false,
        Func<string, bool?>? caseSensitivityProbe = null)
    {
        if (!IsWithin(trustedRoot, candidatePath)) return false;
        var fullRoot = NormalizeDirectoryPath(trustedRoot);
        var fullCand = Path.GetFullPath(candidatePath);
        if (!OperatingSystem.IsWindows())
        {
            if (requireStrictDescendant && string.Equals(fullRoot, Path.TrimEndingDirectorySeparator(fullCand), StringComparison.Ordinal))
                return false;
            return true;
        }

        var (rootPrefix, rootSegs) = SplitNormalizedPath(fullRoot);
        var (candPrefix, candSegs) = SplitNormalizedPath(fullCand);
        if (!string.Equals(rootPrefix, candPrefix, StringComparison.OrdinalIgnoreCase))
            return false;
        if (requireStrictDescendant ? candSegs.Length <= rootSegs.Length : candSegs.Length < rootSegs.Length)
            return false;

        var parentDir = rootPrefix;
        for (var i = 0; i < rootSegs.Length; i++)
        {
            var rSeg = rootSegs[i];
            var cSeg = candSegs[i];
            if (!IsSegmentCaseMatchOnWindows(parentDir, rSeg, cSeg, isDirectory: true, caseSensitivityProbe))
                return false;
            parentDir = Path.Combine(parentDir, rSeg);
        }
        return true;
    }

    internal static bool MatchesAuthorizedDirectory(
        string firstDir,
        string secondDir,
        Func<string, bool?>? caseSensitivityProbe = null)
    {
        var fullFirst = NormalizeDirectoryPath(firstDir);
        var fullSecond = NormalizeDirectoryPath(secondDir);
        if (string.Equals(fullFirst, fullSecond, StringComparison.Ordinal)) return true;
        if (!OperatingSystem.IsWindows()) return false;
        if (!string.Equals(fullFirst, fullSecond, StringComparison.OrdinalIgnoreCase)) return false;

        var (firstPrefix, firstSegs) = SplitNormalizedPath(fullFirst);
        var (secondPrefix, secondSegs) = SplitNormalizedPath(fullSecond);
        if (!string.Equals(firstPrefix, secondPrefix, StringComparison.OrdinalIgnoreCase) || firstSegs.Length != secondSegs.Length)
            return false;

        var parentDir = firstPrefix;
        for (var i = 0; i < firstSegs.Length; i++)
        {
            if (!IsSegmentCaseMatchOnWindows(parentDir, firstSegs[i], secondSegs[i], isDirectory: true, caseSensitivityProbe))
                return false;
            parentDir = Path.Combine(parentDir, firstSegs[i]);
        }
        return true;
    }

    public bool IsLexicallyAuthorized(string path, bool directory = false)
    {
        if (!FModelService.IsValidAbsolutePath(path)) return false;
        var full = directory ? NormalizeDirectoryPath(path) : Path.GetFullPath(path);
        if (IsDriveRoot(full)) return false;
        if (options.InputRoots.Any(root => FModelService.IsValidAbsolutePath(root) && !IsDriveRoot(root) && IsWithinAuthorizedDirectory(root, full, requireStrictDescendant: !directory)))
            return true;
        if (!options.TrustSavedGameRoots) return false;
        var (trustedDirectories, trustedFiles) = GetTrustedSavedRoots();
        return trustedDirectories.Any(root => IsWithinAuthorizedDirectory(root, full, requireStrictDescendant: !directory)) ||
            (!directory && trustedFiles.Any(file => MatchesAuthorizedFile(file, full)));
    }

    public bool IsAllowed(string path, bool directory = false)
    {
        if (!IsLexicallyAuthorized(path, directory)) return false;
        var full = directory ? NormalizeDirectoryPath(path) : Path.GetFullPath(path);
        return !HasReparsePoint(full);
    }

    public string[] EffectiveInputRoots()
    {
        var roots = options.InputRoots
            .Where(r => FModelService.IsValidAbsolutePath(r) && !IsDriveRoot(r) && !HasReparsePoint(r))
            .Select(NormalizeDirectoryPath)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (options.TrustSavedGameRoots)
        {
            var (trustedDirectories, _) = GetTrustedSavedRoots();
            foreach (var dir in trustedDirectories)
                if (!HasReparsePoint(dir) && !roots.Contains(dir, StringComparer.Ordinal)) roots.Add(dir);
        }
        return roots.ToArray();
    }

    public static bool IsDriveRoot(string path)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var root = Path.TrimEndingDirectorySeparator(Path.GetPathRoot(Path.GetFullPath(path)) ?? string.Empty);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(full, root, comparison);
    }

    internal SettingsSourceSnapshot[] GetSettingsSourceSnapshots()
    {
        var box = _authScope.Value;
        if (box is not null)
        {
            box.Sources ??= LoadSettingsSourceSnapshots();
            return box.Sources;
        }
        return LoadSettingsSourceSnapshots();
    }

    internal static string ReadBoundedStreamText(
        Stream stream,
        int maxSingleBytes,
        long remainingTotalBytes,
        out long bytesRead,
        out bool exceededSingleLimit,
        out bool exceededCumulativeLimit)
    {
        bytesRead = 0;
        exceededSingleLimit = false;
        exceededCumulativeLimit = false;

        var effectiveLimit = Math.Min((long)maxSingleBytes, Math.Max(0L, remainingTotalBytes));
        using var bufferStream = new MemoryStream();
        var chunk = new byte[65536];

        while (true)
        {
            var maxNext = (effectiveLimit - bytesRead) + 1;
            var toRead = (int)Math.Min(chunk.Length, maxNext);
            var n = stream.Read(chunk, 0, toRead);
            if (n == 0) break;

            bytesRead += n;
            if (bytesRead > maxSingleBytes)
            {
                exceededSingleLimit = true;
                return string.Empty;
            }
            if (bytesRead > effectiveLimit)
            {
                exceededCumulativeLimit = true;
                return string.Empty;
            }
            bufferStream.Write(chunk, 0, n);
        }

        bufferStream.Position = 0;
        using var reader = new StreamReader(bufferStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private SettingsSourceSnapshot[] LoadSettingsSourceSnapshots()
    {
        var paths = options.EffectiveSettingsPaths().Take(ServerOptions.MaxAdditionalSettingsPaths + 1).ToArray();
        var results = new List<SettingsSourceSnapshot>(paths.Length);
        long totalBytesRead = 0;

        for (var i = 0; i < paths.Length; i++)
        {
            var settingsPath = paths[i];
            var isPrimary = i == 0 && !string.IsNullOrWhiteSpace(options.FModelSettingsPath) &&
                MatchesAuthorizedFile(settingsPath, Path.GetFullPath(options.FModelSettingsPath));
            long actualBytesRead = 0;
            try
            {
                var remaining = MaxTotalTrustedSettingsBytes - totalBytesRead;
                if (remaining <= 0)
                {
                    RejectLinks(settingsPath);
                    results.Add(new(i, settingsPath, isPrimary, null, new ArgumentException("FModel settings sources exceed the cumulative 64 MiB limit."), true));
                    continue;
                }
                using var stream = OpenSettingsStreamForTest is not null
                    ? OpenSettingsStreamForTest(settingsPath)
                    : OpenSettingsFileStreamNoLinks(settingsPath);
                var json = ReadBoundedStreamText(
                    stream,
                    MaxTrustedSettingsBytes,
                    remaining,
                    out actualBytesRead,
                    out var exceededSingle,
                    out var exceededCumulative);
                if (exceededSingle)
                {
                    results.Add(new(i, settingsPath, isPrimary, null, new ArgumentException("FModel settings exceed the 16 MiB limit."), false));
                    continue;
                }
                if (exceededCumulative)
                {
                    results.Add(new(i, settingsPath, isPrimary, null, new ArgumentException("FModel settings sources exceed the cumulative 64 MiB limit."), true));
                    continue;
                }
                if (json.Length > MaxTrustedSettingsBytes)
                {
                    results.Add(new(i, settingsPath, isPrimary, null, new ArgumentException("FModel settings exceed the size limit."), false));
                    continue;
                }
                var parsed = JObject.Parse(json);
                results.Add(new(i, settingsPath, isPrimary, parsed, null, false));
            }
            catch (Newtonsoft.Json.JsonException)
            {
                results.Add(new(i, settingsPath, isPrimary, null, new ArgumentException("FModel settings contain invalid JSON. Save the settings in FModel and retry."), false));
            }
            catch (FileNotFoundException)
            {
                results.Add(new(i, settingsPath, isPrimary, null, new FileNotFoundException("Configured FModel settings file was not found."), false));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                results.Add(new(i, settingsPath, isPrimary, null, new IOException("Unable to read the configured FModel settings file."), false));
            }
            catch (Exception ex)
            {
                results.Add(new(i, settingsPath, isPrimary, null, ex, false));
            }
            finally
            {
                totalBytesRead += actualBytesRead;
            }
        }

        return results.ToArray();
    }

    private (string[] Directories, string[] Files) GetTrustedSavedRoots()
    {
        var box = _authScope.Value;
        if (box is not null)
        {
            box.Trusted ??= ReadTrustedSavedRoots(GetSettingsSourceSnapshots());
            return box.Trusted.Value;
        }
        return ReadTrustedSavedRoots(LoadSettingsSourceSnapshots());
    }

    private static bool IsSupportedMappingFileExtension(string path) =>
        path.EndsWith(".usmap", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".jmap", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".jmap.gz", StringComparison.OrdinalIgnoreCase);

    private (string[] Directories, string[] Files) ReadTrustedSavedRoots(SettingsSourceSnapshot[] snapshots)
    {
        var directories = new List<string>();
        var files = new List<string>();
        foreach (var snapshot in snapshots)
        {
            if (snapshot.Settings is not { } settings) continue;

            try
            {
                var output = settings["OutputDirectory"]?.Type == JTokenType.String ? (string?)settings["OutputDirectory"] : null;
                if (FModelService.IsValidAbsolutePath(output) && !IsDriveRoot(output!) && Directory.Exists(output!) && !HasReparsePoint(output!))
                {
                    var cache = NormalizeDirectoryPath(Path.Combine(output!, ".data", "mappings"));
                    if (!IsDriveRoot(cache) && Directory.Exists(cache) && !HasReparsePoint(cache) && !directories.Contains(cache, StringComparer.Ordinal))
                        directories.Add(cache);
                }
            }
            catch
            {
                // Isolate malformed OutputDirectory so PerDirectory entries still authorize cleanly.
            }

            if (settings["PerDirectory"] is not JObject perDir || perDir.Count > 100) continue;
            foreach (var entry in perDir.Properties())
            {
                try
                {
                    if (entry.Value is not JObject value) continue;
                    var dir = (value["GameDirectory"]?.Type == JTokenType.String ? (string?)value["GameDirectory"] : null) ?? entry.Name;
                    if (FModelService.IsValidAbsolutePath(dir))
                    {
                        var fullDir = NormalizeDirectoryPath(dir);
                        if (!IsDriveRoot(fullDir) && Directory.Exists(fullDir) && !HasReparsePoint(fullDir) && !directories.Contains(fullDir, StringComparer.Ordinal))
                            directories.Add(fullDir);
                    }
                    var endpoint = (value["Endpoints"] as JArray)?.ElementAtOrDefault(1) as JObject;
                    var explicitMapping = endpoint?["Overwrite"]?.Type == JTokenType.Boolean && (bool)endpoint["Overwrite"]! &&
                        endpoint["FilePath"]?.Type == JTokenType.String ? (string?)endpoint["FilePath"] : null;
                    if (FModelService.IsValidAbsolutePath(explicitMapping))
                    {
                        var fullFile = Path.GetFullPath(explicitMapping!);
                        if (!IsDriveRoot(fullFile) && !Directory.Exists(fullFile) && !HasReparsePoint(fullFile) &&
                            IsSupportedMappingFileExtension(fullFile) &&
                            !files.Contains(fullFile, StringComparer.Ordinal))
                            files.Add(fullFile);
                    }
                }
                catch
                {
                    // Isolate malformed PerDirectory entries so subsequent healthy games retain dynamic authorization.
                }
            }
        }
        return (directories.ToArray(), files.ToArray());
    }
}

public sealed partial class FModelService
{
    private bool IsSessionCurrentlyAuthorizedInCurrentScope(GameSession session) =>
        _paths.IsAllowed(session.Directory, directory: true) &&
        (session.MappingsPath is null || _paths.IsAllowed(session.MappingsPath, directory: false));

    private void VerifyPathsStillAuthorized(string directory, string? mappingsPath)
    {
        using (_paths.BeginAuthorizationScope(reuseExisting: false))
        {
            _paths.Input(directory, directory: true);
            if (mappingsPath is not null) _paths.Input(mappingsPath, directory: false);
        }
    }

    private void EnsureSessionAuthorized(GameSession session, bool reuseCurrentScope = false)
    {
        using (_paths.BeginAuthorizationScope(reuseExisting: reuseCurrentScope))
        {
            if (IsSessionCurrentlyAuthorizedInCurrentScope(session)) return;
        }

        RevokeSessionLocked(session);
        throw new InvalidOperationException("Session authorization has been revoked because its game directory or mappings path is no longer allowed. The session has been closed.");
    }

    private void RevokeSessionLocked(GameSession session)
    {
        lock (_jobsSync)
        {
            session.Closed = true;
            foreach (var job in _jobs.Values)
            {
                if (job.SessionId != session.Id) continue;
                lock (job.Sync)
                {
                    if (!job.Terminal)
                    {
                        job.State = "cancelling";
                        job.Cancellation.Cancel();
                    }
                }
            }
        }
        _sessions.TryRemove(session.Id, out _);
        try { session.Provider.Dispose(); }
        catch { }
    }

    private static bool IsLinkRejection(Exception ex) =>
        ex is ArgumentException && ex.Message.Contains("Symbolic links and junctions are not allowed", StringComparison.OrdinalIgnoreCase);

    private SavedGame[] ReadAllSavedGames(out string[] settingsWarnings)
    {
        var snapshots = _paths.GetSettingsSourceSnapshots();
        if (snapshots.Length == 0)
        {
            settingsWarnings = [];
            return [];
        }
        var keys = new List<(string Key, bool IsAbsolute)>();
        var allGames = new List<SavedGame>();
        var warnings = new List<string>();
        var anySelected = false;
        foreach (var snapshot in snapshots)
        {
            if (snapshot.Error is not null)
            {
                if (snapshot.IsPrimary || IsLinkRejection(snapshot.Error)) throw snapshot.Error;
                if (snapshot.SkippedForCumulativeBudget)
                    warnings.Add($"Additional FModel settings source #{snapshot.Index + 1} was skipped because total configured settings exceeded the 64 MiB cumulative limit.");
                else if (snapshot.Error is FileNotFoundException)
                    warnings.Add($"Additional FModel settings source #{snapshot.Index + 1} was not found and was skipped.");
                else
                    warnings.Add($"Additional FModel settings source #{snapshot.Index + 1} could not be loaded (invalid JSON, size/directory limit, or unreadable) and was skipped.");
                continue;
            }

            SavedGame[] sourceGames;
            try
            {
                sourceGames = ParseSavedGamesFromJObject(snapshot.Settings!, allowSelected: true);
            }
            catch (Exception ex) when (!snapshot.IsPrimary && !IsLinkRejection(ex) && ex is ArgumentException or IOException or UnauthorizedAccessException)
            {
                warnings.Add($"Additional FModel settings source #{snapshot.Index + 1} could not be loaded (invalid JSON, size/directory limit, or unreadable) and was skipped.");
                continue;
            }

            foreach (var item in sourceGames)
            {
                var isAbs = IsValidAbsolutePath(item.Options.Directory);
                var dedupKey = isAbs
                    ? PathPolicy.NormalizeDirectoryPath(item.Options.Directory)
                    : $"invalid:{snapshot.Path}:{item.Name}:{item.Options.Directory}";

                var existingIndex = -1;
                for (var idx = 0; idx < keys.Count; idx++)
                {
                    var existing = keys[idx];
                    if (isAbs && existing.IsAbsolute
                        ? PathPolicy.MatchesAuthorizedDirectory(existing.Key, dedupKey)
                        : string.Equals(existing.Key, dedupKey, StringComparison.Ordinal))
                    {
                        existingIndex = idx;
                        break;
                    }
                }

                if (existingIndex >= 0)
                {
                    if (!anySelected && item.Selected)
                    {
                        allGames[existingIndex] = allGames[existingIndex] with { Selected = true };
                        anySelected = true;
                    }
                    continue;
                }

                var effectiveSelected = !anySelected && item.Selected;
                if (effectiveSelected) anySelected = true;
                keys.Add((dedupKey, isAbs));
                allGames.Add(item with { Selected = effectiveSelected });
            }
        }
        settingsWarnings = warnings.ToArray();
        return allGames.ToArray();
    }
}
