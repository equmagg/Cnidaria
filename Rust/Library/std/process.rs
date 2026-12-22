pub fn exit(code: i32) -> ! {
    crate::sys::exit(code)
}

pub fn abort() -> ! {
    core::intrinsics::abort()
}
