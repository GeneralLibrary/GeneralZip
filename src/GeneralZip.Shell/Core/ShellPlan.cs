using System.Globalization;

namespace GeneralZip.Shell.Core;

/// <summary>
/// 右键集成纯逻辑（无 UI 依赖，可单测）：压缩包默认名推导、解压目标推导、
/// 归档扩展名表（与 installer 的 NSIS 注册片段保持一致）、体积字符串解析。
/// </summary>
public static class ShellPlan
{
    /// <summary>注册进右键菜单的归档扩展名（小写、不含点）。修改时须同步 installer/GeneralZip.gpack 的 NSIS 片段。</summary>
    public static readonly string[] ArchiveExtensions =
    [
        "zip", "7z", "rar", "tar", "tgz", "tbz2", "txz", "tzst",
        "gz", "bz2", "xz", "zst", "lz4", "br", "cpio", "iso", "cab",
    ];

    /// <summary>压缩默认名推导的兜底名（多选且父目录不可名时使用）。</summary>
    public const string FallbackArchiveName = "Archive";

    /// <summary>
    /// 推导选中项的压缩包基名（不含扩展名）：
    /// 单文件 → 去扩展名的文件名；单文件夹 → 文件夹名；
    /// 多选同父目录 → 父目录名（盘根退化到 <see cref="FallbackArchiveName"/>）；
    /// 多选散落 → 首项基名。
    /// </summary>
    public static string GetBaseName(IReadOnlyList<string> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        if (sources.Count == 0)
        {
            return FallbackArchiveName;
        }

        var fulls = sources.Select(Path.GetFullPath).ToList();

        if (fulls.Count == 1)
        {
            var path = fulls[0];
            if (Directory.Exists(path))
            {
                return GetDirectoryName(path) ?? FallbackArchiveName;
            }

            // Explorer 风格：先剥归档扩展名（a.tar.gz → a），再剥常规扩展名（a.txt → a）
            var stripped = StripArchiveExtension(Path.GetFileName(path));
            var withoutExt = Path.GetFileNameWithoutExtension(stripped);
            var baseName = withoutExt.Length == 0 ? stripped : withoutExt;
            return baseName.Length == 0 ? FallbackArchiveName : baseName;
        }

        var parents = fulls
            .Select(p => Path.GetDirectoryName(p) ?? string.Empty)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (parents.Count == 1)
        {
            return GetDirectoryName(parents[0]) ?? FallbackArchiveName;
        }

        var first = StripArchiveExtension(Path.GetFileName(fulls[0]));
        var firstWithoutExt = Path.GetFileNameWithoutExtension(first);
        var firstName = firstWithoutExt.Length == 0 ? first : firstWithoutExt;
        return firstName.Length == 0 ? FallbackArchiveName : firstName;
    }

    /// <summary>
    /// 推导默认压缩包完整路径：目标目录取公共父目录（单选取项所在目录），基名 + 格式扩展名；
    /// 目标已存在时追加 yyyyMMdd-HHmmss 时间戳避让。
    /// </summary>
    public static string DeriveDefaultArchivePath(IReadOnlyList<string> sources, string formatExtension)
    {
        if (string.IsNullOrEmpty(formatExtension))
        {
            throw new ArgumentException("Format extension required", nameof(formatExtension));
        }

        var ext = formatExtension.StartsWith('.') ? formatExtension : "." + formatExtension;
        var fulls = sources.Select(Path.GetFullPath).ToList();
        var targetDir = fulls.Count == 1
            ? Path.GetDirectoryName(fulls[0]) ?? string.Empty
            : Path.GetDirectoryName(fulls[0]) ?? string.Empty;

        var name = GetBaseName(sources) + ext;
        var candidate = Path.Combine(targetDir, name);
        if (!File.Exists(candidate) && !Directory.Exists(candidate))
        {
            return candidate;
        }

        var stamped = $"{GetBaseName(sources)}.{DateTime.Now:yyyyMMdd-HHmmss}{ext}";
        return Path.Combine(targetDir, stamped);
    }

    /// <summary>
    /// 归档文件名 → 同名文件夹名：迭代剥离已知归档扩展名（处理 .tar.gz 双扩展）。
    /// "a.tar.gz"→"a"，"a.zip"→"a"，"v1.2.zip"→"v1.2"，"readme"→"readme"。
    /// </summary>
    public static string StripArchiveExtension(string fileName)
    {
        var name = fileName;
        while (true)
        {
            var ext = MatchArchiveExtension(name);
            if (ext == null)
            {
                return name;
            }

            var stem = name[..^ext.Length];
            if (stem.Length == 0 || stem.EndsWith('.'))
            {
                return name;
            }

            name = stem;
        }
    }

    /// <summary>匹配路径末尾的归档扩展名（含点，大小写不敏感）；非归档扩展名返回 null。</summary>
    public static string? MatchArchiveExtension(string path)
    {
        var name = path;
        var dot = name.LastIndexOf('.');
        if (dot < 0)
        {
            return null;
        }

        var ext = name[dot..];
        return ArchiveExtensions.Any(e => string.Equals(ext, "." + e, StringComparison.OrdinalIgnoreCase))
            ? ext
            : null;
    }

    /// <summary>解压目标目录推导。"here"=归档所在目录；"subdir"=归档同名文件夹（去归档扩展名）。</summary>
    public static string DeriveExtractDestination(string archivePath, ExtractPlacement placement)
    {
        var full = Path.GetFullPath(archivePath);
        var dir = Path.GetDirectoryName(full) ?? throw new ArgumentException("Archive has no parent directory", nameof(archivePath));
        return placement == ExtractPlacement.Here
            ? dir
            : Path.Combine(dir, StripArchiveExtension(Path.GetFileName(full)));
    }

    /// <summary>
    /// 解析体积字符串为字节（7-Zip 风格后缀）：空/0 → 0（不分卷）；
    /// 支持 K/KB、M/MB、G/GB 后缀（大小写不敏感，可带 B）；纯数字按字节。非法时抛 FormatException。
    /// </summary>
    public static long ParseSizeBytes(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return 0;
        }

        var s = text.Trim();
        long multiplier = 1;
        var end = s.Length;
        if (end >= 2 && char.ToLowerInvariant(s[end - 1]) == 'b')
        {
            end--;
        }

        var unit = char.ToUpperInvariant(s[end - 1]);
        if (unit is 'K' or 'M' or 'G')
        {
            multiplier = unit switch
            {
                'K' => 1024L,
                'M' => 1024L * 1024,
                'G' => 1024L * 1024 * 1024,
                _ => 1,
            };
            end--;
        }

        var numberPart = s[..end].Trim();
        if (numberPart.Length == 0 || !long.TryParse(numberPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
        {
            throw new FormatException($"Invalid size: {text}");
        }

        if (value < 0)
        {
            throw new FormatException($"Negative size: {text}");
        }

        return checked(value * multiplier);
    }

    private static string? GetDirectoryName(string path)
    {
        var name = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        return string.IsNullOrEmpty(name) ? null : name;
    }
}

/// <summary>解压落点模式。</summary>
public enum ExtractPlacement
{
    /// <summary>解压到归档所在目录。</summary>
    Here,

    /// <summary>解压到归档同名子文件夹。</summary>
    Subdir,
}
