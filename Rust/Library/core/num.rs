pub enum IntErrorKind {
    Empty,
    InvalidDigit,
    PosOverflow,
    NegOverflow,
    Zero,
}

pub struct ParseIntError {
    kind: IntErrorKind,
}

impl crate::fmt::Debug for IntErrorKind {
    fn fmt(&self, f: &mut crate::fmt::Formatter<'_>) -> crate::fmt::Result {
        f.write_str(match self {
            IntErrorKind::Empty => "Empty",
            IntErrorKind::InvalidDigit => "InvalidDigit",
            IntErrorKind::PosOverflow => "PosOverflow",
            IntErrorKind::NegOverflow => "NegOverflow",
            IntErrorKind::Zero => "Zero",
        })
    }
}

impl crate::fmt::Debug for ParseIntError {
    fn fmt(&self, f: &mut crate::fmt::Formatter<'_>) -> crate::fmt::Result {
        f.debug_struct("ParseIntError").field("kind", &self.kind).finish()
    }
}

impl crate::fmt::Display for ParseIntError {
    fn fmt(&self, f: &mut crate::fmt::Formatter<'_>) -> crate::fmt::Result {
        f.pad(match self.kind {
            IntErrorKind::Empty => "cannot parse integer from empty string",
            IntErrorKind::InvalidDigit => "invalid digit found in string",
            IntErrorKind::PosOverflow => "number too large to fit in target type",
            IntErrorKind::NegOverflow => "number too small to fit in target type",
            IntErrorKind::Zero => "number would be zero for non-zero type",
        })
    }
}

impl Clone for IntErrorKind {
    fn clone(&self) -> IntErrorKind {
        match self {
            IntErrorKind::Empty => IntErrorKind::Empty,
            IntErrorKind::InvalidDigit => IntErrorKind::InvalidDigit,
            IntErrorKind::PosOverflow => IntErrorKind::PosOverflow,
            IntErrorKind::NegOverflow => IntErrorKind::NegOverflow,
            IntErrorKind::Zero => IntErrorKind::Zero,
        }
    }
}

impl PartialEq for IntErrorKind {
    fn eq(&self, other: &IntErrorKind) -> bool {
        matches!(
            (self, other),
            (IntErrorKind::Empty, IntErrorKind::Empty)
                | (IntErrorKind::InvalidDigit, IntErrorKind::InvalidDigit)
                | (IntErrorKind::PosOverflow, IntErrorKind::PosOverflow)
                | (IntErrorKind::NegOverflow, IntErrorKind::NegOverflow)
                | (IntErrorKind::Zero, IntErrorKind::Zero)
        )
    }
}

impl Eq for IntErrorKind {}

impl Clone for ParseIntError {
    fn clone(&self) -> ParseIntError {
        ParseIntError { kind: self.kind.clone() }
    }
}

impl PartialEq for ParseIntError {
    fn eq(&self, other: &ParseIntError) -> bool {
        self.kind == other.kind
    }
}

impl Eq for ParseIntError {}

impl ParseIntError {
    pub fn kind(&self) -> &IntErrorKind {
        &self.kind
    }
}

macro_rules! uint_impl {
    ($($t:ty, $u:ty, $n:expr, $bits:expr;)*) => {
        $(
            impl $t {
                pub const MIN: $t = 0;
                pub const MAX: $t = !0;
                pub const BITS: u32 = $bits;

                pub const fn count_ones(self) -> u32 {
                    let mut v = self as $u;
                    let mut n = 0;
                    while v != 0 {
                        n += (v & 1) as u32;
                        v >>= 1;
                    }
                    n
                }

                pub const fn count_zeros(self) -> u32 {
                    Self::BITS - self.count_ones()
                }

                pub const fn leading_zeros(self) -> u32 {
                    let v = self as $u;
                    let mut n = 0;
                    while n < Self::BITS && (v >> (Self::BITS - 1 - n)) & 1 == 0 {
                        n += 1;
                    }
                    n
                }

                pub const fn trailing_zeros(self) -> u32 {
                    let v = self as $u;
                    let mut n = 0;
                    while n < Self::BITS && (v >> n) & 1 == 0 {
                        n += 1;
                    }
                    n
                }

                pub const fn leading_ones(self) -> u32 {
                    (!self).leading_zeros()
                }

                pub const fn trailing_ones(self) -> u32 {
                    (!self).trailing_zeros()
                }

                pub const fn rotate_left(self, n: u32) -> $t {
                    let n = n % Self::BITS;
                    if n == 0 { self } else { ((self as $u) << n | (self as $u) >> (Self::BITS - n)) as $t }
                }

                pub const fn rotate_right(self, n: u32) -> $t {
                    self.rotate_left(Self::BITS - n % Self::BITS)
                }

                pub const fn swap_bytes(self) -> $t {
                    let mut bytes = self.to_le_bytes();
                    bytes.reverse();
                    Self::from_le_bytes(bytes)
                }

                pub const fn reverse_bits(self) -> $t {
                    let mut v = self as $u;
                    let mut r: $u = 0;
                    let mut i = 0;
                    while i < Self::BITS {
                        r = r << 1 | v & 1;
                        v >>= 1;
                        i += 1;
                    }
                    r as $t
                }

                pub const fn to_be(self) -> $t {
                    self.swap_bytes()
                }

                pub const fn to_le(self) -> $t {
                    self
                }

                pub const fn from_be(x: $t) -> $t {
                    x.swap_bytes()
                }

                pub const fn from_le(x: $t) -> $t {
                    x
                }

                pub const fn to_le_bytes(self) -> [u8; $n] {
                    unsafe { crate::intrinsics::transmute(self) }
                }

                pub const fn to_be_bytes(self) -> [u8; $n] {
                    self.swap_bytes().to_le_bytes()
                }

                pub const fn to_ne_bytes(self) -> [u8; $n] {
                    self.to_le_bytes()
                }

                pub const fn from_le_bytes(bytes: [u8; $n]) -> $t {
                    unsafe { crate::intrinsics::transmute(bytes) }
                }

                pub const fn from_be_bytes(bytes: [u8; $n]) -> $t {
                    Self::from_le_bytes(bytes).swap_bytes()
                }

                pub const fn from_ne_bytes(bytes: [u8; $n]) -> $t {
                    Self::from_le_bytes(bytes)
                }

                pub const fn wrapping_add(self, rhs: $t) -> $t {
                    self + rhs
                }

                pub const fn wrapping_sub(self, rhs: $t) -> $t {
                    self - rhs
                }

                pub const fn wrapping_mul(self, rhs: $t) -> $t {
                    self * rhs
                }

                pub const fn wrapping_neg(self) -> $t {
                    (0 as $t) - self
                }

                pub const fn wrapping_shl(self, rhs: u32) -> $t {
                    self << rhs
                }

                pub const fn wrapping_shr(self, rhs: u32) -> $t {
                    self >> rhs
                }

                pub const fn wrapping_pow(self, exp: u32) -> $t {
                    let mut base = self;
                    let mut exp = exp;
                    let mut acc: $t = 1;
                    while exp > 0 {
                        if exp & 1 == 1 {
                            acc = acc * base;
                        }
                        exp >>= 1;
                        base = base * base;
                    }
                    acc
                }

                pub const fn pow(self, exp: u32) -> $t {
                    self.wrapping_pow(exp)
                }

                pub const fn overflowing_add(self, rhs: $t) -> ($t, bool) {
                    crate::intrinsics::add_with_overflow(self, rhs)
                }

                pub const fn overflowing_sub(self, rhs: $t) -> ($t, bool) {
                    crate::intrinsics::sub_with_overflow(self, rhs)
                }

                pub const fn overflowing_mul(self, rhs: $t) -> ($t, bool) {
                    crate::intrinsics::mul_with_overflow(self, rhs)
                }

                pub const fn checked_add(self, rhs: $t) -> Option<$t> {
                    match self.overflowing_add(rhs) {
                        (v, false) => Some(v),
                        _ => None,
                    }
                }

                pub const fn checked_sub(self, rhs: $t) -> Option<$t> {
                    match self.overflowing_sub(rhs) {
                        (v, false) => Some(v),
                        _ => None,
                    }
                }

                pub const fn checked_mul(self, rhs: $t) -> Option<$t> {
                    match self.overflowing_mul(rhs) {
                        (v, false) => Some(v),
                        _ => None,
                    }
                }

                pub const fn checked_div(self, rhs: $t) -> Option<$t> {
                    if rhs == 0 || self == Self::MIN && rhs == (0 as $t).wrapping_sub(1) && Self::MIN != 0 { None } else { Some(self / rhs) }
                }

                pub const fn checked_rem(self, rhs: $t) -> Option<$t> {
                    if rhs == 0 || self == Self::MIN && rhs == (0 as $t).wrapping_sub(1) && Self::MIN != 0 { None } else { Some(self % rhs) }
                }

                pub const fn checked_pow(self, exp: u32) -> Option<$t> {
                    let mut acc: $t = 1;
                    let mut i = 0;
                    while i < exp {
                        acc = match acc.checked_mul(self) {
                            Some(v) => v,
                            None => return None,
                        };
                        i += 1;
                    }
                    Some(acc)
                }

                pub const fn checked_shl(self, rhs: u32) -> Option<$t> {
                    if rhs < Self::BITS { Some(self << rhs) } else { None }
                }

                pub const fn checked_shr(self, rhs: u32) -> Option<$t> {
                    if rhs < Self::BITS { Some(self >> rhs) } else { None }
                }

                pub const fn saturating_pow(self, exp: u32) -> $t {
                    match self.checked_pow(exp) {
                        Some(v) => v,
                        None => if self < (0 as $t) && exp % 2 == 1 { Self::MIN } else { Self::MAX },
                    }
                }

                pub const fn is_power_of_two(self) -> bool {
                    self > (0 as $t) && self & (self - 1) == 0
                }

                pub const fn ilog2(self) -> u32 {
                    Self::BITS - 1 - self.leading_zeros()
                }

                pub const fn ilog10(self) -> u32 {
                    let mut v = self;
                    let mut n = 0;
                    while v >= 10 {
                        v /= 10;
                        n += 1;
                    }
                    n
                }

                pub const fn ilog(self, base: $t) -> u32 {
                    let mut v = self;
                    let mut n = 0;
                    while v >= base {
                        v /= base;
                        n += 1;
                    }
                    n
                }

                pub fn from_str_radix(src: &str, radix: u32) -> Result<$t, ParseIntError> {
                    let bytes = src.as_bytes();
                    if bytes.is_empty() {
                        return Err(ParseIntError { kind: IntErrorKind::Empty });
                    }
                    let negative = bytes[0] == b'-' && Self::MIN != 0;
                    let mut i = if bytes[0] == b'+' || negative { 1 } else { 0 };
                    if i == bytes.len() {
                        return Err(ParseIntError { kind: IntErrorKind::InvalidDigit });
                    }
                    let mut acc: $t = 0;
                    while i < bytes.len() {
                        let digit = match (bytes[i] as char).to_digit(radix) {
                            Some(d) => d as $t,
                            None => return Err(ParseIntError { kind: IntErrorKind::InvalidDigit }),
                        };
                        let scaled = match acc.checked_mul(radix as $t) {
                            Some(v) => v,
                            None => return Err(ParseIntError { kind: if negative { IntErrorKind::NegOverflow } else { IntErrorKind::PosOverflow } }),
                        };
                        acc = match if negative { scaled.checked_sub(digit) } else { scaled.checked_add(digit) } {
                            Some(v) => v,
                            None => return Err(ParseIntError { kind: if negative { IntErrorKind::NegOverflow } else { IntErrorKind::PosOverflow } }),
                        };
                        i += 1;
                    }
                    Ok(acc)
                }

                pub const fn saturating_add(self, rhs: $t) -> $t {
                    match self.checked_add(rhs) {
                        Some(v) => v,
                        None => Self::MAX,
                    }
                }

                pub const fn saturating_sub(self, rhs: $t) -> $t {
                    if self < rhs { 0 } else { self - rhs }
                }

                pub const fn saturating_mul(self, rhs: $t) -> $t {
                    match self.checked_mul(rhs) {
                        Some(v) => v,
                        None => Self::MAX,
                    }
                }

                pub const fn checked_neg(self) -> Option<$t> {
                    if self == 0 { Some(0) } else { None }
                }

                pub const fn abs_diff(self, other: $t) -> $t {
                    if self < other { other - self } else { self - other }
                }

                #[track_caller]
                pub const fn div_euclid(self, rhs: $t) -> $t {
                    self / rhs
                }

                #[track_caller]
                pub const fn rem_euclid(self, rhs: $t) -> $t {
                    self % rhs
                }

                #[track_caller]
                pub const fn div_ceil(self, rhs: $t) -> $t {
                    let q = self / rhs;
                    if self % rhs != 0 { q + 1 } else { q }
                }

                pub const fn next_power_of_two(self) -> $t {
                    let mut p: $t = 1;
                    while p < self {
                        p <<= 1;
                    }
                    p
                }

                pub const fn isqrt(self) -> $t {
                    let mut lo: $t = 0;
                    let mut hi: $t = if self < 2 { self } else { self / 2 + 1 };
                    while lo < hi {
                        let mid = hi - (hi - lo) / 2;
                        if mid <= self / mid { lo = mid } else { hi = mid - 1 }
                    }
                    lo
                }            }

            impl crate::str::FromStr for $t {
                type Err = ParseIntError;
                fn from_str(src: &str) -> Result<$t, ParseIntError> {
                    <$t>::from_str_radix(src, 10)
                }
            }
        )*
    };
}

macro_rules! int_impl {
    ($($t:ty, $u:ty, $n:expr, $bits:expr;)*) => {
        $(
            impl $t {
                pub const MIN: $t = !<$t>::MAX;
                pub const MAX: $t = (<$u>::MAX >> 1) as $t;
                pub const BITS: u32 = $bits;

                pub const fn count_ones(self) -> u32 {
                    let mut v = self as $u;
                    let mut n = 0;
                    while v != 0 {
                        n += (v & 1) as u32;
                        v >>= 1;
                    }
                    n
                }

                pub const fn count_zeros(self) -> u32 {
                    Self::BITS - self.count_ones()
                }

                pub const fn leading_zeros(self) -> u32 {
                    let v = self as $u;
                    let mut n = 0;
                    while n < Self::BITS && (v >> (Self::BITS - 1 - n)) & 1 == 0 {
                        n += 1;
                    }
                    n
                }

                pub const fn trailing_zeros(self) -> u32 {
                    let v = self as $u;
                    let mut n = 0;
                    while n < Self::BITS && (v >> n) & 1 == 0 {
                        n += 1;
                    }
                    n
                }

                pub const fn leading_ones(self) -> u32 {
                    (!self).leading_zeros()
                }

                pub const fn trailing_ones(self) -> u32 {
                    (!self).trailing_zeros()
                }

                pub const fn rotate_left(self, n: u32) -> $t {
                    let n = n % Self::BITS;
                    if n == 0 { self } else { ((self as $u) << n | (self as $u) >> (Self::BITS - n)) as $t }
                }

                pub const fn rotate_right(self, n: u32) -> $t {
                    self.rotate_left(Self::BITS - n % Self::BITS)
                }

                pub const fn swap_bytes(self) -> $t {
                    let mut bytes = self.to_le_bytes();
                    bytes.reverse();
                    Self::from_le_bytes(bytes)
                }

                pub const fn reverse_bits(self) -> $t {
                    let mut v = self as $u;
                    let mut r: $u = 0;
                    let mut i = 0;
                    while i < Self::BITS {
                        r = r << 1 | v & 1;
                        v >>= 1;
                        i += 1;
                    }
                    r as $t
                }

                pub const fn to_be(self) -> $t {
                    self.swap_bytes()
                }

                pub const fn to_le(self) -> $t {
                    self
                }

                pub const fn from_be(x: $t) -> $t {
                    x.swap_bytes()
                }

                pub const fn from_le(x: $t) -> $t {
                    x
                }

                pub const fn to_le_bytes(self) -> [u8; $n] {
                    unsafe { crate::intrinsics::transmute(self) }
                }

                pub const fn to_be_bytes(self) -> [u8; $n] {
                    self.swap_bytes().to_le_bytes()
                }

                pub const fn to_ne_bytes(self) -> [u8; $n] {
                    self.to_le_bytes()
                }

                pub const fn from_le_bytes(bytes: [u8; $n]) -> $t {
                    unsafe { crate::intrinsics::transmute(bytes) }
                }

                pub const fn from_be_bytes(bytes: [u8; $n]) -> $t {
                    Self::from_le_bytes(bytes).swap_bytes()
                }

                pub const fn from_ne_bytes(bytes: [u8; $n]) -> $t {
                    Self::from_le_bytes(bytes)
                }

                pub const fn wrapping_add(self, rhs: $t) -> $t {
                    self + rhs
                }

                pub const fn wrapping_sub(self, rhs: $t) -> $t {
                    self - rhs
                }

                pub const fn wrapping_mul(self, rhs: $t) -> $t {
                    self * rhs
                }

                pub const fn wrapping_neg(self) -> $t {
                    (0 as $t) - self
                }

                pub const fn wrapping_shl(self, rhs: u32) -> $t {
                    self << rhs
                }

                pub const fn wrapping_shr(self, rhs: u32) -> $t {
                    self >> rhs
                }

                pub const fn wrapping_pow(self, exp: u32) -> $t {
                    let mut base = self;
                    let mut exp = exp;
                    let mut acc: $t = 1;
                    while exp > 0 {
                        if exp & 1 == 1 {
                            acc = acc * base;
                        }
                        exp >>= 1;
                        base = base * base;
                    }
                    acc
                }

                pub const fn pow(self, exp: u32) -> $t {
                    self.wrapping_pow(exp)
                }

                pub const fn overflowing_add(self, rhs: $t) -> ($t, bool) {
                    crate::intrinsics::add_with_overflow(self, rhs)
                }

                pub const fn overflowing_sub(self, rhs: $t) -> ($t, bool) {
                    crate::intrinsics::sub_with_overflow(self, rhs)
                }

                pub const fn overflowing_mul(self, rhs: $t) -> ($t, bool) {
                    crate::intrinsics::mul_with_overflow(self, rhs)
                }

                pub const fn checked_add(self, rhs: $t) -> Option<$t> {
                    match self.overflowing_add(rhs) {
                        (v, false) => Some(v),
                        _ => None,
                    }
                }

                pub const fn checked_sub(self, rhs: $t) -> Option<$t> {
                    match self.overflowing_sub(rhs) {
                        (v, false) => Some(v),
                        _ => None,
                    }
                }

                pub const fn checked_mul(self, rhs: $t) -> Option<$t> {
                    match self.overflowing_mul(rhs) {
                        (v, false) => Some(v),
                        _ => None,
                    }
                }

                pub const fn checked_div(self, rhs: $t) -> Option<$t> {
                    if rhs == 0 || self == Self::MIN && rhs == (0 as $t).wrapping_sub(1) && Self::MIN != 0 { None } else { Some(self / rhs) }
                }

                pub const fn checked_rem(self, rhs: $t) -> Option<$t> {
                    if rhs == 0 || self == Self::MIN && rhs == (0 as $t).wrapping_sub(1) && Self::MIN != 0 { None } else { Some(self % rhs) }
                }

                pub const fn checked_pow(self, exp: u32) -> Option<$t> {
                    let mut acc: $t = 1;
                    let mut i = 0;
                    while i < exp {
                        acc = match acc.checked_mul(self) {
                            Some(v) => v,
                            None => return None,
                        };
                        i += 1;
                    }
                    Some(acc)
                }

                pub const fn checked_shl(self, rhs: u32) -> Option<$t> {
                    if rhs < Self::BITS { Some(self << rhs) } else { None }
                }

                pub const fn checked_shr(self, rhs: u32) -> Option<$t> {
                    if rhs < Self::BITS { Some(self >> rhs) } else { None }
                }

                pub const fn saturating_pow(self, exp: u32) -> $t {
                    match self.checked_pow(exp) {
                        Some(v) => v,
                        None => if self < (0 as $t) && exp % 2 == 1 { Self::MIN } else { Self::MAX },
                    }
                }

                pub const fn is_power_of_two(self) -> bool {
                    self > (0 as $t) && self & (self - 1) == 0
                }

                pub const fn ilog2(self) -> u32 {
                    Self::BITS - 1 - self.leading_zeros()
                }

                pub const fn ilog10(self) -> u32 {
                    let mut v = self;
                    let mut n = 0;
                    while v >= 10 {
                        v /= 10;
                        n += 1;
                    }
                    n
                }

                pub const fn ilog(self, base: $t) -> u32 {
                    let mut v = self;
                    let mut n = 0;
                    while v >= base {
                        v /= base;
                        n += 1;
                    }
                    n
                }

                pub fn from_str_radix(src: &str, radix: u32) -> Result<$t, ParseIntError> {
                    let bytes = src.as_bytes();
                    if bytes.is_empty() {
                        return Err(ParseIntError { kind: IntErrorKind::Empty });
                    }
                    let negative = bytes[0] == b'-' && Self::MIN != 0;
                    let mut i = if bytes[0] == b'+' || negative { 1 } else { 0 };
                    if i == bytes.len() {
                        return Err(ParseIntError { kind: IntErrorKind::InvalidDigit });
                    }
                    let mut acc: $t = 0;
                    while i < bytes.len() {
                        let digit = match (bytes[i] as char).to_digit(radix) {
                            Some(d) => d as $t,
                            None => return Err(ParseIntError { kind: IntErrorKind::InvalidDigit }),
                        };
                        let scaled = match acc.checked_mul(radix as $t) {
                            Some(v) => v,
                            None => return Err(ParseIntError { kind: if negative { IntErrorKind::NegOverflow } else { IntErrorKind::PosOverflow } }),
                        };
                        acc = match if negative { scaled.checked_sub(digit) } else { scaled.checked_add(digit) } {
                            Some(v) => v,
                            None => return Err(ParseIntError { kind: if negative { IntErrorKind::NegOverflow } else { IntErrorKind::PosOverflow } }),
                        };
                        i += 1;
                    }
                    Ok(acc)
                }

                pub const fn abs(self) -> $t {
                    if self < 0 { -self } else { self }
                }

                pub const fn wrapping_abs(self) -> $t {
                    self.abs()
                }

                pub const fn unsigned_abs(self) -> $u {
                    self.abs() as $u
                }

                pub const fn checked_abs(self) -> Option<$t> {
                    if self == Self::MIN { None } else { Some(self.abs()) }
                }

                pub const fn checked_neg(self) -> Option<$t> {
                    if self == Self::MIN { None } else { Some(-self) }
                }

                pub const fn signum(self) -> $t {
                    if self < 0 { -1 } else if self == 0 { 0 } else { 1 }
                }

                pub const fn is_positive(self) -> bool {
                    self > 0
                }

                pub const fn is_negative(self) -> bool {
                    self < 0
                }

                pub const fn saturating_add(self, rhs: $t) -> $t {
                    match self.checked_add(rhs) {
                        Some(v) => v,
                        None => if rhs > 0 { Self::MAX } else { Self::MIN },
                    }
                }

                pub const fn saturating_sub(self, rhs: $t) -> $t {
                    match self.checked_sub(rhs) {
                        Some(v) => v,
                        None => if rhs < 0 { Self::MAX } else { Self::MIN },
                    }
                }

                pub const fn saturating_mul(self, rhs: $t) -> $t {
                    match self.checked_mul(rhs) {
                        Some(v) => v,
                        None => if (self < 0) != (rhs < 0) { Self::MIN } else { Self::MAX },
                    }
                }

                pub const fn saturating_neg(self) -> $t {
                    if self == Self::MIN { Self::MAX } else { -self }
                }

                pub const fn saturating_abs(self) -> $t {
                    if self == Self::MIN { Self::MAX } else { self.abs() }
                }

                pub const fn abs_diff(self, other: $t) -> $u {
                    if self < other { (other as $u) - (self as $u) } else { (self as $u) - (other as $u) }
                }

                #[track_caller]
                pub const fn div_euclid(self, rhs: $t) -> $t {
                    let q = self / rhs;
                    if self % rhs < 0 { if rhs > 0 { q - 1 } else { q + 1 } } else { q }
                }

                #[track_caller]
                pub const fn rem_euclid(self, rhs: $t) -> $t {
                    let r = self % rhs;
                    if r < 0 { r + rhs.wrapping_abs() } else { r }
                }

                pub const fn isqrt(self) -> $t {
                    (self as $u).isqrt() as $t
                }            }

            impl crate::str::FromStr for $t {
                type Err = ParseIntError;
                fn from_str(src: &str) -> Result<$t, ParseIntError> {
                    <$t>::from_str_radix(src, 10)
                }
            }
        )*
    };
}

uint_impl! { u8, u8, 1, 8; u16, u16, 2, 16; u32, u32, 4, 32; u64, u64, 8, 64; u128, u128, 16, 128; }
int_impl! { i8, u8, 1, 8; i16, u16, 2, 16; i32, u32, 4, 32; i64, u64, 8, 64; i128, u128, 16, 128; }

#[cfg(target_pointer_width = "32")]
uint_impl! { usize, usize, 4, 32; }
#[cfg(target_pointer_width = "32")]
int_impl! { isize, usize, 4, 32; }
#[cfg(target_pointer_width = "64")]
uint_impl! { usize, usize, 8, 64; }
#[cfg(target_pointer_width = "64")]
int_impl! { isize, usize, 8, 64; }

impl f32 {
    pub const RADIX: u32 = 2;
    pub const MANTISSA_DIGITS: u32 = 24;
    pub const DIGITS: u32 = 6;
    pub const EPSILON: f32 = 1.19209290e-07;
    pub const MIN: f32 = -3.40282347e+38;
    pub const MIN_POSITIVE: f32 = 1.17549435e-38;
    pub const MAX: f32 = 3.40282347e+38;
    pub const NAN: f32 = 0.0 / 0.0;
    pub const INFINITY: f32 = 1.0 / 0.0;
    pub const NEG_INFINITY: f32 = -1.0 / 0.0;

    pub fn sqrt(self) -> f32 {
        crate::intrinsics::sqrtf32(self)
    }

    pub fn floor(self) -> f32 {
        crate::intrinsics::floorf32(self)
    }

    pub fn ceil(self) -> f32 {
        crate::intrinsics::ceilf32(self)
    }

    pub fn round(self) -> f32 {
        crate::intrinsics::roundf32(self)
    }

    pub fn trunc(self) -> f32 {
        crate::intrinsics::truncf32(self)
    }

    pub fn fract(self) -> f32 {
        self - self.trunc()
    }

    pub fn abs(self) -> f32 {
        crate::intrinsics::fabsf32(self)
    }

    pub fn powf(self, n: f32) -> f32 {
        crate::intrinsics::powf32(self, n)
    }

    pub fn powi(self, n: i32) -> f32 {
        let mut base = self;
        let mut exp = if n < 0 { (0 as u32).wrapping_sub(n as u32) } else { n as u32 };
        let mut acc: f32 = 1.0;
        while exp > 0 {
            if exp & 1 == 1 {
                acc *= base;
            }
            exp >>= 1;
            base *= base;
        }
        if n < 0 { 1.0 / acc } else { acc }
    }

    pub fn exp(self) -> f32 {
        crate::intrinsics::expf32(self)
    }

    pub fn exp2(self) -> f32 {
        crate::intrinsics::exp2f32(self)
    }

    pub fn ln(self) -> f32 {
        crate::intrinsics::logf32(self)
    }

    pub fn log2(self) -> f32 {
        crate::intrinsics::log2f32(self)
    }

    pub fn log10(self) -> f32 {
        crate::intrinsics::log10f32(self)
    }

    pub fn log(self, base: f32) -> f32 {
        self.ln() / base.ln()
    }

    pub fn copysign(self, sign: f32) -> f32 {
        crate::intrinsics::copysignf32(self, sign)
    }

    pub fn min(self, other: f32) -> f32 {
        crate::intrinsics::minnumf32(self, other)
    }

    pub fn max(self, other: f32) -> f32 {
        crate::intrinsics::maxnumf32(self, other)
    }

    pub fn clamp(self, min: f32, max: f32) -> f32 {
        let mut x = self;
        if x < min {
            x = min;
        }
        if x > max {
            x = max;
        }
        x
    }

    pub fn hypot(self, other: f32) -> f32 {
        (self * self + other * other).sqrt()
    }

    pub fn mul_add(self, a: f32, b: f32) -> f32 {
        crate::intrinsics::fmaf32(self, a, b)
    }

    pub fn recip(self) -> f32 {
        1.0 / self
    }

    pub fn to_degrees(self) -> f32 {
        self * (180.0 / crate::f32::consts::PI)
    }

    pub fn to_radians(self) -> f32 {
        self * (crate::f32::consts::PI / 180.0)
    }

    pub const fn is_nan(self) -> bool {
        self != self
    }

    pub const fn is_infinite(self) -> bool {
        self == Self::INFINITY || self == Self::NEG_INFINITY
    }

    pub const fn is_finite(self) -> bool {
        !self.is_nan() && !self.is_infinite()
    }

    pub const fn to_bits(self) -> u32 {
        unsafe { crate::intrinsics::transmute(self) }
    }

    pub const fn from_bits(v: u32) -> f32 {
        unsafe { crate::intrinsics::transmute(v) }
    }

    pub const fn is_sign_negative(self) -> bool {
        self.to_bits() >> (<u32>::BITS - 1) == 1
    }

    pub const fn is_sign_positive(self) -> bool {
        !self.is_sign_negative()
    }

    pub fn signum(self) -> f32 {
        if self.is_nan() { Self::NAN } else { (1.0 as f32).copysign(self) }
    }

    pub fn rem_euclid(self, rhs: f32) -> f32 {
        let r = self % rhs;
        if r < 0.0 { r + rhs.abs() } else { r }
    }

    pub fn div_euclid(self, rhs: f32) -> f32 {
        let q = (self / rhs).trunc();
        if self % rhs < 0.0 { if rhs > 0.0 { q - 1.0 } else { q + 1.0 } } else { q }
    }

    pub fn total_cmp(&self, other: &f32) -> crate::cmp::Ordering {
        let mut left = self.to_bits() as i32;
        let mut right = other.to_bits() as i32;
        left ^= (((left >> (<u32>::BITS - 1)) as u32) >> 1) as i32;
        right ^= (((right >> (<u32>::BITS - 1)) as u32) >> 1) as i32;
        left.cmp(&right)
    }}

impl f64 {
    pub const RADIX: u32 = 2;
    pub const MANTISSA_DIGITS: u32 = 53;
    pub const DIGITS: u32 = 15;
    pub const EPSILON: f64 = 2.2204460492503131e-16;
    pub const MIN: f64 = -1.7976931348623157e+308;
    pub const MIN_POSITIVE: f64 = 2.2250738585072014e-308;
    pub const MAX: f64 = 1.7976931348623157e+308;
    pub const NAN: f64 = 0.0 / 0.0;
    pub const INFINITY: f64 = 1.0 / 0.0;
    pub const NEG_INFINITY: f64 = -1.0 / 0.0;

    pub fn sqrt(self) -> f64 {
        crate::intrinsics::sqrtf64(self)
    }

    pub fn floor(self) -> f64 {
        crate::intrinsics::floorf64(self)
    }

    pub fn ceil(self) -> f64 {
        crate::intrinsics::ceilf64(self)
    }

    pub fn round(self) -> f64 {
        crate::intrinsics::roundf64(self)
    }

    pub fn trunc(self) -> f64 {
        crate::intrinsics::truncf64(self)
    }

    pub fn fract(self) -> f64 {
        self - self.trunc()
    }

    pub fn abs(self) -> f64 {
        crate::intrinsics::fabsf64(self)
    }

    pub fn powf(self, n: f64) -> f64 {
        crate::intrinsics::powf64(self, n)
    }

    pub fn powi(self, n: i32) -> f64 {
        let mut base = self;
        let mut exp = if n < 0 { (0 as u32).wrapping_sub(n as u32) } else { n as u32 };
        let mut acc: f64 = 1.0;
        while exp > 0 {
            if exp & 1 == 1 {
                acc *= base;
            }
            exp >>= 1;
            base *= base;
        }
        if n < 0 { 1.0 / acc } else { acc }
    }

    pub fn exp(self) -> f64 {
        crate::intrinsics::expf64(self)
    }

    pub fn exp2(self) -> f64 {
        crate::intrinsics::exp2f64(self)
    }

    pub fn ln(self) -> f64 {
        crate::intrinsics::logf64(self)
    }

    pub fn log2(self) -> f64 {
        crate::intrinsics::log2f64(self)
    }

    pub fn log10(self) -> f64 {
        crate::intrinsics::log10f64(self)
    }

    pub fn log(self, base: f64) -> f64 {
        self.ln() / base.ln()
    }

    pub fn copysign(self, sign: f64) -> f64 {
        crate::intrinsics::copysignf64(self, sign)
    }

    pub fn min(self, other: f64) -> f64 {
        crate::intrinsics::minnumf64(self, other)
    }

    pub fn max(self, other: f64) -> f64 {
        crate::intrinsics::maxnumf64(self, other)
    }

    pub fn clamp(self, min: f64, max: f64) -> f64 {
        let mut x = self;
        if x < min {
            x = min;
        }
        if x > max {
            x = max;
        }
        x
    }

    pub fn hypot(self, other: f64) -> f64 {
        (self * self + other * other).sqrt()
    }

    pub fn mul_add(self, a: f64, b: f64) -> f64 {
        crate::intrinsics::fmaf64(self, a, b)
    }

    pub fn recip(self) -> f64 {
        1.0 / self
    }

    pub fn to_degrees(self) -> f64 {
        self * (180.0 / crate::f64::consts::PI)
    }

    pub fn to_radians(self) -> f64 {
        self * (crate::f64::consts::PI / 180.0)
    }

    pub const fn is_nan(self) -> bool {
        self != self
    }

    pub const fn is_infinite(self) -> bool {
        self == Self::INFINITY || self == Self::NEG_INFINITY
    }

    pub const fn is_finite(self) -> bool {
        !self.is_nan() && !self.is_infinite()
    }

    pub const fn to_bits(self) -> u64 {
        unsafe { crate::intrinsics::transmute(self) }
    }

    pub const fn from_bits(v: u64) -> f64 {
        unsafe { crate::intrinsics::transmute(v) }
    }

    pub const fn is_sign_negative(self) -> bool {
        self.to_bits() >> (<u64>::BITS - 1) == 1
    }

    pub const fn is_sign_positive(self) -> bool {
        !self.is_sign_negative()
    }

    pub fn signum(self) -> f64 {
        if self.is_nan() { Self::NAN } else { (1.0 as f64).copysign(self) }
    }

    pub fn rem_euclid(self, rhs: f64) -> f64 {
        let r = self % rhs;
        if r < 0.0 { r + rhs.abs() } else { r }
    }

    pub fn div_euclid(self, rhs: f64) -> f64 {
        let q = (self / rhs).trunc();
        if self % rhs < 0.0 { if rhs > 0.0 { q - 1.0 } else { q + 1.0 } } else { q }
    }

    pub fn total_cmp(&self, other: &f64) -> crate::cmp::Ordering {
        let mut left = self.to_bits() as i64;
        let mut right = other.to_bits() as i64;
        left ^= (((left >> (<u64>::BITS - 1)) as u64) >> 1) as i64;
        right ^= (((right >> (<u64>::BITS - 1)) as u64) >> 1) as i64;
        left.cmp(&right)
    }}

impl u8 {
    pub const fn is_ascii(&self) -> bool {
        *self < 0x80
    }

    pub const fn is_ascii_alphabetic(&self) -> bool {
        matches!(*self, b'A'..=b'Z' | b'a'..=b'z')
    }

    pub const fn is_ascii_uppercase(&self) -> bool {
        matches!(*self, b'A'..=b'Z')
    }

    pub const fn is_ascii_lowercase(&self) -> bool {
        matches!(*self, b'a'..=b'z')
    }

    pub const fn is_ascii_digit(&self) -> bool {
        matches!(*self, b'0'..=b'9')
    }

    pub const fn is_ascii_alphanumeric(&self) -> bool {
        matches!(*self, b'0'..=b'9' | b'A'..=b'Z' | b'a'..=b'z')
    }

    pub const fn is_ascii_hexdigit(&self) -> bool {
        matches!(*self, b'0'..=b'9' | b'A'..=b'F' | b'a'..=b'f')
    }

    pub const fn is_ascii_whitespace(&self) -> bool {
        matches!(*self, b'\t' | b'\n' | b'\x0C' | b'\r' | b' ')
    }

    pub const fn is_ascii_punctuation(&self) -> bool {
        matches!(*self, b'!'..=b'/' | b':'..=b'@' | b'['..=b'`' | b'{'..=b'~')
    }

    pub const fn to_ascii_uppercase(&self) -> u8 {
        if self.is_ascii_lowercase() { *self - 32 } else { *self }
    }

    pub const fn to_ascii_lowercase(&self) -> u8 {
        if self.is_ascii_uppercase() { *self + 32 } else { *self }
    }

    pub const fn eq_ignore_ascii_case(&self, other: &u8) -> bool {
        self.to_ascii_lowercase() == other.to_ascii_lowercase()
    }

    pub fn make_ascii_uppercase(&mut self) {
        *self = self.to_ascii_uppercase();
    }

    pub fn make_ascii_lowercase(&mut self) {
        *self = self.to_ascii_lowercase();
    }
}
