<div align="center">

<img src="docs/banner.png" alt="GeneralZip">

# GeneralZip

**跨格式、可加密（含国密）、事件驱动的 .NET 压缩组件**

[![CI](https://github.com/GeneralLibrary/GeneralZip/actions/workflows/ci.yml/badge.svg)](https://github.com/GeneralLibrary/GeneralZip/actions/workflows/ci.yml)
[![Release](https://github.com/GeneralLibrary/GeneralZip/actions/workflows/release.yml/badge.svg)](https://github.com/GeneralLibrary/GeneralZip/actions/workflows/release.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![.NET](https://img.shields.io/badge/.NET-netstandard2.0%20%7C%20net8.0-blueviolet)](https://learn.microsoft.com/dotnet/standard/net-standard)

[English](README.en.md) | [**中文**](README.md)

</div>

---

## 为什么选择 GeneralZip？

- **一套 API 覆盖多种格式** —— ZIP、7z、RAR、TAR、GZ、BZ2、XZ、Zstd、LZ4、Brotli、CPIO（读写），ISO9660 与 CAB（只读），魔数自动探测。再也不用为某个文件找专门的库。
- **真实世界归档兼容** —— TAR 支持 PAX 扩展头/硬链接/GNU 长名，gzip 支持多 member 拼接，7z 覆盖 7-Zip 全部常规方法与 BCJ2 滤链（经 py7zr 互操作锚点回归）。
- **正确的加密** —— WinZip AES 通用互通；**SM4-GM 国密**以文档化的自定义 ZIP 扩展实现；**SM2-GM 国密信封**（数据密钥经 SM2 公钥封装，公钥分发、无共享口令）；KDF 注册表可插拔；所有算法通过一个 `EncryptionAlgorithm` 开关切换。
- **为应用而生** —— 完整事件系统（进度、交互取密、覆盖决策、错误策略）、全 API `CancellationToken`、`IProgress<T>` 支持、并行压缩/解压、`IAsyncEnumerable` 条目枚举、glob 过滤。
- **核心包零第三方 NuGet 依赖** —— 密码学原语（SM3/SM4/SM2）与 TAR/CPIO 容器为纯 C# 实现，经 GB/T 标准向量锁定；原生编解码（7z/bzip2/xz/zstd/lz4/brotli）位于可选的 Rust 原生核心，全部纯 Rust，回调式流式转码零临时文件。

## 安装

```
dotnet add package GeneralZip
```

目标框架 `netstandard2.0` 与 `net8.0`。

> 一个包，能力齐全。包内已捆绑 win-x64、linux-x64、linux-musl-x64、osx-x64、osx-arm64
> 五个平台的预编译 Rust 原生核心，首次使用时自动探测并加载，**无需任何初始化调用**；
> 若平台无对应核心，7z/RAR 与原生编解码优雅降级，其余能力不受影响。

## Windows 安装包与右键菜单

`GeneralZip.Shell` 提供带图形界面的 Windows 桌面集成：安装后右键文件 / 文件夹，在
「GeneralZip」子菜单（经典菜单，Windows 11 中位于「显示更多选项」）里压缩与解压。
子菜单由与 7-Zip 同构的 COM Shell 扩展 `generalzip_shellext.dll`（Rust，实现
`IShellExtInit` + `IContextMenu`）在 Explorer 进程内按选中项类型运行时生成：归档文件显示
解压项，其它文件 / 文件夹显示压缩项，多选时全部为归档才显示解压项；点击后拉起同目录的
`GeneralZip.Shell.exe`（`--compress` / `--extract` / `--browse`）。

- **添加到压缩包...** —— 7-Zip 风格参数对话框（格式 / 等级 / 方法 / 线程 / 分卷 /
  追加模式 / 完成后删除源文件 / 密码加密），确定后进入进度窗（可取消）。
- **解压到当前文件夹 / 解压到同名文件夹** —— 直达执行；加密归档弹密码窗，
  目标冲突弹覆盖确认（是 / 否 / 全是 / 全否 / 取消）。
- **解压文件...** —— 先弹参数对话框再解压（目标路径、覆盖方式、预置密码）。
- **查看压缩包** —— 条目列表窗（名称 / 大小 / 压缩后 / 修改时间 / 加密标记），
  勾选任意条目解压到指定目录。
- 多选文件 / 多个归档一次传入（`IDataObject::CF_HDROP`）。

构建安装包（一条命令）：

```
powershell -ExecutionPolicy Bypass -File installer\make-installer.ps1
```

脚本依次完成：原生核心检查 → `cargo build` 右键菜单扩展（`native/generalzip-shellext`）→
Shell 自包含单文件发布 → 复制两个原生 DLL 到 `installer\publish` → 用 NSIS 编译
`installer\GeneralZip.nsi`，得到 `installer\output\GeneralZip-Setup-<版本>.exe`。
NSIS 3.13 在首次运行时自动下载到 `installer\tools\nsis`（下载经 SHA-256 校验；
`-NsisPath` 可指向已安装的 makensis）。

安装向导与主流安装包一致——欢迎 → 许可协议 → 安装目录 → 安装 → 完成——并随 Windows
显示语言自动切换中 / 英（任意中文显示语言回退简体中文）。许可页是中英双语的协议文本
（基于 MIT，见 `installer/license/`），exe 内嵌版本信息，安装后登记「程序和功能」
（名称 / 发布者 / 图标 / 大小 / 卸载入口 / 安装日期）。安装前自动关闭正在运行的
GeneralZip 窗口，并检查 64 位 + Windows 10 及以上。

静默安装 / 卸载：`GeneralZip-Setup-<版本>.exe /S`、
`"C:\Program Files\GeneralZip\Uninstall.exe" /S`。指定安装目录（必须是最后一个参数，
含空格也不加引号）：`/D=C:\我的工具`。

右键菜单的注册 / 清理与 7-Zip 一样直接写注册表（CLSID / Approved /
`*`·`Directory`·`Folder` 三个 `ContextMenuHandlers`）——安装器是 32 位进程，`RegDLL`
加载不了 x64 的扩展 DLL。Explorer 构建过菜单后会常驻映射该 DLL，覆盖安装时先把被占用
的旧文件改名成 `generalzip_shellext.N.old` 再落新文件，卸载时仍在用的 DLL 被挪到
`%TEMP%`。推送 `v*` 标签的 Release 流水线会用 release 的 win-x64 原生核心制作 Setup exe，
与 NuGet 包一起挂到 GitHub Release；CI 另在干净的 runner 上做静默安装 / 卸载往返冒烟。

## 快速开始

### 一行式压缩 / 解压

```csharp
using GeneralZip;

// 目录 → 归档（格式由扩展名决定）
await GeneralZip.CompressAsync(@"C:\data", @"D:\backup.zip");

// 归档 → 目录
var result = await GeneralZip.ExtractAsync(@"D:\backup.zip", @"D:\restore");
Console.WriteLine($"解压 {result.ProcessedCount} 个条目，失败 {result.FailedCount}");
```

### 加密归档

```csharp
using GeneralZip;
using GeneralZip.Abstractions;

// 写入：SM4-GM 国密 —— 规范见 docs/CRYPTO-SPEC.md
await GeneralZip.CompressAsync(@"C:\data", @"D:\backup.zip", o =>
{
    o.Level = CompressionLevelChoice.Optimal;
    o.EncryptionAlgorithm = "SM4-GM";          // 通用互通场景用 "WinZipAES256"
    o.Password = password;                     // 从密钥管理服务获取，切勿硬编码
    o.KdfIterations = 200_000;                 // SM3-PBKDF2 迭代次数（默认值；每条目独立盐）
});

// 读取：错误口令快速失败（条目级校验值），不会静默产生坏数据
using var reader = GeneralZipReader.Open(@"D:\backup.zip", o => o.Password = password);
var entry = reader.Entries[0];
using var stream = reader.OpenEntryStream(entry);   // 惰性解密 + 解压流
```

### 流式 API 与事件

```csharp
using GeneralZip;
using GeneralZip.Abstractions;

// 带进度创建归档
using var writer = GeneralZipWriter.CreateNew(@"D:\photos.zip", o =>
{
    o.Level = CompressionLevelChoice.SmallestSize;
    o.Progress = new Progress<ArchiveProgress>(p =>
        Console.Write($"\r{p.Percent:F0}% {p.CurrentEntry}"));
});
writer.AddFile(@"C:\a.pdf", "docs/a.pdf");
await writer.AddDirectoryAsync(@"C:\photos", "photos");
await writer.FinishAsync();     // Dispose 未 Finish 时也会自动收尾
```

```csharp
// 交互取密、覆盖与错误处理
using var reader = GeneralZipReader.Open(archivePath, configure: null, r =>
{
    // 整包加密格式（如 7z 头部加密）请在此订阅 —— Open 期间就可能需要口令。
    r.PasswordRequired += (_, e) =>
    {
        e.Password = PromptPassword(e.EntryName, e.Attempt);   // 你的 UI 逻辑
        if (e.Attempt >= 3) e.Cancel = true;                   // 3 次后放弃
    };
    r.OverallProgress += (_, p) => UpdateProgressBar(p.Percent, p.Eta);
});

var result = reader.ExtractToDirectory(@"D:\out", new ExtractionOptions
{
    OverwritePolicy = OverwritePolicy.Ask,      // 触发 reader.OverwriteQuery
    ErrorPolicy = ErrorPolicy.RaiseEvent,       // 触发 reader.ErrorReport（重试/跳过/中止）
    Filter = e => e.FullName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase),
});
```

### 完整性测试

```csharp
// 明文归档无需口令；加密归档需提供口令
using var testReader = GeneralZipReader.Open(path, o => o.Password = password);
var test = testReader.TestAll();
Console.WriteLine(test.Success ? "OK" : $"{test.FailedCount} 个条目失败");
```

### 格式探测与扩展

```csharp
var info = GeneralZip.DetectFormat(mysteryFile);    // 魔数优先，扩展名兜底
Console.WriteLine(info?.Name);                      // "ZIP"、"7Z"、"TAR.GZ" ...

// 注册自定义格式或加密算法
GeneralZip.Registry.Register(new MyArchiveFormat());
GeneralZip.Encryption.Register(new MyEncryptionProvider());
```

> 门面类与组件同名（`namespace GeneralZip` 中的 `class GeneralZip`）。
> 若需要与其它类型限定写法混用，可用 `using static GeneralZip.GeneralZip;` 裸调用 `CompressAsync()` 等。

## 格式与加密矩阵

| 格式 | 读 | 写 | 加密读 | 加密写 |
|---|:---:|:---:|:---:|:---:|
| ZIP（Store/Deflate/**BZip2/Zstd/LZMA**/Zip64） | ✓ | ✓ | ZipCrypto / WinZip AES / **SM4-GM** / **SM2-GM** | ✓ |
| 7z（读：LZMA/LZMA2/PPMd/BZip2/Deflate + BCJ2/BCJ×9/Delta 滤链；写：LZMA/LZMA2） | ✓ | ✓ | AES-256 | AES-256 |
| RAR4/RAR5 | ✓ | —（专有） | ✓ 密码 | — |
| TAR / TAR.GZ | ✓ | ✓ | — | — |
| GZ | ✓（.NET 内置） | ✓（.NET 内置） | — | — |
| BZ2 / XZ / ZSTD / LZ4 / BROTLI | ✓（原生核心） | ✓（原生核心） | — | — |
| CPIO（newc/odc/binary） | ✓ | ✓（newc） | — | — |
| ISO9660（+Joliet/Rock Ridge） | ✓ | —（只读） | — | — |
| CAB | ✓（NONE/MSZIP/LZX） | —（只读） | — | — |

> 7z/RAR 与 BZ2/XZ/ZSTD/LZ4/BROTLI 由 **Rust 原生核心**提供（全部纯 Rust crate）；
> 7z 读取基于 sevenz-rust2 0.27（经 py7zr/7-Zip 真实归档互操作验证，含 BCJ2 滤链、solid、
> 多 block、非 ASCII 文件名；Deflate64 与 zstd-in-7z 明确拒绝——7-Zip 本体不产生后者），
> 经回调式 FFI 流式转码，零临时文件。核心缺失时优雅降级：ZIP/TAR/CPIO/GZ（纯托管）
> 与全部 ZIP 系加密不受影响。ZIP 条目可选用 BZip2/Zstd/LZMA 压缩方法（与 7-Zip/Info-ZIP 互通）。

**部分 "—" 的原因：**

- **RAR 不可写** —— RAR 压缩算法为 RARLAB 专有，公开的 unrar 许可证明确禁止将其用于实现
  压缩器，全球只有 WinRAR 能生成 RAR 文件（7-Zip、libarchive 等同样只读不写）。
  读取（含密码解密）由原生核心完整支持。
- **TAR / GZ / BZ2 / XZ / ZSTD / LZ4 的加密列** —— 这些格式的规范中根本不存在加密机制：
  TAR 是纯"头 + 数据"容器，单文件编解码器也没有存放 KDF 参数、IV 或认证标签的位置。
  需要加密时可在应用层"先加密后压缩"，或改用 ZIP + WinZip AES / SM4-GM / SM2-GM。
- **SM4-GM 仅落地于 ZIP 是刻意设计** —— ZIP 的 extra field 机制天生支持第三方扩展，
  SM4-GM 与 SM2-GM 信封容器的二进制规范已在 [docs/CRYPTO-SPEC.md](docs/CRYPTO-SPEC.md) 完整文档化，
  供第三方实现互通；向 7z 这类标准化容器注入自定义加密会产出其他工具无法打开的归档。
- **ZipCrypto 写入默认关闭**（遗留 56 位弱加密），需显式启用；
  正式场景请选择 WinZip AES（通用互通）或 SM4-GM（国密合规）。
- **7z 加密由口令驱动**：只设 `Password` 即启用内容 AES-256（没有算法标识可选）；
  头部（文件名）加密由 `ArchiveWriteOptions.EncryptSevenZipHeader` 控制（默认 `true`）。
  7z 写入时条目内容直接流式进入原生编码器（无镜像暂存目录），单条目读取也是流式的
  （无逐条目临时文件）。

## 从源码构建

```powershell
.\build\build.ps1              # Rust 原生核心 + 托管构建 + 全部测试
.\build\build.ps1 -SkipNative  # 仅托管部分（7z/RAR 与原生编解码不可用）
```

前置要求：
- .NET SDK 8.0+
- Rust（仅原生核心需要）—— Windows 建议 GNU 工具链：
  ```powershell
  rustup-init.exe -y --default-toolchain stable-x86_64-pc-windows-gnu --profile minimal
  ```
- RAR 支持（`rar` cargo feature）：需要 C++ 工具链（Windows 为 MSVC，GNU 工具链不可用），默认关闭；
  Release 流水线在 win-x64/linux-x64/linux-arm64/osx-x64/osx-arm64 上启用（linux-musl-x64、win-arm64 与 win-x86 降级，见下）

### 手动部署原生核心

将 `generalzip_native.dll/.so/.dylib` 放到以下任一位置：
1. 应用程序目录；
2. 应用目录下的 `runtimes/<RID>/native/`；
3. `GENERALZIP_NATIVE` 环境变量指向的路径，

首次使用库时核心会被自动探测并加载，无需任何初始化调用。

## 示例文件

[samples/fixtures/](samples/fixtures/README.md) 内置**全部支持格式**的样例归档
（10 种明文 + 4 种加密变体），含公开演示口令与明文 SHA-256 校验值，
同时作为跨版本兼容性锚点由测试套件自动验证。

## 性能基准

全部格式的吞吐数据（含各加密算法的开销对比），由
[samples/GeneralZip.Bench](samples/GeneralZip.Bench/Program.cs) 测量：[docs/BENCHMARKS.md](docs/BENCHMARKS.md)。

## 文档

| 文档 | 内容 |
|---|---|
| [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) | 分层架构、接口契约、事件协议、Rust FFI 设计 |
| [docs/CRYPTO-SPEC.md](docs/CRYPTO-SPEC.md) | SM4-GM 加密 ZIP 容器二进制规范（第三方互通依据） |
| [docs/BENCHMARKS.md](docs/BENCHMARKS.md) | 全格式性能数据 |
| [samples/](samples/) | 可运行示例：基础用法、事件、基准、fixture 生成器 |
| [fuzz/](fuzz/) | 读路径 fuzzing：SharpFuzz/AFL++ 深挖 + CI 变异 fuzz（每日夜间任务）+ 健壮性回归 |

## 项目结构

```
src/GeneralZip/           组件库（托管核心 + 内置 Rust 原生核心绑定）
src/GeneralZip.Shell/     Windows 右键菜单 GUI（Avalonia）：压缩/解压参数对话框 + 进度窗
src/GeneralZip.Cli/       gz 命令行工具（dotnet tool）
native/generalzip-native/ Rust cdylib：7z/bzip2/xz/zstd/lz4 编解码（C ABI）
native/dlltool-shim-rs/   windows-gnu raw-dylib 构建辅助
native/generalzip-shellext/ Rust cdylib：Explorer 右键菜单 COM 扩展（IShellExtInit + IContextMenu）
installer/                Windows NSIS 安装包（中英双语许可页）+ 一键构建脚本，含右键菜单注册
tests/                    207+ 个托管测试 + 53 个原生集成测试：标准向量、互操作 oracle、事件、
                          fixtures、健壮性、格式边界
samples/                  示例 + 示例归档（fixtures）
build/                    一键构建脚本
```

## 已知限制

- RAR **仅读取** —— 压缩算法专有，任何合规实现均无法创建 RAR。发布的原生核心
  在 win-x64/linux-x64/linux-arm64/osx-x64/osx-arm64 启用 RAR 读取
  （linux-musl-x64 与 win-arm64 无 C++ 工具链而降级；win-x86 因 unrar crate 的
  32 位 Windows cdecl/stdcall 错配而降级；能力位协商，缺失时格式不注册）。
  Release 流水线 smoke test 对实际发布产物复检 RAR 读取。
- 7z 归档不支持原地追加（Append/Convert 为读出→重写语义）。
- SM4-GM 为自定义规范（ZIP 无官方 SM4 标准）；互通限于本组件与实现同一规范的第三方。
- BZ2/XZ/ZSTD/LZ4 依赖原生核心；GZip 始终可用（纯托管，且支持多 member 拼接流）。
- 7z 读取不含 Deflate64 与 zstd 方法（遇到即明确的 `UnsupportedCompressionMethod`）；
  7z+brotli 支持标准 brotli 流与 zstdmt skippable-frame 变体，python-brotli 流式产物
  （py7zr 创建）可解出全部数据但尾部校验失败——上游 brotli crate 与其 flush 语义的
  兼容问题，行为为 fail-fast 不产生坏数据。
- CAB 只读，支持 NONE（存储）/MSZIP/LZX 压缩文件夹；Quantum 以明确的
  `UnsupportedFormatException` 拒绝。ISO9660 亦只读。
- 原生编码的主流路径（`gzp_codec_crun` → `stream.rs` 流式编码器）为**流式零临时文件**转码；
  仅遗留的整文件 API（`gzp_codec_compress`）仍是一次性内存实现。
- 追加/删除/转换会重写归档：条目加密参数（盐/IV）重新生成，但**逐条目算法会保留**
  （含混合算法归档与明文条目）；分卷 ZIP 支持原地重写并沿用原卷大小。
- CPIO 写入支持 newc/odc/binary 三种变体（`ArchiveWriteOptions.CpioVariant`）；读取四者皆可。
- SM3/SM4/SM2 为自研实现且未经第三方密码学审计：托管 SM2 路径已加标量盲化但仍非严格常时，
  合规/密评场景请使用原生核心的 RustCrypto SM2 解密路径（见 `docs/CRYPTO-SPEC.md` §12）。

## 依赖与许可

**核心包零第三方 NuGet 依赖**——除微软官方维护的包外，不引用任何第三方 NuGet：

| 组件 | 用途 | 维护方 |
|---|---|---|
| System.IO.Compression / System.Security.Cryptography | Deflate、GZip 容器、AES、SHA1、PBKDF2-SHA1 | 微软官方 |
| SM3 / SM4 / HMAC-SM3 / PBKDF2-SM3 / TAR(ustar) / CRC32 | 本组件纯 C# 自研实现（GB/T 标准向量锁定） | GeneralZip |
| Microsoft.Bcl.AsyncInterfaces | netstandard2.0 异步 API 填充 | 微软官方 |
| Rust 原生核心：sevenz-rust2 / lzma-rs / lzma_rust2 / bzip2(libbz2-rs) / lz4_flex / rust-zstd | 7z、xz、bzip2、lz4、zstd 编解码 | Rust 社区（各依上游） |

欢迎 Issue 与 PR。提交前请运行 `build\build.ps1` 并确保全部测试通过。
基于 [MIT License](LICENSE) 发布。
