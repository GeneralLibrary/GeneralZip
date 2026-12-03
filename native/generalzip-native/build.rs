//! 构建脚本：补齐依赖 crate 缺失的系统库链接。
//!
//! unrar_sys 0.5.8 在 Windows 上只链接 shell32/powrprof，遗漏了 vendored unrar
//! C++ 代码所需的 advapi32（registry / 令牌 / 旧版 CryptoAPI，共 13 个符号）。
//! windows-gnu 目标的 mingw 链接 spec 默认带 advapi32 所以侥幸可用；MSVC 目标
//! 必须显式链接。本地文件为 Cargo 自动探测的 package 根 build.rs，输出作用于
//! 最终 cdylib 链接，正好覆盖符号缺失的位置。
//!
//! 上游修复后（unrar_sys 补上 advapi32）本文件可移除。

fn main() {
    let target_os = std::env::var("CARGO_CFG_TARGET_OS").unwrap_or_default();
    let target_env = std::env::var("CARGO_CFG_TARGET_ENV").unwrap_or_default();
    if target_os == "windows" && target_env == "msvc" {
        println!("cargo:rustc-link-lib=advapi32");
    }
}
