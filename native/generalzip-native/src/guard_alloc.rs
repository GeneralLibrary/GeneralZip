//! 分配守卫（全局分配器）：拒绝单次超过 [`MAX_SINGLE_ALLOC`]（1 GiB）的异常分配请求。
//!
//! 背景：解析损坏/恶意压缩包（例如头部加密的 7z 用错误口令解密出的随机明文）时，
//! 头部尺寸字段可能达到 EB 级。`sevenz-rust2` 0.27 在头部解析路径上已全面采用
//! `try_reserve`/`try_with_capacity` 等可失败分配；按 Rust [`GlobalAlloc`] 规范，
//! 全局分配器**绝不能 unwind**（Release + LTO 下 `__rust_alloc` 带有 `nounwind` 属性，
//! 在其内部 `panic!` 属于 UB，在 Linux 上会直接触发
//! `fatal runtime error: failed to initiate panic, error 3, aborting`）。
//!
//! 策略：单次分配上限 [`MAX_SINGLE_ALLOC`]。本库所有流式路径的缓冲区都是 64 KiB
//! 量级，LZMA2 字典最大 64 MiB，因此 1 GiB 对正常数据绰绰有余；超出时按规范返回
//! `null_mut()`，由 `try_reserve` 等可失败路径干净地返回错误而不是 abort。

use std::alloc::{GlobalAlloc, Layout, System};

/// 单次分配上限：1 GiB。
pub const MAX_SINGLE_ALLOC: usize = 1 << 30;

pub struct GuardedAllocator;

unsafe impl GlobalAlloc for GuardedAllocator {
    unsafe fn alloc(&self, layout: Layout) -> *mut u8 {
        if layout.size() > MAX_SINGLE_ALLOC {
            return std::ptr::null_mut();
        }
        System.alloc(layout)
    }

    unsafe fn alloc_zeroed(&self, layout: Layout) -> *mut u8 {
        if layout.size() > MAX_SINGLE_ALLOC {
            return std::ptr::null_mut();
        }
        System.alloc_zeroed(layout)
    }

    unsafe fn realloc(&self, ptr: *mut u8, layout: Layout, new_size: usize) -> *mut u8 {
        if new_size > MAX_SINGLE_ALLOC {
            return std::ptr::null_mut();
        }
        System.realloc(ptr, layout, new_size)
    }

    unsafe fn dealloc(&self, ptr: *mut u8, layout: Layout) {
        System.dealloc(ptr, layout)
    }
}

#[cfg(test)]
mod tests {
    /// 超过上限的单次分配必须返回 null（由可失败分配路径转成 Err，而不是 unwind/abort）。
    #[test]
    fn refuses_oversized_single_allocation() {
        let mut v: Vec<u8> = Vec::new();
        assert!(v.try_reserve_exact(super::MAX_SINGLE_ALLOC + 1).is_err());
    }

    /// 已有缓冲区的 oversized realloc 必须返回 null 且保留原数据完好。
    #[test]
    fn refuses_oversized_realloc_and_preserves_existing_data() {
        let mut v: Vec<u8> = vec![1, 2, 3, 4];
        assert!(v.try_reserve_exact(super::MAX_SINGLE_ALLOC + 1).is_err());
        assert_eq!(v, vec![1, 2, 3, 4]);
    }

    /// 正常尺寸的分配不受影响。
    #[test]
    fn allows_normal_allocation() {
        let mut v: Vec<u8> = Vec::with_capacity(64 * 1024);
        v.push(1);
        assert_eq!(v.len(), 1);
    }
}
