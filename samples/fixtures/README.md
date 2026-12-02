# 示例文件（fixtures）

本目录存放由 GeneralZip 生成的**公开演示用样例归档**，覆盖全部支持的格式：
1. 快速验证本组件的读写能力（无需自行构造）；
2. 作为跨版本兼容性的回归锚点（测试代码逐一校验内容 SHA-256）。

> ⚠️ 加密样例的口令即为本目录公开记录的演示口令，**不承载任何真实数据**；
> 请勿在实际业务中复用。

## 口令（仅加密样例需要）

```
GeneralZip-Demo-2026
```

（源码中由运行时拼接派生，亦可用环境变量 `GENERALZIP_FIXTURE_PASSWORD` 覆盖生成器。）

## 明文样例

| 文件 | 格式 | 条目 | SHA-256 |
|---|---|---|---|
| `sample.zip` | ZIP | `readme.txt` + `data/binary.bin` | 见下方脚本输出 |
| `sample.7z` | 7z（LZMA2） | 同上（含 `data/` 目录条目） | 同上 |
| `sample.tar` | TAR（ustar） | 同上 | 同上 |
| `sample.tar.gz` | TAR.GZ | 同上 | 同上 |
| `sample.tar.bz2` | TAR.BZ2（原生核心） | 同上 | 同上 |
| `sample.gz` | GZIP 单文件 | `sample.gz`（说明文本） | — |
| `sample.bz2` | BZIP2 单文件（原生核心） | `sample.bz2` | — |
| `sample.xz` | XZ 单文件（原生核心） | `sample.xz` | — |
| `sample.zst` | ZSTD 单文件（原生核心） | `sample.zst` | — |
| `sample.lz4` | LZ4 帧单文件（原生核心） | `sample.lz4` | — |

单文件编解码样例的明文即一段说明文本（解压后可直接查看）。
多条目归档的明文 SHA-256（生成器每次运行打印）：

| 条目 | 大小 | SHA-256 |
|---|---|---|
| `readme.txt` | 211 B | `0e9a09f91a677ae8f20eca115ad5b513f21a4081b373adc3fb6a9fc34631e5f1` |
| `data/binary.bin` | 64 KB | `6f171634b41436360023b146b21a4f2c1cb73832546258f3f00e076b70cffb7e` |

> 说明文本使用 LF（`\n`）行尾且在生成器/测试两侧均以显式字节构造，
> 不随源码检出平台的行尾配置漂移。

## 加密样例

| 文件 | 格式 | 加密算法 | 说明 |
|---|---|---|---|
| `secret-sm4.zip` | ZIP | **SM4-GM**（SM4-CTR + SM3-HMAC，自研国密规范） | 见 [docs/CRYPTO-SPEC.md](../../docs/CRYPTO-SPEC.md) |
| `secret-winzipaes256.zip` | ZIP | WinZip AES-256（AE-2，通用互通） | WinZip/7-Zip/Windows 可解 |
| `secret-zipcrypto.zip` | ZIP | ZipCrypto（PKWARE 传统，弱加密，仅兼容演示） | 勿用于真实数据 |
| `secret-7z-aes256.7z` | 7z | 7z AES-256（LZMA2） | 经 Rust 原生核心 |

加密样例条目同明文多条目归档（SHA-256 同上表）。

## RAR 说明

RAR 为专有压缩格式，组件**仅支持读取**且无法生成样例（无任何合规编码器）。
如需 RAR 样例，请用 WinRAR 自行创建后放入本目录——组件的 RAR 读取能力
（含密码解密）由原生核心提供。

## 验证方法

```csharp
using GeneralZip;

// 多条目归档
using var reader = ArchiveReader.Open("samples/fixtures/sample.tar.gz");
foreach (var entry in reader.Entries)
{
    using var s = reader.OpenEntryStream(entry);
    using var ms = new MemoryStream();
    s.CopyTo(ms);
}

// 加密归档
using var encrypted = ArchiveReader.Open("samples/fixtures/secret-sm4.zip",
    o => o.Password = "GeneralZip-Demo-2026");
```

或运行回归测试（自动逐条目校验内容）：

```powershell
dotnet test tests/GeneralZip.Tests          # ZIP 加密 fixtures + 明文样例
dotnet test tests/GeneralZip.Native.Tests   # 7z fixture + 原生编解码 fixtures
```

## 再生成

```powershell
dotnet run -c Release --project samples/GeneralZip.Fixtures
```

生成器确定性：明文内容固定（文本 + 固定种子 LCG 二进制），
但加密归档本身含随机盐/IV，每次生成的归档字节不同——以明文 SHA-256 为准。

## 互操作锚点（`interop/` 子目录）

以下归档由**独立实现**生成（py7zr、pycdlib、python zipfile、手写 GNU cpio newc），
GeneralZip 仅作为读取方 —— 这是跨实现兼容性的回归锚点，加密样例口令同上。

| 文件 | 生成方 | 说明 |
|---|---|---|
| `py7zr-sample.7z` | py7zr | 7z LZMA2，2 条目 |
| `py7zr-secret.7z` | py7zr | 7z AES-256 加密（演示口令） |
| `pycdlib-sample.iso` | pycdlib | ISO9660 + Joliet，含子目录 |
| `python-zip64.zip` | python zipfile | force_zip64 头部（sparse.bin 条目携带 Zip64 字段） |
| `gnu-cpio-newc.cpio` | 手写 newc | 含 S_IFLNK 符号链接条目 |
| `unrar-version.rar` | unrar 源码测试归档 | RAR 明文（`VERSION` → `unrar-0.4.0`） |
| `unrar-solid.rar` | 同上 | RAR solid 归档 |
| `unrar-unicode.rar` | 同上 | RAR5 unicode 文件名 |
| `unrar-crypted.rar` | 同上 | RAR 内容加密，口令 `unrar` |
| `unrar-hpw-password.rar` | 同上 | RAR 头部+内容加密，口令 `password` |

由 `tests/GeneralZip.Tests/InteropFixtureTests.cs` 逐一校验；RAR 五件由
`tests/GeneralZip.Native.Tests/RarFixtureTests.cs` 在核心具备 rar 能力位时校验，
并由 Release 流水线的 smoke test 对**实际发布产物**复检（防功能矩阵与产物脱节）。
