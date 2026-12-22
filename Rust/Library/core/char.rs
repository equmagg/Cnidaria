pub const MAX: char = '\u{10FFFF}';

pub const fn from_u32(i: u32) -> Option<char> {
    if i > 0x10FFFF || i >= 0xD800 && i <= 0xDFFF { None } else { Some(unsafe { crate::intrinsics::transmute(i) }) }
}

pub const unsafe fn from_u32_unchecked(i: u32) -> char {
    unsafe { crate::intrinsics::transmute(i) }
}

pub const fn from_digit(num: u32, radix: u32) -> Option<char> {
    if radix < 2 || radix > 36 || num >= radix {
        None
    } else if num < 10 {
        Some((b'0' + num as u8) as char)
    } else {
        Some((b'a' + (num - 10) as u8) as char)
    }
}

impl char {
    pub const MAX: char = '\u{10FFFF}';
    pub const REPLACEMENT_CHARACTER: char = '\u{FFFD}';

    pub const fn from_u32(i: u32) -> Option<char> {
        from_u32(i)
    }

    pub const fn from_digit(num: u32, radix: u32) -> Option<char> {
        from_digit(num, radix)
    }

    pub const fn to_digit(self, radix: u32) -> Option<u32> {
        let c = self as u32;
        let digit = if c >= '0' as u32 && c <= '9' as u32 {
            c - '0' as u32
        } else if c >= 'a' as u32 && c <= 'z' as u32 {
            c - 'a' as u32 + 10
        } else if c >= 'A' as u32 && c <= 'Z' as u32 {
            c - 'A' as u32 + 10
        } else {
            return None;
        };
        if digit < radix { Some(digit) } else { None }
    }

    pub const fn is_digit(self, radix: u32) -> bool {
        self.to_digit(radix).is_some()
    }

    pub const fn len_utf8(self) -> usize {
        let c = self as u32;
        if c < 0x80 { 1 } else if c < 0x800 { 2 } else if c < 0x10000 { 3 } else { 4 }
    }

    pub fn encode_utf8(self, dst: &mut [u8]) -> &mut str {
        let code = self as u32;
        let len = self.len_utf8();
        match len {
            1 => dst[0] = code as u8,
            2 => {
                dst[0] = (code >> 6 & 0x1F) as u8 | 0xC0;
                dst[1] = (code & 0x3F) as u8 | 0x80;
            }
            3 => {
                dst[0] = (code >> 12 & 0x0F) as u8 | 0xE0;
                dst[1] = (code >> 6 & 0x3F) as u8 | 0x80;
                dst[2] = (code & 0x3F) as u8 | 0x80;
            }
            _ => {
                dst[0] = (code >> 18 & 0x07) as u8 | 0xF0;
                dst[1] = (code >> 12 & 0x3F) as u8 | 0x80;
                dst[2] = (code >> 6 & 0x3F) as u8 | 0x80;
                dst[3] = (code & 0x3F) as u8 | 0x80;
            }
        }
        unsafe { crate::str::from_utf8_unchecked_mut(&mut dst[..len]) }
    }

    pub const fn len_utf16(self) -> usize {
        if (self as u32) < 0x10000 { 1 } else { 2 }
    }

    pub const fn is_ascii(&self) -> bool {
        (*self as u32) < 0x80
    }

    pub const fn is_ascii_alphabetic(&self) -> bool {
        self.is_ascii_uppercase() || self.is_ascii_lowercase()
    }

    pub const fn is_ascii_uppercase(&self) -> bool {
        *self >= 'A' && *self <= 'Z'
    }

    pub const fn is_ascii_lowercase(&self) -> bool {
        *self >= 'a' && *self <= 'z'
    }

    pub const fn is_ascii_digit(&self) -> bool {
        *self >= '0' && *self <= '9'
    }

    pub const fn is_ascii_alphanumeric(&self) -> bool {
        self.is_ascii_alphabetic() || self.is_ascii_digit()
    }

    pub const fn is_ascii_hexdigit(&self) -> bool {
        self.is_ascii_digit() || *self >= 'a' && *self <= 'f' || *self >= 'A' && *self <= 'F'
    }

    pub const fn is_ascii_whitespace(&self) -> bool {
        matches!(*self, ' ' | '\t' | '\n' | '\x0C' | '\r')
    }

    pub const fn is_ascii_control(&self) -> bool {
        (*self as u32) < 0x20 || *self == '\x7F'
    }

    pub const fn is_ascii_graphic(&self) -> bool {
        *self >= '!' && *self <= '~'
    }

    pub const fn is_ascii_punctuation(&self) -> bool {
        self.is_ascii_graphic() && !self.is_ascii_alphanumeric()
    }

    pub const fn to_ascii_uppercase(&self) -> char {
        if self.is_ascii_lowercase() { ((*self as u8) - 32) as char } else { *self }
    }

    pub const fn to_ascii_lowercase(&self) -> char {
        if self.is_ascii_uppercase() { ((*self as u8) + 32) as char } else { *self }
    }

    pub const fn eq_ignore_ascii_case(&self, other: &char) -> bool {
        self.to_ascii_lowercase() == other.to_ascii_lowercase()
    }

    pub fn make_ascii_uppercase(&mut self) {
        *self = self.to_ascii_uppercase();
    }

    pub fn make_ascii_lowercase(&mut self) {
        *self = self.to_ascii_lowercase();
    }

    pub const fn is_whitespace(self) -> bool {
        matches!(self, ' ' | '\x09'..='\x0D' | '\u{85}' | '\u{A0}' | '\u{1680}' | '\u{2000}'..='\u{200A}' | '\u{2028}' | '\u{2029}' | '\u{202F}' | '\u{205F}' | '\u{3000}')
    }

    pub const fn is_control(self) -> bool {
        (self as u32) < 0x20 || (self as u32) >= 0x7F && (self as u32) < 0xA0
    }

    pub const fn is_alphabetic(self) -> bool {
        self.is_ascii_alphabetic() || (self as u32) > 0x7F && self.is_latin_letter()
    }

    pub const fn is_numeric(self) -> bool {
        self.is_ascii_digit()
    }

    pub const fn is_alphanumeric(self) -> bool {
        self.is_alphabetic() || self.is_numeric()
    }

    pub const fn is_uppercase(self) -> bool {
        self.is_ascii_uppercase() || (self as u32) >= 0xC0 && (self as u32) <= 0xDE && (self as u32) != 0xD7
    }

    pub const fn is_lowercase(self) -> bool {
        self.is_ascii_lowercase() || (self as u32) >= 0xDF && (self as u32) <= 0xFF && (self as u32) != 0xF7
    }

    const fn is_latin_letter(self) -> bool {
        let c = self as u32;
        c == 0xAA || c == 0xB5 || c == 0xBA || c >= 0xC0 && c <= 0x24F && c != 0xD7 && c != 0xF7 || c >= 0x370 && c <= 0x3FF || c >= 0x400 && c <= 0x4FF
    }
}
