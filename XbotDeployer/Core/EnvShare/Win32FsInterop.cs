using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace XbotDeployer.Core.EnvShare;

public static class Win32FsInterop
{
    private const uint INVALID_FILE_ATTRIBUTES = 0xFFFFFFFF;
    private const uint FILE_ATTRIBUTE_READONLY = 0x00000001;
    private const uint FILE_ATTRIBUTE_REPARSE_POINT = 0x00000400;
    private const uint FILE_ATTRIBUTE_NORMAL = 0x00000080;
    private const uint FILE_READ_ATTRIBUTES = 0x00000080;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint FILE_SHARE_DELETE = 0x00000004;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
    private const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;
    private const uint MOVEFILE_REPLACE_EXISTING = 0x00000001;
    private const uint TH32CS_SNAPPROCESS = 0x00000002;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x00001000;
    private const int ERROR_ACCESS_DENIED = 5;
    private static readonly IntPtr INVALID_HANDLE_VALUE = new(-1);
    private static int _tempSequence;

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BY_HANDLE_FILE_INFORMATION
    {
        public uint dwFileAttributes;
        public FILETIME ftCreationTime;
        public FILETIME ftLastAccessTime;
        public FILETIME ftLastWriteTime;
        public uint dwVolumeSerialNumber;
        public uint nFileSizeHigh;
        public uint nFileSizeLow;
        public uint nNumberOfLinks;
        public uint nFileIndexHigh;
        public uint nFileIndexLow;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint GetFileAttributesW(string lpFileName);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetFileAttributesW(string lpFileName, uint dwFileAttributes);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(
        IntPtr hFile,
        out BY_HANDLE_FILE_INFORMATION lpFileInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool GetVolumePathNameW(
        string lpszFileName,
        StringBuilder lpszVolumePathName,
        uint cchBufferLength);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool GetVolumeInformationW(
        string lpRootPathName,
        StringBuilder? lpVolumeNameBuffer,
        uint nVolumeNameSize,
        out uint lpVolumeSerialNumber,
        out uint lpMaximumComponentLength,
        out uint lpFileSystemFlags,
        StringBuilder lpFileSystemNameBuffer,
        uint nFileSystemNameSize);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateHardLinkW(
        string lpFileName,
        string lpExistingFileName,
        IntPtr lpSecurityAttributes);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool MoveFileExW(
        string lpExistingFileName,
        string lpNewFileName,
        uint dwFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Process32FirstW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Process32NextW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageNameW(
        IntPtr hProcess,
        uint dwFlags,
        StringBuilder lpExeName,
        ref uint lpdwSize);

    public static string ToLongPath(string path)
    {
        if (string.IsNullOrEmpty(path)) return path;
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) return path;
        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch
        {
            return path;
        }
        if (full.StartsWith(@"\\?\", StringComparison.Ordinal)) return full;
        if (full.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return @"\\?\UNC\" + full[2..];
        }
        if (full.Length >= 248)
        {
            return @"\\?\" + full;
        }
        return full;
    }

    internal static string StripLongPathPrefix(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            return @"\\" + path[8..];
        }
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            return path[4..];
        }
        return path;
    }

    public static void EnsureWritable(string path)
    {
        try
        {
            var lp = ToLongPath(path);
            var attrs = GetFileAttributesW(lp);
            if (attrs == INVALID_FILE_ATTRIBUTES) return;
            if ((attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0) return;
            if ((attrs & FILE_ATTRIBUTE_READONLY) != 0)
            {
                var updated = attrs & ~FILE_ATTRIBUTE_READONLY;
                if (updated == 0) updated = FILE_ATTRIBUTE_NORMAL;
                SetFileAttributesW(lp, updated);
            }
        }
        catch
        {
            // Best-effort writable normalization.
        }
    }

    public static bool IsReparsePoint(string path)
    {
        var attrs = GetFileAttributesW(ToLongPath(path));
        return attrs != INVALID_FILE_ATTRIBUTES && (attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0;
    }

    public static WinFileInfo? GetFileInfo(string path)
    {
        var lp = ToLongPath(path);
        var handle = CreateFileW(
            lp,
            FILE_READ_ATTRIBUTES,
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            IntPtr.Zero,
            OPEN_EXISTING,
            FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT,
            IntPtr.Zero);
        if (handle == INVALID_HANDLE_VALUE || handle == IntPtr.Zero)
        {
            return null;
        }
        try
        {
            if (!GetFileInformationByHandle(handle, out var info))
            {
                return null;
            }
            var fileIndex = ((ulong)info.nFileIndexHigh << 32) | info.nFileIndexLow;
            var fileSize = ((long)info.nFileSizeHigh << 32) | info.nFileSizeLow;
            return new WinFileInfo(
                info.dwVolumeSerialNumber,
                fileIndex,
                info.nNumberOfLinks,
                fileSize,
                info.dwFileAttributes);
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    public static VolumeInfo GetVolumeInfo(string path)
    {
        string full;
        try
        {
            var stripped = StripLongPathPrefix(path ?? "");
            full = StripLongPathPrefix(Path.GetFullPath(stripped));
        }
        catch
        {
            full = StripLongPathPrefix(path ?? "");
        }

        // Walk up to nearest existing ancestor so GetVolumePathNameW succeeds even when target doesn't exist yet
        var probe = full;
        while (!string.IsNullOrEmpty(probe) && !DirectoryExistsLong(probe) && !FileExistsLong(probe))
        {
            var parent = Path.GetDirectoryName(probe);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, probe, StringComparison.OrdinalIgnoreCase)) break;
            probe = parent;
        }

        var volBuf = new StringBuilder(512);
        string volRoot;
        if (!string.IsNullOrEmpty(probe) && GetVolumePathNameW(probe, volBuf, (uint)volBuf.Capacity) && volBuf.Length > 0)
        {
            volRoot = volBuf.ToString();
        }
        else
        {
            volRoot = Path.GetPathRoot(full) ?? full;
        }
        volRoot = EnsureTrailingSeparator(volRoot);
        var fsBuf = new StringBuilder(64);
        if (!GetVolumeInformationW(volRoot, null, 0, out var serial, out _, out _, fsBuf, (uint)fsBuf.Capacity))
        {
            return new VolumeInfo(volRoot, "UNKNOWN", 0);
        }
        return new VolumeInfo(volRoot, fsBuf.ToString(), serial);
    }

    public static bool CreateHardLink(string newLinkPath, string existingFilePath)
    {
        return CreateHardLinkW(ToLongPath(newLinkPath), ToLongPath(existingFilePath), IntPtr.Zero);
    }

    public static void AtomicReplaceFile(string tempPath, string destPath)
    {
        var srcLp = ToLongPath(tempPath);
        var dstLp = ToLongPath(destPath);
        EnsureWritable(tempPath);
        if (GetFileAttributesW(dstLp) != INVALID_FILE_ATTRIBUTES)
        {
            EnsureWritable(destPath);
        }
        if (!MoveFileExW(srcLp, dstLp, MOVEFILE_REPLACE_EXISTING))
        {
            var err = Marshal.GetLastWin32Error();
            if (err == ERROR_ACCESS_DENIED)
            {
                throw new UnauthorizedAccessException($"拒绝访问，无法替换文件: {destPath}");
            }
            throw new Win32Exception(err, $"替换文件失败 ({err}): {destPath}");
        }
    }

    public static void AtomicWriteText(string filePath, string content, Encoding encoding)
    {
        var fullPath = StripLongPathPrefix(Path.GetFullPath(filePath));
        var parent = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(parent))
        {
            var parentLp = ToLongPath(parent);
            if (!Directory.Exists(parentLp))
            {
                Directory.CreateDirectory(parentLp);
            }
        }
        var lf = content.Replace("\r\n", "\n").Replace("\r", "\n");
        var bytes = encoding.GetBytes(lf);
        var tmpPath = $"{fullPath}.sb_tmp.{Environment.ProcessId}.{Interlocked.Increment(ref _tempSequence)}";
        var tmpLp = ToLongPath(tmpPath);
        try
        {
            using (var fs = new FileStream(tmpLp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }
            AtomicReplaceFile(tmpPath, fullPath);
        }
        catch
        {
            TryDeleteFile(tmpPath);
            throw;
        }
    }

    public static void AtomicCopyFile(string srcPath, string destPath, bool verifySha256 = false)
    {
        var srcFull = StripLongPathPrefix(Path.GetFullPath(srcPath));
        var dstFull = StripLongPathPrefix(Path.GetFullPath(destPath));
        var dstDir = Path.GetDirectoryName(dstFull);
        if (!string.IsNullOrEmpty(dstDir))
        {
            var dstDirLp = ToLongPath(dstDir);
            if (!Directory.Exists(dstDirLp))
            {
                Directory.CreateDirectory(dstDirLp);
            }
        }
        var srcLp = ToLongPath(srcFull);
        var tmpPath = $"{dstFull}.sb_cp.{Environment.ProcessId}.{Interlocked.Increment(ref _tempSequence)}";
        var tmpLp = ToLongPath(tmpPath);
        try
        {
            using (var src = new FileStream(srcLp, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536))
            using (var dst = new FileStream(tmpLp, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
            {
                src.CopyTo(dst, 65536);
                dst.Flush();
            }
            try
            {
                var mtimeUtc = File.GetLastWriteTimeUtc(srcLp);
                File.SetLastWriteTimeUtc(tmpLp, mtimeUtc);
            }
            catch
            {
                // Timestamp preservation is best-effort.
            }
            EnsureWritable(tmpPath);
            if (verifySha256)
            {
                var srcHash = ComputeSha256(srcFull);
                var tmpHash = ComputeSha256(tmpPath);
                if (!string.Equals(srcHash, tmpHash, StringComparison.OrdinalIgnoreCase))
                {
                    throw new IOException($"复制校验失败 (SHA-256 不一致): {srcFull} -> {dstFull}");
                }
            }
            AtomicReplaceFile(tmpPath, dstFull);
        }
        catch
        {
            TryDeleteFile(tmpPath);
            throw;
        }
    }

    public static string ComputeSha256(string filePath)
    {
        var lp = ToLongPath(filePath);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var fs = new FileStream(lp, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536);
        var buf = new byte[65536];
        int read;
        while ((read = fs.Read(buf, 0, buf.Length)) > 0)
        {
            sha.AppendData(buf, 0, read);
        }
        return Convert.ToHexStringLower(sha.GetHashAndReset());
    }

    public static string ComputePartialSha256(string filePath, long fileSize, int edgeBytes = 8192)
    {
        var lp = ToLongPath(filePath);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var fs = new FileStream(lp, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 16384);
        if (edgeBytes <= 0 || fileSize <= edgeBytes * 2L)
        {
            var buf = new byte[16384];
            int read;
            while ((read = fs.Read(buf, 0, buf.Length)) > 0)
            {
                sha.AppendData(buf, 0, read);
            }
        }
        else
        {
            var head = new byte[edgeBytes];
            var headRead = ReadUpTo(fs, head, edgeBytes);
            sha.AppendData(head, 0, headRead);
            fs.Seek(fileSize - edgeBytes, SeekOrigin.Begin);
            var tail = new byte[edgeBytes];
            var tailRead = ReadUpTo(fs, tail, edgeBytes);
            sha.AppendData(tail, 0, tailRead);
        }
        return Convert.ToHexStringLower(sha.GetHashAndReset());
    }

    private static int ReadUpTo(Stream stream, byte[] buffer, int count)
    {
        var total = 0;
        while (total < count)
        {
            var n = stream.Read(buffer, total, count - total);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }

    public static TreeUsageStats MeasureTreeUsage(IEnumerable<string> paths, HashSet<(uint VolSerial, ulong FileIndex)>? seenInodes = null)
    {
        var seen = seenInodes ?? new HashSet<(uint, ulong)>();
        var visitedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stack = new Stack<string>();
        int fileCount = 0;
        long logicalBytes = 0;
        long uniqueBytes = 0;
        int hardlinkedFiles = 0;
        int reparseSkipped = 0;

        foreach (var raw in paths)
        {
            if (string.IsNullOrEmpty(raw)) continue;
            var full = StripLongPathPrefix(Path.GetFullPath(raw));
            var lp = ToLongPath(full);
            var attrs = GetFileAttributesW(lp);
            if (attrs == INVALID_FILE_ATTRIBUTES) continue;
            if ((attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
            {
                reparseSkipped++;
                continue;
            }
            if ((attrs & (uint)FileAttributes.Directory) != 0)
            {
                if (visitedDirs.Add(full))
                {
                    stack.Push(full);
                }
            }
            else
            {
                AccumulateFile(full, ref fileCount, ref logicalBytes, ref uniqueBytes, ref hardlinkedFiles, seen);
            }
        }

        while (stack.Count > 0)
        {
            var cur = stack.Pop();
            IEnumerable<FileSystemInfo> entries;
            try
            {
                entries = new DirectoryInfo(ToLongPath(cur)).EnumerateFileSystemInfos();
            }
            catch
            {
                continue;
            }
            foreach (var entry in entries)
            {
                try
                {
                    var attrs = entry.Attributes;
                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                    {
                        reparseSkipped++;
                        continue;
                    }
                    var entryPath = StripLongPathPrefix(entry.FullName);
                    if ((attrs & FileAttributes.Directory) != 0)
                    {
                        if (visitedDirs.Add(entryPath))
                        {
                            stack.Push(entryPath);
                        }
                    }
                    else
                    {
                        var fallbackLen = entry is FileInfo fi ? fi.Length : 0L;
                        AccumulateFile(entryPath, ref fileCount, ref logicalBytes, ref uniqueBytes, ref hardlinkedFiles, seen, fallbackLen);
                    }
                }
                catch
                {
                    // Skip unreadable entries.
                }
            }
        }

        return new TreeUsageStats(fileCount, logicalBytes, uniqueBytes, hardlinkedFiles, reparseSkipped);
    }

    private static void AccumulateFile(
        string fullPath,
        ref int fileCount,
        ref long logicalBytes,
        ref long uniqueBytes,
        ref int hardlinkedFiles,
        HashSet<(uint VolSerial, ulong FileIndex)> seen,
        long fallbackSize = 0)
    {
        var info = GetFileInfo(fullPath);
        if (info is not null)
        {
            fileCount++;
            logicalBytes += info.FileSize;
            if (info.LinkCount > 1)
            {
                hardlinkedFiles++;
            }
            if (seen.Add((info.VolumeSerial, info.FileIndex)))
            {
                uniqueBytes += info.FileSize;
            }
        }
        else
        {
            fileCount++;
            logicalBytes += fallbackSize;
            uniqueBytes += fallbackSize;
        }
    }

    public static List<RunningProcessInfo> DetectRunningShadowBot(string rootDir)
    {
        var found = new List<RunningProcessInfo>();
        var myPid = Environment.ProcessId;
        var watchPrefixes = new List<string>();
        try
        {
            watchPrefixes.Add(EnsureTrailingSeparator(StripLongPathPrefix(Path.GetFullPath(rootDir))));
        }
        catch
        {
            watchPrefixes.Add(EnsureTrailingSeparator(rootDir));
        }
        try
        {
            foreach (var inst in EnvSharePaths.DetectAllVersionedInstallDirs())
            {
                watchPrefixes.Add(EnsureTrailingSeparator(StripLongPathPrefix(Path.GetFullPath(inst))));
            }
        }
        catch
        {
            // Best-effort install directory discovery.
        }

        var snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snap == INVALID_HANDLE_VALUE || snap == IntPtr.Zero)
        {
            return found;
        }

        var parentMap = new Dictionary<int, int>();
        var sbPids = new HashSet<int>();
        var pyCandidates = new List<(int Pid, int ParentPid, string ExeName, string ImagePath)>();
        try
        {
            var entry = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            if (!Process32FirstW(snap, ref entry))
            {
                return found;
            }
            do
            {
                var pid = unchecked((int)entry.th32ProcessID);
                var ppid = unchecked((int)entry.th32ParentProcessID);
                if (pid <= 0 || pid == myPid) continue;
                parentMap[pid] = ppid;
                var exeName = entry.szExeFile ?? "";
                var exeLower = exeName.ToLowerInvariant();
                var isSb = exeLower.StartsWith("shadowbot", StringComparison.Ordinal)
                    || (exeLower.StartsWith("xbot", StringComparison.Ordinal) && !exeLower.StartsWith("xbotdeployer", StringComparison.Ordinal));
                var isPy = exeLower.StartsWith("python", StringComparison.Ordinal) && exeLower.EndsWith(".exe", StringComparison.Ordinal);
                if (!isSb && !isPy) continue;

                var imagePath = "";
                var hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, entry.th32ProcessID);
                if (hProc != IntPtr.Zero)
                {
                    try
                    {
                        var buf = new StringBuilder(1024);
                        var size = (uint)buf.Capacity;
                        if (QueryFullProcessImageNameW(hProc, 0, buf, ref size))
                        {
                            imagePath = buf.ToString();
                        }
                    }
                    finally
                    {
                        CloseHandle(hProc);
                    }
                }

                if (isSb)
                {
                    sbPids.Add(pid);
                    found.Add(new RunningProcessInfo(pid, exeName, imagePath));
                }
                else if (isPy)
                {
                    pyCandidates.Add((pid, ppid, exeName, imagePath));
                }
            }
            while (Process32NextW(snap, ref entry));
        }
        finally
        {
            CloseHandle(snap);
        }

        foreach (var py in pyCandidates)
        {
            var matched = false;
            if (!string.IsNullOrEmpty(py.ImagePath))
            {
                try
                {
                    var imgFull = StripLongPathPrefix(Path.GetFullPath(py.ImagePath));
                    foreach (var prefix in watchPrefixes)
                    {
                        if (imgFull.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        {
                            matched = true;
                            break;
                        }
                    }
                }
                catch
                {
                    // Ignore malformed image paths.
                }
            }
            else if (sbPids.Count > 0)
            {
                // 提权运行的子 python.exe 无法读取镜像路径时，沿父进程链追溯是否隶属影刀进程
                var cur = py.ParentPid;
                for (var depth = 0; depth < 8 && cur > 0; depth++)
                {
                    if (sbPids.Contains(cur))
                    {
                        matched = true;
                        break;
                    }
                    if (!parentMap.TryGetValue(cur, out var next) || next == cur) break;
                    cur = next;
                }
            }
            if (matched)
            {
                found.Add(new RunningProcessInfo(py.Pid, py.ExeName, py.ImagePath));
            }
        }

        return found;
    }

    internal static bool TryDeleteFile(string path)
    {
        try
        {
            var lp = ToLongPath(path);
            if (GetFileAttributesW(lp) == INVALID_FILE_ATTRIBUTES) return false;
            EnsureWritable(path);
            File.Delete(lp);
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static bool FileExistsLong(string path)
    {
        var attrs = GetFileAttributesW(ToLongPath(path));
        return attrs != INVALID_FILE_ATTRIBUTES && (attrs & (uint)FileAttributes.Directory) == 0;
    }

    internal static bool DirectoryExistsLong(string path)
    {
        var attrs = GetFileAttributesW(ToLongPath(path));
        return attrs != INVALID_FILE_ATTRIBUTES && (attrs & (uint)FileAttributes.Directory) != 0;
    }

    internal static bool PathExistsLong(string path)
    {
        return GetFileAttributesW(ToLongPath(path)) != INVALID_FILE_ATTRIBUTES;
    }

    internal static void DeleteDirectoryRecursiveClearingReadOnly(string dirPath)
    {
        var full = StripLongPathPrefix(Path.GetFullPath(dirPath));
        var lp = ToLongPath(full);
        if (!DirectoryExistsLong(full)) return;

        var stack = new Stack<(string Dir, bool Visited)>();
        stack.Push((full, false));
        while (stack.Count > 0)
        {
            var (cur, visited) = stack.Pop();
            var curLp = ToLongPath(cur);
            if (visited)
            {
                EnsureWritable(cur);
                Directory.Delete(curLp, recursive: false);
                continue;
            }
            stack.Push((cur, true));
            if (IsReparsePoint(cur))
            {
                // Do not descend into reparse points.
                continue;
            }
            foreach (var entry in new DirectoryInfo(curLp).EnumerateFileSystemInfos())
            {
                var childPath = StripLongPathPrefix(entry.FullName);
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    if ((entry.Attributes & FileAttributes.Directory) != 0)
                    {
                        Directory.Delete(ToLongPath(childPath), recursive: false);
                    }
                    else
                    {
                        EnsureWritable(childPath);
                        File.Delete(ToLongPath(childPath));
                    }
                }
                else if ((entry.Attributes & FileAttributes.Directory) != 0)
                {
                    stack.Push((childPath, false));
                }
                else
                {
                    EnsureWritable(childPath);
                    File.Delete(ToLongPath(childPath));
                }
            }
        }
    }

    private static string EnsureTrailingSeparator(string path)
    {
        return path.EndsWith(Path.DirectorySeparatorChar) || path.EndsWith(Path.AltDirectorySeparatorChar)
            ? path
            : path + Path.DirectorySeparatorChar;
    }
}
