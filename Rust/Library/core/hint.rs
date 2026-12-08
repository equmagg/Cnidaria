pub fn black_box<T>(dummy: T) -> T {
    crate::intrinsics::black_box(dummy)
}

pub unsafe fn unreachable_unchecked() -> ! {
    crate::intrinsics::abort()
}

pub fn spin_loop() {}
