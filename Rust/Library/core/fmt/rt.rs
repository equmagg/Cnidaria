use super::{Binary, Debug, Display, Formatter, LowerExp, LowerHex, Octal, Pointer, Result, UpperExp, UpperHex};

pub struct Placeholder {
    pub position: usize,
    pub fill: char,
    pub align: Alignment,
    pub flags: u32,
    pub precision: Count,
    pub width: Count,
}

impl Placeholder {
    pub const fn new(position: usize, fill: char, align: Alignment, flags: u32, precision: Count, width: Count) -> Self {
        Self { position, fill, align, flags, precision, width }
    }
}

pub enum Alignment {
    Left,
    Right,
    Center,
    Unknown,
}

impl Clone for Alignment {
    fn clone(&self) -> Alignment {
        *self
    }
}
impl Copy for Alignment {}

pub enum Count {
    Is(usize),
    Param(usize),
    Implied,
}

struct Opaque;

pub struct Argument<'a> {
    value: &'a Opaque,
    formatter: fn(&Opaque, &mut Formatter<'_>) -> Result,
}

macro_rules! argument_new {
    ($($name:ident $shim:ident $tr:ident),*) => {
        $(
        fn $shim<T: $tr>(value: &Opaque, f: &mut Formatter<'_>) -> Result {
            unsafe { $tr::fmt(&*(value as *const Opaque as *const T), f) }
        }

        impl<'a> Argument<'a> {
            pub fn $name<T: $tr>(x: &'a T) -> Argument<'a> {
                Argument { value: unsafe { &*(x as *const T as *const Opaque) }, formatter: $shim::<T> }
            }
        }
        )*
    };
}

argument_new! {
    new_display display Display, new_debug debug Debug, new_octal octal Octal, new_lower_hex lower_hex LowerHex,
    new_upper_hex upper_hex UpperHex, new_pointer pointer Pointer, new_binary binary Binary,
    new_lower_exp lower_exp LowerExp, new_upper_exp upper_exp UpperExp
}

impl<'a> Argument<'a> {
    pub fn from_usize(x: &'a usize) -> Argument<'a> {
        Argument::new_display(x)
    }

    pub(super) unsafe fn as_usize(&self) -> usize {
        unsafe { *(self.value as *const Opaque as *const usize) }
    }

    pub(super) fn fmt(&self, f: &mut Formatter<'_>) -> Result {
        (self.formatter)(self.value, f)
    }

    pub const fn none() -> [Self; 0] {
        []
    }
}
