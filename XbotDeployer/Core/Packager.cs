using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace XbotDeployer.Core;

public static class Packager
{
    /// <summary>
    /// 影刀自身写出的 json 均为无 BOM UTF-8；带 BOM 会让影刀读取失败（其 Trim 无法去除 U+FEFF）。
    /// </summary>
    public static UTF8Encoding Utf8NoBom => CommonUtil.Utf8NoBom;

    /// <summary>
    /// 标准 JSON 输出配置：保持缩进，同时使用 UnsafeRelaxedJsonEscaping 确保中文等字符原样输出为 UTF-8，杜绝 \uXXXX 转义。
    /// </summary>
    public static JsonSerializerOptions JsonWriteOptions => CommonUtil.JsonWriteOptions;

    private static readonly DateTime MinDosDateTime = new(1980, 1, 1, 0, 0, 0, DateTimeKind.Local);
    private static readonly DateTime MaxDosDateTime = new(2107, 12, 31, 23, 59, 58, DateTimeKind.Local);
    private static readonly string[] BlockContainerKeys = ["children", "blocks", "body", "subBlocks", "elseBody", "tryBody", "catchBody", "finallyBody"];

    public static string CalculateMd5(string filePath)
    {
        using var md5 = MD5.Create();
        using var stream = File.OpenRead(filePath);
        var hash = md5.ComputeHash(stream);
        return Convert.ToHexStringLower(hash);
    }

    public static (string ZipPath, string PackageMd5, JsonObject PkgData, string PkgFilePath) BuildAppPackage(
        string robotDir,
        string? newAppName = null,
        string? newUuid = null,
        bool encryptPython = false,
        string? outputDir = null,
        bool resetVersionToOne = true,
        Action<string>? logCallback = null,
        CancellationToken ct = default)
    {
        if (!Directory.Exists(robotDir))
        {
            throw new DirectoryNotFoundException($"应用目录不存在: {robotDir}");
        }

        ct.ThrowIfCancellationRequested();
        var workTempDir = Path.Combine(Path.GetTempPath(), $"xbot_pack_{Guid.NewGuid():N}");
        var stageDir = Path.Combine(workTempDir, "xbot_robot");
        Directory.CreateDirectory(stageDir);

        var createdOwnOutDir = string.IsNullOrEmpty(outputDir);
        string? outTargetDir = null;

        try
        {
            // Copy files ignoring vcs, venv*, cache, and reparse points
            CopyDirectory(robotDir, stageDir, encryptPython, ct);

            // Read and validate package.json (malformed JSON must fail loudly instead of silently generating an empty manifest)
            var pkgFile = Path.Combine(stageDir, "package.json");
            JsonObject pkgData = [];
            if (File.Exists(pkgFile))
            {
                JsonNode? node;
                try
                {
                    node = JsonNode.Parse(File.ReadAllText(pkgFile, Encoding.UTF8));
                }
                catch (JsonException ex)
                {
                    throw new InvalidDataException($"package.json 解析失败（JSON 格式损坏）: {ex.Message}", ex);
                }
                if (node is not JsonObject jo)
                {
                    throw new InvalidDataException("package.json 根节点必须是 JSON 对象。");
                }
                pkgData = jo;
            }

            if (!string.IsNullOrEmpty(newAppName))
            {
                pkgData["name"] = newAppName;
            }

            if (!string.IsNullOrEmpty(newUuid))
            {
                pkgData["uuid"] = newUuid;
            }

            if (resetVersionToOne || pkgData["version"] == null)
            {
                pkgData["version"] = "1";
            }

            var robotType = pkgData["robot_type"]?.ToString();
            if (string.Equals(robotType, "activity", StringComparison.OrdinalIgnoreCase))
            {
                var actCode = pkgData["activity_code"]?.ToString();
                if (string.IsNullOrEmpty(actCode))
                {
                    actCode = $"activity_{Guid.NewGuid():N}"[..17];
                    pkgData["activity_code"] = actCode;
                }
                pkgData["package_code"] = actCode;
            }

            // 确保依赖指令集完整性
            ct.ThrowIfCancellationRequested();
            CollectMissingInternalDependencies(stageDir, pkgData, robotDir, encryptPython);

            // 确保每个在 package.json flows 中声明的子流程文件完整就绪（Visual/Code），并保留 workspace.state.json
            ct.ThrowIfCancellationRequested();
            EnsureSubflowIntegrity(stageDir, pkgData, robotDir);

            if (encryptPython)
            {
                ct.ThrowIfCancellationRequested();
                // 按应用 venv 声明的运行时版本选择匹配解释器，避免 .pyc 魔数不匹配
                var runtimeVer = Scanner.ReadAppPythonVersion(robotDir);
                var runtimeMM = string.IsNullOrEmpty(runtimeVer)
                    ? null
                    : string.Join('.', runtimeVer.Split('.').Take(2));
                var (allCompiled, compileErrors) = CompilePythonFiles(stageDir, runtimeMM, ct);
                if (allCompiled)
                {
                    pkgData["encrypt_bot"] = true;
                }
                else
                {
                    var reason = compileErrors.Count > 0 ? string.Join("; ", compileErrors.Take(3)) : "未找到匹配版本的影刀 Python 解释器";
                    logCallback?.Invoke($"[WARN] Python 源码编译未完全成功，已保留未编译的 .py 源码且未标记 encrypt_bot：{reason}");
                }
            }

            // 修复流程内部积木块显示名与明文 flow.json 同步，确保接收端影刀编辑器完整加载子流程
            ct.ThrowIfCancellationRequested();
            RepairFlowBlockDisplays(stageDir, pkgData);

            // Write back package.json (无 BOM，中文原样 UTF-8)
            File.WriteAllText(pkgFile, pkgData.ToJsonString(JsonWriteOptions), Utf8NoBom);

            // Target output directory
            outTargetDir = createdOwnOutDir
                ? Path.Combine(Path.GetTempPath(), $"xbot_out_{Guid.NewGuid():N}")
                : outputDir!;
            Directory.CreateDirectory(outTargetDir);

            var zipPath = Path.Combine(outTargetDir, "package.bot");
            if (File.Exists(zipPath)) File.Delete(zipPath);

            var outJsonPath = Path.Combine(outTargetDir, "package.json");
            File.WriteAllText(outJsonPath, pkgData.ToJsonString(JsonWriteOptions), Utf8NoBom);

            // Zip archive (统一使用标准正斜杠路径，并钳制 DOS 时间戳范围)
            CreateStandardZip(stageDir, zipPath, ct);

            var md5 = CalculateMd5(zipPath);
            return (zipPath, md5, pkgData, outJsonPath);
        }
        catch
        {
            if (createdOwnOutDir && !string.IsNullOrEmpty(outTargetDir))
            {
                TryDeleteDir(outTargetDir);
            }
            throw;
        }
        finally
        {
            TryDeleteDir(workTempDir);
        }
    }

    private static DateTime ClampDosDateTime(DateTime dt)
    {
        if (dt < MinDosDateTime) return MinDosDateTime;
        if (dt > MaxDosDateTime) return MaxDosDateTime;
        return dt;
    }

    private static void CreateStandardZip(string sourceDir, string zipPath, CancellationToken ct = default)
    {
        using var zipStream = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None);
        using var archive = new ZipArchive(zipStream, ZipArchiveMode.Create, false, Encoding.UTF8);

        foreach (var file in Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            var relPath = Path.GetRelativePath(sourceDir, file).Replace('\\', '/');
            var entry = archive.CreateEntry(relPath, CompressionLevel.Optimal);
            entry.LastWriteTime = ClampDosDateTime(File.GetLastWriteTime(file));

            using var entryStream = entry.Open();
            using var fileStream = File.OpenRead(file);
            fileStream.CopyTo(entryStream);
        }
    }

    internal static bool IsIgnoredDirectoryName(string dirName)
    {
        if (string.IsNullOrEmpty(dirName)) return false;
        if (dirName.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
            dirName.Equals(".svn", StringComparison.OrdinalIgnoreCase) ||
            dirName.Equals("__pycache__", StringComparison.OrdinalIgnoreCase) ||
            dirName.Equals(".vscode", StringComparison.OrdinalIgnoreCase) ||
            dirName.Equals(".idea", StringComparison.OrdinalIgnoreCase) ||
            dirName.Equals("venv", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // 跳过任意版本号或带后缀的虚拟环境目录：venv310, venv311, venv_37, venv-py310, venv.bak 等
        if (dirName.StartsWith("venv", StringComparison.OrdinalIgnoreCase) && dirName.Length > 4)
        {
            var next = dirName[4];
            if (char.IsDigit(next) || next == '_' || next == '-' || next == '.')
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsSafeSingleSegment(string segment)
    {
        if (string.IsNullOrWhiteSpace(segment)) return false;
        if (segment is "." or "..") return false;
        if (segment.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) >= 0) return false;
        if (Path.IsPathRooted(segment)) return false;
        return true;
    }

    private static void CopyDirectory(string sourceDir, string destDir, bool encryptPython, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(destDir);

        foreach (var dir in Directory.GetDirectories(sourceDir))
        {
            ct.ThrowIfCancellationRequested();
            var dirName = Path.GetFileName(dir);
            if (IsIgnoredDirectoryName(dirName)) continue;
            if (CommonUtil.IsReparsePoint(dir)) continue;
            var targetDir = Path.Combine(destDir, dirName);
            Directory.CreateDirectory(targetDir);
            CopyDirectory(dir, targetDir, encryptPython, ct);
        }

        foreach (var file in Directory.GetFiles(sourceDir))
        {
            ct.ThrowIfCancellationRequested();
            if (CommonUtil.IsReparsePoint(file)) continue;
            var ext = Path.GetExtension(file);
            // 仅当存在同名 .py 源码时才跳过 .pyc（避免源码与字节码重复）；
            // 若应用此前已被 encrypt_bot 处理过（只剩 .pyc、无 .py），必须保留 .pyc。
            if (ext.Equals(".pyc", StringComparison.OrdinalIgnoreCase) && !encryptPython)
            {
                var siblingPy = Path.ChangeExtension(file, ".py");
                if (File.Exists(siblingPy)) continue;
            }

            var fileName = Path.GetFileName(file);
            var targetFile = Path.Combine(destDir, fileName);
            File.Copy(file, targetFile, true);
        }
    }

    internal static void CollectMissingInternalDependencies(string stageDir, JsonObject pkgData, string robotDir, bool encryptPython)
    {
        var internalDeps = pkgData["internaldependencies"] as JsonArray;
        if (internalDeps == null || internalDeps.Count == 0) return;

        var targetExtDir = Path.Combine(stageDir, "xbot_extensions");
        Directory.CreateDirectory(targetExtDir);

        var candidateSearchDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var parentDir = Directory.GetParent(robotDir)?.FullName;
        if (!string.IsNullOrEmpty(parentDir) && !string.Equals(parentDir, robotDir, StringComparison.OrdinalIgnoreCase))
        {
            candidateSearchDirs.Add(Path.Combine(parentDir, "xbot_extensions"));
            var grandParent = Directory.GetParent(parentDir)?.FullName;
            if (!string.IsNullOrEmpty(grandParent))
            {
                candidateSearchDirs.Add(Path.Combine(grandParent, "xbot_extensions"));
                candidateSearchDirs.Add(Path.Combine(grandParent, "activities"));
            }
        }

        var defaultCacheAct = Path.Combine(Scanner.GetDefaultShadowBotDir(), "cache", "activities");
        if (Directory.Exists(defaultCacheAct)) candidateSearchDirs.Add(defaultCacheAct);

        foreach (var installDir in Scanner.DetectShadowBotInstallDirs())
        {
            candidateSearchDirs.Add(Path.Combine(installDir, "activities"));
            candidateSearchDirs.Add(Path.Combine(installDir, "whls"));
            try
            {
                foreach (var sub in Directory.GetDirectories(installDir, "shadowbot-*"))
                {
                    candidateSearchDirs.Add(Path.Combine(sub, "whls"));
                }
            }
            catch { }
        }

        foreach (var depNode in internalDeps)
        {
            var rawDep = depNode?.ToString();
            if (string.IsNullOrEmpty(rawDep)) continue;

            var actName = rawDep.Contains("==") ? rawDep.Split("==")[0].Trim() : rawDep.Trim();
            if (!IsSafeSingleSegment(actName)) continue;

            var existingDest = Path.Combine(targetExtDir, actName);
            if (!CommonUtil.IsSubPathOf(targetExtDir, existingDest)) continue;
            if (Directory.Exists(existingDest)) continue;

            var copied = false;
            foreach (var searchRoot in candidateSearchDirs)
            {
                if (!Directory.Exists(searchRoot)) continue;
                var candidateAct = Path.Combine(searchRoot, actName);
                if (!CommonUtil.IsSubPathOf(searchRoot, candidateAct)) continue;
                if (Directory.Exists(candidateAct) && File.Exists(Path.Combine(candidateAct, "package.json")))
                {
                    CopyDirectory(candidateAct, existingDest, encryptPython);
                    copied = true;
                    break;
                }
            }

            if (!copied)
            {
                TryExtractFromCacheZip(actName, existingDest, rawDep);
            }
        }
    }

    /// <summary>
    /// 从影刀全局指令集缓存 <c>cache\activities\&lt;act&gt;\&lt;version&gt;.zip</c> 中解出扩展。
    /// 优先选择与依赖声明版本一致的 zip，其次取版本号最大的一个。
    /// 加密 zip 直接放弃（返回 false），避免写出密文垃圾。
    /// </summary>
    private static bool TryExtractFromCacheZip(string actName, string destDir, string rawDep)
    {
        if (!IsSafeSingleSegment(actName)) return false;
        try
        {
            var activitiesBase = Path.Combine(Scanner.GetDefaultShadowBotDir(), "cache", "activities");
            var cacheRoot = Path.Combine(activitiesBase, actName);
            if (!CommonUtil.IsSubPathOf(activitiesBase, cacheRoot)) return false;
            if (!Directory.Exists(cacheRoot)) return false;

            var zips = Directory.GetFiles(cacheRoot, "*.zip");
            if (zips.Length == 0) return false;

            string? chosen = null;
            if (rawDep.Contains("=="))
            {
                var wantVer = rawDep.Split("==")[1].Trim();
                chosen = zips.FirstOrDefault(z =>
                    string.Equals(Path.GetFileNameWithoutExtension(z), wantVer, StringComparison.OrdinalIgnoreCase));
            }
            chosen ??= zips
                .OrderByDescending(z => ParseVersion(Path.GetFileNameWithoutExtension(z)))
                .First();

            if (IsZipEncrypted(chosen)) return false;

            var temp = Path.Combine(Path.GetTempPath(), $"xbot_act_{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(temp);
                // 安全解压：校验每个条目的目标路径严格位于 temp 内，防 Zip Slip
                using (var archive = ZipFile.OpenRead(chosen))
                {
                    foreach (var entry in archive.Entries)
                    {
                        if (string.IsNullOrEmpty(entry.FullName)) continue;
                        var destPath = Path.GetFullPath(Path.Combine(temp, entry.FullName));
                        if (!CommonUtil.IsSubPathOf(temp, destPath, allowEqual: true))
                        {
                            return false;
                        }
                        if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
                        {
                            Directory.CreateDirectory(destPath);
                        }
                        else
                        {
                            var dir = Path.GetDirectoryName(destPath);
                            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                            entry.ExtractToFile(destPath, overwrite: true);
                        }
                    }
                }

                var src = File.Exists(Path.Combine(temp, "package.json"))
                    ? temp
                    : Directory.GetDirectories(temp).FirstOrDefault(d => File.Exists(Path.Combine(d, "package.json")));
                if (src == null) return false;

                if (!IsValidJsonFile(Path.Combine(src, "package.json"))) return false;

                CopyDirectory(src, destDir, encryptPython: false);
                if (!File.Exists(Path.Combine(destDir, "package.json")) ||
                    !IsValidJsonFile(Path.Combine(destDir, "package.json")))
                {
                    TryDeleteDir(destDir);
                    return false;
                }
                return true;
            }
            finally
            {
                TryDeleteDir(temp);
            }
        }
        catch
        {
            TryDeleteDir(destDir);
            return false;
        }
    }

    private static void TryDeleteDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
    }

    private static bool IsValidJsonFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            using var doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
            return doc.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch
        {
            return false;
        }
    }

    private static ushort ReadUInt16LE(ReadOnlySpan<byte> buf, int offset) =>
        (ushort)(buf[offset] | (buf[offset + 1] << 8));

    private static uint ReadUInt32LE(ReadOnlySpan<byte> buf, int offset) =>
        (uint)(buf[offset] | (buf[offset + 1] << 8) | (buf[offset + 2] << 16) | (buf[offset + 3] << 24));

    private static long ReadInt64LE(ReadOnlySpan<byte> buf, int offset) =>
        BitConverter.ToInt64(buf.Slice(offset, 8));

    /// <summary>
    /// 流式检测 zip 中央目录是否存在加密条目（general purpose bit flag 的 bit0）。
    /// 仅读取尾部 EOCD（最多 65557 字节）与中央目录头，支持 ZIP64 并严格校验边界与注释长度。
    /// </summary>
    internal static bool IsZipEncrypted(string zipPath)
    {
        try
        {
            using var fs = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var fileLen = fs.Length;
            if (fileLen < 22) return false;

            // 1. 仅读取尾部最多 65557 字节以定位 EOCD (0x06054b50) 并校验 commentLength
            var tailLen = (int)Math.Min(fileLen, 22 + 65535);
            var tailStart = fileLen - tailLen;
            var tail = new byte[tailLen];
            fs.Seek(tailStart, SeekOrigin.Begin);
            fs.ReadExactly(tail);

            var eocdIdx = -1;
            for (var i = tailLen - 22; i >= 0; i--)
            {
                if (tail[i] == 0x50 && tail[i + 1] == 0x4B && tail[i + 2] == 0x05 && tail[i + 3] == 0x06)
                {
                    var commentLen = ReadUInt16LE(tail, i + 20);
                    if (i + 22 + commentLen == tailLen)
                    {
                        eocdIdx = i;
                        break;
                    }
                }
            }
            if (eocdIdx < 0) return false;

            long cdSize = ReadUInt32LE(tail, eocdIdx + 12);
            long cdOffset = ReadUInt32LE(tail, eocdIdx + 16);
            var eocdFileOffset = tailStart + eocdIdx;

            // 2. 支持 ZIP64 EOCD Locator (0x07064b50) 与 ZIP64 EOCD Record (0x06064b50)
            if ((cdSize == 0xFFFFFFFFL || cdOffset == 0xFFFFFFFFL) && eocdFileOffset >= 20)
            {
                Span<byte> loc = stackalloc byte[20];
                fs.Seek(eocdFileOffset - 20, SeekOrigin.Begin);
                fs.ReadExactly(loc);
                if (loc[0] == 0x50 && loc[1] == 0x4B && loc[2] == 0x06 && loc[3] == 0x07)
                {
                    var z64Offset = ReadInt64LE(loc, 8);
                    if (z64Offset < 0 || z64Offset + 56 > fileLen) return true;
                    Span<byte> z64 = stackalloc byte[56];
                    fs.Seek(z64Offset, SeekOrigin.Begin);
                    fs.ReadExactly(z64);
                    if (z64[0] == 0x50 && z64[1] == 0x4B && z64[2] == 0x06 && z64[3] == 0x06)
                    {
                        cdSize = ReadInt64LE(z64, 40);
                        cdOffset = ReadInt64LE(z64, 48);
                    }
                }
            }

            if (cdOffset < 0 || cdSize <= 0 || cdOffset >= fileLen) return false;
            var cdEnd = Math.Min(cdOffset + cdSize, fileLen);
            if (cdEnd <= cdOffset) return false;

            // 3. 流式按 46 字节中央目录条目头步进扫描（零整文件内存占用，严格边界校验）
            Span<byte> hdr = stackalloc byte[46];
            var pos = cdOffset;
            while (pos + 46 <= cdEnd)
            {
                fs.Seek(pos, SeekOrigin.Begin);
                fs.ReadExactly(hdr);
                if (hdr[0] != 0x50 || hdr[1] != 0x4B || hdr[2] != 0x01 || hdr[3] != 0x02)
                {
                    break;
                }

                var flag = ReadUInt16LE(hdr, 8);
                if ((flag & 0x0001) != 0) return true;

                var nameLen = ReadUInt16LE(hdr, 28);
                var extraLen = ReadUInt16LE(hdr, 30);
                var cmtLen = ReadUInt16LE(hdr, 32);
                var step = 46L + nameLen + extraLen + cmtLen;
                if (pos + step > cdEnd) break;
                pos += step;
            }
            return false;
        }
        catch
        {
            // 无法判定时按"不可用"处理，避免写入未知内容
            return true;
        }
    }

    private static Version ParseVersion(string s)
    {
        var parts = s.Split('.');
        var nums = new List<int>();
        foreach (var p in parts)
        {
            if (int.TryParse(p, out var n)) nums.Add(n);
            else break;
        }
        while (nums.Count < 4) nums.Add(0);
        return new Version(nums[0], nums[1], nums[2], nums[3]);
    }

    internal static (bool AllCompiled, List<string> Errors) CompilePythonFiles(
        string stageDir,
        string? runtimeMajorMinor,
        CancellationToken ct = default)
    {
        var errors = new List<string>();
        var pyFiles = Directory.GetFiles(stageDir, "*.py", SearchOption.AllDirectories)
            .Where(path => !Path.GetFileName(path).Equals("__init__.py", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (pyFiles.Count == 0) return (true, errors);

        if (string.IsNullOrEmpty(runtimeMajorMinor))
        {
            errors.Add("未能识别应用虚拟环境对应的 Python 运行时版本");
            return (false, errors);
        }

        var pyExe = Scanner.FindPythonExeMatching(runtimeMajorMinor);
        if (string.IsNullOrEmpty(pyExe))
        {
            errors.Add($"未找到与 Python {runtimeMajorMinor} 匹配的影刀解释器");
            return (false, errors);
        }

        var exeVer = Scanner.GetPythonMajorMinor(pyExe);
        if (!string.Equals(exeVer, runtimeMajorMinor, StringComparison.Ordinal))
        {
            errors.Add($"解释器版本 {exeVer ?? "未知"} 与应用运行时 {runtimeMajorMinor} 不一致");
            return (false, errors);
        }

        // 单进程批量编译所有 .py 文件，通过 UTF-8 stdin 传递路径列表，既提速又避免命令行长度限制
        const string batchCompileScript =
            "import os, py_compile, sys\n" +
            "for raw in sys.stdin.read().splitlines():\n" +
            "    p = raw.strip()\n" +
            "    if not p: continue\n" +
            "    pyc = os.path.splitext(p)[0] + '.pyc'\n" +
            "    try:\n" +
            "        py_compile.compile(p, cfile=pyc, doraise=True)\n" +
            "        print('OK\t' + p, flush=True)\n" +
            "    except Exception as e:\n" +
            "        print('ERR\t' + p + '\t' + repr(e), file=sys.stderr, flush=True)\n";

        var psi = new ProcessStartInfo
        {
            FileName = pyExe,
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Utf8NoBom,
            StandardOutputEncoding = Utf8NoBom,
            StandardErrorEncoding = Utf8NoBom
        };
        psi.Environment["PYTHONUTF8"] = "1";
        psi.Environment["PYTHONIOENCODING"] = "utf-8";
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(batchCompileScript);

        var okPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var process = Process.Start(psi);
            if (process == null)
            {
                errors.Add("无法启动 Python 编译进程");
                return (false, errors);
            }

            var outTask = process.StandardOutput.ReadToEndAsync();
            var errTask = process.StandardError.ReadToEndAsync();

            try
            {
                foreach (var pyPath in pyFiles)
                {
                    process.StandardInput.WriteLine(pyPath);
                }
                process.StandardInput.Close();
            }
            catch (IOException)
            {
                // 子进程提前退出时，下方继续收集 stderr 诊断信息
            }

            var timeoutMs = Math.Clamp(pyFiles.Count * 5000, 30_000, 300_000);
            var sw = Stopwatch.StartNew();
            while (!process.WaitForExit(100))
            {
                if (ct.IsCancellationRequested)
                {
                    try { process.Kill(true); } catch { }
                    ct.ThrowIfCancellationRequested();
                }
                if (sw.ElapsedMilliseconds >= timeoutMs)
                {
                    try { process.Kill(true); } catch { }
                    errors.Add($"Python 批量编译超时 ({timeoutMs / 1000}s)");
                    return (false, errors);
                }
            }

            var outText = outTask.GetAwaiter().GetResult();
            var errText = errTask.GetAwaiter().GetResult();

            foreach (var line in outText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                if (line.StartsWith("OK\t", StringComparison.Ordinal))
                {
                    okPaths.Add(line[3..].Trim());
                }
            }

            foreach (var line in errText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                errors.Add(line.Trim());
            }

            var compiledCount = 0;
            foreach (var pyPath in pyFiles)
            {
                var pycPath = Path.ChangeExtension(pyPath, ".pyc");
                if (okPaths.Contains(pyPath) && File.Exists(pycPath))
                {
                    try
                    {
                        File.Delete(pyPath);
                        compiledCount++;
                    }
                    catch (Exception ex)
                    {
                        errors.Add($"删除已编译源码失败 {Path.GetFileName(pyPath)}: {ex.Message}");
                    }
                }
            }

            var allCompiled = process.ExitCode == 0 && compiledCount == pyFiles.Count && errors.Count == 0;
            if (!allCompiled && errors.Count == 0)
            {
                errors.Add($"仅编译成功 {compiledCount}/{pyFiles.Count} 个 Python 文件 (exit={process.ExitCode})");
            }
            return (allCompiled, errors);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            errors.Add($"Python 编译异常: {ex.Message}");
            return (false, errors);
        }
    }

    internal static void EnsureSubflowIntegrity(string stageDir, JsonObject pkgData, string robotDir)
    {
        var flows = pkgData["flows"] as JsonArray;
        var stageDev = Path.Combine(stageDir, ".dev");
        Directory.CreateDirectory(stageDev);

        // 1. 确保并保留 workspace.state.json（影刀设计器打开流程标签页与工作区布局所必需）
        var stageStateFile = Path.Combine(stageDev, "workspace.state.json");
        if (!File.Exists(stageStateFile))
        {
            var candidateStateDirs = new[]
            {
                Path.Combine(robotDir, ".dev"),
                robotDir,
                Directory.GetParent(robotDir)?.FullName != null ? Path.Combine(Directory.GetParent(robotDir)!.FullName, ".dev") : null
            };
            foreach (var cDir in candidateStateDirs)
            {
                if (string.IsNullOrEmpty(cDir)) continue;
                var srcState = Path.Combine(cDir, "workspace.state.json");
                if (File.Exists(srcState))
                {
                    try
                    {
                        File.Copy(srcState, stageStateFile, true);
                        break;
                    }
                    catch { }
                }
            }
        }

        if (flows == null || flows.Count == 0) return;

        var candidateSrcDirs = new List<string> { robotDir };
        var parentDir = Directory.GetParent(robotDir)?.FullName;
        if (!string.IsNullOrEmpty(parentDir) && !string.Equals(parentDir, robotDir, StringComparison.OrdinalIgnoreCase))
        {
            candidateSrcDirs.Add(parentDir);
            var subRobot = Path.Combine(parentDir, "xbot_robot");
            if (Directory.Exists(subRobot) && !candidateSrcDirs.Contains(subRobot))
            {
                candidateSrcDirs.Add(subRobot);
            }
        }

        // 2. 遍历校验并修复 package.json 中声明的每一个流程文件
        foreach (var fl in flows)
        {
            if (fl is not JsonObject fo) continue;
            var fn = fo["filename"]?.ToString();
            var kind = fo["kind"]?.ToString() ?? "Visual";
            if (string.IsNullOrWhiteSpace(fn) || !IsSafeSingleSegment(fn)) continue;

            if (string.Equals(kind, "Visual", StringComparison.OrdinalIgnoreCase))
            {
                var plainFlowPath = Path.Combine(stageDev, $"{fn}.flow.json");
                var encFlowPath = Path.Combine(stageDev, $"{fn}.flow.json.enc");
                if (!CommonUtil.IsSubPathOf(stageDev, plainFlowPath) || !CommonUtil.IsSubPathOf(stageDev, encFlowPath))
                    continue;

                // 若只有 .enc，将其解密生成明文 .flow.json
                if (!File.Exists(plainFlowPath) && File.Exists(encFlowPath))
                {
                    try
                    {
                        var encBytes = File.ReadAllBytes(encFlowPath);
                        var (doc, _) = CryptoHelper.DecryptFlowData(encBytes);
                        using (doc)
                        {
                            if (doc != null)
                            {
                                File.WriteAllText(plainFlowPath, doc.RootElement.GetRawText(), Utf8NoBom);
                            }
                        }
                    }
                    catch { }
                }

                // 若 stageDir 内均未找到，从源目录各候选路径中深度检索
                if (!File.Exists(plainFlowPath))
                {
                    foreach (var sDir in candidateSrcDirs)
                    {
                        var srcPlain = Path.Combine(sDir, ".dev", $"{fn}.flow.json");
                        var srcEnc = Path.Combine(sDir, ".dev", $"{fn}.flow.json.enc");

                        if (File.Exists(srcPlain))
                        {
                            try
                            {
                                File.Copy(srcPlain, plainFlowPath, true);
                                break;
                            }
                            catch { }
                        }
                        else if (File.Exists(srcEnc))
                        {
                            try
                            {
                                File.Copy(srcEnc, encFlowPath, true);
                                var encBytes = File.ReadAllBytes(srcEnc);
                                var (doc, _) = CryptoHelper.DecryptFlowData(encBytes);
                                using (doc)
                                {
                                    if (doc != null)
                                    {
                                        File.WriteAllText(plainFlowPath, doc.RootElement.GetRawText(), Utf8NoBom);
                                        break;
                                    }
                                }
                            }
                            catch { }
                        }
                    }
                }

                // 确保旧版本遗留的 base64 密文文件被解密为标准 JSON
                if (File.Exists(plainFlowPath))
                {
                    try
                    {
                        var rawBytes = File.ReadAllBytes(plainFlowPath);
                        var (doc, wasEncrypted) = CryptoHelper.DecryptFlowData(rawBytes);
                        using (doc)
                        {
                            if (doc != null && wasEncrypted)
                            {
                                File.WriteAllText(plainFlowPath, doc.RootElement.GetRawText(), Utf8NoBom);
                            }
                        }
                    }
                    catch { }
                }
                else
                {
                    try
                    {
                        var stub = new JsonObject
                        {
                            ["name"] = fo["name"]?.ToString() ?? fn,
                            ["memo"] = "",
                            ["kind"] = "visual",
                            ["blocks"] = new JsonArray()
                        };
                        File.WriteAllText(plainFlowPath, stub.ToJsonString(JsonWriteOptions), Utf8NoBom);
                    }
                    catch { }
                }
            }
            else if (string.Equals(kind, "Code", StringComparison.OrdinalIgnoreCase))
            {
                var pyFile = Path.Combine(stageDir, $"{fn}.py");
                if (!CommonUtil.IsSubPathOf(stageDir, pyFile)) continue;
                if (!File.Exists(pyFile))
                {
                    foreach (var sDir in candidateSrcDirs)
                    {
                        var srcPy = Path.Combine(sDir, $"{fn}.py");
                        if (File.Exists(srcPy))
                        {
                            try
                            {
                                File.Copy(srcPy, pyFile, true);
                                break;
                            }
                            catch { }
                        }
                    }
                }
            }
        }
    }

    internal static void RepairFlowBlockDisplays(string stageDir, JsonObject pkgData)
    {
        // 仅处理本应用自身的 .dev 目录，不触碰 xbot_extensions\activity_*\.dev
        var rootDev = Path.Combine(stageDir, ".dev");
        if (!Directory.Exists(rootDev)) return;

        var flows = pkgData["flows"] as JsonArray;
        if (flows == null || flows.Count == 0) return;

        var flowMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var fl in flows)
        {
            if (fl is JsonObject fo)
            {
                var fn = fo["filename"]?.ToString();
                var nm = fo["name"]?.ToString();
                if (!string.IsNullOrEmpty(fn) && !string.IsNullOrEmpty(nm))
                {
                    flowMap[fn] = nm;
                }
            }
        }
        if (flowMap.Count == 0) return;

        // 按明文 .flow.json 路径配对分组，避免旧 .flow.json.enc 覆盖更新的明文 .flow.json
        var pairs = new Dictionary<string, (bool HasPlain, bool HasEnc)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var file in Directory.GetFiles(rootDev, "*.*", SearchOption.AllDirectories))
            {
                if (file.EndsWith(".flow.json", StringComparison.OrdinalIgnoreCase))
                {
                    pairs.TryGetValue(file, out var state);
                    pairs[file] = (true, state.HasEnc);
                }
                else if (file.EndsWith(".flow.json.enc", StringComparison.OrdinalIgnoreCase))
                {
                    var plain = file[..^4];
                    pairs.TryGetValue(plain, out var state);
                    pairs[plain] = (state.HasPlain, true);
                }
            }
        }
        catch
        {
            return;
        }

        foreach (var (plainFlowFile, state) in pairs)
        {
            var encFlowFile = plainFlowFile + ".enc";
            try
            {
                // 优先采用修改时间更新的权威源；仅当明文不存在或 .enc 严格更新时才读取 .enc
                bool useEncAsSource;
                if (state.HasPlain && state.HasEnc)
                {
                    useEncAsSource = File.GetLastWriteTimeUtc(encFlowFile) > File.GetLastWriteTimeUtc(plainFlowFile);
                }
                else
                {
                    useEncAsSource = !state.HasPlain && state.HasEnc;
                }

                var sourceFile = useEncAsSource ? encFlowFile : plainFlowFile;
                var rawData = File.ReadAllBytes(sourceFile);
                var (doc, wasEncrypted) = CryptoHelper.DecryptFlowData(rawData);
                string rootJson;
                using (doc)
                {
                    if (doc == null) continue;
                    rootJson = doc.RootElement.GetRawText();
                }

                var node = JsonNode.Parse(rootJson);
                if (node is not JsonObject flowObj) continue;

                var modified = false;
                if (flowObj["blocks"] is JsonArray blocks)
                {
                    modified = RepairBlocksRecursive(blocks, flowMap);
                }

                var updatedJson = flowObj.ToJsonString(JsonWriteOptions);

                // 仅在需要更新或缺少明文时写明文（绝不回退覆盖更新的明文）
                if (modified || !state.HasPlain || useEncAsSource || wasEncrypted)
                {
                    File.WriteAllText(plainFlowFile, updatedJson, Utf8NoBom);
                }

                // 若存在 .enc，用权威修复后的最新内容回写 .enc，保证双格式一致
                if (state.HasEnc)
                {
                    var encryptedBytes = CryptoHelper.EncryptFlowData(updatedJson);
                    File.WriteAllBytes(encFlowFile, encryptedBytes);
                }
            }
            catch
            {
                // ignore flow repair errors for corrupted files
            }
        }
    }

    private static bool TryRepairRefDisplay(JsonObject? refObj, Dictionary<string, string> flowMap)
    {
        if (refObj == null) return false;
        var val = refObj["value"]?.ToString();
        if (string.IsNullOrEmpty(val)) return false;
        var targetFn = val.Contains(':') ? val.Split(':')[^1] : val;
        if (flowMap.TryGetValue(targetFn, out var expectedName) && refObj["display"]?.ToString() != expectedName)
        {
            refObj["display"] = expectedName;
            return true;
        }
        return false;
    }

    private static bool RepairBlocksRecursive(JsonArray blocks, Dictionary<string, string> flowMap)
    {
        var modified = false;
        foreach (var b in blocks)
        {
            if (b is not JsonObject bObj) continue;

            var inputs = bObj["inputs"] as JsonObject;
            if (TryRepairRefDisplay(inputs?["process"] as JsonObject, flowMap))
            {
                modified = true;
            }
            if (TryRepairRefDisplay(inputs?["module"] as JsonObject, flowMap))
            {
                modified = true;
            }

            foreach (var containerKey in BlockContainerKeys)
            {
                if (bObj[containerKey] is JsonArray subBlocks && subBlocks.Count > 0)
                {
                    if (RepairBlocksRecursive(subBlocks, flowMap))
                    {
                        modified = true;
                    }
                }
            }
        }
        return modified;
    }
}
