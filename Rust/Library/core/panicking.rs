use crate::fmt;
use crate::panic::{Location, PanicInfo};

// The final crate defines this, forwarding to std or to its own #[panic_handler]
unsafe extern "Rust" {
    fn rust_begin_unwind(info: &PanicInfo<'_>) -> !;
}

#[cold]
#[track_caller]
pub fn panic_fmt(fmt: fmt::Arguments<'_>) -> ! {
    unsafe { rust_begin_unwind(&PanicInfo::new(&fmt, Location::caller(), true)) }
}

#[cold]
#[track_caller]
pub fn panic_nounwind_fmt(fmt: fmt::Arguments<'_>) -> ! {
    unsafe { rust_begin_unwind(&PanicInfo::new(&fmt, Location::caller(), false)) }
}

#[cold]
#[track_caller]
pub fn panic(expr: &'static str) -> ! {
    panic_fmt(fmt::Arguments::new_const(&[expr]))
}

#[lang = "panic_cannot_unwind"]
pub extern "C" fn panic_cannot_unwind(_exception: *mut u8) -> ! {
    panic_nounwind_fmt(fmt::Arguments::new_const(&["panic in a function that cannot unwind"]))
}

pub fn panic_in_cleanup() -> ! {
    panic_nounwind_fmt(fmt::Arguments::new_const(&["panic in a destructor during cleanup"]))
}

#[doc(hidden)]
#[track_caller]
pub fn assert_failed(operator: &str, left: &dyn fmt::Debug, right: &dyn fmt::Debug, message: Option<fmt::Arguments<'_>>) -> ! {
    match message {
        Some(message) => panic!("assertion `left {operator} right` failed: {message}\n  left: {left:?}\n right: {right:?}"),
        None => panic!("assertion `left {operator} right` failed\n  left: {left:?}\n right: {right:?}"),
    }
}

#[lang = "panic_bounds_check"]
#[track_caller]
fn panic_bounds_check(index: usize, len: usize) -> ! {
    panic!("index out of bounds: the len is {len} but the index is {index}")
}

pub mod panic_const {
    use super::panic_fmt;
    use crate::fmt;

    #[lang = "panic_const_div_by_zero"]
    #[track_caller]
    pub fn panic_const_div_by_zero() -> ! {
        panic_fmt(fmt::Arguments::new_const(&["attempt to divide by zero"]))
    }

    #[lang = "panic_const_rem_by_zero"]
    #[track_caller]
    pub fn panic_const_rem_by_zero() -> ! {
        panic_fmt(fmt::Arguments::new_const(&["attempt to calculate the remainder with a divisor of zero"]))
    }

    #[lang = "panic_const_div_overflow"]
    #[track_caller]
    pub fn panic_const_div_overflow() -> ! {
        panic_fmt(fmt::Arguments::new_const(&["attempt to divide with overflow"]))
    }

    #[lang = "panic_const_rem_overflow"]
    #[track_caller]
    pub fn panic_const_rem_overflow() -> ! {
        panic_fmt(fmt::Arguments::new_const(&["attempt to calculate the remainder with overflow"]))
    }

    #[lang = "panic_const_add_overflow"]
    #[track_caller]
    pub fn panic_const_add_overflow() -> ! {
        panic_fmt(fmt::Arguments::new_const(&["attempt to add with overflow"]))
    }

    #[lang = "panic_const_sub_overflow"]
    #[track_caller]
    pub fn panic_const_sub_overflow() -> ! {
        panic_fmt(fmt::Arguments::new_const(&["attempt to subtract with overflow"]))
    }

    #[lang = "panic_const_mul_overflow"]
    #[track_caller]
    pub fn panic_const_mul_overflow() -> ! {
        panic_fmt(fmt::Arguments::new_const(&["attempt to multiply with overflow"]))
    }

    #[lang = "panic_const_neg_overflow"]
    #[track_caller]
    pub fn panic_const_neg_overflow() -> ! {
        panic_fmt(fmt::Arguments::new_const(&["attempt to negate with overflow"]))
    }

    #[lang = "panic_const_shl_overflow"]
    #[track_caller]
    pub fn panic_const_shl_overflow() -> ! {
        panic_fmt(fmt::Arguments::new_const(&["attempt to shift left with overflow"]))
    }

    #[lang = "panic_const_shr_overflow"]
    #[track_caller]
    pub fn panic_const_shr_overflow() -> ! {
        panic_fmt(fmt::Arguments::new_const(&["attempt to shift right with overflow"]))
    }
}
