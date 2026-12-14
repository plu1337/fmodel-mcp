#Requires -Version 5.1
[CmdletBinding()]
param(
    [string]$PackagePath,
    [string]$InstallRoot,
    [string[]]$InputRoots,
    [string[]]$MigrateLegacyRoots,
    [string]$OutputRoot,
    [string]$CodexPath,
    [switch]$ImportFModel,
    [switch]$TrustSavedGameRoots,
    [string]$FModelSettingsPath,
    [string[]]$AdditionalFModelSettingsPaths,
    [switch]$SkipRegistration
)
$ErrorActionPreference = 'Stop'
if (!$PackagePath) { $PackagePath = $PSScriptRoot }
if (!$InstallRoot) { $InstallRoot = Join-Path $env:LOCALAPPDATA 'FModelMcp' }
if ([Environment]::OSVersion.Platform -ne 'Win32NT' -or ![Environment]::Is64BitOperatingSystem) {
    throw 'This release requires Windows x64.'
}
$PackagePath = [IO.Path]::GetFullPath($PackagePath)
$InstallRoot = [IO.Path]::GetFullPath($InstallRoot)
if ($InstallRoot.TrimEnd('\', '/') -eq $PackagePath.TrimEnd('\', '/') -or
    $InstallRoot.StartsWith($PackagePath.TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'InstallRoot must be outside the extracted PackagePath to avoid recursive copying.'
}
if (!(Test-Path -LiteralPath (Join-Path $PackagePath 'FModel.Mcp.exe'))) {
    throw 'Run the installer from an extracted release, or pass -PackagePath pointing to the complete published directory.'
}
if (!$SkipRegistration) {
    if (!$CodexPath) {
        $cli = Get-Command codex -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($cli) { $CodexPath = $cli.Source }
    }
    if (!$CodexPath) {
        $bundledRoot = Join-Path $env:LOCALAPPDATA 'OpenAI/Codex/bin'
        $cli = Get-ChildItem -Path (Join-Path $bundledRoot '*/codex.exe') -File -ErrorAction SilentlyContinue |
            Sort-Object LastWriteTime -Descending | Select-Object -First 1
        if ($cli) { $CodexPath = $cli.FullName }
    }
    if (!$CodexPath -or !(Test-Path -LiteralPath $CodexPath -PathType Leaf)) {
        throw 'Codex CLI was not found. Open the desktop app once, pass -CodexPath, or use -SkipRegistration and the generated client configuration.'
    }
}

$MaxSingleSettingsBytes = [int64](16 * 1024 * 1024)
$MaxTotalSettingsBytes = [int64](64 * 1024 * 1024)

if (-not ('FModelMcpNativeFile' -as [type])) {
    Add-Type -Language CSharp -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

public static class FModelMcpNativeFile
{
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
    private struct ByHandleFileInformation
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
    private struct FileIdInfo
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

    private static string ToNativePath(string fullPath)
    {
        if (fullPath.Length < 248 || fullPath.StartsWith(@"\\?\", StringComparison.Ordinal))
            return fullPath;
        return fullPath.StartsWith(@"\\", StringComparison.Ordinal)
            ? @"\\?\UNC\" + fullPath.Substring(2)
            : @"\\?\" + fullPath;
    }

    private static string StripDevicePrefix(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            return @"\\" + path.Substring(8);
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
            return path.Substring(4);
        return path;
    }

    private static string ExpandLongPath(string fullPath)
    {
        string nativePath = ToNativePath(fullPath);
        char[] buf = new char[Math.Max(512, nativePath.Length + 16)];
        uint len = GetLongPathNameW(nativePath, buf, (uint)buf.Length);
        if (len >= buf.Length)
        {
            buf = new char[len + 1];
            len = GetLongPathNameW(nativePath, buf, (uint)buf.Length);
        }
        return (len > 0 && len < buf.Length)
            ? StripDevicePrefix(new string(buf, 0, (int)len))
            : fullPath;
    }

    private static string TryGetFinalPath(SafeFileHandle handle)
    {
        char[] buf = new char[512];
        uint len = GetFinalPathNameByHandleW(handle, buf, (uint)buf.Length, FileNameNormalized);
        if (len == 0) return null;
        if (len >= buf.Length)
        {
            buf = new char[len + 1];
            len = GetFinalPathNameByHandleW(handle, buf, (uint)buf.Length, FileNameNormalized);
            if (len == 0 || len >= buf.Length) return null;
        }
        return StripDevicePrefix(new string(buf, 0, (int)len));
    }

    private static bool? TryQueryDirectoryCaseSensitive(string directoryPath)
    {
        if (string.IsNullOrEmpty(directoryPath) || !Directory.Exists(directoryPath))
            return null;
        try
        {
            using (SafeFileHandle handle = CreateFileW(
                ToNativePath(directoryPath),
                FileReadAttributes,
                FileShareAll,
                IntPtr.Zero,
                OpenExisting,
                FileFlagBackupSemantics | FileFlagOpenReparsePoint,
                IntPtr.Zero))
            {
                if (handle.IsInvalid) return null;
                IoStatusBlock iosb;
                FileCaseSensitiveInformation info;
                int status = NtQueryInformationFile(
                    handle,
                    out iosb,
                    out info,
                    (uint)Marshal.SizeOf(typeof(FileCaseSensitiveInformation)),
                    FileCaseSensitiveInformationClass);
                if (status != 0) return null;
                return (info.Flags & FileCsFlagCaseSensitiveDir) != 0;
            }
        }
        catch
        {
            return null;
        }
    }

    private static bool IsValidVerifiedFileId(FileIdInfo info)
    {
        if (info.VolumeSerialNumber == 0) return false;
        if (info.FileIdLow == 0 && info.FileIdHigh == 0) return false;
        if (info.FileIdLow == ulong.MaxValue && info.FileIdHigh == ulong.MaxValue) return false;
        if (info.FileIdLow == ulong.MaxValue && info.FileIdHigh == 0) return false;
        return true;
    }

    private static bool IsLocalNonRemoteDrive(string fullPath)
    {
        if (string.IsNullOrEmpty(fullPath) || fullPath.StartsWith(@"\\", StringComparison.Ordinal))
            return false;
        string root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\", StringComparison.Ordinal))
            return false;
        uint driveType = GetDriveTypeW(root);
        return driveType == DriveFixed || driveType == DriveRemovable || driveType == DriveRamDisk;
    }

    private static bool? TryAreSameEntry(string firstPath, string secondPath)
    {
        try
        {
            string fullFirst = Path.GetFullPath(firstPath);
            string fullSecond = Path.GetFullPath(secondPath);
            if (!IsLocalNonRemoteDrive(fullFirst) || !IsLocalNonRemoteDrive(fullSecond))
                return null;

            using (SafeFileHandle h1 = CreateFileW(
                ToNativePath(fullFirst),
                FileReadAttributes,
                FileShareAll,
                IntPtr.Zero,
                OpenExisting,
                FileFlagBackupSemantics | FileFlagOpenReparsePoint,
                IntPtr.Zero))
            {
                ByHandleFileInformation info1;
                if (h1.IsInvalid || !GetFileInformationByHandle(h1, out info1)) return null;
                if ((info1.FileAttributes & FileAttributeReparsePoint) != 0) return null;
                string final1 = TryGetFinalPath(h1);
                if (string.IsNullOrEmpty(final1) || !IsLocalNonRemoteDrive(final1) || HasAnyReparsePoint(final1)) return null;
                FileIdInfo id1;
                if (!GetFileInformationByHandleEx(h1, FileIdInfoClass, out id1, (uint)Marshal.SizeOf(typeof(FileIdInfo)))) return null;
                if (!IsValidVerifiedFileId(id1)) return null;

                using (SafeFileHandle h2 = CreateFileW(
                    ToNativePath(fullSecond),
                    FileReadAttributes,
                    FileShareAll,
                    IntPtr.Zero,
                    OpenExisting,
                    FileFlagBackupSemantics | FileFlagOpenReparsePoint,
                    IntPtr.Zero))
                {
                    ByHandleFileInformation info2;
                    if (h2.IsInvalid || !GetFileInformationByHandle(h2, out info2)) return null;
                    if ((info2.FileAttributes & FileAttributeReparsePoint) != 0) return null;
                    if ((info1.FileAttributes & FileAttributeDirectory) != (info2.FileAttributes & FileAttributeDirectory)) return false;
                    string final2 = TryGetFinalPath(h2);
                    if (string.IsNullOrEmpty(final2) || !IsLocalNonRemoteDrive(final2) || HasAnyReparsePoint(final2)) return null;
                    FileIdInfo id2;
                    if (!GetFileInformationByHandleEx(h2, FileIdInfoClass, out id2, (uint)Marshal.SizeOf(typeof(FileIdInfo)))) return null;
                    if (!IsValidVerifiedFileId(id2)) return null;

                    return id1.VolumeSerialNumber == id2.VolumeSerialNumber &&
                        id1.FileIdLow == id2.FileIdLow &&
                        id1.FileIdHigh == id2.FileIdHigh;
                }
            }
        }
        catch
        {
            return null;
        }
    }

    private sealed class StrictJsonValidator
    {
        private const int MaxDepth = 64;
        private readonly string _text;
        private readonly StringComparer _comparer;
        private readonly string _label;
        private int _pos;

        public StrictJsonValidator(string text, bool caseInsensitive, string label)
        {
            _text = text ?? string.Empty;
            _comparer = caseInsensitive ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            _label = label;
            _pos = (_text.Length > 0 && _text[0] == '\uFEFF') ? 1 : 0;
        }

        private InvalidOperationException InvalidJson()
        {
            return new InvalidOperationException(_label + " contains invalid JSON and could not be parsed.");
        }

        private void SkipWs()
        {
            while (_pos < _text.Length)
            {
                char c = _text[_pos];
                if (c == ' ' || c == '\t' || c == '\r' || c == '\n') _pos++;
                else break;
            }
        }

        public void ValidateRootObject()
        {
            SkipWs();
            if (_pos >= _text.Length || _text[_pos] != '{')
                throw new InvalidOperationException(_label + " must contain a top-level JSON object.");
            ParseObject(0);
            SkipWs();
            if (_pos != _text.Length)
                throw InvalidJson();
        }

        private void ParseValue(int depth)
        {
            SkipWs();
            if (_pos >= _text.Length) throw InvalidJson();
            char c = _text[_pos];
            if (c == '{') { ParseObject(depth); return; }
            if (c == '[') { ParseArray(depth); return; }
            if (c == '"') { ParseString(); return; }
            if (c == 't') { ConsumeLiteral("true"); return; }
            if (c == 'f') { ConsumeLiteral("false"); return; }
            if (c == 'n') { ConsumeLiteral("null"); return; }
            if (c == '-' || (c >= '0' && c <= '9')) { ParseNumber(); return; }
            throw InvalidJson();
        }

        private void ParseObject(int depth)
        {
            if (depth > MaxDepth) throw InvalidJson();
            _pos++; // '{'
            SkipWs();
            HashSet<string> keys = new HashSet<string>(_comparer);
            if (_pos < _text.Length && _text[_pos] == '}')
            {
                _pos++;
                return;
            }
            while (true)
            {
                if (_pos >= _text.Length || _text[_pos] != '"') throw InvalidJson();
                string key = ParseString();
                if (!keys.Add(key))
                    throw new InvalidOperationException(_label + " contains duplicate JSON properties.");
                SkipWs();
                if (_pos >= _text.Length || _text[_pos] != ':') throw InvalidJson();
                _pos++;
                ParseValue(depth + 1);
                SkipWs();
                if (_pos >= _text.Length) throw InvalidJson();
                char next = _text[_pos++];
                if (next == '}') return;
                if (next != ',') throw InvalidJson();
                SkipWs();
            }
        }

        private void ParseArray(int depth)
        {
            if (depth > MaxDepth) throw InvalidJson();
            _pos++; // '['
            SkipWs();
            if (_pos < _text.Length && _text[_pos] == ']')
            {
                _pos++;
                return;
            }
            while (true)
            {
                ParseValue(depth + 1);
                SkipWs();
                if (_pos >= _text.Length) throw InvalidJson();
                char next = _text[_pos++];
                if (next == ']') return;
                if (next != ',') throw InvalidJson();
                SkipWs();
            }
        }

        private string ParseString()
        {
            if (_pos >= _text.Length || _text[_pos] != '"') throw InvalidJson();
            _pos++;
            StringBuilder sb = new StringBuilder();
            while (_pos < _text.Length)
            {
                char c = _text[_pos++];
                if (c == '"') return sb.ToString();
                if (c < 0x20) throw InvalidJson();
                if (c == '\\')
                {
                    if (_pos >= _text.Length) throw InvalidJson();
                    char esc = _text[_pos++];
                    switch (esc)
                    {
                        case '"': sb.Append('"'); break;
                        case '\\': sb.Append('\\'); break;
                        case '/': sb.Append('/'); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'u':
                            if (_pos + 4 > _text.Length) throw InvalidJson();
                            int code;
                            if (!int.TryParse(_text.Substring(_pos, 4), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out code))
                                throw InvalidJson();
                            sb.Append((char)code);
                            _pos += 4;
                            break;
                        default:
                            throw InvalidJson();
                    }
                }
                else
                {
                    sb.Append(c);
                }
            }
            throw InvalidJson();
        }

        private void ConsumeLiteral(string literal)
        {
            if (_pos + literal.Length > _text.Length ||
                string.CompareOrdinal(_text, _pos, literal, 0, literal.Length) != 0)
                throw InvalidJson();
            _pos += literal.Length;
        }

        private void ParseNumber()
        {
            if (_pos < _text.Length && _text[_pos] == '-') _pos++;
            if (_pos >= _text.Length) throw InvalidJson();
            if (_text[_pos] == '0')
            {
                _pos++;
                if (_pos < _text.Length && _text[_pos] >= '0' && _text[_pos] <= '9') throw InvalidJson();
            }
            else if (_text[_pos] >= '1' && _text[_pos] <= '9')
            {
                while (_pos < _text.Length && _text[_pos] >= '0' && _text[_pos] <= '9') _pos++;
            }
            else
            {
                throw InvalidJson();
            }
            if (_pos < _text.Length && _text[_pos] == '.')
            {
                _pos++;
                if (_pos >= _text.Length || _text[_pos] < '0' || _text[_pos] > '9') throw InvalidJson();
                while (_pos < _text.Length && _text[_pos] >= '0' && _text[_pos] <= '9') _pos++;
            }
            if (_pos < _text.Length && (_text[_pos] == 'e' || _text[_pos] == 'E'))
            {
                _pos++;
                if (_pos < _text.Length && (_text[_pos] == '+' || _text[_pos] == '-')) _pos++;
                if (_pos >= _text.Length || _text[_pos] < '0' || _text[_pos] > '9') throw InvalidJson();
                while (_pos < _text.Length && _text[_pos] >= '0' && _text[_pos] <= '9') _pos++;
            }
        }
    }

    public static void AssertNoDuplicateJsonKeys(string rawJson, bool caseInsensitive, string label)
    {
        // Full RFC 8259 recursive-descent validation matching ServerOptions.Load (rejects comments, unquoted/single-quoted keys, trailing commas, and duplicate keys).
        StrictJsonValidator validator = new StrictJsonValidator(rawJson, caseInsensitive, label);
        validator.ValidateRootObject();
    }

    private static bool IsDriveOrShareRoot(string fullPath)
    {
        string trimmed = fullPath.TrimEnd('\\', '/');
        string root = (Path.GetPathRoot(fullPath) ?? string.Empty).TrimEnd('\\', '/');
        return string.Equals(trimmed, root, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizePath(string path, bool isDirectory)
    {
        string full = Path.GetFullPath(path);
        return (isDirectory && !IsDriveOrShareRoot(full)) ? full.TrimEnd('\\', '/') : full;
    }

    private static string[] SplitSegments(string normalized, out string root)
    {
        root = Path.GetPathRoot(normalized) ?? string.Empty;
        string remainder = normalized.Length > root.Length
            ? normalized.Substring(root.Length).TrimStart('\\', '/')
            : string.Empty;
        return string.IsNullOrEmpty(remainder)
            ? new string[0]
            : remainder.Split(new char[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
    }

    public static bool AreSamePathIdentity(string firstPath, string secondPath, bool isDirectory)
    {
        if (string.IsNullOrWhiteSpace(firstPath) || string.IsNullOrWhiteSpace(secondPath))
            return false;
        string full1 = NormalizePath(firstPath, isDirectory);
        string full2 = NormalizePath(secondPath, isDirectory);
        if (string.Equals(full1, full2, StringComparison.Ordinal)) return true;
        if (!string.Equals(full1, full2, StringComparison.OrdinalIgnoreCase)) return false;

        string root1;
        string root2;
        string[] segs1 = SplitSegments(full1, out root1);
        string[] segs2 = SplitSegments(full2, out root2);
        if (!string.Equals(root1, root2, StringComparison.OrdinalIgnoreCase) || segs1.Length != segs2.Length)
            return false;

        string parentDir = root1;
        for (int i = 0; i < segs1.Length; i++)
        {
            string s1 = segs1[i];
            string s2 = segs2[i];
            bool segIsDir = isDirectory || i < segs1.Length - 1;
            if (!string.Equals(s1, s2, StringComparison.Ordinal))
            {
                bool? cs = TryQueryDirectoryCaseSensitive(parentDir);
                if (cs == true) return false;
                if (cs == null)
                {
                    string p1 = Path.Combine(parentDir, s1);
                    string p2 = Path.Combine(parentDir, s2);
                    bool e1 = segIsDir ? Directory.Exists(p1) : File.Exists(p1);
                    bool e2 = segIsDir ? Directory.Exists(p2) : File.Exists(p2);
                    if (!(e1 && e2 && TryAreSameEntry(p1, p2) == true))
                        return false;
                }
            }
            parentDir = Path.Combine(parentDir, s1);
        }
        return true;
    }

    private static bool HasAnyReparsePoint(string fullPath)
    {
        try
        {
            for (FileInfo item = new FileInfo(fullPath); item != null; item = item.Directory != null ? new FileInfo(item.Directory.FullName) : null)
            {
                if ((File.Exists(item.FullName) || Directory.Exists(item.FullName)) &&
                    (File.GetAttributes(item.FullName) & FileAttributes.ReparsePoint) != 0)
                    return true;
            }
            return false;
        }
        catch
        {
            return true;
        }
    }

    public static FileStream OpenFileStreamNoLinks(string path)
    {
        string fullPath = Path.GetFullPath(path);
        if (HasAnyReparsePoint(fullPath))
            throw new ArgumentException("Reparse points and symbolic links are not allowed: " + fullPath);

        SafeFileHandle handle = CreateFileW(
            ToNativePath(fullPath),
            GenericRead,
            FileShareAll,
            IntPtr.Zero,
            OpenExisting,
            FileFlagBackupSemantics | FileFlagOpenReparsePoint,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            int err = Marshal.GetLastWin32Error();
            handle.Dispose();
            if (err == 2 || err == 3)
                throw new FileNotFoundException("File was not found.", fullPath);
            if (err == 5)
                throw new UnauthorizedAccessException("Access denied.");
            throw new IOException("Unable to open file.");
        }

        try
        {
            ByHandleFileInformation info;
            if (!GetFileInformationByHandle(handle, out info))
                throw new IOException("Unable to verify opened file handle.");
            if ((info.FileAttributes & FileAttributeReparsePoint) != 0)
                throw new ArgumentException("Reparse points and symbolic links are not allowed: " + fullPath);
            if ((info.FileAttributes & FileAttributeDirectory) != 0)
                throw new IOException("Path is a directory.");

            string finalPath = TryGetFinalPath(handle);
            string expectedPath = ExpandLongPath(fullPath);
            if (string.IsNullOrEmpty(finalPath) ||
                !AreSamePathIdentity(finalPath, expectedPath, false) ||
                HasAnyReparsePoint(finalPath))
                throw new ArgumentException("Reparse points and symbolic links are not allowed: " + fullPath);

            return new FileStream(handle, FileAccess.Read);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }
}
'@
}

function Test-NoReparsePoint([string]$FullPath) {
    for ($cur = [IO.DirectoryInfo]::new($FullPath); $null -ne $cur; $cur = $cur.Parent) {
        if ($cur.Exists -and (($cur.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0)) {
            throw "Reparse points and symbolic links are not allowed: $($cur.FullName)"
        }
    }
    if ((Test-Path -LiteralPath $FullPath -PathType Leaf) -and (((Get-Item -LiteralPath $FullPath -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0)) {
        throw "Reparse points and symbolic links are not allowed: $FullPath"
    }
}

function Test-HasReparsePoint([string]$FullPath) {
    try {
        Test-NoReparsePoint $FullPath
        return $false
    } catch {
        return $true
    }
}

function Test-IsAbsolutePath([string]$PathValue) {
    if ([string]::IsNullOrWhiteSpace($PathValue)) { return $false }
    return ($PathValue -match '^[A-Za-z]:[\\/]') -or ($PathValue -match '^(\\\\|//)[^\\/]+[\\/][^\\/]+')
}

function Test-IsDriveOrShareRoot([string]$PathValue) {
    $full = [IO.Path]::GetFullPath($PathValue)
    $root = [IO.Path]::GetPathRoot($full)
    if ([string]::IsNullOrEmpty($root)) { return $false }
    return [string]::Equals($full.TrimEnd('\', '/'), $root.TrimEnd('\', '/'), [StringComparison]::OrdinalIgnoreCase)
}

function Normalize-ComparisonPath([string]$RawPath, [string]$BaseDir) {
    if ([string]::IsNullOrWhiteSpace($RawPath)) { return $null }
    # Preserve ambiguous drive-relative paths like "C:Mappings" untouched so migration never mis-prunes them.
    if ($RawPath -match '^[A-Za-z]:(?![\\/])') { return $null }
    $resolved = if (Test-IsAbsolutePath $RawPath) {
        [IO.Path]::GetFullPath($RawPath)
    } elseif ($RawPath -match '^[\\/]') {
        $baseRoot = [IO.Path]::GetPathRoot($BaseDir)
        [IO.Path]::GetFullPath((Join-Path $baseRoot $RawPath.TrimStart('\', '/')))
    } else {
        [IO.Path]::GetFullPath((Join-Path $BaseDir $RawPath))
    }
    if (Test-IsDriveOrShareRoot $resolved) { return $resolved }
    return $resolved.TrimEnd('\', '/')
}

function Test-PathListContains([string[]]$PathList, [string]$CandidatePath, [bool]$IsDirectory) {
    foreach ($existing in @($PathList)) {
        if ([FModelMcpNativeFile]::AreSamePathIdentity($existing, $CandidatePath, $IsDirectory)) {
            return $true
        }
    }
    return $false
}

function New-NormalizedPathList([string[]]$Paths, [string]$BaseDir, [bool]$IsDirectory = $true) {
    $list = @()
    foreach ($p in @($Paths)) {
        $norm = Normalize-ComparisonPath $p $BaseDir
        if ($null -ne $norm -and !(Test-PathListContains $list $norm $IsDirectory)) {
            $list += $norm
        }
    }
    return ,$list
}

function Get-OrdinalJsonProperty([object]$InputObject, [string]$PropertyName) {
    if ($null -eq $InputObject -or !($InputObject -is [pscustomobject])) { return $null }
    foreach ($p in $InputObject.PSObject.Properties) {
        if ([string]::Equals($p.Name, $PropertyName, [StringComparison]::Ordinal)) { return $p }
    }
    return $null
}

function Get-ConfigJsonProperty([object]$ConfigObject, [string]$PropertyName) {
    if ($null -eq $ConfigObject -or !($ConfigObject -is [pscustomobject])) { return $null }
    $matches = @($ConfigObject.PSObject.Properties | Where-Object { [string]::Equals($_.Name, $PropertyName, [StringComparison]::OrdinalIgnoreCase) })
    if ($matches.Count -gt 1) {
        throw "Configuration contains duplicate properties matching '$PropertyName'."
    }
    if ($matches.Count -eq 1) { return $matches[0] }
    return $null
}

function Set-ConfigJsonProperty([object]$ConfigObject, [string]$CanonicalName, [object]$Value) {
    foreach ($p in @($ConfigObject.PSObject.Properties | Where-Object {
        [string]::Equals($_.Name, $CanonicalName, [StringComparison]::OrdinalIgnoreCase) -and
        ![string]::Equals($_.Name, $CanonicalName, [StringComparison]::Ordinal)
    })) {
        $ConfigObject.PSObject.Properties.Remove($p.Name)
    }
    $ConfigObject | Add-Member -NotePropertyName $CanonicalName -NotePropertyValue $Value -Force
}

$script:AllowedServerConfigProperties = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($allowedName in @('inputRoots', 'outputRoot', 'oodleLibrary', 'fmodelSettingsPath', 'additionalFModelSettingsPaths', 'trustSavedGameRoots', 'maxSessions', 'maxJobs', 'maxBatchAssets', 'maxReadBytes', 'maxResponseChars')) {
    [void]$script:AllowedServerConfigProperties.Add($allowedName)
}

function Assert-ValidServerConfigProperties([object]$ConfigObject, [string]$Label) {
    if ($null -eq $ConfigObject -or !($ConfigObject -is [pscustomobject])) {
        throw "$Label must contain a top-level JSON object."
    }
    foreach ($p in $ConfigObject.PSObject.Properties) {
        if (!$script:AllowedServerConfigProperties.Contains($p.Name)) {
            throw "$Label contains an unknown configuration property."
        }
    }
}

function Test-StrictJsonTrue([object]$ConfigObject, [string]$PropertyName) {
    # Match ServerOptions.cs (System.Text.Json PropertyNameCaseInsensitive = true, non-nullable bool: null/non-bool rejected).
    $prop = Get-ConfigJsonProperty $ConfigObject $PropertyName
    if ($null -eq $prop) { return $false }
    if ($null -eq $prop.Value -or !($prop.Value -is [bool])) {
        throw "Configuration property '$PropertyName' must be a JSON boolean (true or false)."
    }
    return ([bool]$prop.Value -eq $true)
}

function Assert-JsonRootObjectText([string]$RawJson, [string]$Label) {
    if ($null -eq $RawJson) {
        throw "$Label contains invalid JSON and could not be parsed."
    }
    $trimmed = $RawJson.TrimStart([char]0xFEFF, [char]' ', [char]"`t", [char]"`r", [char]"`n")
    if (!$trimmed.StartsWith('{')) {
        throw "$Label must contain a top-level JSON object."
    }
}

function ConvertFrom-JsonObjectStrict([string]$RawJson, [string]$Label) {
    # Reject top-level arrays/primitives on both Windows PowerShell 5.1 and PowerShell 7 (which otherwise unrolls single-element arrays).
    Assert-JsonRootObjectText $RawJson $Label
    $parsed = $null
    try {
        # Never propagate raw ConvertFrom-Json exception text on Windows PowerShell 5.1, which can echo secret JSON contents.
        if ($PSVersionTable.PSVersion.Major -ge 7) {
            $parsed = ConvertFrom-Json -InputObject $RawJson -NoEnumerate
        } else {
            $parsed = ConvertFrom-Json -InputObject $RawJson
        }
    } catch {
        throw "$Label contains invalid JSON and could not be parsed."
    }
    if ($null -eq $parsed -or !($parsed -is [pscustomobject])) {
        throw "$Label must contain a top-level JSON object."
    }
    return $parsed
}

function Read-BoundedUtf8Text([string]$FilePath, [int64]$MaxSingleBytes, [int64]$RemainingTotalBytes, [string]$Label) {
    $effectiveLimit = [Math]::Min($MaxSingleBytes, [Math]::Max([int64]0, $RemainingTotalBytes))
    $stream = $null
    $mem = $null
    [int64]$bytesRead = 0
    try {
        # Bind reparse-point & final-path verification directly to the opened Windows handle (no check/open TOCTOU).
        $stream = [FModelMcpNativeFile]::OpenFileStreamNoLinks($FilePath)
        $mem = [IO.MemoryStream]::new()
        $buf = New-Object byte[] 65536
        while ($true) {
            $maxNext = ($effectiveLimit - $bytesRead) + 1
            $toRead = [int][Math]::Min([int64]$buf.Length, $maxNext)
            $n = $stream.Read($buf, 0, $toRead)
            if ($n -eq 0) { break }
            $bytesRead += $n
            if ($bytesRead -gt $MaxSingleBytes) {
                return [pscustomobject]@{ Ok = $false; Status = 'single_limit'; BytesRead = $bytesRead; Text = $null; Message = $null }
            }
            if ($bytesRead -gt $effectiveLimit) {
                return [pscustomobject]@{ Ok = $false; Status = 'cumulative_limit'; BytesRead = $bytesRead; Text = $null; Message = $null }
            }
            $mem.Write($buf, 0, $n)
        }
        $mem.Position = 0
        $reader = [IO.StreamReader]::new($mem, [Text.UTF8Encoding]::new($false, $false), $true)
        try {
            $text = $reader.ReadToEnd()
        } finally {
            $reader.Dispose()
        }
        if ($text.Length -gt $MaxSingleBytes) {
            return [pscustomobject]@{ Ok = $false; Status = 'single_limit'; BytesRead = $bytesRead; Text = $null; Message = $null }
        }
        return [pscustomobject]@{ Ok = $true; Status = 'ok'; BytesRead = $bytesRead; Text = $text; Message = $null }
    } catch [ArgumentException] {
        return [pscustomobject]@{ Ok = $false; Status = 'link_error'; BytesRead = $bytesRead; Text = $null; Message = $_.Exception.Message }
    } catch {
        return [pscustomobject]@{ Ok = $false; Status = 'io_error'; BytesRead = $bytesRead; Text = $null; Message = $null }
    } finally {
        if ($null -ne $mem) { $mem.Dispose() }
        if ($null -ne $stream) { $stream.Dispose() }
    }
}

[int64]$script:InstallerSettingsBytesRead = 0
$script:ValidatedAdditionalSettingsCache = @()

function Get-CachedValidatedSettings([string]$FilePath) {
    foreach ($entry in @($script:ValidatedAdditionalSettingsCache)) {
        if ([FModelMcpNativeFile]::AreSamePathIdentity($entry.Path, $FilePath, $false)) {
            return $entry.Parsed
        }
    }
    return $null
}

function Read-SettingsUtf8WithSharedBudget([string]$FilePath, [string]$Label) {
    $remaining = $MaxTotalSettingsBytes - $script:InstallerSettingsBytesRead
    if ($remaining -le 0) {
        return [pscustomobject]@{ Ok = $false; Status = 'cumulative_limit'; BytesRead = [int64]0; Text = $null; Message = $null }
    }
    $res = Read-BoundedUtf8Text $FilePath $MaxSingleSettingsBytes $remaining $Label
    # Single shared 64 MiB cumulative settings budget across the entire Install-Mcp.ps1 invocation.
    $script:InstallerSettingsBytesRead += $res.BytesRead
    return $res
}

function Read-JsonFileUtf8([string]$FilePath, [string]$Label, [int64]$MaxBytes = 16777216, [bool]$RejectCaseInsensitiveDuplicates = $false) {
    $readRes = Read-BoundedUtf8Text $FilePath $MaxBytes $MaxBytes $Label
    if (!$readRes.Ok) {
        if ($readRes.Status -eq 'link_error') { throw $readRes.Message }
        if ($readRes.Status -eq 'single_limit') { throw "$Label exceeds the 16 MiB limit." }
        throw "Unable to read $Label."
    }
    if ($RejectCaseInsensitiveDuplicates) {
        [FModelMcpNativeFile]::AssertNoDuplicateJsonKeys($readRes.Text, $true, $Label)
    }
    $parsedObj = ConvertFrom-JsonObjectStrict $readRes.Text $Label
    if ($RejectCaseInsensitiveDuplicates) {
        Assert-ValidServerConfigProperties $parsedObj $Label
    }
    return $parsedObj
}

function Get-ValidSavedFModelDirs([object]$DesktopSettings) {
    if ($null -eq $DesktopSettings -or !($DesktopSettings -is [pscustomobject])) {
        return
    }
    # Match runtime Newtonsoft.Json JObject["PerDirectory"] ordinal case-sensitive lookup.
    $perDirProp = Get-OrdinalJsonProperty $DesktopSettings 'PerDirectory'
    if ($null -eq $perDirProp -or !($perDirProp.Value -is [pscustomobject])) {
        return
    }
    $entries = @($perDirProp.Value.PSObject.Properties)
    # Match runtime PathPolicy.ReadTrustedSavedRoots 100-entry cap per settings file.
    if ($entries.Count -gt 100) {
        return
    }
    foreach ($prop in $entries) {
        if (!($prop.Value -is [pscustomobject])) {
            continue
        }
        # Match runtime JObject["GameDirectory"]: any string (including blank/whitespace) is used verbatim without falling back to the entry key name.
        $gameDirProp = Get-OrdinalJsonProperty $prop.Value 'GameDirectory'
        $dirCandidate = if ($null -ne $gameDirProp -and $gameDirProp.Value -is [string]) {
            [string]$gameDirProp.Value
        } else {
            [string]$prop.Name
        }
        if ($dirCandidate -and (Test-IsAbsolutePath $dirCandidate)) {
            $fullCandidate = [IO.Path]::GetFullPath($dirCandidate)
            if (!(Test-IsDriveOrShareRoot $fullCandidate) -and (Test-Path -LiteralPath $fullCandidate -PathType Container) -and !(Test-HasReparsePoint $fullCandidate)) {
                Write-Output $fullCandidate
            }
        }
    }
}

function Get-RuntimeAuthorizedFModelDirs([string]$PrimaryPath, [string[]]$AdditionalPaths, [bool]$RequirePrimaryValid) {
    $seenSources = @()
    $orderedSources = @()
    if (![string]::IsNullOrWhiteSpace($PrimaryPath)) {
        $fullPrimary = [IO.Path]::GetFullPath($PrimaryPath)
        if (!(Test-PathListContains $seenSources $fullPrimary $false)) {
            $seenSources += $fullPrimary
            $orderedSources += [pscustomobject]@{ Path = $fullPrimary; IsPrimary = $true }
        }
    }
    foreach ($extra in @($AdditionalPaths)) {
        if ([string]::IsNullOrWhiteSpace($extra)) { continue }
        $fullExtra = [IO.Path]::GetFullPath($extra)
        if (!(Test-PathListContains $seenSources $fullExtra $false)) {
            $seenSources += $fullExtra
            $orderedSources += [pscustomobject]@{ Path = $fullExtra; IsPrimary = $false }
        }
        if ($orderedSources.Count -ge 17) { break }
    }

    $seenDirs = @()
    $validDirs = @()
    $primarySettings = $null

    foreach ($src in $orderedSources) {
        $srcPath = $src.Path
        $isPrimary = [bool]$src.IsPrimary
        $label = if ($isPrimary) { 'FModel settings file' } else { 'Additional FModel settings file' }
        if (Test-HasReparsePoint $srcPath) {
            throw "Reparse points and symbolic links are not allowed: $srcPath"
        }
        $cachedParsed = Get-CachedValidatedSettings $srcPath
        if ($null -ne $cachedParsed) {
            $parsed = $cachedParsed
        } else {
            if (!(Test-Path -LiteralPath $srcPath -PathType Leaf)) {
                if ($isPrimary -and $RequirePrimaryValid) {
                    throw 'FModel settings were not found. Open a game in FModel and save its settings first.'
                }
                continue
            }
            $readRes = Read-SettingsUtf8WithSharedBudget $srcPath $label
            if (!$readRes.Ok) {
                if ($readRes.Status -eq 'link_error') { throw $readRes.Message }
                if ($isPrimary -and $RequirePrimaryValid) {
                    if ($readRes.Status -eq 'single_limit') { throw 'FModel settings exceed the 16 MiB limit.' }
                    if ($readRes.Status -eq 'cumulative_limit') { throw 'FModel settings sources exceed the cumulative 64 MiB limit.' }
                    throw "Unable to read $label."
                }
                continue
            }
            $parsed = $null
            try {
                $parsed = ConvertFrom-JsonObjectStrict $readRes.Text $label
            } catch {
                if ($isPrimary -and $RequirePrimaryValid) { throw }
                continue
            }
        }
        if ($isPrimary) { $primarySettings = $parsed }
        foreach ($dir in @(Get-ValidSavedFModelDirs $parsed)) {
            if (!(Test-PathListContains $seenDirs $dir $true)) {
                $seenDirs += $dir
                $validDirs += $dir
            }
        }
    }

    return [pscustomobject]@{
        ValidDirs = $validDirs
        PrimarySettings = $primarySettings
    }
}

function Try-ConnectCachedOodle([object]$DesktopSettings, [object]$ConfigObject) {
    $existingOodleProp = Get-ConfigJsonProperty $ConfigObject 'oodleLibrary'
    if ($null -eq $DesktopSettings -or ($null -ne $existingOodleProp -and $existingOodleProp.Value)) {
        return $false
    }
    $outProp = Get-OrdinalJsonProperty $DesktopSettings 'OutputDirectory'
    if ($null -eq $outProp -or !($outProp.Value -is [string]) -or !(Test-IsAbsolutePath $outProp.Value)) {
        return $false
    }
    $fullOut = [IO.Path]::GetFullPath($outProp.Value)
    if ((Test-IsDriveOrShareRoot $fullOut) -or (Test-HasReparsePoint $fullOut)) {
        return $false
    }
    $oodlePath = Join-Path (Join-Path $fullOut '.data') 'oodle-data-shared.dll'
    if ((Test-Path -LiteralPath $oodlePath -PathType Leaf) -and !(Test-HasReparsePoint $oodlePath)) {
        Set-ConfigJsonProperty $ConfigObject 'oodleLibrary' ([IO.Path]::GetFullPath($oodlePath))
        return $true
    }
    return $false
}

$defaultInputsDir = Join-Path $InstallRoot 'Inputs'
$configPath = Join-Path $InstallRoot 'config.json'
$configBaseDir = [IO.Path]::GetDirectoryName($configPath)
$existingConfig = Test-Path -LiteralPath $configPath
$configChanged = !$existingConfig
if ($existingConfig) {
    Test-NoReparsePoint $configPath
    $config = Read-JsonFileUtf8 $configPath 'Existing MCP configuration file' $MaxSingleSettingsBytes $true
} else {
    $config = [pscustomobject]@{
        inputRoots = @($defaultInputsDir)
        outputRoot = (Join-Path $InstallRoot 'Exports')
        oodleLibrary = $null
        trustSavedGameRoots = $false
        maxSessions = 4
        maxJobs = 32
        maxBatchAssets = 500
        maxReadBytes = 268435456
        maxResponseChars = 100000
    }
}
if ($PSBoundParameters.ContainsKey('InputRoots')) {
    if (!$InputRoots -or $InputRoots.Count -eq 0) { throw 'InputRoots cannot be empty.' }
    $resolvedRoots = @($InputRoots | ForEach-Object {
        if (!(Test-IsAbsolutePath $_)) { throw "Input root must be absolute: $_" }
        $root = [IO.Path]::GetFullPath($_)
        if (Test-IsDriveOrShareRoot $root) { throw "Input root cannot be a drive or share root: $root" }
        Test-NoReparsePoint $root
        if (!(Test-Path -LiteralPath $root -PathType Container)) { throw "Input directory does not exist: $root" }
        $root
    })
    Set-ConfigJsonProperty $config 'inputRoots' $resolvedRoots
    $configChanged = $true
}
if ($PSBoundParameters.ContainsKey('OutputRoot')) {
    if (!(Test-IsAbsolutePath $OutputRoot)) { throw 'OutputRoot must be an absolute directory path.' }
    $resolvedOutput = [IO.Path]::GetFullPath($OutputRoot)
    if (Test-IsDriveOrShareRoot $resolvedOutput) { throw "OutputRoot cannot be a drive or share root: $resolvedOutput" }
    Test-NoReparsePoint $resolvedOutput
    Set-ConfigJsonProperty $config 'outputRoot' $resolvedOutput
    $configChanged = $true
}
if ($PSBoundParameters.ContainsKey('AdditionalFModelSettingsPaths')) {
    $rawAdditional = @($AdditionalFModelSettingsPaths)
    if ($rawAdditional.Count -gt 16) {
        throw 'At most 16 additionalFModelSettingsPaths are allowed.'
    }
    $resolvedAdditional = @()
    foreach ($extraPath in $rawAdditional) {
        if (!(Test-IsAbsolutePath $extraPath)) { throw "AdditionalFModelSettingsPaths entries must be absolute: $extraPath" }
        $fullExtra = [IO.Path]::GetFullPath($extraPath)
        Test-NoReparsePoint $fullExtra
        if (!(Test-Path -LiteralPath $fullExtra -PathType Leaf)) { throw "Additional FModel settings file was not found: $fullExtra" }
        $cachedExtra = Get-CachedValidatedSettings $fullExtra
        if ($null -eq $cachedExtra) {
            $extraRead = Read-SettingsUtf8WithSharedBudget $fullExtra 'Additional FModel settings file'
            if (!$extraRead.Ok) {
                if ($extraRead.Status -eq 'link_error') { throw $extraRead.Message }
                if ($extraRead.Status -eq 'single_limit') { throw "Additional FModel settings file exceeds the 16 MiB limit: $fullExtra" }
                if ($extraRead.Status -eq 'cumulative_limit') { throw 'Additional FModel settings files exceed the cumulative 64 MiB limit.' }
                throw "Unable to read Additional FModel settings file: $fullExtra"
            }
            $parsedExtra = ConvertFrom-JsonObjectStrict $extraRead.Text 'Additional FModel settings file'
            $script:ValidatedAdditionalSettingsCache += [pscustomobject]@{ Path = $fullExtra; Parsed = $parsedExtra }
        }
        $resolvedAdditional += $fullExtra
    }
    Set-ConfigJsonProperty $config 'additionalFModelSettingsPaths' $resolvedAdditional
    $configChanged = $true
}

$defaultFModelSettings = Join-Path ([Environment]::GetFolderPath('ApplicationData')) 'FModel/AppSettings.json'
$hasConfiguredPrimarySettings = $false
$existingSettingsProp = if ($existingConfig) { Get-ConfigJsonProperty $config 'fmodelSettingsPath' } else { $null }
if ($PSBoundParameters.ContainsKey('FModelSettingsPath') -and ![string]::IsNullOrWhiteSpace($FModelSettingsPath)) {
    $FModelSettingsPath = [IO.Path]::GetFullPath($FModelSettingsPath)
    $hasConfiguredPrimarySettings = $true
} elseif ($null -ne $existingSettingsProp -and $existingSettingsProp.Value) {
    $rawSavedSettingsPath = [string]$existingSettingsProp.Value
    $resolvedExistingSettings = Normalize-ComparisonPath $rawSavedSettingsPath $configBaseDir
    $FModelSettingsPath = if ($resolvedExistingSettings) { $resolvedExistingSettings } else { $rawSavedSettingsPath }
    $hasConfiguredPrimarySettings = $true
} else {
    $FModelSettingsPath = $defaultFModelSettings
}
$effectiveAdditionalSettings = @()
$existingAdditionalProp = Get-ConfigJsonProperty $config 'additionalFModelSettingsPaths'
if ($null -ne $existingAdditionalProp -and $existingAdditionalProp.Value) {
    foreach ($rawExtra in @($existingAdditionalProp.Value)) {
        $normExtra = Normalize-ComparisonPath ([string]$rawExtra) $configBaseDir
        if ($normExtra) { $effectiveAdditionalSettings += $normExtra }
    }
}

$existingDynamicTrust = if ($existingConfig) { Test-StrictJsonTrue $config 'trustSavedGameRoots' } else { $false }
$useDynamicTrust = [bool]($TrustSavedGameRoots -or $existingDynamicTrust)
$wantsLegacyRootMigration = !$PSBoundParameters.ContainsKey('InputRoots') -and ($PSBoundParameters.ContainsKey('MigrateLegacyRoots') -and $MigrateLegacyRoots)
if ($wantsLegacyRootMigration -and !$useDynamicTrust) {
    throw 'Pass -TrustSavedGameRoots (or enable trustSavedGameRoots in config.json) when using -MigrateLegacyRoots so saved FModel roots remain authorized after pruning static inputRoots.'
}

$validSavedDirsForHint = @()
$shouldConnectFModel = $ImportFModel -or $TrustSavedGameRoots -or $PSBoundParameters.ContainsKey('FModelSettingsPath') -or
    (!$existingConfig -and !$PSBoundParameters.ContainsKey('InputRoots') -and (Test-Path -LiteralPath $FModelSettingsPath))

if ($shouldConnectFModel -or $wantsLegacyRootMigration) {
    if ($useDynamicTrust) {
        $primaryForCheck = if ($hasConfiguredPrimarySettings -or $ImportFModel -or $PSBoundParameters.ContainsKey('FModelSettingsPath') -or ($effectiveAdditionalSettings.Count -eq 0)) {
            $FModelSettingsPath
        } else {
            $null
        }
        $requirePrimaryValid = [bool]($ImportFModel -or $PSBoundParameters.ContainsKey('FModelSettingsPath') -or (($TrustSavedGameRoots -or $wantsLegacyRootMigration) -and ($hasConfiguredPrimarySettings -or $effectiveAdditionalSettings.Count -eq 0)))
        $authSummary = Get-RuntimeAuthorizedFModelDirs $primaryForCheck $effectiveAdditionalSettings $requirePrimaryValid
        $validSavedDirs = @($authSummary.ValidDirs)
        $validSavedDirsForHint = $validSavedDirs
        if ($validSavedDirs.Count -gt 0) {
            if ($primaryForCheck -and $null -ne $authSummary.PrimarySettings) {
                Set-ConfigJsonProperty $config 'fmodelSettingsPath' ([IO.Path]::GetFullPath($primaryForCheck))
            }
            Set-ConfigJsonProperty $config 'trustSavedGameRoots' $true
            $null = Try-ConnectCachedOodle $authSummary.PrimarySettings $config
            $configChanged = $true
            Write-Host "Connected saved FModel profiles dynamically: $($validSavedDirs.Count) game folder(s) trusted via trustSavedGameRoots"
            $selectedDirProp = Get-OrdinalJsonProperty $authSummary.PrimarySettings 'GameDirectory'
            if ($null -ne $selectedDirProp -and $selectedDirProp.Value -is [string] -and ![string]::IsNullOrWhiteSpace($selectedDirProp.Value)) {
                Write-Host "Selected game directory: $($selectedDirProp.Value)"
            }
            Write-Host 'Saved keys and directories are evaluated dynamically by the server; they are not baked into static inputRoots.'
        } elseif ($ImportFModel -or $TrustSavedGameRoots -or $PSBoundParameters.ContainsKey('FModelSettingsPath') -or $wantsLegacyRootMigration) {
            throw 'No runtime-authorized saved FModel game directory was found (settings missing, invalid, over 16/64 MiB or 100-entry limit, or PerDirectory has no valid object entries). Existing static inputRoots were preserved.'
        }
    } else {
        # Default static mode preserves upstream SECURITY.md behavior: trustSavedGameRoots stays false and only the selected game/mapping roots are added to static inputRoots.
        $FModelSettingsPath = [IO.Path]::GetFullPath($FModelSettingsPath)
        Test-NoReparsePoint $FModelSettingsPath
        if (!(Test-Path -LiteralPath $FModelSettingsPath -PathType Leaf)) {
            throw 'FModel settings were not found. Open a game in FModel and save its settings first.'
        }
        $cachedPrimary = Get-CachedValidatedSettings $FModelSettingsPath
        if ($null -ne $cachedPrimary) {
            $desktopSettings = $cachedPrimary
        } else {
            $primaryRead = Read-SettingsUtf8WithSharedBudget $FModelSettingsPath 'FModel settings file'
            if (!$primaryRead.Ok) {
                if ($primaryRead.Status -eq 'link_error') { throw $primaryRead.Message }
                if ($primaryRead.Status -eq 'single_limit') { throw 'FModel settings exceed the 16 MiB limit.' }
                if ($primaryRead.Status -eq 'cumulative_limit') { throw 'FModel settings sources exceed the cumulative 64 MiB limit.' }
                throw 'Unable to read FModel settings file.'
            }
            $desktopSettings = ConvertFrom-JsonObjectStrict $primaryRead.Text 'FModel settings file'
        }
        $gameDirProp = Get-OrdinalJsonProperty $desktopSettings 'GameDirectory'
        $gameDirectory = if ($null -ne $gameDirProp -and $gameDirProp.Value -is [string]) { [string]$gameDirProp.Value } else { '' }
        if ($gameDirectory -and (Test-IsAbsolutePath $gameDirectory) -and (Test-Path -LiteralPath $gameDirectory -PathType Container)) {
            $fullGameDir = [IO.Path]::GetFullPath($gameDirectory)
            if (Test-IsDriveOrShareRoot $fullGameDir) { throw "Selected FModel game directory cannot be a drive or share root: $fullGameDir" }
            Test-NoReparsePoint $fullGameDir
            $perDirProp = Get-OrdinalJsonProperty $desktopSettings 'PerDirectory'
            $profile = $null
            if ($null -ne $perDirProp -and $perDirProp.Value -is [pscustomobject]) {
                $profileProp = Get-OrdinalJsonProperty $perDirProp.Value $gameDirectory
                if ($null -ne $profileProp -and $profileProp.Value -is [pscustomobject]) {
                    $profile = $profileProp.Value
                }
            }
            if (!$profile) { throw 'FModel has no saved profile for its selected directory. Save its settings first.' }
            $existingInputRootsProp = Get-ConfigJsonProperty $config 'inputRoots'
            $roots = @(if ($null -ne $existingInputRootsProp -and $null -ne $existingInputRootsProp.Value) { $existingInputRootsProp.Value } else { @() }) + @($fullGameDir)
            $endpointsProp = Get-OrdinalJsonProperty $profile 'Endpoints'
            $mappingEndpoint = if ($null -ne $endpointsProp) { @($endpointsProp.Value) | Select-Object -Skip 1 -First 1 } else { $null }
            if ($mappingEndpoint -is [pscustomobject]) {
                $overwriteProp = Get-OrdinalJsonProperty $mappingEndpoint 'Overwrite'
                $filePathProp = Get-OrdinalJsonProperty $mappingEndpoint 'FilePath'
                if ($null -ne $overwriteProp -and ($overwriteProp.Value -is [bool]) -and ([bool]$overwriteProp.Value -eq $true) -and
                    $null -ne $filePathProp -and ($filePathProp.Value -is [string]) -and (Test-IsAbsolutePath $filePathProp.Value) -and
                    (Test-Path -LiteralPath $filePathProp.Value -PathType Leaf) -and !(Test-HasReparsePoint $filePathProp.Value)) {
                    $mappingDir = [IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($filePathProp.Value))
                    if ($mappingDir -and !(Test-IsDriveOrShareRoot $mappingDir) -and !(Test-HasReparsePoint $mappingDir)) {
                        $roots += $mappingDir
                    }
                }
            }
            $outProp = Get-OrdinalJsonProperty $desktopSettings 'OutputDirectory'
            if ($null -ne $outProp -and ($outProp.Value -is [string]) -and (Test-IsAbsolutePath $outProp.Value)) {
                $fullOut = [IO.Path]::GetFullPath($outProp.Value)
                if (!(Test-IsDriveOrShareRoot $fullOut) -and !(Test-HasReparsePoint $fullOut)) {
                    $mappingsRoot = Join-Path (Join-Path $fullOut '.data') 'mappings'
                    if ((Test-Path -LiteralPath $mappingsRoot -PathType Container) -and !(Test-HasReparsePoint $mappingsRoot)) {
                        $roots += [IO.Path]::GetFullPath($mappingsRoot)
                    }
                }
            }
            $null = Try-ConnectCachedOodle $desktopSettings $config
            $seenStatic = @()
            $uniqueRoots = @()
            foreach ($r in $roots) {
                $normR = Normalize-ComparisonPath ([string]$r) $configBaseDir
                if ($null -ne $normR) {
                    if (!(Test-PathListContains $seenStatic $normR $true)) {
                        $seenStatic += $normR
                        $uniqueRoots += [string]$r
                    }
                } elseif (@($uniqueRoots | Where-Object { [string]::Equals([string]$_, [string]$r, [StringComparison]::Ordinal) }).Count -eq 0) {
                    $uniqueRoots += [string]$r
                }
            }
            Set-ConfigJsonProperty $config 'inputRoots' $uniqueRoots
            Set-ConfigJsonProperty $config 'fmodelSettingsPath' $FModelSettingsPath
            Set-ConfigJsonProperty $config 'trustSavedGameRoots' $false
            $configChanged = $true
            $gameNameProp = Get-OrdinalJsonProperty $profile 'GameName'
            $gameNameText = if ($null -ne $gameNameProp -and $gameNameProp.Value -is [string] -and ![string]::IsNullOrWhiteSpace($gameNameProp.Value)) { $gameNameProp.Value } else { $fullGameDir }
            Write-Host "Connected saved FModel profile: $gameNameText"
            Write-Host "Allowed game directory: $fullGameDir"
            Write-Host 'Saved keys are read directly by the server when opening a saved game; they are not copied into MCP configuration.'
        } elseif ($ImportFModel -or $PSBoundParameters.ContainsKey('FModelSettingsPath')) {
            throw 'The selected FModel game directory does not exist.'
        }
    }
}

# Only prune static inputRoots when -MigrateLegacyRoots is explicitly supplied; never infer deletions from AppSettings.json.
if (!$PSBoundParameters.ContainsKey('InputRoots')) {
    $inputRootsProp = Get-ConfigJsonProperty $config 'inputRoots'
    $currentInputRoots = if ($null -ne $inputRootsProp -and $null -ne $inputRootsProp.Value) { @($inputRootsProp.Value) } else { @() }
    if ($wantsLegacyRootMigration) {
        $pruneList = New-NormalizedPathList @($MigrateLegacyRoots) $configBaseDir $true
        $rawBefore = @($currentInputRoots | ForEach-Object { [string]$_ })
        $keptRoots = @()
        foreach ($rawEntry in $rawBefore) {
            $normEntry = Normalize-ComparisonPath $rawEntry $configBaseDir
            if ($null -eq $normEntry) {
                Write-Warning "Preserved unaligned input root '$rawEntry' during migration; update it explicitly if needed."
                $keptRoots += $rawEntry
            } elseif (!(Test-PathListContains $pruneList $normEntry $true)) {
                $keptRoots += $rawEntry
            }
        }
        if ($keptRoots.Count -eq 0) {
            New-Item -ItemType Directory -Path $defaultInputsDir -Force | Out-Null
            $keptRoots = @($defaultInputsDir)
        }
        foreach ($rem in $keptRoots) {
            $normRem = Normalize-ComparisonPath $rem $configBaseDir
            if ($null -ne $normRem -and (Test-PathListContains $pruneList $normRem $true)) {
                throw "Failed to revoke migrated input root '$rem'."
            }
        }
        if ($keptRoots.Count -ne $rawBefore.Count -or ![string]::Equals(($keptRoots -join "`n"), ($rawBefore -join "`n"), [StringComparison]::Ordinal)) {
            Set-ConfigJsonProperty $config 'inputRoots' $keptRoots
            $configChanged = $true
        }
    } elseif ($useDynamicTrust -and ($ImportFModel -or $TrustSavedGameRoots) -and $existingConfig -and $validSavedDirsForHint.Count -gt 0) {
        $savedList = New-NormalizedPathList $validSavedDirsForHint $configBaseDir $true
        $overlappingStatic = @($currentInputRoots | Where-Object {
            $n = Normalize-ComparisonPath ([string]$_) $configBaseDir
            $null -ne $n -and (Test-PathListContains $savedList $n $true)
        })
        if ($overlappingStatic.Count -gt 0) {
            Write-Warning "Existing static inputRoots still include $($overlappingStatic.Count) saved FModel root(s); they remain static until pruned explicitly with -MigrateLegacyRoots."
        }
    }
}

if (!(Test-Path -LiteralPath $InstallRoot)) { New-Item -ItemType Directory -Path $InstallRoot | Out-Null }
Test-NoReparsePoint $InstallRoot
$finalInputRootsProp = Get-ConfigJsonProperty $config 'inputRoots'
$finalInputRoots = if ($null -ne $finalInputRootsProp -and $null -ne $finalInputRootsProp.Value) { @($finalInputRootsProp.Value) } else { @() }
$finalNormalizedRoots = @($finalInputRoots | ForEach-Object { Normalize-ComparisonPath ([string]$_) $configBaseDir } | Where-Object { $null -ne $_ })
if (Test-PathListContains $finalNormalizedRoots $defaultInputsDir $true) {
    New-Item -ItemType Directory -Path $defaultInputsDir -Force | Out-Null
}
# Each installation gets a new directory so a running server cannot leave an update half-copied.
$version = (Get-Item -LiteralPath (Join-Path $PackagePath 'FModel.Mcp.exe')).VersionInfo.ProductVersion.Split('+')[0]
if ($version -notmatch '^\d+\.\d+\.\d+([-.][A-Za-z0-9.]+)?$') { throw 'The release executable has an invalid version.' }
$installId = $version + '-' + [Guid]::NewGuid().ToString('N').Substring(0, 12)
$destination = Join-Path $InstallRoot ('versions/' + $installId)
New-Item -ItemType Directory -Path $destination -Force | Out-Null
Get-ChildItem -LiteralPath $PackagePath -Force | Copy-Item -Destination $destination -Recurse
$executable = Join-Path $destination 'FModel.Mcp.exe'
# Validate the copied package before changing the user's configuration or client registration.
& (Join-Path $destination 'Smoke-Mcp.ps1') -ServerPath $executable
$clientPath = Join-Path $InstallRoot 'mcp-client.json'
if ($configChanged) {
    # Smoke-test a temporary config in InstallRoot BEFORE replacing live config.json.
    $tempConfigPath = $configPath + '.' + $installId + '.tmp'
    try {
        [IO.File]::WriteAllText($tempConfigPath, ($config | ConvertTo-Json -Depth 20), [Text.UTF8Encoding]::new($false))
        & (Join-Path $destination 'Smoke-Mcp.ps1') -ServerPath $executable -ConfigPath $tempConfigPath
        if ($existingConfig) {
            Copy-Item -LiteralPath $configPath -Destination ($configPath + '.' + $installId + '.bak')
        }
        Move-Item -LiteralPath $tempConfigPath -Destination $configPath -Force
    } finally {
        if (Test-Path -LiteralPath $tempConfigPath) { Remove-Item -LiteralPath $tempConfigPath -Force }
    }
} else {
    & (Join-Path $destination 'Smoke-Mcp.ps1') -ServerPath $executable -ConfigPath $configPath
}
$client = @{ mcpServers = @{ fmodel = @{ command = $executable; args = @('--config', $configPath) } } }
[IO.File]::WriteAllText($clientPath, ($client | ConvertTo-Json -Depth 10), [Text.UTF8Encoding]::new($false))
if (!$SkipRegistration) {
    & $CodexPath mcp add fmodel -- $executable --config $configPath
    if ($LASTEXITCODE -ne 0) { throw 'Files were installed, but Codex registration failed. Use mcp-client.json for manual registration.' }
    & $CodexPath mcp get fmodel --json
    if ($LASTEXITCODE -ne 0) { throw 'Codex registration could not be verified.' }
}
Write-Host "Installed FModel MCP $version at $destination"
Write-Host "Game folders and export settings: $configPath"
Write-Host 'Restart the fmodel server in Settings > MCP servers, or restart the desktop app, to load its tools.'
Write-Host 'To uninstall the registration: codex mcp remove fmodel. Installed files and exports are retained.'
