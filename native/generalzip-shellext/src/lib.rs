//! GeneralZip 资源管理器右键菜单扩展（cdylib）
//!
//! 与 7-Zip 同构的 COM Shell 扩展：实现 IShellExtInit + IContextMenu，
//! 由 Explorer 加载到自身进程，为文件 / 文件夹 / 归档提供「GeneralZip」级联子菜单。
//!
//! 边界纪律（继承 generalzip-native）：
//! - 不跨 COM 边界 panic：所有导出入口 catch_unwind；
//! - 本 DLL 不做压缩，只读选中项、生成菜单、拉起 GeneralZip.Shell.exe；
//! - DllCanUnloadNow 恒返回 S_FALSE（永不从 explorer.exe 卸载，避免菜单句柄悬空）。

#![allow(non_snake_case, non_camel_case_types)]

mod com;
mod context_menu;
mod registry;

use std::ffi::c_void;
use std::panic::{catch_unwind, AssertUnwindSafe};
use std::sync::atomic::{AtomicUsize, Ordering};

use windows_sys::core::{GUID, HRESULT};
use windows_sys::Win32::Foundation::HMODULE;
use windows_sys::Win32::System::LibraryLoader::GetModuleFileNameW;

use com::{
    guid_eq, IClassFactory, IClassFactoryVtbl, IUnknownVtbl, CLASS_E_CLASSNOTAVAILABLE,
    CLASS_E_NOAGGREGATION, E_NOINTERFACE, E_POINTER, E_UNEXPECTED, S_FALSE, S_OK, IID_ICLASSFACTORY,
    IID_IUNKNOWN,
};
use context_menu::create_instance;

static PANIC_HOOK: std::sync::Once = std::sync::Once::new();
static DLL_HANDLE: AtomicUsize = AtomicUsize::new(0);

/// 静默 panic：本 DLL 住在 explorer.exe 里，默认 panic 输出只会污染宿主；RUST_BACKTRACE 时保留。
fn ensure_panic_hook() {
    PANIC_HOOK.call_once(|| {
        let default_hook = std::panic::take_hook();
        std::panic::set_hook(Box::new(move |info| {
            if std::env::var_os("RUST_BACKTRACE").is_some() {
                default_hook(info);
            }
        }));
    });
}

/// 本 DLL 的完整路径（自注册时写入 InprocServer32）。
pub(crate) fn dll_path() -> String {
    let mut buf = vec![0u16; 1024];
    let h = DLL_HANDLE.load(Ordering::SeqCst) as HMODULE;
    let len = unsafe { GetModuleFileNameW(h, buf.as_mut_ptr(), buf.len() as u32) } as usize;
    String::from_utf16_lossy(&buf[..len])
}

// ---------- 类工厂（进程级单例，无状态） ----------

static FACTORY_VTBL: IClassFactoryVtbl = IClassFactoryVtbl {
    base: IUnknownVtbl {
        QueryInterface: factory_query_interface as unsafe extern "system" fn(_, _, _) -> _,
        AddRef: factory_add_ref as unsafe extern "system" fn(_) -> _,
        Release: factory_release as unsafe extern "system" fn(_) -> _,
    },
    CreateInstance: factory_create_instance as unsafe extern "system" fn(_, _, _, _) -> _,
    LockServer: factory_lock_server as unsafe extern "system" fn(_, _) -> _,
};

static FACTORY: IClassFactory = IClassFactory { vtbl: &FACTORY_VTBL };

unsafe extern "system" fn factory_query_interface(
    this: *mut c_void,
    riid: *const GUID,
    ppv: *mut *mut c_void,
) -> HRESULT {
    if ppv.is_null() {
        return E_POINTER;
    }
    *ppv = std::ptr::null_mut();
    if riid.is_null() {
        return E_POINTER;
    }
    let riid = &*riid;
    if guid_eq(&*riid, &IID_IUNKNOWN) || guid_eq(&*riid, &IID_ICLASSFACTORY) {
        *ppv = this as *mut c_void;
        return S_OK;
    }
    E_NOINTERFACE
}

unsafe extern "system" fn factory_add_ref(_this: *mut c_void) -> u32 {
    2
}

unsafe extern "system" fn factory_release(_this: *mut c_void) -> u32 {
    1
}

unsafe extern "system" fn factory_create_instance(
    _this: *mut c_void,
    outer: *mut c_void,
    riid: *const GUID,
    ppv: *mut *mut c_void,
) -> HRESULT {
    ensure_panic_hook();
    catch_unwind(AssertUnwindSafe(|| {
        if !outer.is_null() {
            return CLASS_E_NOAGGREGATION;
        }
        create_instance(riid, ppv)
    }))
    .unwrap_or(E_UNEXPECTED)
}

unsafe extern "system" fn factory_lock_server(_this: *mut c_void, _lock: i32) -> HRESULT {
    S_OK
}

// ---------- DLL 导出 ----------

#[no_mangle]
pub unsafe extern "system" fn DllGetClassObject(
    clsid: *const GUID,
    riid: *const GUID,
    ppv: *mut *mut c_void,
) -> HRESULT {
    ensure_panic_hook();
    if clsid.is_null() || ppv.is_null() {
        return E_POINTER;
    }
    *ppv = std::ptr::null_mut();
    if !guid_eq(&*clsid, &registry::CLSID) {
        return CLASS_E_CLASSNOTAVAILABLE;
    }
    factory_query_interface(&FACTORY as *const IClassFactory as *mut c_void, riid, ppv)
}

#[no_mangle]
pub unsafe extern "system" fn DllCanUnloadNow() -> HRESULT {
    // 永不卸载：Explorer 可能缓存接口指针，卸载会导致崩溃
    S_FALSE
}

/// DLL 入口：仅记录模块句柄（供 dll_path 使用）。
#[no_mangle]
pub unsafe extern "system" fn DllMain(
    hinst: HMODULE,
    reason: u32,
    _reserved: *mut c_void,
) -> i32 {
    const DLL_PROCESS_ATTACH: u32 = 1;
    if reason == DLL_PROCESS_ATTACH {
        DLL_HANDLE.store(hinst as usize, Ordering::SeqCst);
    }
    1
}
