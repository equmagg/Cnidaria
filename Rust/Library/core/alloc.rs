use crate::fmt;
use crate::mem;
use crate::ptr;

pub struct Layout {
    size: usize,
    align: usize,
}

impl Layout {
    pub const fn from_size_align(size: usize, align: usize) -> Result<Layout, LayoutError> {
        if !align.is_power_of_two() || size > Layout::max_size_for_align(align) {
            return Err(LayoutError);
        }
        Ok(Layout { size, align })
    }

    // Rounded up to its alignment, a size must still fit in isize
    const fn max_size_for_align(align: usize) -> usize {
        isize::MAX as usize - (align - 1)
    }

    pub const unsafe fn from_size_align_unchecked(size: usize, align: usize) -> Layout {
        Layout { size, align }
    }

    pub const fn size(&self) -> usize {
        self.size
    }

    pub const fn align(&self) -> usize {
        self.align
    }

    pub const fn new<T>() -> Layout {
        Layout { size: mem::size_of::<T>(), align: mem::align_of::<T>() }
    }

    pub fn for_value<T: ?Sized>(value: &T) -> Layout {
        Layout { size: mem::size_of_val(value), align: mem::align_of_val(value) }
    }

    pub fn array<T>(n: usize) -> Result<Layout, LayoutError> {
        let Some(size) = mem::size_of::<T>().checked_mul(n) else {
            return Err(LayoutError);
        };
        Layout::from_size_align(size, mem::align_of::<T>())
    }

    pub fn align_to(&self, align: usize) -> Result<Layout, LayoutError> {
        Layout::from_size_align(self.size, if align > self.align { align } else { self.align })
    }

    pub const fn padding_needed_for(&self, align: usize) -> usize {
        let rounded = self.size.wrapping_add(align).wrapping_sub(1) & !align.wrapping_sub(1);
        rounded.wrapping_sub(self.size)
    }

    pub const fn pad_to_align(&self) -> Layout {
        Layout { size: self.size + self.padding_needed_for(self.align), align: self.align }
    }

    pub fn repeat(&self, n: usize) -> Result<(Layout, usize), LayoutError> {
        let padded = self.pad_to_align().size;
        let Some(size) = padded.checked_mul(n) else {
            return Err(LayoutError);
        };
        match Layout::from_size_align(size, self.align) {
            Ok(layout) => Ok((layout, padded)),
            Err(error) => Err(error),
        }
    }

    pub fn extend(&self, next: Layout) -> Result<(Layout, usize), LayoutError> {
        let align = if next.align > self.align { next.align } else { self.align };
        let Some(offset) = self.size.checked_add(self.padding_needed_for(next.align)) else {
            return Err(LayoutError);
        };
        let Some(size) = offset.checked_add(next.size) else {
            return Err(LayoutError);
        };
        match Layout::from_size_align(size, align) {
            Ok(layout) => Ok((layout, offset)),
            Err(error) => Err(error),
        }
    }
}

impl Clone for Layout {
    fn clone(&self) -> Layout {
        *self
    }
}

impl Copy for Layout {}

impl PartialEq for Layout {
    fn eq(&self, other: &Layout) -> bool {
        self.size == other.size && self.align == other.align
    }
}

impl Eq for Layout {}

impl fmt::Debug for Layout {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("Layout").field("size", &self.size).field("align", &self.align).finish()
    }
}

pub struct LayoutError;

impl Clone for LayoutError {
    fn clone(&self) -> LayoutError {
        LayoutError
    }
}

impl PartialEq for LayoutError {
    fn eq(&self, _other: &LayoutError) -> bool {
        true
    }
}

impl Eq for LayoutError {}

impl fmt::Debug for LayoutError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str("LayoutError")
    }
}

impl fmt::Display for LayoutError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str("invalid parameters to Layout::from_size_align")
    }
}

pub struct AllocError;

impl Clone for AllocError {
    fn clone(&self) -> AllocError {
        AllocError
    }
}

impl Copy for AllocError {}

impl PartialEq for AllocError {
    fn eq(&self, _other: &AllocError) -> bool {
        true
    }
}

impl Eq for AllocError {}

impl fmt::Debug for AllocError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str("AllocError")
    }
}

impl fmt::Display for AllocError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str("memory allocation failed")
    }
}

#[lang = "global_alloc"]
pub unsafe trait GlobalAlloc {
    unsafe fn alloc(&self, layout: Layout) -> *mut u8;

    unsafe fn dealloc(&self, ptr: *mut u8, layout: Layout);

    unsafe fn alloc_zeroed(&self, layout: Layout) -> *mut u8 {
        let size = layout.size();
        let ptr = unsafe { self.alloc(layout) };
        if !ptr.is_null() {
            unsafe { ptr::write_bytes(ptr, 0, size) };
        }
        ptr
    }

    unsafe fn realloc(&self, ptr: *mut u8, layout: Layout, new_size: usize) -> *mut u8 {
        let new_layout = unsafe { Layout::from_size_align_unchecked(new_size, layout.align()) };
        let new_ptr = unsafe { self.alloc(new_layout) };
        if !new_ptr.is_null() {
            let size = if layout.size() < new_size { layout.size() } else { new_size };
            unsafe {
                ptr::copy_nonoverlapping(ptr, new_ptr, size);
                self.dealloc(ptr, layout);
            }
        }
        new_ptr
    }
}
