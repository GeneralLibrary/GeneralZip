//! 右键菜单扩展（IShellExtInit + IContextMenu）。
//!
//! 职责边界：本 DLL 跑在 explorer.exe 进程里，只做三件事——
//! 读取选中项（CF_HDROP）→ 按类型生成「GeneralZip」子菜单 → 点击时拉起同目录的 GeneralZip.Shell.exe。
//! 不在本 DLL 里做任何压缩工作；所有入口 catch_unwind，绝不让 panic 穿过 COM 边界。
//!
//! 对象布局：一个对象同时实现两个接口。`init`（IShellExtInit）排在对象开头，
//! `menu`（IContextMenu）紧随其后；两个接口指针各带独立 vtable，经字段偏移互相还原。

use std::ffi::c_void;
use std::panic::{catch_unwind, AssertUnwindSafe};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU32, Ordering};

use windows_sys::core::{GUID, HRESULT};
use windows_sys::Win32::Foundation::{HWND, HGLOBAL};
use windows_sys::Win32::System::Com::{IDataObject, FORMATETC, STGMEDIUM, TYMED_HGLOBAL};
use windows_sys::Win32::System::Memory::{GlobalLock, GlobalUnlock};
use windows_sys::Win32::System::Ole::ReleaseStgMedium;
use windows_sys::Win32::UI::Shell::{DragQueryFileW, HDROP, ShellExecuteExW, SHELLEXECUTEINFOW};
use windows_sys::Win32::UI::WindowsAndMessaging::{
    CreatePopupMenu, InsertMenuW, HMENU, MF_BYPOSITION, MF_POPUP, MF_STRING,
};

use crate::com::{
    guid_eq, success, CMINVOKECOMMANDINFO, CMF_DEFAULTONLY, GCS_VERBW, IContextMenu,
    IContextMenuVtbl, IID_ICONTEXTMENU, IID_ICONTEXTMENU2, IID_ICONTEXTMENU3, IID_ISHELLEXTINIT,
    IID_IUNKNOWN, IShellExtInit,
    IShellExtInitVtbl, IUnknownVtbl, E_FAIL, E_INVALIDARG, E_NOINTERFACE, E_NOTIMPL,
    E_OUTOFMEMORY, E_POINTER, E_UNEXPECTED, S_OK,
};

// ---------- 命令表 ----------

/// 子菜单项的命令偏移（InsertMenu 的 uIDItem = id_cmd_first + 偏移；Explorer 回传时偏移放在 lpVerb 低位）。
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
#[repr(u32)]
enum Command {
    Compress = 0,
    Browse = 1,
    ExtractHere = 2,
    ExtractSubdir = 3,
    ExtractDialog = 4,
}

impl Command {
    fn from_offset(off: usize) -> Option<Command> {
        Some(match off {
            0 => Command::Compress,
            1 => Command::Browse,
            2 => Command::ExtractHere,
            3 => Command::ExtractSubdir,
            4 => Command::ExtractDialog,
            _ => return None,
        })
    }

    fn args(self) -> &'static [&'static str] {
        match self {
            Command::Compress => &["--compress"],
            Command::Browse => &["--browse"],
            Command::ExtractHere => &["--extract", "--here"],
            Command::ExtractSubdir => &["--extract", "--subdir"],
            Command::ExtractDialog => &["--extract", "--dialog"],
        }
    }

    fn verb(self) -> &'static str {
        match self {
            Command::Compress => "GeneralZip.Compress",
            Command::Browse => "GeneralZip.Browse",
            Command::ExtractHere => "GeneralZip.ExtractHere",
            Command::ExtractSubdir => "GeneralZip.ExtractSubdir",
            Command::ExtractDialog => "GeneralZip.ExtractDialog",
        }
    }
}

/// 归档扩展名表（与 src/GeneralZip.Shell/Core/ShellPlan.cs 的 ArchiveExtensions 一致）。
const ARCHIVE_EXTENSIONS: &[&str] = &[
    "zip", "7z", "rar", "tar", "tgz", "tbz2", "txz", "tzst", "gz", "bz2", "xz", "zst", "lz4", "br",
    "cpio", "iso", "cab",
];

fn is_archive(path: &Path) -> bool {
    match path.extension().and_then(|e| e.to_str()) {
        Some(e) => ARCHIVE_EXTENSIONS.contains(&e.to_ascii_lowercase().as_str()),
        None => false,
    }
}

const MENU_TITLE: &str = "GeneralZip";
const ITEM_COMPRESS: &str = "添加到压缩包...";
const ITEM_BROWSE: &str = "查看压缩包";
const ITEM_EXTRACT_HERE: &str = "解压到当前文件夹";
const ITEM_EXTRACT_SUBDIR: &str = "解压到同名文件夹";
const ITEM_EXTRACT_DIALOG: &str = "解压文件...";
const SHELL_EXE: &str = "GeneralZip.Shell.exe";

fn to_wide(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}

// ---------- 扩展对象 ----------

/// 存活对象计数（信息用途；本 DLL 选择永不卸载，见 lib.rs）。
static LIVE_OBJECTS: AtomicU32 = AtomicU32::new(0);

/// 一次右键对应一个对象：Explorer 依次调 Initialize → QueryContextMenu → InvokeCommand。
#[repr(C)]
struct ContextMenuExt {
    init: IShellExtInit,
    menu: IContextMenu,
    refs: AtomicU32,
    files: Vec<PathBuf>,
}

// unsafe fn item 不会自动强转为 unsafe fn 指针，vtable 槽位需显式标注类型。
type FnQi = unsafe extern "system" fn(*mut c_void, *const GUID, *mut *mut c_void) -> HRESULT;
type FnRef = unsafe extern "system" fn(*mut c_void) -> u32;

static INIT_VTBL: IShellExtInitVtbl = IShellExtInitVtbl {
    base: IUnknownVtbl {
        QueryInterface: init_query_interface as FnQi,
        AddRef: init_add_ref as FnRef,
        Release: init_release as FnRef,
    },
    Initialize: initialize,
};

static MENU_VTBL: IContextMenuVtbl = IContextMenuVtbl {
    base: IUnknownVtbl {
        QueryInterface: menu_query_interface as FnQi,
        AddRef: menu_add_ref as FnRef,
        Release: menu_release as FnRef,
    },
    QueryContextMenu: query_context_menu as unsafe extern "system" fn(_, isize, _, _, _, _) -> _,
    InvokeCommand: invoke_command as unsafe extern "system" fn(_, _) -> _,
    GetCommandString: get_command_string as unsafe extern "system" fn(_, _, _, _, _, _) -> _,
    HandleMenuMsg: handle_menu_msg as unsafe extern "system" fn(_, _, _, _) -> _,
    HandleMenuMsg2: handle_menu_msg2 as unsafe extern "system" fn(_, _, _, _, _) -> _,
};

/// Explorer 经类工厂创建。ppv 收到与 riid 对应的接口指针。
pub fn create_instance(riid: *const GUID, ppv: *mut *mut c_void) -> HRESULT {
    unsafe {
        if ppv.is_null() {
            return E_POINTER;
        }
        *ppv = std::ptr::null_mut();
        if riid.is_null() {
            return E_INVALIDARG;
        }

        let ext = Box::into_raw(Box::new(ContextMenuExt {
            init: IShellExtInit { vtbl: &INIT_VTBL },
            menu: IContextMenu { vtbl: &MENU_VTBL },
            refs: AtomicU32::new(0),
            files: Vec::new(),
        }));
        LIVE_OBJECTS.fetch_add(1, Ordering::SeqCst);

        // QI 成功则引用计数归调用方；失败回收
        let hr = query_interface(ext, &*riid, ppv);
        if !success(hr) {
            LIVE_OBJECTS.fetch_sub(1, Ordering::SeqCst);
            drop(Box::from_raw(ext));
        }
        hr
    }
}

// ---------- 指针还原：init 在偏移 0，menu 紧随其后 ----------

unsafe fn object_of_init(this: *mut c_void) -> *mut ContextMenuExt {
    this as *mut ContextMenuExt
}

unsafe fn object_of_menu(this: *mut c_void) -> *mut ContextMenuExt {
    let menu_off = std::mem::offset_of!(ContextMenuExt, menu);
    ((this as *mut u8).sub(menu_off)) as *mut ContextMenuExt
}

// ---------- IUnknown ----------

unsafe extern "system" fn init_query_interface(this: *mut c_void, riid: *const GUID, ppv: *mut *mut c_void) -> HRESULT {
    query_interface(object_of_init(this), riid, ppv)
}

unsafe extern "system" fn menu_query_interface(this: *mut c_void, riid: *const GUID, ppv: *mut *mut c_void) -> HRESULT {
    query_interface(object_of_menu(this), riid, ppv)
}

/// 按 IID 分发接口指针并 +1 引用。
unsafe fn query_interface(ext: *mut ContextMenuExt, riid: *const GUID, ppv: *mut *mut c_void) -> HRESULT {
    if ppv.is_null() {
        return E_POINTER;
    }
    *ppv = std::ptr::null_mut();
    if riid.is_null() {
        return E_POINTER;
    }
    let ptr: *mut c_void = if guid_eq(&*riid, &IID_IUNKNOWN) || guid_eq(&*riid, &IID_ISHELLEXTINIT) {
        std::ptr::addr_of_mut!((*ext).init) as *mut c_void
    } else if guid_eq(&*riid, &IID_ICONTEXTMENU)
        || guid_eq(&*riid, &IID_ICONTEXTMENU2)
        || guid_eq(&*riid, &IID_ICONTEXTMENU3)
    {
        std::ptr::addr_of_mut!((*ext).menu) as *mut c_void
    } else {
        return E_NOINTERFACE;
    };
    *ppv = ptr;
    (*ext).refs.fetch_add(1, Ordering::SeqCst);
    S_OK
}

unsafe extern "system" fn init_add_ref(this: *mut c_void) -> u32 {
    (*object_of_init(this)).refs.fetch_add(1, Ordering::SeqCst) + 1
}

unsafe extern "system" fn menu_add_ref(this: *mut c_void) -> u32 {
    (*object_of_menu(this)).refs.fetch_add(1, Ordering::SeqCst) + 1
}

unsafe extern "system" fn init_release(this: *mut c_void) -> u32 {
    release(object_of_init(this))
}

unsafe extern "system" fn menu_release(this: *mut c_void) -> u32 {
    release(object_of_menu(this))
}

unsafe fn release(ext: *mut ContextMenuExt) -> u32 {
    if (*ext).refs.fetch_sub(1, Ordering::SeqCst) == 1 {
        drop(Box::from_raw(ext));
        LIVE_OBJECTS.fetch_sub(1, Ordering::SeqCst);
        return 0;
    }
    (*ext).refs.load(Ordering::SeqCst)
}

// ---------- IShellExtInit ----------

unsafe extern "system" fn initialize(
    this: *mut c_void,
    _pidl_folder: *mut c_void,
    pdtobj: IDataObject,
    _hkey_prog_id: u32,
) -> HRESULT {
    let ext = object_of_init(this);
    let _ = catch_unwind(AssertUnwindSafe(|| {
        (*ext).files.clear();
        if !pdtobj.is_null() {
            if let Some(files) = read_hdrop(pdtobj) {
                (*ext).files = files;
            }
        }
    }));
    if (*ext).files.is_empty() {
        // 没有文件对象：拒绝初始化，Explorer 跳过本扩展
        E_FAIL
    } else {
        S_OK
    }
}

/// 从 IDataObject 取 CF_HDROP 里的全部路径。
unsafe fn read_hdrop(data: IDataObject) -> Option<Vec<PathBuf>> {
    // CF_HDROP 是内建剪贴板格式（winuser.h 固定值 15），不能用 RegisterClipboardFormat 注册
    const CF_HDROP: u16 = 15;
    let fmt = FORMATETC {
        cfFormat: CF_HDROP,
        ptd: std::ptr::null_mut(),
        dwAspect: 1, // DVASPECT_CONTENT
        lindex: -1,
        tymed: TYMED_HGLOBAL as u32,
    };
    let mut medium: STGMEDIUM = std::mem::zeroed();
    // IDataObject::GetData 是 vtable 第 3 个槽（QI / AddRef / Release 之后）
    let obj = data as *mut *mut usize;
    let vtbl = *obj;
    let get_data: unsafe extern "system" fn(IDataObject, *const FORMATETC, *mut STGMEDIUM) -> HRESULT =
        std::mem::transmute(*vtbl.add(3));
    let hr = get_data(data, &fmt, &mut medium);
    if !success(hr) {
        return None;
    }
    let result = (|| {
        let hglobal: HGLOBAL = medium.u.hGlobal;
        if hglobal.is_null() {
            return None;
        }
        let ptr = GlobalLock(hglobal) as *const u16;
        if ptr.is_null() {
            return None;
        }
        // DragQueryFileW 接受 HDROP（isize）= CF_HDROP 的 HGLOBAL 句柄值
        let hdrop = hglobal as HDROP;
        let count = DragQueryFileW(hdrop, 0xFFFF_FFFF, std::ptr::null_mut(), 0);
        let mut paths = Vec::with_capacity(count as usize);
        for i in 0..count {
            let len = DragQueryFileW(hdrop, i, std::ptr::null_mut(), 0);
            let mut buf = vec![0u16; len as usize + 1];
            DragQueryFileW(hdrop, i, buf.as_mut_ptr(), buf.len() as u32);
            paths.push(PathBuf::from(String::from_utf16_lossy(&buf[..len as usize])));
        }
        GlobalUnlock(hglobal);
        Some(paths)
    })();
    ReleaseStgMedium(&mut medium);
    result
}

// ---------- IContextMenu ----------

unsafe extern "system" fn query_context_menu(
    this: *mut c_void,
    hmenu: HMENU,
    index_menu: u32,
    id_cmd_first: u32,
    _id_cmd_last: u32,
    u_flags: u32,
) -> HRESULT {
    if u_flags & CMF_DEFAULTONLY != 0 {
        return 0;
    }
    let ext = object_of_menu(this);
    match catch_unwind(AssertUnwindSafe(|| build_menu(ext, hmenu, index_menu, id_cmd_first))) {
        // 按约定：成功时返回值是「加入的菜单项数」（严格正数的 HRESULT）
        Ok(n) => n,
        Err(_) => E_UNEXPECTED,
    }
}

unsafe fn build_menu(ext: *mut ContextMenuExt, hmenu: HMENU, index_menu: u32, id_cmd_first: u32) -> HRESULT {
    let files = &(*ext).files;
    let all_archives = !files.is_empty() && files.iter().all(|p| is_archive(p));
    let submenu = CreatePopupMenu();
    if submenu == 0 {
        return E_OUTOFMEMORY;
    }
    let mut max_offset = 0u32;
    let mut insert = |label: &str, offset: u32| {
        max_offset = max_offset.max(offset);
        let text = to_wide(label);
        InsertMenuW(
            submenu,
            u32::MAX,
            MF_BYPOSITION | MF_STRING,
            (id_cmd_first + offset) as usize,
            text.as_ptr(),
        )
    };
    if all_archives {
        insert(ITEM_BROWSE, Command::Browse as u32);
        insert(ITEM_EXTRACT_HERE, Command::ExtractHere as u32);
        insert(ITEM_EXTRACT_SUBDIR, Command::ExtractSubdir as u32);
        insert(ITEM_EXTRACT_DIALOG, Command::ExtractDialog as u32);
    } else {
        insert(ITEM_COMPRESS, Command::Compress as u32);
    }
    let title = to_wide(MENU_TITLE);
    InsertMenuW(
        hmenu,
        index_menu,
        MF_BYPOSITION | MF_POPUP | MF_STRING,
        submenu as usize,
        title.as_ptr(),
    );
    // 返回值 = 本次用掉的命令 ID 数（最大偏移 + 1），不是父菜单里占的位置数。
    // Explorer 合并菜单按它给下一个 handler 分配起始 ID：少报会让子菜单项的 ID 落进别人的区间，
    // 点击时被派给别的 handler（实测返回 1 时只有偏移 0 的压缩项能用，解压 4 项全部失效）。
    max_offset as HRESULT + 1
}

// ---------- InvokeCommand ----------

unsafe extern "system" fn invoke_command(this: *mut c_void, pici: *const CMINVOKECOMMANDINFO) -> HRESULT {
    if pici.is_null() {
        return E_INVALIDARG;
    }
    let ext = object_of_menu(this);
    catch_unwind(AssertUnwindSafe(|| {
        let info = &*pici;
        // 偏移量时 lpVerb 高位全 0（MAKEINTRESOURCE）；字符串动词时是指针，值远大于 0xFFFF
        let verb_ptr = info.lpVerb as usize;
        if verb_ptr > 0xFFFF {
            return E_FAIL;
        }
        let Some(cmd) = Command::from_offset(verb_ptr) else {
            return E_FAIL;
        };
        launch(ext, cmd, info)
    }))
    .unwrap_or(E_UNEXPECTED)
}

unsafe fn launch(ext: *mut ContextMenuExt, cmd: Command, info: &CMINVOKECOMMANDINFO) -> HRESULT {
    let files = &(*ext).files;
    if files.is_empty() {
        return E_FAIL;
    }
    let mut params: Vec<String> = cmd.args().iter().map(|s| s.to_string()).collect();
    for f in files {
        params.push(quote_arg(&f.to_string_lossy()));
    }
    let exe = to_wide(&shell_exe_path().to_string_lossy());
    let parameters = to_wide(&params.join(" "));
    let mut sei: SHELLEXECUTEINFOW = std::mem::zeroed();
    sei.cbSize = std::mem::size_of::<SHELLEXECUTEINFOW>() as u32;
    sei.fMask = 0x0000_0100 | 0x0000_0400; // SEE_MASK_NOASYNC | SEE_MASK_NOZONECHECKS
    sei.hwnd = info.hwnd as HWND;
    sei.lpFile = exe.as_ptr();
    sei.lpParameters = parameters.as_ptr();
    sei.nShow = 5; // SW_SHOW
    if ShellExecuteExW(&mut sei) != 0 {
        S_OK
    } else {
        E_FAIL
    }
}

/// DLL 自身所在目录（= 安装目录）下的 GeneralZip.Shell.exe。
/// 必须用 DLL 自己的路径：本 DLL 住在 explorer.exe 里，`current_exe()` 拿到的是宿主的目录。
fn shell_exe_path() -> PathBuf {
    PathBuf::from(crate::dll_path())
        .parent()
        .map(Path::to_path_buf)
        .unwrap_or_else(|| PathBuf::from(r"C:\Program Files\GeneralZip"))
        .join(SHELL_EXE)
}

fn quote_arg(s: &str) -> String {
    if s.contains(' ') || s.contains('"') {
        format!("\"{}\"", s.replace('"', "\\\""))
    } else {
        s.to_string()
    }
}

// ---------- GetCommandString ----------

unsafe extern "system" fn get_command_string(
    _this: *mut c_void,
    idcmd: u64,
    u_type: u32,
    _reserved: *const u32,
    psz_name: *mut u8,
    cch_max: u32,
) -> HRESULT {
    let Some(cmd) = Command::from_offset(idcmd as usize) else {
        return E_INVALIDARG;
    };
    if u_type != GCS_VERBW {
        return E_NOTIMPL;
    }
    if psz_name.is_null() {
        return E_POINTER;
    }
    let verb = to_wide(cmd.verb());
    // cch_max 按 ANSI 字符数计；宽字符复制 (cch_max/2) 个
    let n = (verb.len() - 1).min((cch_max as usize / 2).max(1));
    std::ptr::copy_nonoverlapping(verb.as_ptr() as *const u8, psz_name, n * 2);
    *psz_name.add(n * 2) = 0;
    *psz_name.add(n * 2 + 1) = 0;
    S_OK
}

// ---------- IContextMenu2 / IContextMenu3 ----------

/// HandleMenuMsg(uMsg, wParam, lParam)：Owner-draw 菜单消息。我们不画自绘项，直接 S_OK。
unsafe extern "system" fn handle_menu_msg(_this: *mut c_void, _msg: u32, _wparam: u32, _lparam: isize) -> HRESULT {
    S_OK
}

/// HandleMenuMsg2：同上，但带 plResult（菜单消息的返回值）；置 0 后 S_OK。
unsafe extern "system" fn handle_menu_msg2(
    _this: *mut c_void,
    _msg: u32,
    _wparam: u32,
    _lparam: isize,
    pl_result: *mut i32,
) -> HRESULT {
    if !pl_result.is_null() {
        *pl_result = 0;
    }
    S_OK
}
