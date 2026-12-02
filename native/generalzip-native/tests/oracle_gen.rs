//! 互操作 oracle 归档生成器（不在常规 CI 中断言，按环境变量触发）：
//!
//! ```text
//! GZP_ORACLE_DIR=<目录> cargo test --test oracle_gen -- --nocapture
//! ```
//!
//! 用 sevenz-rust2 的全部编码器方法产出 7z 归档，供托管侧验证矩阵读取回环
//! （BCJ2 只有解码器、无编码器，其样本需外部提供）。加密归档（AES-256、
//! 头部加密开/关）也在此生成，口令固定为 `gzp-oracle-pw`。

use std::fs;
use std::io::Read;
use std::path::PathBuf;

use sevenz_rust2::encoder_options::AesEncoderOptions;
use sevenz_rust2::{ArchiveEntry, ArchiveWriter, EncoderConfiguration, EncoderMethod, Password};

const PASSWORD: &str = "gzp-oracle-pw";

fn payload(seed: u8, len: usize) -> Vec<u8> {
    // 可复现的混合内容：文本头 + LCG 伪随机体（压缩比中等，含不可压段）
    let mut data = Vec::with_capacity(len);
    data.extend_from_slice(b"GeneralZip oracle archive payload\n");
    let mut lcg = (seed as u32).wrapping_mul(0x9E37_79B9) | 1;
    while data.len() < len {
        lcg = lcg.wrapping_mul(1664525).wrapping_add(1013904223);
        data.push((lcg >> 24) as u8);
    }
    data
}

fn write_archive(path: &PathBuf, methods: Vec<EncoderConfiguration>, plain: Option<&str>) {
    let data = payload(42, 512 * 1024);
    let mut writer = ArchiveWriter::create(path).expect("create archive");
    if let Some(pw) = plain {
        // AES-256 内容加密；头部加密开关由调用方在 finish 后无法区分，
        // 因此这里直接用 set_encrypt_header 控制（第二个加密归档由加密+加密头部生成）
        writer.set_content_methods(vec![
            AesEncoderOptions::new(Password::from(pw)).into(),
            EncoderConfiguration::new(EncoderMethod::LZMA2),
        ]);
        writer.set_encrypt_header(true);
    } else {
        writer.set_content_methods(methods);
    }

    let mut entry = ArchiveEntry::new_file("oracle.bin");
    entry.has_stream = true;
    entry.size = data.len() as u64;
    writer
        .push_archive_entry(entry, Some(&data[..]))
        .expect("push entry");

    let text_entry = ArchiveEntry::new_file("notes/readme.txt");
    writer
        .push_archive_entry(text_entry, Some(&b"oracle readme\n"[..]))
        .expect("push text entry");

    writer.finish().expect("finish");
}

fn read_back(path: &PathBuf, pw: Option<&str>) -> (usize, usize) {
    let password = Password::from(pw.unwrap_or(""));
    let mut reader = sevenz_rust2::ArchiveReader::open(path, password).expect("open archive");
    let mut seen = 0;
    let mut bytes = 0usize;
    reader
        .for_each_entries(|entry, stream| {
            if entry.has_stream {
                let mut buf = vec![0u8; 65536];
                loop {
                    let n = stream.read(&mut buf).expect("read entry");
                    if n == 0 {
                        break;
                    }
                    bytes += n;
                }
                seen += 1;
            }
            Ok(true)
        })
        .expect("iterate");
    (seen, bytes)
}

#[test]
fn generate_oracle_archives() {
    let Ok(dir) = std::env::var("GZP_ORACLE_DIR") else {
        println!("GZP_ORACLE_DIR not set; skipping oracle generation");
        return;
    };
    let out = PathBuf::from(&dir);
    fs::create_dir_all(&out).expect("create oracle dir");

    let cases: Vec<(&str, Vec<EncoderConfiguration>)> = vec![
        (
            "lzma2.7z",
            vec![EncoderConfiguration::new(EncoderMethod::LZMA2)],
        ),
        (
            "lzma.7z",
            vec![EncoderConfiguration::new(EncoderMethod::LZMA)],
        ),
        (
            "copy.7z",
            vec![EncoderConfiguration::new(EncoderMethod::COPY)],
        ),
        (
            "bzip2.7z",
            vec![EncoderConfiguration::new(EncoderMethod::BZIP2)],
        ),
        (
            "deflate.7z",
            vec![EncoderConfiguration::new(EncoderMethod::DEFLATE)],
        ),
        (
            "ppmd.7z",
            vec![EncoderConfiguration::new(EncoderMethod::PPMD)],
        ),
        (
            "lz4.7z",
            vec![EncoderConfiguration::new(EncoderMethod::LZ4)],
        ),
        (
            "brotli.7z",
            vec![EncoderConfiguration::new(EncoderMethod::BROTLI)],
        ),
        (
            "bcj-x86-lzma2.7z",
            vec![
                EncoderConfiguration::new(EncoderMethod::BCJ_X86_FILTER),
                EncoderConfiguration::new(EncoderMethod::LZMA2),
            ],
        ),
        (
            "delta-lzma2.7z",
            vec![
                EncoderConfiguration::new(EncoderMethod::DELTA_FILTER),
                EncoderConfiguration::new(EncoderMethod::LZMA2),
            ],
        ),
    ];

    for (name, methods) in &cases {
        let path = out.join(name);
        write_archive(&path, methods.clone(), None);
        let (count, bytes) = read_back(&path, None);
        assert_eq!(count, 2, "{name}: entry count");
        assert!(bytes > 0, "{name}: payload bytes");
        println!("oracle {} -> {} entries, {} bytes", name, count, bytes);
    }

    // 加密：AES-256 + 头部加密
    let encrypted = out.join("aes256-headerenc.7z");
    write_archive(&encrypted, Vec::new(), Some(PASSWORD));
    let (count, bytes) = read_back(&encrypted, Some(PASSWORD));
    assert_eq!(count, 2);
    println!("oracle aes256-headerenc.7z -> {} entries, {} bytes", count, bytes);

    // 加密：AES-256，明文头部（文件名可无口令列出）
    let data = payload(42, 512 * 1024);
    let path = out.join("aes256-plainheader.7z");
    let mut writer = ArchiveWriter::create(&path).expect("create archive");
    writer.set_content_methods(vec![
        AesEncoderOptions::new(Password::from(PASSWORD)).into(),
        EncoderConfiguration::new(EncoderMethod::LZMA2),
    ]);
    writer.set_encrypt_header(false);
    let mut entry = ArchiveEntry::new_file("oracle.bin");
    entry.has_stream = true;
    entry.size = data.len() as u64;
    writer
        .push_archive_entry(entry, Some(&data[..]))
        .expect("push entry");
    writer.finish().expect("finish");
    let (count, bytes) = read_back(&path, Some(PASSWORD));
    assert_eq!(count, 1);
    println!("oracle aes256-plainheader.7z -> {} entries, {} bytes", count, bytes);
}
