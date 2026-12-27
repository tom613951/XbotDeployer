using System;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace XbotDeployer.Core;

internal static class CommonUtil
{
    private static readonly string[] SizeUnits = ["B", "KB", "MB", "GB", "TB"];
    private const int CryptProtectUiForbidden = 0x1;

    /// <summary>
    /// 无 BOM UTF-8 编码：影刀自身写出的 JSON/脚本均无 BOM。
    /// </summary>
    public static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// 缩进 JSON 序列化选项：保持中文原样 UTF-8，不产生 \uXXXX 转义。
    /// </summary>
    public static readonly JsonSerializerOptions JsonWriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>
    /// 紧凑 JSON 序列化选项：用于 HTTP API 请求体。
    /// </summary>
    public static readonly JsonSerializerOptions JsonCompactOptions = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static string FormatBytes(long numBytes)
    {
        var sign = numBytes < 0 ? "-" : "";
        ulong abs = numBytes < 0 ? unchecked((ulong)(-(numBytes + 1))) + 1UL : (ulong)numBytes;
        double val = abs;
        foreach (var unit in SizeUnits)
        {
            if (val < 1024.0 || unit == "TB")
            {
                if (unit == "B")
                {
                    return string.Create(CultureInfo.InvariantCulture, $"{sign}{(long)val} B");
                }
                return string.Create(CultureInfo.InvariantCulture, $"{sign}{val:F2} {unit}");
            }
            val /= 1024.0;
        }
        return string.Create(CultureInfo.InvariantCulture, $"{sign}{val:F2} TB");
    }

    /// <summary>
    /// 按 Windows CreateProcess 规则安全转义命令行单个参数。
    /// </summary>
    public static string QuoteArg(string arg)
    {
        if (string.IsNullOrEmpty(arg)) return "\"\"";
        var needsQuote = false;
        foreach (var ch in arg)
        {
            if (char.IsWhiteSpace(ch) || ch == '"')
            {
                needsQuote = true;
                break;
            }
        }
        if (!needsQuote) return arg;

        var sb = new StringBuilder(arg.Length + 8);
        sb.Append('"');
        var backslashes = 0;
        foreach (var ch in arg)
        {
            if (ch == '\\')
            {
                backslashes++;
            }
            else if (ch == '"')
            {
                sb.Append('\\', backslashes * 2 + 1);
                sb.Append('"');
                backslashes = 0;
            }
            else
            {
                if (backslashes > 0)
                {
                    sb.Append('\\', backslashes);
                    backslashes = 0;
                }
                sb.Append(ch);
            }
        }
        if (backslashes > 0)
        {
            sb.Append('\\', backslashes * 2);
        }
        sb.Append('"');
        return sb.ToString();
    }

    public static bool IsReparsePoint(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            var attrs = File.GetAttributes(path);
            return (attrs & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 判断 candidatePath 在规范化后是否严格位于 baseDir 之内（allowEqual=true 时允许相等）。
    /// </summary>
    public static bool IsSubPathOf(string baseDir, string candidatePath, bool allowEqual = false)
    {
        if (string.IsNullOrWhiteSpace(baseDir) || string.IsNullOrWhiteSpace(candidatePath))
            return false;
        try
        {
            var fullBase = Path.GetFullPath(baseDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var fullCand = Path.GetFullPath(candidatePath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(fullBase, fullCand, StringComparison.OrdinalIgnoreCase))
            {
                return allowEqual;
            }
            var prefix = fullBase + Path.DirectorySeparatorChar;
            return fullCand.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 检查从 targetPath 向上直到 baseDir（包含 targetPath 本身、不含 baseDir）之间
    /// 是否存在任意已落盘的重解析点（符号链接/目录联接）。若 targetPath 不在 baseDir 内则视为不安全返回 true。
    /// </summary>
    public static bool HasReparsePointBetween(string baseDir, string targetPath)
    {
        if (!IsSubPathOf(baseDir, targetPath, allowEqual: true))
            return true;
        try
        {
            var fullBase = Path.GetFullPath(baseDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var current = Path.GetFullPath(targetPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            while (!string.IsNullOrEmpty(current) && !string.Equals(current, fullBase, StringComparison.OrdinalIgnoreCase))
            {
                if ((File.Exists(current) || Directory.Exists(current)) && IsReparsePoint(current))
                {
                    return true;
                }
                var parent = Path.GetDirectoryName(current);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }
                current = parent.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            return false;
        }
        catch
        {
            return true;
        }
    }

    public static string TruncateForDisplay(string? text, int maxLen = 200)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var sb = new StringBuilder(Math.Min(text.Length, maxLen + 4));
        var prevSpace = false;
        foreach (var ch in text.Trim())
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
            else
            {
                sb.Append(ch);
                prevSpace = false;
            }
            if (sb.Length >= maxLen)
            {
                sb.Append("...");
                break;
            }
        }
        return sb.ToString();
    }

    public static byte[] ProtectCurrentUser(byte[] plainBytes)
    {
        ArgumentNullException.ThrowIfNull(plainBytes);
        if (plainBytes.Length == 0) return [];

        var inBlob = default(DataBlob);
        var outBlob = default(DataBlob);
        try
        {
            inBlob.cbData = plainBytes.Length;
            inBlob.pbData = Marshal.AllocHGlobal(plainBytes.Length);
            Marshal.Copy(plainBytes, 0, inBlob.pbData, plainBytes.Length);

            if (!CryptProtectData(ref inBlob, null, nint.Zero, nint.Zero, nint.Zero, CryptProtectUiForbidden, out outBlob))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "DPAPI CryptProtectData failed");
            }

            var result = new byte[outBlob.cbData];
            if (outBlob.cbData > 0 && outBlob.pbData != nint.Zero)
            {
                Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
            }
            return result;
        }
        finally
        {
            if (inBlob.pbData != nint.Zero) Marshal.FreeHGlobal(inBlob.pbData);
            if (outBlob.pbData != nint.Zero) LocalFree(outBlob.pbData);
        }
    }

    public static byte[] UnprotectCurrentUser(byte[] cipherBytes)
    {
        ArgumentNullException.ThrowIfNull(cipherBytes);
        if (cipherBytes.Length == 0) return [];

        var inBlob = default(DataBlob);
        var outBlob = default(DataBlob);
        try
        {
            inBlob.cbData = cipherBytes.Length;
            inBlob.pbData = Marshal.AllocHGlobal(cipherBytes.Length);
            Marshal.Copy(cipherBytes, 0, inBlob.pbData, cipherBytes.Length);

            if (!CryptUnprotectData(ref inBlob, nint.Zero, nint.Zero, nint.Zero, nint.Zero, CryptProtectUiForbidden, out outBlob))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "DPAPI CryptUnprotectData failed");
            }

            var result = new byte[outBlob.cbData];
            if (outBlob.cbData > 0 && outBlob.pbData != nint.Zero)
            {
                Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
            }
            return result;
        }
        finally
        {
            if (inBlob.pbData != nint.Zero) Marshal.FreeHGlobal(inBlob.pbData);
            if (outBlob.pbData != nint.Zero) LocalFree(outBlob.pbData);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public nint pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        nint pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        nint ppszDataDescr,
        nint pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint LocalFree(nint hMem);
}
