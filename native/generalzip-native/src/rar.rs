//! RAR 解密读取（feature `rar`）：封装官方 unrar 源码（unrar crate）。
//! RAR 压缩算法专有，仅支持读取。进度回调参数保留 ABI 位置，v1 未实现细粒度上报。

use std::os::raw::{c_char, c_int, c_void};
use std::path::{Path, PathBuf};

use crate::caps::{password_from_ptr, set_error, str_from_c_ptr};
use crate::status;
use crate::{json_escape, ProgressCb};

/// 列出条目 → JSON 数组（两段式：out 为 NULL 时回填所需长度）。
///
/// # Safety
/// 指针必须有效。
#[no_mangle]
pub unsafe extern "system" fn gzp_rar_list_json(
    path: *const c_char,
    password: *const u8,
    password_len: u32,
    out: *mut u8,
    cap: u32,
    out_len: *mut u32,
) -> c_int {
    if out_len.is_null() {
        return status::ERR_ARG;
    }
    *out_len = 0;

    let result = std::panic::catch_unwind(|| {
        let path = match str_from_c_ptr(path) {
            Ok(p) => p.to_string(),
            Err(e) => return Err(e),
        };
        let password = password_from_ptr(password, password_len);
        list_impl(&path, password.as_deref())
    });

    match result {
        Ok(Ok(json)) => {
            let bytes = json.as_bytes();
            *out_len = bytes.len() as u32;
            if out.is_null() {
                return status::ERR_BUFFER;
            }
            if bytes.len() as u32 > cap {
                return status::ERR_BUFFER;
            }
            std::ptr::copy_nonoverlapping(bytes.as_ptr(), out, bytes.len());
            status::OK
        }
        Ok(Err(code)) => code,
        Err(_) => {
            set_error("rar list: internal panic");
            status::ERR_PANIC
        }
    }
}

/// 解压：index = -1 全部，否则单条目。
///
/// # Safety
/// 指针必须有效。
#[no_mangle]
pub unsafe extern "system" fn gzp_rar_extract(
    path: *const c_char,
    password: *const u8,
    password_len: u32,
    index: i64,
    dest_dir: *const c_char,
    progress: ProgressCb,
    user: *mut c_void,
) -> c_int {
    let _ = (progress, user); // v1：RAR 进度暂不实现细粒度上报

    let result = std::panic::catch_unwind(|| {
        extract_impl(
            path,
            password_from_ptr(password, password_len),
            index,
            dest_dir,
        )
    });
    match result {
        Ok(r) => r,
        Err(_) => {
            set_error("rar extract: internal panic");
            status::ERR_PANIC
        }
    }
}

fn list_impl(path: &str, password: Option<&str>) -> Result<String, c_int> {
    let open = match open_archive(path, password).open_for_listing() {
        Ok(o) => o,
        Err(e) => return Err(map_error(&e)),
    };

    let mut json = String::from("[");
    let mut first = true;
    for entry in open {
        let entry = match entry {
            Ok(e) => e,
            Err(e) => return Err(map_process_error(&e)),
        };

        if !first {
            json.push(',');
        }
        first = false;

        json.push_str("{\"name\":\"");
        json_escape(&entry.filename.to_string_lossy(), &mut json);
        json.push_str("\",\"size\":");
        json.push_str(&entry.unpacked_size.to_string());
        json.push_str(",\"isDir\":");
        json.push_str(if entry.is_directory() {
            "true"
        } else {
            "false"
        });
        json.push_str(",\"mtime\":0,\"hasMtime\":false}");
    }
    json.push(']');
    Ok(json)
}

fn extract_impl(
    path: *const c_char,
    password: Option<String>,
    index: i64,
    dest_dir: *const c_char,
) -> c_int {
    let path = match str_from_c_ptr(path) {
        Ok(p) => p.to_string(),
        Err(e) => return e,
    };
    let dest_dir = match str_from_c_ptr(dest_dir) {
        Ok(p) => p.to_string(),
        Err(e) => return e,
    };

    let dest = PathBuf::from(&dest_dir);

    if index < 0 {
        return extract_all(&path, password.as_deref(), &dest);
    }

    // 单条目：先列表取条目名
    let list = match open_archive(&path, password.as_deref()).open_for_listing() {
        Ok(l) => l,
        Err(e) => return map_error(&e),
    };

    let mut names: Vec<String> = Vec::new();
    for entry in list {
        match entry {
            Ok(e) => names.push(e.filename.to_string_lossy().into_owned()),
            Err(e) => return map_process_error(&e),
        }
    }

    if (index as usize) >= names.len() {
        set_error(format!(
            "rar: entry index out of range {index} (of {})",
            names.len()
        ));
        return status::ERR_ARG;
    }

    if let Some(parent) = dest.parent() {
        if let Err(e) = std::fs::create_dir_all(parent) {
            set_error(format!("rar: failed to create extraction directory: {e}"));
            return status::ERR_IO;
        }
    }

    let mut extraction = match open_archive(&path, password.as_deref()).open_for_processing() {
        Ok(x) => x,
        Err(e) => return map_error(&e),
    };
    for current_index in 0..=index as usize {
        let current = match extraction.read_header() {
            Ok(Some(current)) => current,
            Ok(None) => {
                set_error(format!("rar: entry index out of range {index}"));
                return status::ERR_ARG;
            }
            Err(e) => return map_process_error(&e),
        };
        if current_index == index as usize {
            if current.entry().is_directory() {
                set_error("rar: cannot extract a directory as a single file");
                return status::ERR_ARG;
            }

            return match current.extract_to(&dest) {
                Ok(_) => match make_readable(&dest) {
                    Ok(()) => status::OK,
                    Err(e) => {
                        set_error(format!("rar: failed to make extracted file readable: {e}"));
                        status::ERR_IO
                    }
                },
                Err(e) => map_process_error(&e),
            };
        }
        extraction = match current.skip() {
            Ok(next) => next,
            Err(e) => return map_process_error(&e),
        };
    }

    status::ERR_ARG
}

fn extract_all(path: &str, password: Option<&str>, dest: &Path) -> c_int {
    if let Err(e) = std::fs::create_dir_all(dest) {
        set_error(format!("rar: failed to create extraction directory: {e}"));
        return status::ERR_IO;
    }

    let mut extraction = match open_archive(path, password).open_for_processing() {
        Ok(x) => x,
        Err(e) => return map_error(&e),
    };
    loop {
        let current = match extraction.read_header() {
            Ok(Some(current)) => current,
            Ok(None) => return status::OK,
            Err(e) => return map_process_error(&e),
        };
        let Some(target) = safe_target(dest, &current.entry().filename.to_string_lossy()) else {
            set_error("rar: unsafe empty entry path");
            return status::ERR_ARG;
        };

        if current.entry().is_directory() {
            if let Err(e) = std::fs::create_dir_all(&target) {
                set_error(format!("rar: failed to create extraction directory: {e}"));
                return status::ERR_IO;
            }
            extraction = match current.skip() {
                Ok(next) => next,
                Err(e) => return map_process_error(&e),
            };
            continue;
        }

        if let Some(parent) = target.parent() {
            if let Err(e) = std::fs::create_dir_all(parent) {
                set_error(format!("rar: failed to create extraction directory: {e}"));
                return status::ERR_IO;
            }
        }
        extraction = match current.extract_to(&target) {
            Ok(next) => next,
            Err(e) => return map_process_error(&e),
        };
        if let Err(e) = make_readable(&target) {
            set_error(format!("rar: failed to make extracted file readable: {e}"));
            return status::ERR_IO;
        }
    }
}

fn open_archive<'a>(path: &'a str, password: Option<&'a str>) -> unrar::Archive<'a> {
    match password {
        Some(password) => unrar::Archive::with_password(path, password.as_bytes()),
        None => unrar::Archive::new(path),
    }
}

fn safe_target(dest: &Path, name: &str) -> Option<PathBuf> {
    let relative = sanitize_rel(name);
    if relative.as_os_str().is_empty()
        || relative.components().any(|component| {
            matches!(
                component,
                std::path::Component::Prefix(_)
                    | std::path::Component::RootDir
                    | std::path::Component::ParentDir
            )
        })
    {
        return None;
    }

    let target = dest.join(relative);
    target.strip_prefix(dest).ok()?;
    Some(target)
}

fn make_readable(path: &Path) -> std::io::Result<()> {
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        std::fs::set_permissions(path, std::fs::Permissions::from_mode(0o600))
    }

    #[cfg(not(unix))]
    {
        let mut permissions = std::fs::metadata(path)?.permissions();
        permissions.set_readonly(false);
        std::fs::set_permissions(path, permissions)
    }
}

fn map_error(e: &unrar::error::UnrarError) -> c_int {
    let text = e.to_string();
    set_error(format!("rar: {text}"));
    map_unrar_code(e)
}

fn map_process_error(e: &unrar::error::UnrarError) -> c_int {
    let text = e.to_string();
    set_error(format!("rar: {text}"));
    map_unrar_code(e)
}

fn map_unrar_code(e: &unrar::error::UnrarError) -> c_int {
    use unrar::error::Code;
    match e.code {
        Code::MissingPassword | Code::BadPassword => status::ERR_PASSWORD,
        Code::BadData | Code::BadArchive | Code::UnknownFormat => status::ERR_FORMAT,
        _ => status::ERR_IO,
    }
}

fn sanitize_rel(name: &str) -> PathBuf {
    let normalized = name.replace('\\', "/");
    let mut parts: Vec<String> = Vec::new();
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
