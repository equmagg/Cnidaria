pub use crate::intrinsics::transmute;

pub const fn size_of<T>() -> usize {
    crate::intrinsics::size_of::<T>()
}

pub const fn align_of<T>() -> usize {
    crate::intrinsics::align_of::<T>()
}

pub fn size_of_val<T: ?Sized>(val: &T) -> usize {
    unsafe { crate::intrinsics::size_of_val(val) }
}

pub fn align_of_val<T: ?Sized>(val: &T) -> usize {
    unsafe { crate::intrinsics::align_of_val(val) }
}

pub fn swap<T>(x: &mut T, y: &mut T) {
    unsafe {
        let a = crate::ptr::read(x);
        let b = crate::ptr::read(y);
        crate::ptr::write(x, b);
        crate::ptr::write(y, a);
    }
}

pub fn replace<T>(dest: &mut T, src: T) -> T {
    unsafe {
        let result = crate::ptr::read(dest);
        crate::ptr::write(dest, src);
        result
    }
}

pub fn take<T: crate::default::Default>(dest: &mut T) -> T {
    replace(dest, T::default())
}

pub const fn needs_drop<T: ?Sized>() -> bool {
    crate::intrinsics::needs_drop::<T>()
}

pub fn forget<T>(t: T) {
    let _ = ManuallyDrop::new(t);
}

pub fn drop<T>(_x: T) {}

#[lang = "manually_drop"]
pub struct ManuallyDrop<T> {
    pub(crate) value: T,
}

impl<T> ManuallyDrop<T> {
    pub const fn new(value: T) -> ManuallyDrop<T> {
        ManuallyDrop { value }
    }

    pub const fn into_inner(slot: ManuallyDrop<T>) -> T {
        slot.value
    }

    pub unsafe fn take(slot: &mut ManuallyDrop<T>) -> T {
        unsafe { crate::ptr::read(&slot.value) }
    }

    pub unsafe fn drop(slot: &mut ManuallyDrop<T>) {
        unsafe { crate::ptr::drop_in_place(&mut slot.value) }
    }
}

impl<T: Clone> Clone for ManuallyDrop<T> {
    fn clone(&self) -> ManuallyDrop<T> {
        ManuallyDrop { value: self.value.clone() }
    }
}

impl<T: Copy> Copy for ManuallyDrop<T> {}

impl<T: crate::fmt::Debug> crate::fmt::Debug for ManuallyDrop<T> {
    fn fmt(&self, f: &mut crate::fmt::Formatter<'_>) -> crate::fmt::Result {
        f.debug_struct("ManuallyDrop").field("value", &self.value).finish()
    }
}
