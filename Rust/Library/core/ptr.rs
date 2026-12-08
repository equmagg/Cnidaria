pub const fn null<T>() -> *const T {
    0usize as *const T
}

pub const fn null_mut<T>() -> *mut T {
    0usize as *mut T
}

pub unsafe fn read<T>(src: *const T) -> T {
    unsafe { crate::intrinsics::read_via_copy(src) }
}

pub unsafe fn write<T>(dst: *mut T, src: T) {
    unsafe { crate::intrinsics::write_via_move(dst, src) }
}

pub unsafe fn swap<T>(x: *mut T, y: *mut T) {
    unsafe {
        let a = read(x);
        write(x, read(y));
        write(y, a);
    }
}

pub unsafe fn copy_nonoverlapping<T>(src: *const T, dst: *mut T, count: usize) {
    let mut i = 0;
    while i < count {
        unsafe { write(dst.add(i), read(src.add(i))) };
        i += 1;
    }
}

pub fn eq<T>(a: *const T, b: *const T) -> bool {
    a == b
}

impl<T> *const T {
    pub fn is_null(self) -> bool {
        self == null()
    }

    pub const fn cast<U>(self) -> *const U {
        self as *const U
    }

    pub unsafe fn offset(self, count: isize) -> *const T {
        unsafe { crate::intrinsics::offset(self, count) }
    }

    pub unsafe fn add(self, count: usize) -> *const T {
        unsafe { crate::intrinsics::offset(self, count as isize) }
    }

    pub unsafe fn sub(self, count: usize) -> *const T {
        unsafe { crate::intrinsics::offset(self, 0 - count as isize) }
    }

    pub unsafe fn read(self) -> T {
        unsafe { read(self) }
    }
}

impl<T> *mut T {
    pub fn is_null(self) -> bool {
        self == null_mut()
    }

    pub const fn cast<U>(self) -> *mut U {
        self as *mut U
    }

    pub unsafe fn offset(self, count: isize) -> *mut T {
        unsafe { crate::intrinsics::offset(self as *const T, count) as *mut T }
    }

    pub unsafe fn add(self, count: usize) -> *mut T {
        unsafe { self.offset(count as isize) }
    }

    pub unsafe fn sub(self, count: usize) -> *mut T {
        unsafe { self.offset(0 - count as isize) }
    }

    pub unsafe fn read(self) -> T {
        unsafe { read(self) }
    }

    pub unsafe fn write(self, value: T) {
        unsafe { write(self, value) }
    }
}
