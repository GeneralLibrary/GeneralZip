//! 自注册（DllRegisterServer / DllUnregisterServer）。
//!
//! 写入结构与 7-Zip 完全一致（已逐键核对本机 7-Zip 的注册）：
//! ```text
//! HKLM\SOFTWARE\Classes\CLSID\{CLSID}                 (Default)="GeneralZip Shell Extension"
//! HKLM\SOFTWARE\Classes\CLSID\{CLSID}\InprocServer32  (Default)="<dll 路径>"  ThreadingModel="Apartment"
//! HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Shell Extensions\Approved  {CLSID}="GeneralZip Shell Extension"
//! HKLM\SOFTWARE\Classes\*\shellex\ContextMenuHandlers\GeneralZip         (Default)="{CLSID}"
//! HKLM\SOFTWARE\Classes\Directory\shellex\ContextMenuHandlers\GeneralZip (Default)="{CLSID}"
//! HKLM\SOFTWARE\Classes\Folder\shellex\ContextMenuHandlers\GeneralZip    (Default)="{CLSID}"
//! ```
//! 注册到 `*`（所有文件）而不是逐个扩展名：DLL 在 QueryContextMenu 时按选中项类型决定子菜单内容，
//! 这样归档文件显示解压项、其它文件显示压缩项，且无需维护 17 个扩展名键。

use std::panic::{catch_unwind, AssertUnwindSafe};

use windows_sys::core::{GUID, HRESULT};
use windows_sys::Win32::Foundation::{ERROR_FILE_NOT_FOUND, WIN32_ERROR};
use windows_sys::Win32::System::Registry::{
    RegCloseKey, RegCreateKeyExW, RegDeleteKeyValueW, RegDeleteTreeW, RegOpenKeyExW, RegSetValueExW, HKEY,
    HKEY_LOCAL_MACHINE, KEY_ENUMERATE_SUB_KEYS, KEY_QUERY_VALUE, KEY_WRITE, REG_OPTION_NON_VOLATILE,
    REG_SZ,
};
use windows_sys::Win32::UI::Shell::SHChangeNotify;

use crate::com::{E_FAIL, E_UNEXPECTED, S_OK};

/// 本扩展的 CLSID（随机生成，固定不变）。
pub const CLSID_STR: &str = "{7D4E2A61-3C58-4B9F-A2E1-6F8D1C5B0E93}";

pub const CLSID: GUID = GUID {
    data1: 0x7D4E_2A61,
    data2: 0x3C58,
    data3: 0x4B9F,
    data4: [0xA2, 0xE1, 0x6F, 0x8D, 0x1C, 0x5B, 0x0E, 0x93],
};

const FRIENDLY_NAME: &str = "GeneralZip Shell Extension";
const HANDLER_KEY_NAME: &str = "GeneralZip";

const KEY_CLASSES_CLSID: &str = r"SOFTWARE\Classes\CLSID";
const KEY_APPROVED: &str = r"SOFTWARE\Microsoft\Windows\CurrentVersion\Shell Extensions\Approved";
const HANDLER_ROOTS: &[&str] = &["*", "Directory", "Folder"];

fn to_wide(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}

/// 以 KEY_WOW64_64KEY 打开/创建（安装器是 64 位，必须写 64 位视图，否则 Explorer 读不到）。
const KEY_WOW64_64KEY: u32 = 0x0100;

unsafe fn create_key(parent: HKEY, path: &str) -> Result<HKEY, WIN32_ERROR> {
    let mut key: HKEY = 0;
    let wpath = to_wide(path);
    let rc = RegCreateKeyExW(
        parent,
        wpath.as_ptr(),
        0,
        std::ptr::null(),
        REG_OPTION_NON_VOLATILE,
        KEY_WRITE | KEY_WOW64_64KEY,
        std::ptr::null(),
        &mut key,
        std::ptr::null_mut(),
    );
    if rc != 0 {
        return Err(rc);
    }
    Ok(key)
}

unsafe fn set_sz(key: HKEY, name: Option<&str>, value: &str) -> Result<(), WIN32_ERROR> {
    let wname = name.map(to_wide);
    let wvalue = to_wide(value);
    let rc = RegSetValueExW(
        key,
        wname.as_ref().map_or(std::ptr::null(), |v| v.as_ptr()),
        0,
        REG_SZ,
        wvalue.as_ptr() as *const u8,
        (wvalue.len() * 2) as u32,
    );
    if rc != 0 {
        return Err(rc);
    }
    Ok(())
}

/// 标准访问权限 DELETE（winnt.h；windows-sys 0.52 未导出该常量）
const DELETE: u32 = 0x0001_0000;

/// 注销时打开父键的访问权限。RegDeleteTree / RegDeleteKeyValue 要求句柄带 DELETE——
/// 只给 KEY_WRITE 会 ACCESS_DENIED（且不报错地什么都没删掉）。
const KEY_UNREGISTER_ACCESS: u32 = DELETE | KEY_QUERY_VALUE | KEY_ENUMERATE_SUB_KEYS | KEY_WRITE;

unsafe fn open_key(parent: HKEY, path: &str) -> Result<HKEY, WIN32_ERROR> {
    let mut key: HKEY = 0;
    let wpath = to_wide(path);
    let rc = RegOpenKeyExW(parent, wpath.as_ptr(), 0, KEY_UNREGISTER_ACCESS | KEY_WOW64_64KEY, &mut key);
    if rc != 0 {
        return Err(rc);
    }
    Ok(key)
}

/// WIN32_ERROR(0 = 成功) → HRESULT；任一注册表写入失败即整体失败。
fn win32_to_hr(rc: WIN32_ERROR) -> HRESULT {
    if rc == 0 {
        S_OK
    } else {
        E_FAIL
    }
}

/// 注销时的"可忽略"结果：成功，或本来就不存在。
fn gone(rc: WIN32_ERROR) -> bool {
    rc == 0 || rc == ERROR_FILE_NOT_FOUND
}

/// DllRegisterServer：写 CLSID + Approved + 三个 ContextMenuHandlers。
#[no_mangle]
pub unsafe extern "system" fn DllRegisterServer() -> HRESULT {
    catch_unwind(AssertUnwindSafe(|| {
        let dll = crate::dll_path();
        let clsid_key = format!(r"{KEY_CLASSES_CLSID}\{CLSID_STR}");

        let key = create_key(HKEY_LOCAL_MACHINE, &clsid_key);
        let key = match key {
            Ok(k) => k,
            Err(rc) => return win32_to_hr(rc),
        };
        let r = set_sz(key, None, FRIENDLY_NAME);
        RegCloseKey(key);
        if let Err(rc) = r {
            return win32_to_hr(rc);
        }

        let key = match create_key(HKEY_LOCAL_MACHINE, &format!(r"{clsid_key}\InprocServer32")) {
            Ok(k) => k,
            Err(rc) => return win32_to_hr(rc),
        };
        let r = set_sz(key, None, &dll).and_then(|_| set_sz(key, Some("ThreadingModel"), "Apartment"));
        RegCloseKey(key);
        if let Err(rc) = r {
            return win32_to_hr(rc);
        }

        let key = match create_key(HKEY_LOCAL_MACHINE, KEY_APPROVED) {
            Ok(k) => k,
            Err(rc) => return win32_to_hr(rc),
        };
        let r = set_sz(key, Some(CLSID_STR), FRIENDLY_NAME);
        RegCloseKey(key);
        if let Err(rc) = r {
            return win32_to_hr(rc);
        }

        for root in HANDLER_ROOTS {
            let path = format!(r"SOFTWARE\Classes\{root}\shellex\ContextMenuHandlers\{HANDLER_KEY_NAME}");
            let key = match create_key(HKEY_LOCAL_MACHINE, &path) {
                Ok(k) => k,
                Err(rc) => return win32_to_hr(rc),
            };
            let r = set_sz(key, None, CLSID_STR);
            RegCloseKey(key);
            if let Err(rc) = r {
                return win32_to_hr(rc);
            }
        }

        SHChangeNotify(0x0800_0000, 0, std::ptr::null(), std::ptr::null()); // SHCNE_ASSOCCHANGED
        S_OK
    }))
    .unwrap_or(E_UNEXPECTED)
}

/// DllUnregisterServer：逐项删除；不存在视为成功，其它失败（权限等）如实返回 E_FAIL。
#[no_mangle]
pub unsafe extern "system" fn DllUnregisterServer() -> HRESULT {
    catch_unwind(AssertUnwindSafe(|| {
        let mut ok = true;
        for root in HANDLER_ROOTS {
            let path = format!(r"SOFTWARE\Classes\{root}\shellex\ContextMenuHandlers");
            if let Ok(key) = open_key(HKEY_LOCAL_MACHINE, &path) {
                ok &= gone(RegDeleteTreeW(key, to_wide(HANDLER_KEY_NAME).as_ptr()));
                RegCloseKey(key);
            }
        }
        if let Ok(key) = open_key(HKEY_LOCAL_MACHINE, KEY_APPROVED) {
            ok &= gone(RegDeleteKeyValueW(key, std::ptr::null(), to_wide(CLSID_STR).as_ptr()));
            RegCloseKey(key);
        }
        if let Ok(key) = open_key(HKEY_LOCAL_MACHINE, KEY_CLASSES_CLSID) {
            ok &= gone(RegDeleteTreeW(key, to_wide(CLSID_STR).as_ptr()));
            RegCloseKey(key);
        }
        SHChangeNotify(0x0800_0000, 0, std::ptr::null(), std::ptr::null());
        if ok {
            S_OK
        } else {
            E_FAIL
        }
    }))
    .unwrap_or(E_UNEXPECTED)
}
