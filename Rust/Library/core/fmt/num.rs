use super::{Binary, Debug, Display, Formatter, LowerHex, Octal, Result, UpperHex};
use crate::str;

fn fmt_decimal(mut n: u64, is_nonnegative: bool, f: &mut Formatter<'_>) -> Result {
    let mut buf = [0u8; 20];
    let mut start = 20;
    loop {
        start -= 1;
        buf[start] = b'0' + (n % 10) as u8;
        n /= 10;
        if n == 0 {
            break;
        }
    }
    f.pad_integral(is_nonnegative, "", unsafe { str::from_utf8_unchecked(&buf[start..]) })
}

fn fmt_decimal_128(mut n: u128, is_nonnegative: bool, f: &mut Formatter<'_>) -> Result {
    // The largest power of ten in a u64 costs one wide division per nineteen digits
    const CHUNK: u64 = 10_000_000_000_000_000_000;
    let mut buf = [b'0'; 39];
    let mut end = 39;
    while n >= CHUNK as u128 {
        let quotient = n / CHUNK as u128;
        let mut low = (n as u64).wrapping_sub((quotient as u64).wrapping_mul(CHUNK));
        let mut position = end;
        while low != 0 {
            position -= 1;
            buf[position] = b'0' + (low % 10) as u8;
            low /= 10;
        }
        n = quotient;
        end -= 19;
    }
    let mut high = n as u64;
    loop {
        end -= 1;
        buf[end] = b'0' + (high % 10) as u8;
        high /= 10;
        if high == 0 {
            break;
        }
    }
    f.pad_integral(is_nonnegative, "", unsafe { str::from_utf8_unchecked(&buf[end..]) })
}

macro_rules! radix_fn {
    ($name:ident, $t:ty, $bits:expr) => {
        fn $name(mut n: $t, shift: u32, prefix: &str, upper: bool, f: &mut Formatter<'_>) -> Result {
            let mut buf = [0u8; $bits];
            let mut start = $bits;
            let mask = ((1 as $t) << shift) - 1;
            loop {
                start -= 1;
                let digit = (n & mask) as u8;
                buf[start] = if digit < 10 {
                    b'0' + digit
                } else if upper {
                    b'A' + digit - 10
                } else {
                    b'a' + digit - 10
                };
                n >>= shift;
                if n == 0 {
                    break;
                }
            }
            f.pad_integral(true, prefix, unsafe { str::from_utf8_unchecked(&buf[start..]) })
        }
    };
}

radix_fn! { fmt_radix, u64, 64 }
radix_fn! { fmt_radix_128, u128, 128 }

macro_rules! radix {
    ($radix:ident $wide:ident: $($t:ident $u:ident),*) => {
        $(
        impl Binary for $t {
            fn fmt(&self, f: &mut Formatter<'_>) -> Result { $radix(*self as $u as $wide, 1, "0b", false, f) }
        }
        impl Octal for $t {
            fn fmt(&self, f: &mut Formatter<'_>) -> Result { $radix(*self as $u as $wide, 3, "0o", false, f) }
        }
        impl LowerHex for $t {
            fn fmt(&self, f: &mut Formatter<'_>) -> Result { $radix(*self as $u as $wide, 4, "0x", false, f) }
        }
        impl UpperHex for $t {
            fn fmt(&self, f: &mut Formatter<'_>) -> Result { $radix(*self as $u as $wide, 4, "0x", true, f) }
        }
        impl Debug for $t {
            fn fmt(&self, f: &mut Formatter<'_>) -> Result {
                if f.debug_lower_hex() {
                    LowerHex::fmt(self, f)
                } else if f.debug_upper_hex() {
                    UpperHex::fmt(self, f)
                } else {
                    Display::fmt(self, f)
                }
            }
        }
        )*
    };
}

radix! { fmt_radix u64: i8 u8, i16 u16, i32 u32, i64 u64, isize usize, u8 u8, u16 u16, u32 u32, u64 u64, usize usize }
radix! { fmt_radix_128 u128: i128 u128, u128 u128 }

macro_rules! signed {
    ($decimal:ident $wide:ident $bits:ident: $($t:ident),*) => {
        $(
        impl Display for $t {
            fn fmt(&self, f: &mut Formatter<'_>) -> Result {
                let is_nonnegative = *self >= 0;
                let bits = *self as $wide as $bits;
                $decimal(if is_nonnegative { bits } else { (!bits) + 1 }, is_nonnegative, f)
            }
        }
        )*
    };
}

macro_rules! unsigned {
    ($decimal:ident $wide:ident: $($t:ident),*) => {
        $(
        impl Display for $t {
            fn fmt(&self, f: &mut Formatter<'_>) -> Result { $decimal(*self as $wide, true, f) }
        }
        )*
    };
}

signed! { fmt_decimal i64 u64: i8, i16, i32, i64, isize }
signed! { fmt_decimal_128 i128 u128: i128 }
unsigned! { fmt_decimal u64: u8, u16, u32, u64, usize }
unsigned! { fmt_decimal_128 u128: u128 }
