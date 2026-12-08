pub use crate::intrinsics::transmute;

pub const fn size_of<T>() -> usize {
    crate::intrinsics::size_of::<T>()
}

pub const fn align_of<T>() -> usize {
    crate::intrinsics::align_of::<T>()
}

pub fn size_of_val<T>(_value: &T) -> usize {
    size_of::<T>()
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

pub fn forget<T>(_value: T) {}

pub fn drop<T>(_value: T) {}
