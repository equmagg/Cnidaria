pub use core::alloc::*;

// The final crate defines these, forwarding to its #[global_allocator] or to std's default
unsafe extern "Rust" {
    fn __rust_alloc(size: usize, align: usize) -> *mut u8;
    fn __rust_dealloc(ptr: *mut u8, size: usize, align: usize);
    fn __rust_realloc(ptr: *mut u8, old_size: usize, align: usize, new_size: usize) -> *mut u8;
    fn __rust_alloc_zeroed(size: usize, align: usize) -> *mut u8;
}

pub unsafe fn alloc(layout: Layout) -> *mut u8 {
    unsafe { __rust_alloc(layout.size(), layout.align()) }
}

pub unsafe fn dealloc(ptr: *mut u8, layout: Layout) {
    unsafe { __rust_dealloc(ptr, layout.size(), layout.align()) }
}

pub unsafe fn realloc(ptr: *mut u8, layout: Layout, new_size: usize) -> *mut u8 {
    unsafe { __rust_realloc(ptr, layout.size(), layout.align(), new_size) }
}

pub unsafe fn alloc_zeroed(layout: Layout) -> *mut u8 {
    unsafe { __rust_alloc_zeroed(layout.size(), layout.align()) }
}

pub fn handle_alloc_error(layout: Layout) -> ! {
    core::panicking::panic_nounwind_fmt(format_args!("memory allocation of {} bytes failed", layout.size()))
}

#[doc(hidden)]
#[lang = "__rg_alloc"]
pub unsafe fn __rg_alloc<A: GlobalAlloc>(allocator: &A, size: usize, align: usize) -> *mut u8 {
    unsafe { allocator.alloc(Layout::from_size_align_unchecked(size, align)) }
}

#[doc(hidden)]
#[lang = "__rg_dealloc"]
pub unsafe fn __rg_dealloc<A: GlobalAlloc>(allocator: &A, ptr: *mut u8, size: usize, align: usize) {
    unsafe { allocator.dealloc(ptr, Layout::from_size_align_unchecked(size, align)) }
}

#[doc(hidden)]
#[lang = "__rg_realloc"]
pub unsafe fn __rg_realloc<A: GlobalAlloc>(allocator: &A, ptr: *mut u8, old_size: usize, align: usize, new_size: usize) -> *mut u8 {
    unsafe { allocator.realloc(ptr, Layout::from_size_align_unchecked(old_size, align), new_size) }
}

#[doc(hidden)]
#[lang = "__rg_alloc_zeroed"]
pub unsafe fn __rg_alloc_zeroed<A: GlobalAlloc>(allocator: &A, size: usize, align: usize) -> *mut u8 {
    unsafe { allocator.alloc_zeroed(Layout::from_size_align_unchecked(size, align)) }
}
