#![no_std]
#![feature(lang_items)]

extern crate alloc as alloc_crate;

pub use alloc_crate::fmt;
pub use core::{any, arch, char, clone, cmp, convert, default, f32, f64, hint, iter, marker, mem, num, ops, option, ptr, result};
pub use core::{format_args, format_args_nl};
pub use alloc_crate::{borrow, boxed, format, slice, str, string, vec};
pub use core::{assert, assert_eq, assert_ne, cfg, column, compile_error, concat, debug_assert, debug_assert_eq, debug_assert_ne, file, line};
pub use core::{matches, module_path, stringify, todo, unimplemented, unreachable, write, writeln};

pub mod alloc;
pub mod io;
pub mod panic;
mod panicking;
pub mod process;
mod sys;

pub mod thread {
    pub type Result<T> = core::result::Result<T, crate::boxed::Box<dyn core::any::Any + Send + 'static>>;

    pub fn panicking() -> bool {
        crate::panicking::is_panicking()
    }
}

pub mod prelude {
    pub mod v1 {
        pub use core::prelude::v1::*;
        pub use crate::borrow::ToOwned;
        pub use crate::boxed::Box;
        pub use crate::string::{String, ToString};
        pub use crate::vec::Vec;
        pub use crate::{format, vec};
    }

    pub mod rust_2015 {
        pub use super::v1::*;
    }

    pub mod rust_2018 {
        pub use super::v1::*;
    }

    pub mod rust_2021 {
        pub use super::v1::*;
    }

    pub mod rust_2024 {
        pub use super::v1::*;
    }
}

#[macro_export]
macro_rules! panic {
    ($($arg:tt)*) => {
        ::core::panic!($($arg)*)
    };
}

#[macro_export]
macro_rules! print {
    ($($arg:tt)*) => {{
        $crate::io::_print($crate::format_args!($($arg)*));
    }};
}

#[macro_export]
macro_rules! println {
    () => {
        $crate::print!("\n")
    };
    ($($arg:tt)*) => {{
        $crate::io::_print($crate::format_args_nl!($($arg)*));
    }};
}

#[macro_export]
macro_rules! eprint {
    ($($arg:tt)*) => {{
        $crate::io::_eprint($crate::format_args!($($arg)*));
    }};
}

#[macro_export]
macro_rules! eprintln {
    () => {
        $crate::eprint!("\n")
    };
    ($($arg:tt)*) => {{
        $crate::io::_eprint($crate::format_args_nl!($($arg)*));
    }};
}
