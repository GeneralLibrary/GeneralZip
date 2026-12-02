using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using GeneralZip;
using GeneralZip.Abstractions;

namespace GeneralZip.Native;

/// <summary>原生条目视图（由列表 JSON 反序列化）。</summary>
internal sealed class NativeEntryView : IArchiveEntry
{
    public string FullName { get; set; } = string.Empty;

    public long Size { get; set; } = -1;

    public bool IsDirectory { get; set; }

    public long MtimeWindowsFileTime { get; set; }

    public bool HasMtime { get; set; }

    public string Name
    {
        get
        {
            var idx = FullName.LastIndexOf('/');
            return idx >= 0 ? FullName.Substring(idx + 1) : FullName;
        }
    }

    public long CompressedSize => -1;

    public DateTimeOffset? LastWriteTime =>
        HasMtime ? DateTimeOffset.FromFileTime(MtimeWindowsFileTime) : null;

    public bool IsEncrypted { get; set; }

    public string? EncryptionAlgorithm { get; set; }

    public uint? Crc32 => null;

    public string? Comment => null;

    /// <summary>解析核心返回的条目 JSON：[{"name":..,"size":..,"isDir":..,"mtime":..,"hasMtime":..}]。</summary>
    /// <exception cref="ArchiveCorruptedException">核心返回空/非法 JSON（损坏归档或核心内部错误）。</exception>
    public static List<NativeEntryView> Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new ArchiveCorruptedException("Native entry listing is empty (corrupted archive or native core failure)");
        }

        var list = new List<NativeEntryView>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                throw new ArchiveCorruptedException(
                    $"Native entry listing is not a JSON array (kind={doc.RootElement.ValueKind}, length={json.Length})");
            }

            foreach (var element in doc.RootElement.EnumerateArray())
            {
                var name = element.TryGetProperty("name", out var nameElement) && nameElement.ValueKind == JsonValueKind.String
                    ? nameElement.GetString() ?? string.Empty
                    : string.Empty;
                list.Add(new NativeEntryView
                {
                    FullName = name.Replace('\\', '/'),
                    Size = element.TryGetProperty("size", out var size) && size.TryGetInt64(out var s) ? s : -1,
                    IsDirectory = element.TryGetProperty("isDir", out var dir) && dir.ValueKind == JsonValueKind.True,
                    MtimeWindowsFileTime = element.TryGetProperty("mtime", out var mtime) && mtime.TryGetInt64(out var m) ? m : 0,
                    HasMtime = element.TryGetProperty("hasMtime", out var has) && has.ValueKind == JsonValueKind.True,
                });
            }
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException or OverflowException)
        {
            // 损坏归档可能让原生列表返回半截/非法 JSON；一律视作归档损坏，不泄漏 JSON 细节异常
            throw new ArchiveCorruptedException(
                $"Native entry listing is malformed (length={json.Length}, head='{Excerpt(json)}')", null, ex);
        }

        return list;
    }

    private static string Excerpt(string text)
    {
        const int max = 64;
        var printable = new string(text.Take(max)
            .Select(c => c < 0x20 || c > 0x7E ? '?' : c)
            .ToArray());
        return text.Length > max ? printable + "…" : printable;
    }
}

/// <summary>原生调用状态 → 异常映射（口令错误由调用方结合 PasswordProvider 重试）。</summary>
internal static class NativeCall
{
    public static Exception ToException(int status, string context, string? entryName = null)
    {
        var detail = GzpNative.LastError();
        return status switch
        {
            GzpNative.GzpErrPassword => new InvalidPasswordException(entryName ?? context),
            GzpNative.GzpErrNotFound => new FileNotFoundException($"{context}: {detail}"),
            GzpNative.GzpErrFormat => new ArchiveCorruptedException($"{context}: {detail}", entryName),
            GzpNative.GzpErrUnsupported => new NotSupportedException($"{context}: {detail}"),
            GzpNative.GzpErrPanic => new ArchiveException($"{context}: native core internal error: {detail}", entryName),
            GzpNative.GzpErrArg => new ArgumentException($"{context}: invalid argument: {detail}"),
            GzpNative.GzpErrBuffer => new ArchiveException($"{context}: buffer too small", entryName),
            _ => new ArchiveException($"{context}: {detail}", entryName),
        };
    }

    /// <summary>两段式条目列表获取（先探长度，再取数据）。</summary>
    public static string ListJson(bool rar, string path, byte[]? password)
    {
        var pwLen = password != null ? (uint)(password.Length - 1) : 0;

        var status = rar
            ? GzpNative.gzp_rar_list_json(GzpNative.Utf8Z(path), password, pwLen, null, 0, out var needed)
            : GzpNative.gzp_7z_list_json(GzpNative.Utf8Z(path), password, pwLen, null, 0, out needed);

        if (status == GzpNative.GzpOk)
        {
            return "[]";
        }

        if (status != GzpNative.GzpErrBuffer)
        {
            throw ToException(status, $"{(rar ? "RAR" : "7z")} listing failed: {path}");
        }

        // 损坏归档可能给出荒谬的条目列表长度；上限保护避免为错误尺寸预分配大缓冲。
        const uint MaxListingBytes = 64u * 1024 * 1024;
        if (needed == 0 || needed > MaxListingBytes)
        {
            throw new ArchiveCorruptedException(
                $"{(rar ? "RAR" : "7z")} listing reported an implausible JSON length ({needed} bytes): {path}");
        }

        var buffer = new byte[needed];
        status = rar
            ? GzpNative.gzp_rar_list_json(GzpNative.Utf8Z(path), password, pwLen, buffer, (uint)buffer.Length, out var written)
            : GzpNative.gzp_7z_list_json(GzpNative.Utf8Z(path), password, pwLen, buffer, (uint)buffer.Length, out written);

        if (status != GzpNative.GzpOk)
        {
            throw ToException(status, $"{(rar ? "RAR" : "7z")} listing failed: {path}");
        }

        if ((long)written > buffer.Length)
        {
            throw new ArchiveCorruptedException(
                $"{(rar ? "RAR" : "7z")} listing returned {written} bytes into a {buffer.Length}-byte buffer: {path}");
        }

        return System.Text.Encoding.UTF8.GetString(buffer, 0, (int)written);
    }
}

/// <summary>口令解析：预置口令 → 提供者（重试计数由提供者内部管理）。</summary>
internal static class PasswordResolver
{
    public static byte[]? Resolve(ArchiveOpenOptions options, string? entryName)
    {
        if (options.PasswordProvider != null)
        {
            var pw = options.PasswordProvider.GetPassword(new PasswordRequest(
                PasswordScope.WholeArchive, entryName, 1, options.MaxPasswordAttempts));
            return GzpNative.PasswordBytes(pw);
        }

        return GzpNative.PasswordBytes(options.Password);
    }
}
