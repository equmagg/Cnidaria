use crate::str;

mod builders;
mod float;
mod num;
pub mod rt;

pub use self::builders::{DebugList, DebugMap, DebugSet, DebugStruct, DebugTuple};

pub type Result = crate::result::Result<(), Error>;

pub struct Error;

impl Clone for Error {
    fn clone(&self) -> Error {
        Error
    }
}
impl Copy for Error {}
impl PartialEq for Error {
    fn eq(&self, _other: &Error) -> bool {
        true
    }
}
impl Eq for Error {}
impl Default for Error {
    fn default() -> Error {
        Error
    }
}
impl Debug for Error {
    fn fmt(&self, f: &mut Formatter<'_>) -> Result {
        f.write_str("Error")
    }
}
impl Display for Error {
    fn fmt(&self, f: &mut Formatter<'_>) -> Result {
        f.pad("an error occurred when formatting an argument")
    }
}

pub enum Alignment {
    Left,
    Right,
    Center,
}

impl Clone for Alignment {
    fn clone(&self) -> Alignment {
        *self
    }
}
impl Copy for Alignment {}
impl PartialEq for Alignment {
    fn eq(&self, other: &Alignment) -> bool {
        matches!((self, other), (Alignment::Left, Alignment::Left) | (Alignment::Right, Alignment::Right) | (Alignment::Center, Alignment::Center))
    }
}
impl Eq for Alignment {}
impl Debug for Alignment {
    fn fmt(&self, f: &mut Formatter<'_>) -> Result {
        f.write_str(match self {
            Alignment::Left => "Left",
            Alignment::Right => "Right",
            Alignment::Center => "Center",
        })
    }
}

pub trait Write {
    fn write_str(&mut self, s: &str) -> Result;

    fn write_char(&mut self, c: char) -> Result {
        self.write_str(c.encode_utf8(&mut [0; 4]))
    }

    fn write_fmt(&mut self, args: Arguments<'_>) -> Result {
        let mut this = self;
        write(&mut this, args)
    }
}

impl<W: Write + ?Sized> Write for &mut W {
    fn write_str(&mut self, s: &str) -> Result {
        (**self).write_str(s)
    }

    fn write_char(&mut self, c: char) -> Result {
        (**self).write_char(c)
    }

    fn write_fmt(&mut self, args: Arguments<'_>) -> Result {
        (**self).write_fmt(args)
    }
}

const SIGN_PLUS: u32 = 1 << 0;
const SIGN_MINUS: u32 = 1 << 1;
const ALTERNATE: u32 = 1 << 2;
const SIGN_AWARE_ZERO_PAD: u32 = 1 << 3;
const DEBUG_LOWER_HEX: u32 = 1 << 4;
const DEBUG_UPPER_HEX: u32 = 1 << 5;

struct Options {
    flags: u32,
    fill: char,
    align: rt::Alignment,
    width: Option<usize>,
    precision: Option<usize>,
}

impl Clone for Options {
    fn clone(&self) -> Options {
        *self
    }
}
impl Copy for Options {}

pub struct Formatter<'a> {
    options: Options,
    buf: &'a mut (dyn Write + 'a),
}

pub(crate) struct PostPadding {
    fill: char,
    padding: usize,
}

impl PostPadding {
    pub(crate) fn write(self, f: &mut Formatter<'_>) -> Result {
        let mut i = 0;
        while i < self.padding {
            f.buf.write_char(self.fill)?;
            i += 1;
        }
        Ok(())
    }
}

fn char_count(s: &str) -> usize {
    let bytes = s.as_bytes();
    let mut count = 0;
    let mut i = 0;
    while i < bytes.len() {
        if (bytes[i] & 0xC0) != 0x80 {
            count += 1;
        }
        i += 1;
    }
    count
}

fn char_prefix(s: &str, chars: usize) -> &str {
    let bytes = s.as_bytes();
    let mut count = 0;
    let mut i = 0;
    while i < bytes.len() {
        if (bytes[i] & 0xC0) != 0x80 {
            if count == chars {
                return &s[..i];
            }
            count += 1;
        }
        i += 1;
    }
    s
}

impl<'a> Formatter<'a> {
    pub(crate) fn new(buf: &'a mut (dyn Write + 'a)) -> Formatter<'a> {
        Formatter { options: Options { flags: 0, fill: ' ', align: rt::Alignment::Unknown, width: None, precision: None }, buf }
    }

    fn padding(&mut self, padding: usize, default: rt::Alignment) -> crate::result::Result<PostPadding, Error> {
        let align = match self.options.align {
            rt::Alignment::Unknown => default,
            other => other,
        };
        let (pre, post) = match align {
            rt::Alignment::Left => (0, padding),
            rt::Alignment::Center => (padding / 2, (padding + 1) / 2),
            _ => (padding, 0),
        };
        let mut i = 0;
        while i < pre {
            self.buf.write_char(self.options.fill)?;
            i += 1;
        }
        Ok(PostPadding { fill: self.options.fill, padding: post })
    }

    pub fn pad_integral(&mut self, is_nonnegative: bool, prefix: &str, buf: &str) -> Result {
        let mut width = buf.len();
        let mut sign = "";
        if !is_nonnegative {
            sign = "-";
            width += 1;
        } else if self.sign_plus() {
            sign = "+";
            width += 1;
        }
        let prefix = if self.alternate() {
            width += char_count(prefix);
            prefix
        } else {
            ""
        };
        let min = match self.options.width {
            Some(min) if width < min => min,
            _ => {
                self.buf.write_str(sign)?;
                self.buf.write_str(prefix)?;
                return self.buf.write_str(buf);
            }
        };
        if self.sign_aware_zero_pad() {
            let old = self.options;
            self.options.fill = '0';
            self.options.align = rt::Alignment::Right;
            self.buf.write_str(sign)?;
            self.buf.write_str(prefix)?;
            let post = self.padding(min - width, rt::Alignment::Right)?;
            self.buf.write_str(buf)?;
            post.write(self)?;
            self.options = old;
            Ok(())
        } else {
            let post = self.padding(min - width, rt::Alignment::Right)?;
            self.buf.write_str(sign)?;
            self.buf.write_str(prefix)?;
            self.buf.write_str(buf)?;
            post.write(self)
        }
    }

    pub fn pad(&mut self, s: &str) -> Result {
        if self.options.width.is_none() && self.options.precision.is_none() {
            return self.buf.write_str(s);
        }
        let s = match self.options.precision {
            Some(max) => char_prefix(s, max),
            None => s,
        };
        match self.options.width {
            Some(width) => {
                let count = char_count(s);
                if count >= width {
                    self.buf.write_str(s)
                } else {
                    let post = self.padding(width - count, rt::Alignment::Left)?;
                    self.buf.write_str(s)?;
                    post.write(self)
                }
            }
            None => self.buf.write_str(s),
        }
    }

    fn pad_formatted_parts(&mut self, formatted: &float::Formatted<'_>) -> Result {
        let mut width = match self.options.width {
            Some(width) => width,
            None => return formatted.write(self),
        };
        let mut sign = formatted.sign;
        let old = self.options;
        if self.sign_aware_zero_pad() {
            self.buf.write_str(sign)?;
            width = if width > sign.len() { width - sign.len() } else { 0 };
            sign = "";
            self.options.fill = '0';
            self.options.align = rt::Alignment::Right;
        }
        let unsigned = float::Formatted { sign, parts: formatted.parts };
        let len = unsigned.len();
        let result = if width <= len {
            unsigned.write(self)
        } else {
            match self.padding(width - len, rt::Alignment::Right) {
                Ok(post) => match unsigned.write(self) {
                    Ok(()) => post.write(self),
                    Err(error) => Err(error),
                },
                Err(error) => Err(error),
            }
        };
        self.options = old;
        result
    }

    pub fn write_str(&mut self, data: &str) -> Result {
        self.buf.write_str(data)
    }

    pub fn write_fmt(&mut self, fmt: Arguments<'_>) -> Result {
        match fmt.as_str() {
            Some(s) => self.buf.write_str(s),
            None => write(self.buf, fmt),
        }
    }

    pub fn fill(&self) -> char {
        self.options.fill
    }

    pub fn align(&self) -> Option<Alignment> {
        match self.options.align {
            rt::Alignment::Left => Some(Alignment::Left),
            rt::Alignment::Right => Some(Alignment::Right),
            rt::Alignment::Center => Some(Alignment::Center),
            rt::Alignment::Unknown => None,
        }
    }

    pub fn width(&self) -> Option<usize> {
        self.options.width
    }

    pub fn precision(&self) -> Option<usize> {
        self.options.precision
    }

    pub fn sign_plus(&self) -> bool {
        self.options.flags & SIGN_PLUS != 0
    }

    pub fn sign_minus(&self) -> bool {
        self.options.flags & SIGN_MINUS != 0
    }

    pub fn alternate(&self) -> bool {
        self.options.flags & ALTERNATE != 0
    }

    pub fn sign_aware_zero_pad(&self) -> bool {
        self.options.flags & SIGN_AWARE_ZERO_PAD != 0
    }

    fn debug_lower_hex(&self) -> bool {
        self.options.flags & DEBUG_LOWER_HEX != 0
    }

    fn debug_upper_hex(&self) -> bool {
        self.options.flags & DEBUG_UPPER_HEX != 0
    }

    pub fn debug_struct<'b>(&'b mut self, name: &str) -> DebugStruct<'b, 'a> {
        builders::debug_struct_new(self, name)
    }

    pub fn debug_tuple<'b>(&'b mut self, name: &str) -> DebugTuple<'b, 'a> {
        builders::debug_tuple_new(self, name)
    }

    pub fn debug_list<'b>(&'b mut self) -> DebugList<'b, 'a> {
        builders::debug_list_new(self)
    }

    pub fn debug_set<'b>(&'b mut self) -> DebugSet<'b, 'a> {
        builders::debug_set_new(self)
    }

    pub fn debug_map<'b>(&'b mut self) -> DebugMap<'b, 'a> {
        builders::debug_map_new(self)
    }
}

impl Write for Formatter<'_> {
    fn write_str(&mut self, s: &str) -> Result {
        self.buf.write_str(s)
    }

    fn write_char(&mut self, c: char) -> Result {
        self.buf.write_char(c)
    }

    fn write_fmt(&mut self, args: Arguments<'_>) -> Result {
        match args.as_str() {
            Some(s) => self.buf.write_str(s),
            None => write(self.buf, args),
        }
    }
}

pub struct Arguments<'a> {
    pieces: &'a [&'static str],
    fmt: Option<&'a [rt::Placeholder]>,
    args: &'a [rt::Argument<'a>],
}

impl Clone for Arguments<'_> {
    fn clone(&self) -> Self {
        *self
    }
}
impl Copy for Arguments<'_> {}

impl<'a> Arguments<'a> {
    #[doc(hidden)]
    pub const fn new_const(pieces: &'a [&'static str]) -> Self {
        Arguments { pieces, fmt: None, args: &[] }
    }

    #[doc(hidden)]
    pub fn new_v1(pieces: &'a [&'static str], args: &'a [rt::Argument<'a>]) -> Arguments<'a> {
        Arguments { pieces, fmt: None, args }
    }

    #[doc(hidden)]
    pub fn new_v1_formatted(pieces: &'a [&'static str], args: &'a [rt::Argument<'a>], placeholders: &'a [rt::Placeholder]) -> Arguments<'a> {
        Arguments { pieces, fmt: Some(placeholders), args }
    }

    pub fn as_str(&self) -> Option<&'static str> {
        match (self.pieces, self.args) {
            ([], []) => Some(""),
            ([piece], []) => Some(*piece),
            _ => None,
        }
    }
}

impl Debug for Arguments<'_> {
    fn fmt(&self, f: &mut Formatter<'_>) -> Result {
        Display::fmt(self, f)
    }
}

impl Display for Arguments<'_> {
    fn fmt(&self, f: &mut Formatter<'_>) -> Result {
        write(f.buf, *self)
    }
}

pub trait Debug {
    fn fmt(&self, f: &mut Formatter<'_>) -> Result;
}

pub trait Display {
    fn fmt(&self, f: &mut Formatter<'_>) -> Result;
}

pub trait Octal {
    fn fmt(&self, f: &mut Formatter<'_>) -> Result;
}

pub trait Binary {
    fn fmt(&self, f: &mut Formatter<'_>) -> Result;
}

pub trait LowerHex {
    fn fmt(&self, f: &mut Formatter<'_>) -> Result;
}

pub trait UpperHex {
    fn fmt(&self, f: &mut Formatter<'_>) -> Result;
}

pub trait Pointer {
    fn fmt(&self, f: &mut Formatter<'_>) -> Result;
}

pub trait LowerExp {
    fn fmt(&self, f: &mut Formatter<'_>) -> Result;
}

pub trait UpperExp {
    fn fmt(&self, f: &mut Formatter<'_>) -> Result;
}

fn count(args: &[rt::Argument<'_>], count: &rt::Count) -> Option<usize> {
    match *count {
        rt::Count::Is(n) => Some(n),
        rt::Count::Implied => None,
        rt::Count::Param(i) => Some(unsafe { args[i].as_usize() }),
    }
}

pub fn write(output: &mut dyn Write, args: Arguments<'_>) -> Result {
    let mut fmt = Formatter::new(output);
    let mut index = 0;
    match args.fmt {
        None => {
            while index < args.args.len() {
                let piece = args.pieces[index];
                if !piece.is_empty() {
                    fmt.buf.write_str(piece)?;
                }
                args.args[index].fmt(&mut fmt)?;
                index += 1;
            }
        }
        Some(placeholders) => {
            while index < placeholders.len() {
                let piece = args.pieces[index];
                if !piece.is_empty() {
                    fmt.buf.write_str(piece)?;
                }
                let placeholder = &placeholders[index];
                fmt.options.fill = placeholder.fill;
                fmt.options.align = placeholder.align;
                fmt.options.flags = placeholder.flags;
                fmt.options.width = count(args.args, &placeholder.width);
                fmt.options.precision = count(args.args, &placeholder.precision);
                args.args[placeholder.position].fmt(&mut fmt)?;
                index += 1;
            }
        }
    }
    if index < args.pieces.len() {
        fmt.buf.write_str(args.pieces[index])?;
    }
    Ok(())
}

macro_rules! fmt_ref {
    ($($tr:ident),*) => {
        $(
        impl<T: ?Sized + $tr> $tr for &T {
            fn fmt(&self, f: &mut Formatter<'_>) -> Result { $tr::fmt(&**self, f) }
        }
        impl<T: ?Sized + $tr> $tr for &mut T {
            fn fmt(&self, f: &mut Formatter<'_>) -> Result { $tr::fmt(&**self, f) }
        }
        )*
    }
}

fmt_ref! { Debug, Display, Octal, Binary, LowerHex, UpperHex, LowerExp, UpperExp }

impl Debug for bool {
    fn fmt(&self, f: &mut Formatter<'_>) -> Result {
        Display::fmt(self, f)
    }
}

impl Display for bool {
    fn fmt(&self, f: &mut Formatter<'_>) -> Result {
        f.pad(if *self { "true" } else { "false" })
    }
}

fn write_escaped(f: &mut Formatter<'_>, c: char, single_quote: bool, double_quote: bool) -> Result {
    match c {
        '\0' => f.buf.write_str("\\0"),
        '\t' => f.buf.write_str("\\t"),
        '\r' => f.buf.write_str("\\r"),
        '\n' => f.buf.write_str("\\n"),
        '\\' => f.buf.write_str("\\\\"),
        '"' if double_quote => f.buf.write_str("\\\""),
        '\'' if single_quote => f.buf.write_str("\\'"),
        _ => {
            let code = c as u32;
            if (code >= 0x20 && code < 0x7f) || code >= 0xa0 {
                return f.buf.write_char(c);
            }
            let mut digits = [0u8; 8];
            let mut start = 8;
            let mut value = code;
            loop {
                start -= 1;
                let digit = (value & 0xF) as u8;
                digits[start] = if digit < 10 { b'0' + digit } else { b'a' + digit - 10 };
                value >>= 4;
                if value == 0 {
                    break;
                }
            }
            f.buf.write_str("\\u{")?;
            f.buf.write_str(unsafe { str::from_utf8_unchecked(&digits[start..]) })?;
            f.buf.write_str("}")
        }
    }
}

impl Debug for str {
    fn fmt(&self, f: &mut Formatter<'_>) -> Result {
        f.buf.write_char('"')?;
        for c in self.chars() {
            write_escaped(f, c, false, true)?;
        }
        f.buf.write_char('"')
    }
}

impl Display for str {
    fn fmt(&self, f: &mut Formatter<'_>) -> Result {
        f.pad(self)
    }
}

impl Debug for char {
    fn fmt(&self, f: &mut Formatter<'_>) -> Result {
        f.buf.write_char('\'')?;
        write_escaped(f, *self, true, false)?;
        f.buf.write_char('\'')
    }
}

impl Display for char {
    fn fmt(&self, f: &mut Formatter<'_>) -> Result {
        if f.options.width.is_none() && f.options.precision.is_none() {
            f.buf.write_char(*self)
        } else {
            f.pad(self.encode_utf8(&mut [0; 4]))
        }
    }
}

impl Debug for ! {
    fn fmt(&self, _: &mut Formatter<'_>) -> Result {
        *self
    }
}

impl Display for ! {
    fn fmt(&self, _: &mut Formatter<'_>) -> Result {
        *self
    }
}

impl Debug for () {
    fn fmt(&self, f: &mut Formatter<'_>) -> Result {
        f.pad("()")
    }
}

impl<T: Debug> Debug for [T] {
    fn fmt(&self, f: &mut Formatter<'_>) -> Result {
        let mut list = f.debug_list();
        let mut i = 0;
        while i < self.len() {
            list.entry(&self[i]);
            i += 1;
        }
        list.finish()
    }
}

macro_rules! tuple_debug {
    ($($name:ident $value:ident)+) => {
        impl<$($name: Debug),+> Debug for ($($name,)+) {
            fn fmt(&self, f: &mut Formatter<'_>) -> Result {
                let ($(ref $value,)+) = *self;
                let mut builder = f.debug_tuple("");
                $(builder.field($value);)+
                builder.finish()
            }
        }
    }
}

tuple_debug! { A a }
tuple_debug! { A a B b }
tuple_debug! { A a B b C c }
tuple_debug! { A a B b C c D d }
tuple_debug! { A a B b C c D d E e }
tuple_debug! { A a B b C c D d E e F f }
tuple_debug! { A a B b C c D d E e F f G g }
tuple_debug! { A a B b C c D d E e F f G g H h }

macro_rules! function_debug {
    (@ $type:ty; $($name:ident)*) => {
        impl<R, $($name),*> Debug for $type {
            fn fmt(&self, f: &mut Formatter<'_>) -> Result {
                pointer_fmt_inner(*self as usize, f)
            }
        }
    };
    ($($name:ident)*) => {
        function_debug! { @ fn($($name),*) -> R; $($name)* }
        function_debug! { @ unsafe fn($($name),*) -> R; $($name)* }
        function_debug! { @ extern "C" fn($($name),*) -> R; $($name)* }
        function_debug! { @ unsafe extern "C" fn($($name),*) -> R; $($name)* }
    };
}

function_debug! {}
function_debug! { A }
function_debug! { A B }
function_debug! { A B C }
function_debug! { A B C D }
function_debug! { A B C D E }
function_debug! { A B C D E F }
function_debug! { A B C D E F G }
function_debug! { A B C D E F G H }

fn pointer_fmt_inner(address: usize, f: &mut Formatter<'_>) -> Result {
    let old = f.options;
    if f.alternate() {
        f.options.flags |= SIGN_AWARE_ZERO_PAD;
        if f.options.width.is_none() {
            f.options.width = Some(crate::mem::size_of::<usize>() * 2 + 2);
        }
    }
    f.options.flags |= ALTERNATE;
    let result = LowerHex::fmt(&address, f);
    f.options = old;
    result
}

impl<T: ?Sized> Pointer for *const T {
    fn fmt(&self, f: &mut Formatter<'_>) -> Result {
        pointer_fmt_inner(*self as *const () as usize, f)
    }
}

impl<T: ?Sized> Pointer for *mut T {
    fn fmt(&self, f: &mut Formatter<'_>) -> Result {
        pointer_fmt_inner(*self as *const () as usize, f)
    }
}

impl<T: ?Sized> Pointer for &T {
    fn fmt(&self, f: &mut Formatter<'_>) -> Result {
        pointer_fmt_inner(*self as *const T as *const () as usize, f)
    }
}

impl<T: ?Sized> Pointer for &mut T {
    fn fmt(&self, f: &mut Formatter<'_>) -> Result {
        pointer_fmt_inner(&**self as *const T as *const () as usize, f)
    }
}

impl<T: ?Sized> Debug for *const T {
    fn fmt(&self, f: &mut Formatter<'_>) -> Result {
        Pointer::fmt(self, f)
    }
}

impl<T: ?Sized> Debug for *mut T {
    fn fmt(&self, f: &mut Formatter<'_>) -> Result {
        Pointer::fmt(self, f)
    }
}
