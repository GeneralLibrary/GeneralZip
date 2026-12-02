//! 7z 读写（含 AES-256 加密），基于 sevenz-rust2。

use std::fs;
use std::io::{BufWriter, Read, Write};
use std::os::raw::{c_char, c_int, c_void};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::mpsc::{sync_channel, Receiver};
use std::sync::Arc;

use sevenz_rust2::{
    ArchiveEntry, ArchiveReader, ArchiveWriter, Password,
    encoder_options::AesEncoderOptions,
};

use crate::caps::{password_from_ptr, set_error, str_from_c_ptr};
use crate::status;
use crate::{json_escape, CountingReader, ProgressCb, ProgressGate};

/// sevenz_rust2::Error → (状态码, 详情)。不触碰线程局部错误槽，
/// 以便工作线程把详情随通道回传给调用线程后再 `set_error`。
fn sz_error_info(err: &sevenz_rust2::Error) -> (c_int, String) {
    use sevenz_rust2::Error::*;
    let text = err.to_string();
    let code = match err {
        PasswordRequired | MaybeBadPassword(_) => status::ERR_PASSWORD,
        FileNotFound => status::ERR_NOT_FOUND,
        BadSignature(_) | UnsupportedVersion { .. } | UnsupportedCompressionMethod(_)
        | Unsupported(_) | ExternalUnsupported => status::ERR_FORMAT,
        ChecksumVerificationFailed | NextHeaderCrcMismatch => status::ERR_FORMAT,
        Io(_, _) | FileOpen(_, _) => status::ERR_IO,
        _ => status::ERR_FORMAT,
    };
    (code, format!("7z: {text}"))
}

/// 统一把 sevenz_rust2::Error 映射为状态码（口令错误独立标识，供上层重询问）。
fn map_sz_error(err: &sevenz_rust2::Error) -> c_int {
    let (code, message) = sz_error_info(err);
    set_error(message);
    code
}

fn make_password(pw: Option<String>) -> Password {
    match pw {
        Some(s) => Password::from(s.as_str()), // 7z 规范：UTF-16LE
        None => Password::empty(),
    }
}

/// 列出条目 → JSON 数组文本（两段式：缓冲不足返回 ERR_BUFFER 并回填所需长度）。
///
/// # Safety
/// path/out/out_len 必须为调用方持有的有效指针。
#[no_mangle]
pub unsafe extern "system" fn gzp_7z_list_json(
    path: *const c_char,
    password: *const u8,
    password_len: u32,
    out: *mut u8,
    cap: u32,
    out_len: *mut u32,
) -> c_int {
    let result = std::panic::catch_unwind(|| {
        list_json_impl(
            path,
            password_from_ptr(password, password_len),
            out,
            cap,
            out_len,
        )
    });
    match result {
        Ok(r) => r,
        Err(_) => {
            set_error("7z list: internal panic");
            if !out_len.is_null() {
                *out_len = 0;
            }
            status::ERR_PANIC
        }
    }
}

unsafe fn list_json_impl(
    path: *const c_char,
    password: Option<String>,
    out: *mut u8,
    cap: u32,
    out_len: *mut u32,
) -> c_int {
    if out_len.is_null() {
        return status::ERR_ARG;
    }
    *out_len = 0;

    let path = match str_from_c_ptr(path) {
        Ok(p) => p.to_string(),
        Err(e) => return e,
    };

    let json = match list_inner(&path, make_password(password)) {
        Ok(j) => j,
        Err(e) => return e,
    };

    let bytes = json.as_bytes();
    *out_len = bytes.len() as u32;
    if out.is_null() {
        return status::ERR_BUFFER; // 仅查询所需长度
    }
    if (bytes.len() as u32) > cap {
        return status::ERR_BUFFER;
    }

    std::ptr::copy_nonoverlapping(bytes.as_ptr(), out, bytes.len());
    status::OK
}

fn list_inner(path: &str, password: Password) -> Result<String, c_int> {
    // 仅解析头部元数据，不构造解码栈：内容加密（无头部加密）时无口令也能列出文件名；
    // 头部加密时 open 本身即因 PasswordRequired 失败。顺序与 `yield_order` 保持一致，
    // 以保证列表索引与 `gzp_7z_entry_open` 的 index 语义相同。
    let reader = ArchiveReader::open(path, password).map_err(|e| map_sz_error(&e))?;
    let archive = reader.archive();
    let order = yield_order(archive);

    let mut json = String::from("[");
    for (position, &file_index) in order.iter().enumerate() {
        let entry = &archive.files[file_index];
        if position > 0 {
            json.push(',');
        }

        json.push_str("{\"name\":\"");
        json_escape(&entry.name, &mut json);
        json.push_str("\",\"size\":");
        json.push_str(&entry.size.to_string());
        json.push_str(",\"isDir\":");
        json.push_str(if entry.is_directory { "true" } else { "false" });
        json.push_str(",\"mtime\":");
        json.push_str(&u64::from(entry.last_modified_date).to_string());
        json.push_str(",\"hasMtime\":");
        json.push_str(if entry.has_last_modified_date { "true" } else { "false" });
        json.push('}');
    }

    json.push(']');
    Ok(json)
}

/// 解压：index = -1 全部（dest_dir 为目录），否则单条目解到 dest_dir 指定文件。
///
/// # Safety
/// 各指针必须为调用方持有的有效指针；cb/user 由 C# 侧保活。
#[no_mangle]
pub unsafe extern "system" fn gzp_7z_extract(
    path: *const c_char,
    password: *const u8,
    password_len: u32,
    index: i64,
    dest_dir: *const c_char,
    progress: ProgressCb,
    user: *mut c_void,
) -> c_int {
    let result = std::panic::catch_unwind(|| {
        extract_impl(
            path,
            password_from_ptr(password, password_len),
            index,
            dest_dir,
            index < 0,
            progress,
            user,
        )
    });
    match result {
        Ok(r) => r,
        Err(_) => {
            set_error("7z extract: internal panic");
            status::ERR_PANIC
        }
    }
}

unsafe fn extract_impl(
    path: *const c_char,
    password: Option<String>,
    index: i64,
    dest_dir: *const c_char,
    as_dir: bool,
    progress: ProgressCb,
    user: *mut c_void,
) -> c_int {
    let path = match str_from_c_ptr(path) {
        Ok(p) => p.to_string(),
        Err(e) => return e,
    };
    let dest_dir = match str_from_c_ptr(dest_dir) {
        Ok(p) => PathBuf::from(p),
        Err(e) => return e,
    };

    let pw = make_password(password.clone());
    let mut reader = match ArchiveReader::open(&path, pw) {
        Ok(r) => r,
        Err(e) => return map_sz_error(&e),
    };

    // 总量（用于进度）
    let mut total: u64 = 0;
    let mut names: Vec<String> = Vec::new();
    if let Err(e) = reader.for_each_entries(|entry, _r| {
        if !entry.is_directory {
            total = total.saturating_add(entry.size);
        }
        names.push(entry.name.clone());
        Ok(true)
    }) {
        return map_sz_error(&e);
    }

    // 需要解压的条目集合
    let want_all = index < 0;
    if !want_all && (index as usize) >= names.len() {
        set_error(format!("7z: entry index out of range {index} (of {})", names.len()));
        return status::ERR_ARG;
    }

    let want_index = index as usize;
    let mut gate = ProgressGate::new(progress, user, total);
    let mut pw = password;

    // 口令重试循环：遇到口令错误时以新口令重开（重开代价为重新解析头部，可接受）
    loop {
        let password_opt = pw.clone();
        let mut reader = match ArchiveReader::open(&path, make_password(password_opt.clone())) {
            Ok(r) => r,
            Err(e) => return map_sz_error(&e),
        };

        let mut done_before = gate.done();
        let res: Result<(), c_int> = (|| {
            let mut index_seen: usize = 0;
            reader
                .for_each_entries(|entry, stream| {
                    let entry_index = index_seen;
                    index_seen += 1;

                    let should_extract = want_all || entry_index == want_index;
                    if !should_extract || entry.is_directory {
                        if should_extract && as_dir {
                            let dir = dest_dir.join(sanitize_rel(&entry.name));
                            let _ = fs::create_dir_all(dir);
                        }
                        return Ok(true);
                    }

                    let rel = sanitize_rel(&entry.name);
                    let target = if as_dir {
                        dest_dir.join(&rel)
                    } else {
                        dest_dir.to_path_buf()
                    };
                    if let Some(parent) = target.parent() {
                        fs::create_dir_all(parent).map_err(|e| {
                            set_error(format!("failed to create directory {:?}: {e}", parent));
                            sevenz_rust2::Error::from(e)
                        })?;
                    }

                    let mut counting = CountingReader::new(stream, &mut gate);
                    let mut file = fs::File::create(&target).map_err(|e| {
                        set_error(format!("failed to create file {:?}: {e}", target));
                        sevenz_rust2::Error::from(e)
                    })?;
                    std::io::copy(&mut counting, &mut file).map_err(|e| {
                        set_error(format!("failed to write entry {:?}: {e}", rel));
                        sevenz_rust2::Error::from(e)
                    })?;
                    let _ = done_before;
                    Ok(true)
                })
                .map_err(|e| map_sz_error(&e))?;
            Ok(())
        })();

        match res {
            Ok(()) => {
                let _ = pw;
                return status::OK;
            }
            Err(status::ERR_PASSWORD) => {
                // 由 C# 侧经 gzip? no——本核心不含口令回调；直接上报口令错误，
                // C# 包装层询问新口令后重试整次调用。
                return status::ERR_PASSWORD;
            }
            Err(e) => return e,
        }
    }
}

/// 压缩：sources 为 JSON 字符串数组（文件或目录，递归）；密码为空则不加密。
///
/// # Safety
/// 指针必须有效。
#[no_mangle]
pub unsafe extern "system" fn gzp_7z_compress(
    sources_json: *const c_char,
    dest: *const c_char,
    password: *const u8,
    password_len: u32,
    progress: ProgressCb,
    user: *mut c_void,
) -> c_int {
    let result = std::panic::catch_unwind(|| {
        compress_impl(
            sources_json,
            dest,
            password_from_ptr(password, password_len),
            progress,
            user,
        )
    });
    match result {
        Ok(r) => r,
        Err(_) => {
            set_error("7z compress: internal panic");
            status::ERR_PANIC
        }
    }
}

unsafe fn compress_impl(
    sources_json: *const c_char,
    dest: *const c_char,
    password: Option<String>,
    progress: ProgressCb,
    user: *mut c_void,
) -> c_int {
    let sources_text = match str_from_c_ptr(sources_json) {
        Ok(p) => p.to_string(),
        Err(e) => return e,
    };
    let dest = match str_from_c_ptr(dest) {
        Ok(p) => p.to_string(),
        Err(e) => return e,
    };

    let sources = match parse_json_string_array(&sources_text) {
        Some(v) => v,
        None => {
            set_error("sources is not a valid JSON string array");
            return status::ERR_ARG;
        }
    };

    // 展开源路径 → (绝对路径, 归档内相对名)
    let mut jobs: Vec<(PathBuf, String)> = Vec::new();
    let mut total: u64 = 0;
    for src in &sources {
        let p = PathBuf::from(src);
        let file_name = p
            .file_name()
            .map(|n| n.to_string_lossy().into_owned())
            .unwrap_or_else(|| "root".to_string());

        if p.is_dir() {
            // 以父目录为根推导相对名，保留目录前缀（7-Zip 语义：压缩目录 → "data/a.txt"）
            let root = p.parent().map(|x| x.to_path_buf()).unwrap_or_else(|| p.clone());
            jobs.insert(0, (p.clone(), format!("{file_name}/")));
            collect_dir(&root, &p, &mut jobs, &mut total);
        } else if p.is_file() {
            match fs::metadata(&p) {
                Ok(m) => total = total.saturating_add(m.len()),
                Err(e) => {
                    set_error(format!("failed to read {src}: {e}"));
                    return status::ERR_NOT_FOUND;
                }
            }
            jobs.push((p, file_name));
        } else {
            set_error(format!("source path does not exist: {src}"));
            return status::ERR_NOT_FOUND;
        }
    }

    let mut gate = ProgressGate::new(progress, user, total);

    let mut writer = match ArchiveWriter::create(&dest) {
        Ok(w) => w,
        Err(e) => return map_sz_error(&e),
    };

    if let Some(pw) = &password {
        writer.set_content_methods(vec![
            AesEncoderOptions::new(Password::from(pw.as_str())).into(),
            sevenz_rust2::EncoderMethod::LZMA2.into(),
        ]);
        // 头部加密沿用默认开启（与 7-Zip "加密文件名" 一致性由上层选项决定，v1 默认开）
    }

    for (path, entry_name) in &jobs {
        if entry_name.ends_with('/') {
            let mut entry = ArchiveEntry::new_directory(entry_name);
            entry.has_last_modified_date = true;
            entry.last_modified_date = file_time_now();
            if let Err(e) = writer.push_archive_entry(entry, None::<&mut std::io::Empty>) {
                return map_sz_error(&e);
            }
            continue;
        }

        let file = match fs::File::open(path) {
            Ok(f) => f,
            Err(e) => {
                set_error(format!("failed to open file {path:?}: {e}"));
                return status::ERR_IO;
            }
        };
        let size = file.metadata().map(|m| m.len()).unwrap_or(0);

        let mut entry = ArchiveEntry::new_file(entry_name);
        entry.has_stream = true;
        entry.size = size;
        entry.has_last_modified_date = true;
        entry.last_modified_date = file_mtime(path);

        let mut counting = CountingReader::new(file, &mut gate);
        if let Err(e) = writer.push_archive_entry(entry, Some(&mut counting)) {
            return map_sz_error(&e);
        }
    }

    match writer.finish() {
        Ok(_) => status::OK,
        Err(e) => map_io_error(&e),
    }
}

/// 完整性测试（解压到内存丢弃）。
///
/// # Safety
/// 指针必须有效。
#[no_mangle]
pub unsafe extern "system" fn gzp_7z_test(
    path: *const c_char,
    password: *const u8,
    password_len: u32,
    progress: ProgressCb,
    user: *mut c_void,
) -> c_int {
    let result = std::panic::catch_unwind(|| {
        test_impl(path, password_from_ptr(password, password_len), progress, user)
    });
    match result {
        Ok(r) => r,
        Err(_) => {
            set_error("7z test: internal panic");
            status::ERR_PANIC
        }
    }
}

unsafe fn test_impl(
    path: *const c_char,
    password: Option<String>,
    progress: ProgressCb,
    user: *mut c_void,
) -> c_int {
    let path = match str_from_c_ptr(path) {
        Ok(p) => p.to_string(),
        Err(e) => return e,
    };

    let mut reader = match ArchiveReader::open(&path, make_password(password)) {
        Ok(r) => r,
        Err(e) => return map_sz_error(&e),
    };

    let mut total: u64 = 0;
    if let Err(e) = reader.for_each_entries(|entry, _r| {
        if !entry.is_directory {
            total = total.saturating_add(entry.size);
        }
        Ok(true)
    }) {
        return map_sz_error(&e);
    }

    let mut gate = ProgressGate::new(progress, user, total);
    let mut sink = std::io::sink();
    if let Err(e) = reader.for_each_entries(|entry, stream| {
        if entry.is_directory {
            return Ok(true);
        }
        let mut counting = CountingReader::new(stream, &mut gate);
        std::io::copy(&mut counting, &mut sink).map_err(|e| {
            set_error(format!("7z test: {e}"));
            sevenz_rust2::Error::from(e)
        })?;
        Ok(true)
    }) {
        return map_sz_error(&e);
    }

    status::OK
}

// ---------- 增量写入器（流式条目，无镜像暂存） ----------
//
// 生命周期：open → add_entry × N → finish → close。
// 条目内容经 `EntryReadCb` 由 C# 侧源流直接拉取，Rust 逐个编码进同一个可寻址临时文件；
// 因 sevenz-rust2 的 `ArchiveWriter` 需要 `Write + Seek` 目标，成品先落单个临时文件，
// 由 C# 在 finish 后回拷到调用方输出流。条目内容不再落地到任何镜像目录。

/// 拉式读取回调：填 buf（≤cap），返回字节数；0 = EOF；负数 = 失败。
pub type EntryReadCb = Option<unsafe extern "system" fn(buf: *mut u8, cap: u32, user: *mut c_void) -> i32>;

/// 回调适配的条目输入流（拉式）。
struct CbEntryReader {
    cb: unsafe extern "system" fn(buf: *mut u8, cap: u32, user: *mut c_void) -> i32,
    user: *mut c_void,
    eof: bool,
}

impl Read for CbEntryReader {
    fn read(&mut self, buf: &mut [u8]) -> std::io::Result<usize> {
        if self.eof || buf.is_empty() {
            return Ok(0);
        }

        let ret = unsafe { (self.cb)(buf.as_mut_ptr(), buf.len() as u32, self.user) };
        if ret > 0 {
            Ok(ret as usize)
        } else if ret == 0 {
            self.eof = true;
            Ok(0)
        } else {
            Err(std::io::Error::new(
                std::io::ErrorKind::Other,
                format!("entry read callback failed ({ret})"),
            ))
        }
    }
}

type NativeSevenZWriter = ArchiveWriter<BufWriter<fs::File>>;

struct SevenZWriterHandle {
    writer: Option<NativeSevenZWriter>,
    path: PathBuf,
    entry_count: usize,
    failed: bool,
    finished: bool,
}

/// 丢弃写入器并删除半成品（失败路径的唯一出口）。
fn abort_writer(handle: &mut SevenZWriterHandle) {
    handle.failed = true;
    handle.writer = None; // 关闭底层文件
    let _ = fs::remove_file(&handle.path);
}

/// Unix 秒 → NT FILETIME（1601-01-01 起的 100ns 刻度，早于 1601 归零）。
fn unix_to_nt(secs: i64) -> sevenz_rust2::NtTime {
    const EPOCH_DIFF_SECS: i64 = 11_644_473_600;
    const TICKS_PER_SEC: i64 = 10_000_000;
    let ticks = secs
        .saturating_add(EPOCH_DIFF_SECS)
        .max(0)
        .saturating_mul(TICKS_PER_SEC);
    sevenz_rust2::NtTime::new(ticks as u64)
}

fn apply_entry_mtime(entry: &mut ArchiveEntry, unix_secs: i64, has_mtime: c_int) {
    if has_mtime == 0 {
        return;
    }
    entry.last_modified_date = unix_to_nt(unix_secs);
    entry.has_last_modified_date = true;
}

/// 打开增量写入器；`encrypt_header` 仅在提供口令（内容加密）时有意义。
///
/// # Safety
/// 指针必须有效；成功时 `out_handle` 回填需由 `gzp_7z_writer_close` 释放。
#[no_mangle]
pub unsafe extern "system" fn gzp_7z_writer_open(
    dest: *const c_char,
    password: *const u8,
    password_len: u32,
    encrypt_header: c_int,
    out_handle: *mut *mut c_void,
) -> c_int {
    let result = std::panic::catch_unwind(|| {
        writer_open_impl(
            dest,
            password_from_ptr(password, password_len),
            encrypt_header,
            out_handle,
        )
    });
    match result {
        Ok(r) => r,
        Err(_) => {
            set_error("7z writer open: internal panic");
            if !out_handle.is_null() {
                *out_handle = std::ptr::null_mut();
            }
            status::ERR_PANIC
        }
    }
}

unsafe fn writer_open_impl(
    dest: *const c_char,
    password: Option<String>,
    encrypt_header: c_int,
    out_handle: *mut *mut c_void,
) -> c_int {
    if out_handle.is_null() {
        set_error("7z writer open: handle argument is null");
        return status::ERR_ARG;
    }
    *out_handle = std::ptr::null_mut();

    let dest = match str_from_c_ptr(dest) {
        Ok(p) => p.to_string(),
        Err(e) => return e,
    };

    let file = match fs::File::create(&dest) {
        Ok(f) => f,
        Err(e) => {
            set_error(format!("failed to create 7z output {dest}: {e}"));
            return status::ERR_IO;
        }
    };

    let mut writer = match ArchiveWriter::new(BufWriter::new(file)) {
        Ok(w) => w,
        Err(e) => {
            set_error(format!("7z: {e}"));
            let _ = fs::remove_file(&dest);
            return status::ERR_IO;
        }
    };

    if let Some(pw) = &password {
        writer.set_content_methods(vec![
            AesEncoderOptions::new(Password::from(pw.as_str())).into(),
            sevenz_rust2::EncoderMethod::LZMA2.into(),
        ]);
        // 7z 头部加密由内容方法中的 AES 编码器实现：关闭时头部以明文 LZMA 编码，
        // 条目内容仍为 AES-256（文件名可无口令列出）。0.27 起 `set_encrypt_header(true)`
        // 在头部编码后反而变大时也会强制加密（不再静默回退明文），无需事后补救。
        writer.set_encrypt_header(encrypt_header != 0);
    }

    let handle = Box::new(SevenZWriterHandle {
        writer: Some(writer),
        path: PathBuf::from(&dest),
        entry_count: 0,
        failed: false,
        finished: false,
    });
    *out_handle = Box::into_raw(handle) as *mut c_void;
    status::OK
}

/// 追加一个条目（目录条目忽略 read_cb；文件条目经回调拉取内容）。
///
/// # Safety
/// handle 必须来自 `gzp_7z_writer_open`；name 必须有效；回调不得重入本核心。
#[no_mangle]
pub unsafe extern "system" fn gzp_7z_writer_add(
    handle: *mut c_void,
    name: *const c_char,
    is_directory: c_int,
    mtime_unix: i64,
    has_mtime: c_int,
    read_cb: EntryReadCb,
    user: *mut c_void,
) -> c_int {
    let result = std::panic::catch_unwind(|| {
        writer_add_impl(handle, name, is_directory, mtime_unix, has_mtime, read_cb, user)
    });
    match result {
        Ok(r) => r,
        Err(_) => {
            set_error("7z writer add: internal panic");
            if !handle.is_null() {
                let h = &mut *(handle as *mut SevenZWriterHandle);
                abort_writer(h);
            }
            status::ERR_PANIC
        }
    }
}

unsafe fn writer_add_impl(
    handle: *mut c_void,
    name: *const c_char,
    is_directory: c_int,
    mtime_unix: i64,
    has_mtime: c_int,
    read_cb: EntryReadCb,
    user: *mut c_void,
) -> c_int {
    if handle.is_null() {
        set_error("7z writer add: handle is null");
        return status::ERR_ARG;
    }
    let h = &mut *(handle as *mut SevenZWriterHandle);
    if h.finished || h.failed {
        set_error("7z writer is not accepting entries");
        return status::ERR_ARG;
    }

    let name = match str_from_c_ptr(name) {
        Ok(p) => p.to_string(),
        Err(e) => return e,
    };
    if name.is_empty() {
        set_error("7z entry name is empty");
        return status::ERR_ARG;
    }

    let mut entry = if is_directory != 0 {
        ArchiveEntry::new_directory(&name)
    } else {
        let mut e = ArchiveEntry::new_file(&name);
        e.has_stream = true;
        e
    };
    apply_entry_mtime(&mut entry, mtime_unix, has_mtime);

    let writer = match h.writer.as_mut() {
        Some(w) => w,
        None => {
            set_error("7z writer is not open");
            return status::ERR_IO;
        }
    };

    let result: Result<(), sevenz_rust2::Error> = if is_directory != 0 {
        writer
            .push_archive_entry(entry, None::<&mut std::io::Empty>)
            .map(|_| ())
    } else {
        let cb = match read_cb {
            Some(cb) => cb,
            None => {
                set_error("7z entry read callback is null");
                return status::ERR_ARG;
            }
        };
        let mut reader = CbEntryReader { cb, user, eof: false };
        writer.push_archive_entry(entry, Some(&mut reader)).map(|_| ())
    };

    match result {
        Ok(()) => {
            h.entry_count += 1;
            status::OK
        }
        Err(e) => {
            let code = map_sz_error(&e);
            abort_writer(h);
            code
        }
    }
}

/// 完成编码（写头部并关闭文件）。成功后临时文件保留，由调用方回拷。
///
/// # Safety
/// handle 必须来自 `gzp_7z_writer_open`。
#[no_mangle]
pub unsafe extern "system" fn gzp_7z_writer_finish(handle: *mut c_void) -> c_int {
    let result = std::panic::catch_unwind(|| writer_finish_impl(handle));
    match result {
        Ok(r) => r,
        Err(_) => {
            set_error("7z writer finish: internal panic");
            if !handle.is_null() {
                let h = &mut *(handle as *mut SevenZWriterHandle);
                abort_writer(h);
            }
            status::ERR_PANIC
        }
    }
}

unsafe fn writer_finish_impl(handle: *mut c_void) -> c_int {
    if handle.is_null() {
        set_error("7z writer finish: handle is null");
        return status::ERR_ARG;
    }
    let h = &mut *(handle as *mut SevenZWriterHandle);
    if h.finished {
        return status::OK;
    }
    if h.failed {
        set_error("7z writer failed earlier; the archive was discarded");
        return status::ERR_IO;
    }
    if h.entry_count == 0 {
        set_error("a 7z archive requires at least one entry");
        abort_writer(h);
        return status::ERR_ARG;
    }

    let writer = match h.writer.take() {
        Some(w) => w,
        None => {
            set_error("7z writer is not open");
            return status::ERR_IO;
        }
    };

    match writer.finish() {
        Ok(mut out) => {
            if let Err(e) = out.flush() {
                set_error(format!("failed to flush 7z output: {e}"));
                h.failed = true;
                let _ = fs::remove_file(&h.path);
                return status::ERR_IO;
            }
            drop(out);

            h.finished = true;
            status::OK
        }
        Err(e) => {
            set_error(format!("7z finish: {e}"));
            h.failed = true;
            let _ = fs::remove_file(&h.path);
            status::ERR_IO
        }
    }
}

/// 释放写入器句柄；未 finish 时视为放弃并删除临时文件。
///
/// # Safety
/// handle 必须为 `gzp_7z_writer_open` 返回的指针且只关闭一次。
#[no_mangle]
pub unsafe extern "system" fn gzp_7z_writer_close(handle: *mut c_void) -> c_int {
    let result = std::panic::catch_unwind(|| {
        if handle.is_null() {
            return status::OK;
        }
        let mut h = Box::from_raw(handle as *mut SevenZWriterHandle);
        let keep = h.finished;
        h.writer = None; // 关闭底层文件（未 finish 时丢弃缓冲）
        if !keep {
            let _ = fs::remove_file(&h.path);
        }
        status::OK
    });
    match result {
        Ok(r) => r,
        Err(_) => {
            set_error("7z writer close: internal panic");
            status::ERR_PANIC
        }
    }
}

// ---------- 拉式条目读取（无临时文件） ----------
//
// 解码由后台线程驱动（sevenz-rust2 只提供回调式遍历），经有界通道把解压后的
// 字节块回传给 C#，`gzp_7z_entry_read` 逐块消费。有界通道提供背压，保证大条目
// 不会整块驻留内存；Dispose 早于 EOF 时置停止位并丢弃接收端，工作线程随即退出。

/// 通道消息：Ok(块)（空块 = EOF）或 Err((状态码, 详情))。
type EntryChunk = Result<Vec<u8>, (c_int, String)>;

struct SevenZEntryStreamHandle {
    rx: Option<Receiver<EntryChunk>>,
    join: Option<std::thread::JoinHandle<()>>,
    stop: Arc<AtomicBool>,
    pending: Vec<u8>,
    pending_pos: usize,
    finished: bool,
    failed_status: Option<c_int>,
}

/// `ArchiveReader::for_each_entries` 的实际产出顺序：先按压缩块内的文件索引，
/// 再按“无数据流”的空条目索引（与列表 JSON 的顺序一致，故 index 语义与旧实现相同）。
fn yield_order(archive: &sevenz_rust2::Archive) -> Vec<usize> {
    let mut order = Vec::with_capacity(archive.files.len());
    for (i, _) in archive.files.iter().enumerate() {
        if archive.stream_map.file_block_index[i].is_some() {
            order.push(i);
        }
    }
    for (i, _) in archive.files.iter().enumerate() {
        if archive.stream_map.file_block_index[i].is_none() {
            order.push(i);
        }
    }
    order
}

/// 打开条目流；成功时回填句柄，条目数据在 `read` 时按需解码。
///
/// # Safety
/// 指针必须有效；成功时 `out_handle` 回填需由 `gzp_7z_entry_close` 释放。
#[no_mangle]
pub unsafe extern "system" fn gzp_7z_entry_open(
    path: *const c_char,
    password: *const u8,
    password_len: u32,
    index: u64,
    out_handle: *mut *mut c_void,
) -> c_int {
    let result = std::panic::catch_unwind(|| {
        entry_open_impl(
            path,
            password_from_ptr(password, password_len),
            index,
            out_handle,
        )
    });
    match result {
        Ok(r) => r,
        Err(_) => {
            set_error("7z entry open: internal panic");
            if !out_handle.is_null() {
                *out_handle = std::ptr::null_mut();
            }
            status::ERR_PANIC
        }
    }
}

unsafe fn entry_open_impl(
    path: *const c_char,
    password: Option<String>,
    index: u64,
    out_handle: *mut *mut c_void,
) -> c_int {
    if out_handle.is_null() {
        set_error("7z entry open: handle argument is null");
        return status::ERR_ARG;
    }
    *out_handle = std::ptr::null_mut();

    let path = match str_from_c_ptr(path) {
        Ok(p) => p.to_string(),
        Err(e) => return e,
    };

    // 先在调用线程解析头部：口令/格式错误同步上报（与旧“解压到临时文件”的失败时机一致），
    // 并校验条目索引。
    let reader = match ArchiveReader::open(&path, make_password(password.clone())) {
        Ok(r) => r,
        Err(e) => return map_sz_error(&e),
    };
    let order_len = yield_order(reader.archive()).len();
    drop(reader);
    if index as usize >= order_len {
        set_error(format!(
            "7z: entry index out of range {index} (of {order_len})"
        ));
        return status::ERR_ARG;
    }

    let (tx, rx) = sync_channel::<EntryChunk>(4);
    let stop = Arc::new(AtomicBool::new(false));
    let worker_stop = Arc::clone(&stop);
    let worker_path = path.clone();
    let spawned = std::thread::Builder::new()
        .name("gzp-7z-entry".to_string())
        .spawn(move || {
            let outcome = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
                run_entry_worker(
                    &worker_path,
                    password,
                    index as usize,
                    &tx,
                    &worker_stop,
                )
            }));
            match outcome {
                Ok(Ok(())) => {
                    let _ = tx.send(Ok(Vec::new())); // EOF 标记
                }
                Ok(Err(info)) => {
                    let _ = tx.send(Err(info));
                }
                Err(_) => {
                    let _ = tx.send(Err((
                        status::ERR_PANIC,
                        "7z entry stream: internal panic".to_string(),
                    )));
                }
            }
        });
    let join = match spawned {
        Ok(j) => j,
        Err(e) => {
            set_error(format!("failed to start 7z entry stream worker: {e}"));
            return status::ERR_IO;
        }
    };

    let handle = Box::new(SevenZEntryStreamHandle {
        rx: Some(rx),
        join: Some(join),
        stop,
        pending: Vec::new(),
        pending_pos: 0,
        finished: false,
        failed_status: None,
    });
    *out_handle = Box::into_raw(handle) as *mut c_void;
    status::OK
}

/// 工作线程：重新打开归档，排空目标所在文件夹中位于目标之前的条目（solid 归档
/// 必须顺序解码），再把目标条目逐块送入通道。
fn run_entry_worker(
    path: &str,
    password: Option<String>,
    target_index: usize,
    tx: &std::sync::mpsc::SyncSender<EntryChunk>,
    stop: &AtomicBool,
) -> Result<(), (c_int, String)> {
    let mut reader = ArchiveReader::open(path, make_password(password)).map_err(|e| sz_error_info(&e))?;

    let order = yield_order(reader.archive());
    if order.get(target_index).is_none() {
        return Err((
            status::ERR_ARG,
            format!("7z: entry index out of range {target_index}"),
        ));
    }
    // 每个产出索引所属的压缩块（None = 空条目/目录占位）。
    let block_of: Vec<Option<usize>> = order
        .iter()
        .map(|&fi| reader.archive().stream_map.file_block_index[fi])
        .collect();
    let target_block = block_of[target_index];

    let mut seen: usize = 0;
    let mut done = false;
    let iter_result = reader.for_each_entries(|_entry, stream| {
        let idx = seen;
        seen += 1;

        if idx < target_index {
            // 同一压缩块内的前置条目必须完整消费，否则后续条目解码位置错位；
            // 其它块可以安全跳过（解码栈按块独立）。
            if block_of.get(idx).copied().flatten() == target_block {
                let mut buf = [0u8; 65536];
                loop {
                    if stop.load(Ordering::Relaxed) {
                        return Ok(false);
                    }
                    let n = stream.read(&mut buf).map_err(sevenz_rust2::Error::from)?;
                    if n == 0 {
                        break;
                    }
                }
            }
            return Ok(true);
        }

        if idx > target_index {
            return Ok(true);
        }

        if !_entry.is_directory {
            let mut buf = [0u8; 65536];
            loop {
                if stop.load(Ordering::Relaxed) {
                    return Ok(false);
                }
                let n = stream.read(&mut buf).map_err(sevenz_rust2::Error::from)?;
                if n == 0 {
                    break;
                }
                if tx.send(Ok(buf[..n].to_vec())).is_err() {
                    return Ok(false); // 消费端已关闭（Dispose 早于 EOF）
                }
            }
        }

        done = true;
        Ok(false)
    });

    if done {
        // 目标条目读取完整（含 CRC 校验）；后续文件夹的错误与本次读取无关。
        return Ok(());
    }

    match iter_result {
        Err(e) => Err(sz_error_info(&e)),
        Ok(()) => Err((
            status::ERR_ARG,
            format!("7z: entry index out of range {target_index}"),
        )),
    }
}

/// 拉取已解压字节；返回 0 时表示 EOF（`out_read` 为 0）。
///
/// # Safety
/// handle 必须来自 `gzp_7z_entry_open`；buf 必须可写且容量 ≥ cap。
#[no_mangle]
pub unsafe extern "system" fn gzp_7z_entry_read(
    handle: *mut c_void,
    buf: *mut u8,
    cap: u32,
    out_read: *mut u32,
) -> c_int {
    let result = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        entry_read_impl(handle, buf, cap, out_read)
    }));
    match result {
        Ok(r) => r,
        Err(_) => {
            set_error("7z entry read: internal panic");
            if !out_read.is_null() {
                *out_read = 0;
            }
            status::ERR_PANIC
        }
    }
}

unsafe fn entry_read_impl(
    handle: *mut c_void,
    buf: *mut u8,
    cap: u32,
    out_read: *mut u32,
) -> c_int {
    if out_read.is_null() {
        set_error("7z entry read: output length is null");
        return status::ERR_ARG;
    }
    *out_read = 0;
    if handle.is_null() || buf.is_null() {
        set_error("7z entry read: argument is null");
        return status::ERR_ARG;
    }

    let h = &mut *(handle as *mut SevenZEntryStreamHandle);
    if let Some(code) = h.failed_status {
        return code;
    }
    if h.finished || cap == 0 {
        return status::OK;
    }

    // 上次块大于调用方容量时先消费余量。
    if h.pending_pos < h.pending.len() {
        let available = h.pending.len() - h.pending_pos;
        let take = available.min(cap as usize);
        std::ptr::copy_nonoverlapping(
            h.pending[h.pending_pos..].as_ptr(),
            buf,
            take,
        );
        h.pending_pos += take;
        if h.pending_pos >= h.pending.len() {
            h.pending.clear();
            h.pending_pos = 0;
        }
        *out_read = take as u32;
        return status::OK;
    }

    let rx = match h.rx.as_ref() {
        Some(rx) => rx,
        None => {
            h.finished = true;
            return status::OK;
        }
    };

    loop {
        match rx.recv() {
            Ok(Ok(chunk)) => {
                if chunk.is_empty() {
                    h.finished = true;
                    return status::OK;
                }
                let take = chunk.len().min(cap as usize);
                std::ptr::copy_nonoverlapping(chunk.as_ptr(), buf, take);
                *out_read = take as u32;
                if take < chunk.len() {
                    h.pending = chunk;
                    h.pending_pos = take;
                }
                return status::OK;
            }
            Ok(Err((code, message))) => {
                set_error(message);
                h.finished = true;
                h.failed_status = Some(code);
                return code;
            }
            Err(_) => {
                set_error("7z entry stream worker terminated unexpectedly");
                h.finished = true;
                h.failed_status = Some(status::ERR_PANIC);
                return status::ERR_PANIC;
            }
        }
    }
}

/// 关闭条目流句柄：置停止位、丢弃接收端（解除工作线程背压阻塞）并等待线程退出。
///
/// # Safety
/// handle 必须为 `gzp_7z_entry_open` 返回的指针且只关闭一次。
#[no_mangle]
pub unsafe extern "system" fn gzp_7z_entry_close(handle: *mut c_void) -> c_int {
    let result = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        if handle.is_null() {
            return status::OK;
        }
        let mut h = Box::from_raw(handle as *mut SevenZEntryStreamHandle);
        h.stop.store(true, Ordering::SeqCst);
        h.rx = None; // drop receiver：send 立即失败，工作线程退出
        if let Some(join) = h.join.take() {
            let _ = join.join();
        }
        status::OK
    }));
    match result {
        Ok(r) => r,
        Err(_) => {
            set_error("7z entry close: internal panic");
            status::ERR_PANIC
        }
    }
}

// ---------- 工具 ----------

/// std::io::Error → 状态码（写入器错误类别）。
fn map_io_error(e: &std::io::Error) -> c_int {
    set_error(format!("7z: {e}"));
    status::ERR_IO
}

/// 归档内路径 → 目标相对路径（拒绝绝对路径/穿越，逐段清洗）。
fn sanitize_rel(name: &str) -> PathBuf {
    let normalized = name.replace('\\', "/");
    let mut parts = Vec::new();
    for seg in normalized.split('/') {
        if seg.is_empty() || seg == "." {
            continue;
        }
        if seg == ".." {
            parts.pop();
            continue;
        }
        parts.push(seg.to_string());
    }
    parts.into_iter().collect()
}

fn collect_dir(root: &Path, dir: &Path, jobs: &mut Vec<(PathBuf, String)>, total: &mut u64) {
    let entries = match fs::read_dir(dir) {
        Ok(e) => e,
        Err(_) => return,
    };

    // 目录条目先于文件条目（保证解压端目录存在性）
    let mut subdirs = Vec::new();
    let mut files = Vec::new();
    for entry in entries.flatten() {
        let path = entry.path();
        if path.is_dir() {
            subdirs.push(path);
        } else {
            files.push(path);
        }
    }

    for sub in &subdirs {
        let rel = rel_from(root, sub);
        jobs.push((sub.clone(), rel));
        collect_dir(root, sub, jobs, total);
    }

    for file in &files {
        let rel = rel_from(root, file);
        if let Ok(m) = fs::metadata(file) {
            *total = total.saturating_add(m.len());
        }
        jobs.push((file.clone(), rel));
    }
}

fn rel_from(root: &Path, path: &Path) -> String {
    let rel = path.strip_prefix(root).unwrap_or(path);
    let text = rel.to_string_lossy().replace('\\', "/");
    if path.is_dir() {
        format!("{text}/")
    } else {
        text
    }
}

fn file_mtime(path: &Path) -> sevenz_rust2::NtTime {
    let secs = fs::metadata(path)
        .ok()
        .and_then(|m| m.modified().ok())
        .and_then(|t| t.duration_since(std::time::UNIX_EPOCH).ok())
        .map(|d| d.as_secs() as i64)
        .unwrap_or(0);
    unix_to_nt(secs)
}

fn file_time_now() -> sevenz_rust2::NtTime {
    sevenz_rust2::NtTime::now()
}

/// 极简 JSON 字符串数组解析（由本核心自身生成的格式，转义规则已知）。
pub(crate) fn parse_json_string_array(text: &str) -> Option<Vec<String>> {
    let trimmed = text.trim();
    if !trimmed.starts_with('[') || !trimmed.ends_with(']') {
        return None;
    }
    let inner = &trimmed[1..trimmed.len() - 1];
    let mut out = Vec::new();
    let mut chars = inner.chars().peekable();

    while let Some(&c) = chars.peek() {
        if c == ',' || c.is_whitespace() {
            chars.next();
            continue;
        }
        if c != '"' {
            return None;
        }
        chars.next();
        let mut s = String::new();
        loop {
            match chars.next() {
                Some('"') => break,
                Some('\\') => match chars.next() {
                    Some('"') => s.push('"'),
                    Some('\\') => s.push('\\'),
                    Some('/') => s.push('/'),
                    Some('n') => s.push('\n'),
                    Some('r') => s.push('\r'),
                    Some('t') => s.push('\t'),
                    Some('u') => {
                        let mut hex = String::new();
                        for _ in 0..4 {
                            hex.push(chars.next()?);
                        }
                        let code = u32::from_str_radix(&hex, 16).ok()?;
                        s.push(char::from_u32(code)?);
                    }
                    _ => return None,
                },
                Some(c) => s.push(c),
                None => return None,
            }
        }
        out.push(s);
    }

    Some(out)
}
