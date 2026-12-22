#![no_std]
#![feature(lang_items, rustc_attrs)]
#![rustc_coherence_is_core]

pub mod alloc;
pub mod borrow;
pub mod boxed;
pub mod fmt;
pub mod slice;
pub mod str;
pub mod string;
pub mod vec;

#[macro_export]
macro_rules! vec {
    () => {
        $crate::vec::Vec::new()
    };
    ($elem:expr; $n:expr) => {
        $crate::vec::from_elem($elem, $n)
    };
    ($($x:expr),+ $(,)?) => {
        $crate::vec::from_array([$($x),+])
    };
}

#[macro_export]
macro_rules! format {
    ($($arg:tt)*) => {
        $crate::fmt::format(::core::format_args!($($arg)*))
    };
}
