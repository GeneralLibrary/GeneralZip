//! 分配守卫（全局分配器）：把"解析恶意/损坏头部 → 按声明尺寸预分配"的 OOM abort
//! 转成可捕获的 panic（各 FFI 入口的 catch_unwind 会把它翻译为错误码）。
//!
//! 背景：`sevenz-rust2` 0.7 在**头部加密**的 7z 上用错误口令/损坏密文解密时得到的是
//! 无完整性保护的随机明文，随后的头部解析会按其中的计数/尺寸字段直接
//! `Vec::with_capacity`/`reserve`。攻击者可以把该值写到 EB 级，Rust 默认的
//! "分配失败即 abort" 会让整个宿主进程退出（CI fuzz 就是这样挂的）。
//!
//! 策略：单次分配上限 [`MAX_SINGLE_ALLOC`]。本库所有流式路径的缓冲区都是 64 KiB
//! 量级，LZMA2 字典最大 64 MiB，因此 1 GiB 对正常数据绰绰有余；超过它的请求只可能
//! 来自损坏的尺寸字段。超出时以静态消息 panic（不在分配器里再申请内存）。

use std::alloc::{GlobalAlloc, Layout, System};

/// 单次分配上限：1 GiB。
pub const MAX_SINGLE_ALLOC: usize = 1 << 30;

pub struct GuardedAllocator;

#[inline]
fn guard(size: usize) {
    if size > MAX_SINGLE_ALLOC {
        // 静态消息 panic：不触发额外（大块）分配，也不会掩盖原始错误；
        // 由各 FFI 边界的 catch_unwind 转成 ERR_PANIC/ERR_FORMAT。
        panic!("native core allocation guard: refused a single allocation larger than 1 GiB (corrupted size field?)");
    }
}

unsafe impl GlobalAlloc for GuardedAllocator {
    unsafe fn alloc(&self, layout: Layout) -> *mut u8 {
        guard(layout.size());
        System.alloc(layout)
    }

    unsafe fn alloc_zeroed(&self, layout: Layout) -> *mut u8 {
        guard(layout.size());
        System.alloc_zeroed(layout)
    }

    unsafe fn realloc(&self, ptr: *mut u8, layout: Layout, new_size: usize) -> *mut u8 {
        guard(new_size);
        System.realloc(ptr, layout, new_size)
    }

    unsafe fn dealloc(&self, ptr: *mut u8, layout: Layout) {
        System.dealloc(ptr, layout)
    }
}

#[cfg(test)]
mod tests {
    /// 超过上限的单次分配必须变成可捕获 panic（而不是 abort）。
    #[test]
    #[should_panic(expected = "allocation guard")]
    fn refuses_oversized_single_allocation() {
        // 用 Vec 触发真实分配路径；push/black_box 防止优化器把未使用的分配消掉。
        let mut v: Vec<u8> = Vec::with_capacity(super::MAX_SINGLE_ALLOC + 1);
        v.push(1);
        std::hint::black_box(&v);
    }

    /// 正常尺寸的分配不受影响。
    #[test]
    fn allows_normal_allocation() {
        let mut v: Vec<u8> = Vec::with_capacity(64 * 1024);
        v.push(1);
        assert_eq!(v.len(), 1);
    }
}
