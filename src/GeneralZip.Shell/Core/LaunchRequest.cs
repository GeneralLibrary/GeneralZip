namespace GeneralZip.Shell.Core;

/// <summary>右键菜单入口的启动请求（由注册表命令行解析而来）。</summary>
public sealed class LaunchRequest
{
    /// <summary>失败原因（解析失败时非空）。</summary>
    public string? Error { get; private init; }

    public ShellMode Mode { get; private init; }

    /// <summary>解压落点（仅解压模式有意义）。</summary>
    public ExtractPlacement Placement { get; private init; }

    /// <summary>解压模式是否先弹参数对话框（--dialog）。</summary>
    public bool ShowDialog { get; private init; }

    /// <summary>选中项（文件/文件夹/归档）。</summary>
    public IReadOnlyList<string> Paths { get; private init; } = [];

    public static LaunchRequest Compress(IReadOnlyList<string> paths) =>
        new() { Mode = ShellMode.Compress, Paths = paths };

    public static LaunchRequest Extract(IReadOnlyList<string> paths, ExtractPlacement placement, bool showDialog) =>
        new() { Mode = ShellMode.Extract, Placement = placement, ShowDialog = showDialog, Paths = paths };

    public static LaunchRequest Browse(IReadOnlyList<string> paths) =>
        new() { Mode = ShellMode.Browse, Paths = paths };

    public static LaunchRequest Fail(string error) => new() { Error = error };

    /// <summary>
    /// 解析注册表命令行参数：
    /// <c>--compress %*</c> / <c>--extract --here %*</c> / <c>--extract --subdir %*</c> /
    /// <c>--extract --dialog %*</c> / <c>--browse %*</c>。
    /// 标志与路径顺序无关（Explorer 一次调用传全部选中项）。
    /// </summary>
    public static LaunchRequest Parse(string[] args)
    {
        if (args.Length == 0)
        {
            return Fail("用法: GeneralZip.Shell.exe --compress <路径...> | --extract --here|--subdir|--dialog <归档...> | --browse <归档...>");
        }

        var paths = new List<string>();
        ShellMode mode = ShellMode.Extract;
        var placement = ExtractPlacement.Here;
        var showDialog = false;
        var modeSeen = false;

        foreach (var raw in args)
        {
            switch (raw)
            {
                case "--compress":
                case "-c":
                    mode = ShellMode.Compress;
                    modeSeen = true;
                    break;
                case "--extract":
                case "-x":
                    mode = ShellMode.Extract;
                    modeSeen = true;
                    break;
                case "--browse":
                case "-b":
                    mode = ShellMode.Browse;
                    modeSeen = true;
                    break;
                case "--here":
                    placement = ExtractPlacement.Here;
                    break;
                case "--subdir":
                    placement = ExtractPlacement.Subdir;
                    break;
                case "--dialog":
                    showDialog = true;
                    break;
                default:
                    if (raw.StartsWith('-'))
                    {
                        return Fail($"未知参数: {raw}");
                    }

                    paths.Add(raw);
                    break;
            }
        }

        if (!modeSeen)
        {
            return Fail("缺少操作模式（--compress / --extract / --browse）");
        }

        if (paths.Count == 0)
        {
            return Fail(mode switch
            {
                ShellMode.Compress => "未选择要压缩的内容",
                ShellMode.Browse => "未选择要查看的归档",
                _ => "未选择要解压的归档",
            });
        }

        return mode switch
        {
            ShellMode.Compress => Compress(paths),
            ShellMode.Browse => Browse(paths),
            _ => Extract(paths, placement, showDialog),
        };
    }
}

/// <summary>右键操作模式。</summary>
public enum ShellMode
{
    /// <summary>添加到压缩包（弹参数对话框）。</summary>
    Compress,

    /// <summary>解压（落点由 Placement 决定；ShowDialog 时先弹参数对话框）。</summary>
    Extract,

    /// <summary>查看压缩包（条目列表 + 勾选解压）。</summary>
    Browse,
}
