# GeneralZip 待办清单

> 来源：2026-11-29 全库审查（功能缺口 + 生产化评估）。
> 实测基线（本轮完成后的最新值）：托管测试 **197/197**，原生集成测试 **41/41**（win-x64 核心），
> 变异 fuzz 90 秒 101 万次执行 0 发现。

## 一、行为正确性问题（P0 · 改动小收益大）

- [x] **1. 加密选项静默忽略** —— 写入口前置校验：格式不支持加密（TAR/CPIO/GZ/BZ2/XZ/ZST/LZ4/BROTLI/ISO/CAB）
  且给了 `EncryptionAlgorithm`/`EncryptionProvider` 时抛 `UnsupportedFormatException`；
  只给 `Password` 不给算法（ZIP 这类）也直接拒绝。7z 这类"口令即加密"格式通过
  `IPasswordOnlyEncryptionFormat` 标记接口豁免。创建失败时删除半成品文件/分卷。
  - `src/GeneralZip/ArchiveWriter.cs`（`OpenOnStreamCore`）
  - 回归：`WriteOptionValidationTests`（6 例）
- [x] **2. 压缩等级透传缺失** —— 新增 `CodecLevels` 统一映射：bzip2(1..9)/zstd(1..22)/xz(0..9)/brotli(0..11)
  按 `CompressionLevelChoice` 选档；单文件格式、TAR.GZ/TAR.BZ2、ZIP 的 BZip2/Zstd 条目全部透传；
  native 侧 bzip2 块大小、xz 预设与 LZMA2 字典属性同步生效。LZ4 帧规范无等级字段（文档说明）。
  - `Formats/Codecs/{CodecLevels,SingleFileCodecFormat,NativeStreams,BuiltinCodecs}.cs`
  - `Formats/Tar/TarFormat.cs`、`Formats/Zip/ZipWriter.cs`、`native/.../stream.rs`、`native/.../xz.rs`
  - 回归：`CompressionLevelTests`（托管 3 例）、`CodecLevelTests`（原生 7 例，含最小/最大档产物大小比较）
- [x] **3. KDF 默认迭代次数偏低** —— 默认 10,000 → **200,000**（`KdfDefaults.Iterations`，20×），
  并校验规范区间 1,000~10,000,000；`iterations` 随容器记录，旧归档照旧解密。
  同时把 PBKDF2-HMAC-SM3 提速约 2×（预计算 ipad/opad 状态 + SM3 工作区复用，输出逐比特不变）。
  - `Abstractions/ArchiveWriteOptions.cs`、`Cryptography/{KdfDefaults,Kdf,Sm3Digest,Sm4GmProvider}.cs`
  - `docs/CRYPTO-SPEC.md` §3/§10.6/§11
  - 回归：`WriteOptionValidationTests`、`CryptoPrimitiveTests`（既有标准向量全绿）

## 二、能力扩展（P1 · 按需求取舍）

- [x] **4. CAB MSZIP 读取** —— MSZIP 块（`CK` + raw deflate）按 32 KiB 共享历史窗口解码；
  支持块内任意条目偏移、前向 seek 与回绕。校验错误的 `CK` 抛 `ArchiveCorruptedException`。
  - `src/GeneralZip/Formats/Cab/CabFormat.cs`
  - 回归：`CabCompressionTests`（11 例，fixtures 见 `samples/fixtures/cab/`）
- [x] **5. 7z 写入增强**
  - [x] 5a. 头部（文件名）加密写选项 —— `ArchiveWriteOptions.EncryptSevenZipHeader`（默认 true）；
    另修复 two 个上游行为：sevenz-rust2 在小归档上会静默退回明文 header，因此加了标准的
    `K_ENCODED_HEADER` 封装步骤；列出改为只读头部元数据（仅内容加密的归档可无口令列名）。
  - [x] 5b. 写入去镜像暂存目录 —— 改为增量 FFI（`gzp_7z_writer_open/add/finish/close`，内容经回调拉取），
    不再创建 `gzp-stage-*` 镜像树（只保留一个压缩工作文件供 sevenz-rust2 寻址）。
  - [x] 5c. 条目读取去临时文件改流式 —— 拉式句柄（`gzp_7z_entry_open/read/close`，有界通道后台解码 + CRC 校验），
    不再产生 `gzp-*.bin`。
  - `native/.../sevenz.rs`、`src/GeneralZip/Native/{GzpNative,SevenZipNativeFormat}.cs`
  - 回归：`SevenZipEnhancementTests`（10 例）、`SevenZipRewriteTests`（4 例）
- [x] **6. split ZIP 支持 append/remove** —— 分卷归档原地重写：源卷经多卷流读取，写回沿用源卷大小，
  临时卷集搬到目标卷集并清理多余旧卷；单卷 `.001` 按普通文件处理。
  - `src/GeneralZip/GeneralZip.cs`、`Internal/SplitVolume.cs`
  - 回归：`SplitVolumeRewriteTests`（5 例）
- [x] **7. 混合加密算法归档的安全重写** —— 不再抛异常：`ArchiveEntryMetadata.EncryptionAlgorithm`
  支持条目级算法（null = 继承写选项、空串 = 显式明文），ZIP 逐条目解析提供者；
  rm/convert/append 保留每个条目的原算法（含明文条目），无口令时仍显式失败。
  - `Abstractions/IArchiveWriter.cs`、`Formats/Zip/ZipWriter.cs`、`Repack.cs`、`GeneralZip.cs`
  - 回归：`MixedEncryptionRewriteTests`（5 例）
- [x] **8. CPIO odc/binary 写入** —— `ArchiveWriteOptions.CpioVariant`（Newc/Odc/Binary）三种布局
  按各自字段宽度/对齐规则序列化，与既有读取器逐字节对齐（含 END/TRAILER 与 512 块填充）。
  - `Formats/Cpio/{CpioFormat,CpioWriteVariant}.cs`
  - 回归：`CpioWriteVariantTests`（10 例）、`CpioRobustnessTests`（6 例）
- [x] **9. CAB LZX 读取** —— 纯托管 LZX 解码器（verbatim/aligned/uncompressed、32 KiB~2 MiB 窗口、
  跨 CFDATA 共享状态、Intel E8 变换）；Quantum 明确拒绝。
  - `Formats/Cab/LzxDecoder.cs`（759 行）
  - 回归：`CabCompressionTests` 的 6 个 LZX 用例（含 2 MiB 窗口回绕、UNCOMPRESSED 块、E8）
- [x] **10. 跨平台集成测试** —— CI 集成 job 改为矩阵：win-x64 / linux-x64 / osx-arm64 / osx-x64
  （`macos-15-intel`），外加 linux-musl-x64 在 Alpine SDK 容器内跑原生测试。
  - `.github/workflows/ci.yml`
  - 备注：配置已就绪，需 push 后首跑确认（本地只能验证 win-x64）
- [x] **11. CI 常态化 fuzz** —— fuzz harness 新增确定性变异模式（`--mutate/--seconds/--seed/--out`，
  保留格式魔数、结构化变异、异常即落盘复现）；CI 增加 `fuzz-smoke` job，另有每日夜间
  `.github/workflows/fuzz-nightly.yml`（15 分钟预算）。AFL++ 仍是本地深挖手段。
  - `fuzz/GeneralZip.Fuzz/Program.cs`、`.github/workflows/{ci,fuzz-nightly}.yml`
  - 附带修复：fuzz 发现的 CPIO 头解析异常泄漏（FormatException/Overflow/超长名称）→ 统一
    `ArchiveCorruptedException`
- [~] **12. 密码学审计** —— **外部第三方审计未做（无法由代码闭环）**。本轮可落地的缓解：
  SM2 托管标量乘加盲化（k' = k + r·n，固定 320 位循环）；解密继续走 RustCrypto 常数时间实现；
  `docs/CRYPTO-SPEC.md` 新增 §12「安全评估与审计状态」明确已验证项、已知弱点与遗留事项。
  合规/密评仍需外部审计报告，这条保持未完成。
  - `src/GeneralZip/Cryptography/Sm2.cs`、`docs/CRYPTO-SPEC.md` §12

## 三、文档与小清理（P2 · 顺手做）

- [x] **13. README 已知限制过时** —— zstd「一次性内存 API」更正为：主流路径
  （`gzp_codec_crun` → `stream.rs`）为流式零临时文件，仅遗留 `gzp_codec_compress` 为一次性实现。
  - `README.zh-CN.md`、`README.md`、`README.en.md`
- [x] **14. README 测试数过时** —— 更新为「197 个托管测试 + 41 个原生集成测试」。
  - `README.zh-CN.md:220`、`README.md` / `README.en.md`
  - 备注：`README.md` 与 `README.en.md` 内容相同，已同步
- [x] **15. CS0169 死字段警告 ×2** —— 删除 `VolumeSplitStream._buffered`、`SevenZipNativeReader._entryViews`
- [x] **16. XML 注释错误** —— `ExtractionOptions` 的 cref 改为 `global::GeneralZip.*`；
  `UnixAbstractions`/`GeneralZip` 的歧义 cref 改为具体签名/`<c>`；补 `Compress(Stream,…)` 的 `<param>`
  - 顺带清理：`Repack.CopyEntries` 新增参数的 `<param>`、7z/CAB 新代码引入的 CS0184/CS0652
- [x] **17. xUnit2013 警告 ×2** —— 改用 `Assert.Empty`
- 额外：`docs/ARCHITECTURE.md` §7.2 FFI 契约按真实导出符号重写，§13 能力表同步本轮变化

## 无需动（固有限制，勿浪费时间）

- RAR 只读 —— 压缩算法 RARLAB 专有，任何合规实现均无法写
- TAR/GZ/BZ2/XZ/ZSTD/LZ4/BROTLI/CPIO/ISO/CAB 无加密 —— 格式规范本身没有加密字段，不是组件未实现；
  写入侧现在会明确拒绝而不是静默产出明文
- ZipCrypto 写默认关闭 —— 刻意设计（56 位弱加密），`AllowWeakZipCrypto` 显式启用
- CAB Quantum 压缩 —— 未实现（LZX 已覆盖主流场景），明确报不支持
- 7z 原地追加 —— 读出→重写语义（Append/Convert），与 ZIP 的原地追加不同

## 已达标（生产化现状基线）

- 测试全绿：托管 197/197 + 原生 41/41（win-x64）
- CI：3 OS 托管测试 + 5 RID Rust 核心构建 + 5 路原生集成（win-x64/linux-x64/linux-musl-x64/osx-x64/osx-arm64）
  + fuzz smoke + release 冒烟
- Fuzz：本地 AFL++（fuzz/README.md）+ CI 变异 fuzz（PR smoke + 每日夜间）
- 加密卫生：常数时间比较、密钥用后清零、SM4-GM encrypt-then-MAC（HMAC-SM3 + AAD）、错误口令快速失败、
  写侧加密选项前置校验、KDF 默认 200k
- 工程面：零第三方 NuGet 依赖、GB/T 标准向量锁定、fixtures 跨版本锚点、MIT

## 建议节奏（更新）

1. 外部密码学审计（#12）—— 需要第三方输入，建议在密评/合规前安排
2. push 后确认 CI 新矩阵首跑（尤其 `macos-15-intel` 与 Alpine 容器内 musl 集成）
3. 后续按需求排期：CAB 多文件夹/多卷、7z 原生 API 的进一步去临时文件（目前仍保留一个压缩工作文件）
