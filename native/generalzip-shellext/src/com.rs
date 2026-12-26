//! 手写 COM 接口（windows-sys 把 COM 接口定义为 `*mut c_void`，接口与 vtable 由本 crate 自行声明）。
//!
//! 只声明右键菜单扩展需要的最小面：IUnknown / IClassFactory / IShellExtInit / IContextMenu。
//! 布局与调用约定按 `objidl.h` / `shlobj.h` 的 C 定义逐字段对应（`#[repr(C)]` + `extern "system"`）。

#![allow(non_snake_case, non_camel_case_types, clippy::missing_safety_doc)]
// 常量按头文件全集声明，部分暂未使用
#![allow(dead_code)]

// vtable 只含函数指针（编译期常量），跨线程只读共享安全；static 要求 Sync，手动声明。
unsafe impl Sync for IUnknownVtbl {}
unsafe impl Sync for IClassFactoryVtbl {}
unsafe impl Sync for IShellExtInitVtbl {}
unsafe impl Sync for IContextMenuVtbl {}
// 接口结构体只含一个指向静态 vtable 的指针；放进 static 需要结构体本身 Sync。
unsafe impl Sync for IClassFactory {}


use std::ffi::c_void;

use windows_sys::core::{GUID, HRESULT};

// ---------- HRESULT 常量 ----------

pub const S_OK: HRESULT = 0;
pub const S_FALSE: HRESULT = 1;
pub const E_FAIL: HRESULT = 0x8000_4005u32 as i32;
pub const E_INVALIDARG: HRESULT = 0x8007_0057u32 as i32;
pub const E_NOINTERFACE: HRESULT = 0x8000_4002u32 as i32;
pub const E_OUTOFMEMORY: HRESULT = 0x8007_000Eu32 as i32;
pub const E_POINTER: HRESULT = 0x8000_4003u32 as i32;
pub const CLASS_E_NOAGGREGATION: HRESULT = 0x8004_0110u32 as i32;
pub const CLASS_E_CLASSNOTAVAILABLE: HRESULT = 0x8004_0111u32 as i32;
pub const E_UNEXPECTED: HRESULT = 0x8000_FFFFu32 as i32;
pub const E_NOTIMPL: HRESULT = 0x8000_4001u32 as i32;

pub const fn success(hr: HRESULT) -> bool {
    hr >= 0
}

// ---------- IID ----------

pub const IID_IUNKNOWN: GUID = GUID {
    data1: 0x0000_0000,
    data2: 0x0000,
    data3: 0x0000,
    data4: [0xC0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x46],
};

pub const IID_ICLASSFACTORY: GUID = GUID {
    data1: 0x0000_0001,
    data2: 0x0000,
    data3: 0x0000,
    data4: [0xC0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x46],
};

/// IShellExtInit {000214E8-0000-0000-C000-000000000046}
/// （000214E2 是 IID_IShellBrowser，曾误写成它导致 Explorer QI 失败、整个扩展被跳过）
pub const IID_ISHELLEXTINIT: GUID = GUID {
    data1: 0x0002_14E8,
    data2: 0x0000,
    data3: 0x0000,
    data4: [0xC0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x46],
};

/// IContextMenu {000214E4-0000-0000-C000-000000000046}
pub const IID_ICONTEXTMENU: GUID = GUID {
    data1: 0x0002_14E4,
    data2: 0x0000,
    data3: 0x0000,
    data4: [0xC0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x46],
};

/// IContextMenu2 {000214F4-0000-0000-C000-000000000046}（追加 HandleMenuMsg）
pub const IID_ICONTEXTMENU2: GUID = GUID {
    data1: 0x0002_14F4,
    data2: 0x0000,
    data3: 0x0000,
    data4: [0xC0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x46],
};

/// IContextMenu3 {BCFCE0A0-EC17-11D0-8D10-00A0C90F2719}（追加 HandleMenuMsg2，带返回值）
/// 可选接口：Explorer 在 QueryContextMenu 后 QI 它，支持即可收到菜单绘制消息。
pub const IID_ICONTEXTMENU3: GUID = GUID {
    data1: 0xBCFC_E0A0,
    data2: 0xEC17,
    data3: 0x11D0,
    data4: [0x8D, 0x10, 0x00, 0xA0, 0xC9, 0x0F, 0x27, 0x19],
};

pub fn guid_eq(a: &GUID, b: &GUID) -> bool {
    a.data1 == b.data1 && a.data2 == b.data2 && a.data3 == b.data3 && a.data4 == b.data4
}

// ---------- IUnknown ----------

#[repr(C)]
pub struct IUnknownVtbl {
    pub QueryInterface: unsafe extern "system" fn(*mut c_void, *const GUID, *mut *mut c_void) -> HRESULT,
    pub AddRef: unsafe extern "system" fn(*mut c_void) -> u32,
    pub Release: unsafe extern "system" fn(*mut c_void) -> u32,
}

#[repr(C)]
pub struct IUnknown {
    pub vtbl: *const IUnknownVtbl,
}

// ---------- IClassFactory ----------

#[repr(C)]
pub struct IClassFactoryVtbl {
    pub base: IUnknownVtbl,
    pub CreateInstance:
        unsafe extern "system" fn(*mut c_void, *mut c_void, *const GUID, *mut *mut c_void) -> HRESULT,
    pub LockServer: unsafe extern "system" fn(*mut c_void, i32) -> HRESULT,
}

#[repr(C)]
pub struct IClassFactory {
    pub vtbl: *const IClassFactoryVtbl,
}

// ---------- IShellExtInit ----------

#[repr(C)]
pub struct IShellExtInitVtbl {
    pub base: IUnknownVtbl,
    /// pidlFolder 对文件对象为 NULL；hkeyProgID 对文件对象为 NULL（RegCloseKey 之前不要关它）。
    pub Initialize: unsafe extern "system" fn(
        *mut c_void,
        *mut c_void,
        windows_sys::Win32::System::Com::IDataObject,
        u32,
    ) -> HRESULT,
}

#[repr(C)]
pub struct IShellExtInit {
    pub vtbl: *const IShellExtInitVtbl,
}

// ---------- IContextMenu ----------

/// CMINVOKECOMMANDINFO（ANSI 版本布局与 W 完全相同，仅 lpVerb 指向的字符串编码不同；用 c_void 承接）
#[repr(C)]
pub struct CMINVOKECOMMANDINFO {
    pub cbSize: u32,
    pub fMask: u32,
    pub hwnd: usize,
    pub lpVerb: *const u8,
    pub lpParameters: *const u16,
    pub lpDirectory: *const u16,
    pub nShow: i32,
    pub dwHotKey: u32,
    pub hIcon: *mut c_void,
}

pub const CPT_STRING: u32 = 0;
pub const GCS_VERBA: u32 = 1;
pub const GCS_HELPTEXTA: u32 = 2;
pub const GCS_VALIDATEA: u32 = 3;
pub const GCS_VERBW: u32 = 4;
pub const GCS_HELPTEXTW: u32 = 5;
pub const GCS_VALIDATEW: u32 = 6;

#[repr(C)]
pub struct IContextMenuVtbl {
    pub base: IUnknownVtbl,
    pub QueryContextMenu:
        unsafe extern "system" fn(*mut c_void, isize, u32, u32, u32, u32) -> HRESULT,
    pub InvokeCommand: unsafe extern "system" fn(*mut c_void, *const CMINVOKECOMMANDINFO) -> HRESULT,
    pub GetCommandString: unsafe extern "system" fn(
        *mut c_void,
        u64,
        u32,
        *const u32,
        *mut u8,
        u32,
    ) -> HRESULT,
    // ---- IContextMenu2 ----
    pub HandleMenuMsg: unsafe extern "system" fn(*mut c_void, u32, u32, isize) -> HRESULT,
    // ---- IContextMenu3 ----
    pub HandleMenuMsg2: unsafe extern "system" fn(*mut c_void, u32, u32, isize, *mut i32) -> HRESULT,
}

#[repr(C)]
pub struct IContextMenu {
    pub vtbl: *const IContextMenuVtbl,
}

// ---------- 常用标志 ----------

pub const CMF_NORMAL: u32 = 0x0000_0000;
pub const CMF_DEFAULTONLY: u32 = 0x0000_0001;
pub const CMF_VERBSONLY: u32 = 0x0000_0002;
pub const CMF_EXPLORE: u32 = 0x0000_0004;
pub const CMF_EXTENDEDVERBS: u32 = 0x0000_0100;

pub const MF_STRING: u32 = 0x0000;
pub const MF_POPUP: u32 = 0x0010;
pub const MF_SEPARATOR: u32 = 0x0800;
pub const TPM_LEFTALIGN: u32 = 0x0000;
