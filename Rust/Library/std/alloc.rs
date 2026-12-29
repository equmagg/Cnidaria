pub use alloc_crate::alloc::*;

use core::ptr;

pub struct System;

impl core::fmt::Debug for System {
    fn fmt(&self, f: &mut core::fmt::Formatter<'_>) -> core::fmt::Result {
        f.write_str("System")
    }
}

// malloc aligns to two words, so only larger alignments need aligned_alloc
const MIN_ALIGN: usize = 2 * core::mem::size_of::<usize>();

unsafe extern "C" {
    #[link_name = "malloc"]
    fn c_malloc(size: usize) -> *mut u8;
    #[link_name = "calloc"]
    fn c_calloc(count: usize, size: usize) -> *mut u8;
    #[link_name = "realloc"]
    fn c_realloc(ptr: *mut u8, size: usize) -> *mut u8;
    #[link_name = "aligned_alloc"]
    fn c_aligned_alloc(align: usize, size: usize) -> *mut u8;
    #[link_name = "free"]
    fn c_free(ptr: *mut u8);
}

fn fits_malloc(align: usize, size: usize) -> bool {
    align <= MIN_ALIGN && align <= size
}

unsafe fn aligned_malloc(layout: Layout) -> *mut u8 {
    unsafe { c_aligned_alloc(layout.align(), layout.pad_to_align().size()) }
}

unsafe impl GlobalAlloc for System {
    unsafe fn alloc(&self, layout: Layout) -> *mut u8 {
        if fits_malloc(layout.align(), layout.size()) {
            unsafe { c_malloc(layout.size()) }
        } else {
            unsafe { aligned_malloc(layout) }
        }
    }

    unsafe fn dealloc(&self, ptr: *mut u8, _layout: Layout) {
        unsafe { c_free(ptr) }
    }

    unsafe fn alloc_zeroed(&self, layout: Layout) -> *mut u8 {
        if fits_malloc(layout.align(), layout.size()) {
            return unsafe { c_calloc(layout.size(), 1) };
        }
        let ptr = unsafe { aligned_malloc(layout) };
        if !ptr.is_null() {
            unsafe { ptr::write_bytes(ptr, 0, layout.size()) };
        }
        ptr
    }

    unsafe fn realloc(&self, ptr: *mut u8, layout: Layout, new_size: usize) -> *mut u8 {
        if fits_malloc(layout.align(), new_size) {
            return unsafe { c_realloc(ptr, new_size) };
        }
        let new_ptr = unsafe { aligned_malloc(Layout::from_size_align_unchecked(new_size, layout.align())) };
        if !new_ptr.is_null() {
            let size = if layout.size() < new_size { layout.size() } else { new_size };
            unsafe {
                ptr::copy_nonoverlapping(ptr, new_ptr, size);
                c_free(ptr);
            }
        }
        new_ptr
    }
}

#[lang = "__rdl_alloc"]
unsafe fn __rdl_alloc(size: usize, align: usize) -> *mut u8 {
    unsafe { System.alloc(Layout::from_size_align_unchecked(size, align)) }
}

#[lang = "__rdl_dealloc"]
unsafe fn __rdl_dealloc(ptr: *mut u8, size: usize, align: usize) {
    unsafe { System.dealloc(ptr, Layout::from_size_align_unchecked(size, align)) }
}

#[lang = "__rdl_realloc"]
unsafe fn __rdl_realloc(ptr: *mut u8, old_size: usize, align: usize, new_size: usize) -> *mut u8 {
    unsafe { System.realloc(ptr, Layout::from_size_align_unchecked(old_size, align), new_size) }
}

#[lang = "__rdl_alloc_zeroed"]
unsafe fn __rdl_alloc_zeroed(size: usize, align: usize) -> *mut u8 {
    unsafe { System.alloc_zeroed(Layout::from_size_align_unchecked(size, align)) }
}
