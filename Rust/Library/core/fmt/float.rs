use super::{Debug, Display, Formatter, LowerExp, Result, UpperExp};
use crate::cmp::Ordering;
use crate::str;

pub(super) enum Part<'a> {
    Zero(usize),
    Num(u16),
    Copy(&'a [u8]),
}

impl Clone for Part<'_> {
    fn clone(&self) -> Self {
        *self
    }
}
impl Copy for Part<'_> {}

const ZEROES: &str = "0000000000000000000000000000000000000000000000000000000000000000";

impl Part<'_> {
    fn len(&self) -> usize {
        match *self {
            Part::Zero(count) => count,
            Part::Num(value) => {
                if value < 10 {
                    1
                } else if value < 100 {
                    2
                } else if value < 1000 {
                    3
                } else if value < 10000 {
                    4
                } else {
                    5
                }
            }
            Part::Copy(bytes) => bytes.len(),
        }
    }

    fn write(&self, f: &mut Formatter<'_>) -> Result {
        match *self {
            Part::Zero(count) => {
                let mut left = count;
                while left > 0 {
                    let chunk = if left < ZEROES.len() { left } else { ZEROES.len() };
                    f.buf.write_str(&ZEROES[..chunk])?;
                    left -= chunk;
                }
                Ok(())
            }
            Part::Num(value) => {
                let mut digits = [0u8; 5];
                let mut start = 5;
                let mut rest = value;
                loop {
                    start -= 1;
                    digits[start] = b'0' + (rest % 10) as u8;
                    rest /= 10;
                    if rest == 0 {
                        break;
                    }
                }
                f.buf.write_str(unsafe { str::from_utf8_unchecked(&digits[start..]) })
            }
            Part::Copy(bytes) => f.buf.write_str(unsafe { str::from_utf8_unchecked(bytes) }),
        }
    }
}

pub(super) struct Parts<'a> {
    items: [Part<'a>; 6],
    count: usize,
}

impl Clone for Parts<'_> {
    fn clone(&self) -> Self {
        *self
    }
}
impl Copy for Parts<'_> {}

impl<'a> Parts<'a> {
    fn new() -> Parts<'a> {
        Parts { items: [Part::Zero(0); 6], count: 0 }
    }

    fn push(&mut self, part: Part<'a>) {
        self.items[self.count] = part;
        self.count += 1;
    }
}

pub(super) struct Formatted<'a> {
    pub(super) sign: &'static str,
    pub(super) parts: Parts<'a>,
}

impl Formatted<'_> {
    pub(super) fn len(&self) -> usize {
        let mut len = self.sign.len();
        let mut i = 0;
        while i < self.parts.count {
            len += self.parts.items[i].len();
            i += 1;
        }
        len
    }

    pub(super) fn write(&self, f: &mut Formatter<'_>) -> Result {
        f.buf.write_str(self.sign)?;
        let mut i = 0;
        while i < self.parts.count {
            self.parts.items[i].write(f)?;
            i += 1;
        }
        Ok(())
    }
}

// value = mant * 2^exp, rounding to it from (mant - minus) * 2^exp up to (mant + plus) * 2^exp
struct Decoded {
    mant: u64,
    minus: u64,
    plus: u64,
    exp: i32,
    inclusive: bool,
}

enum FullDecoded {
    Nan,
    Infinite,
    Zero,
    Finite(Decoded),
}

fn classify(biased: i32, fraction: u64, max: i32, bits: u32, bias: i32) -> FullDecoded {
    if biased == max {
        return if fraction == 0 { FullDecoded::Infinite } else { FullDecoded::Nan };
    }
    if biased == 0 {
        if fraction == 0 {
            return FullDecoded::Zero;
        }
        return FullDecoded::Finite(Decoded { mant: fraction << 1, minus: 1, plus: 1, exp: -bias, inclusive: true });
    }
    let mant = fraction | (1u64 << bits);
    let exp = biased - bias;
    let inclusive = (mant & 1) == 0;
    if fraction == 0 {
        FullDecoded::Finite(Decoded { mant: mant << 2, minus: 1, plus: 2, exp: exp - 2, inclusive })
    } else {
        FullDecoded::Finite(Decoded { mant: mant << 1, minus: 1, plus: 1, exp: exp - 1, inclusive })
    }
}

fn decode_f64(value: f64) -> (bool, FullDecoded) {
    let bits = value.to_bits();
    ((bits >> 63) != 0, classify(((bits >> 52) & 0x7ff) as i32, bits & 0xf_ffff_ffff_ffff, 0x7ff, 52, 1075))
}

fn decode_f32(value: f32) -> (bool, FullDecoded) {
    let bits = value.to_bits();
    ((bits >> 31) != 0, classify(((bits >> 23) & 0xff) as i32, (bits & 0x7f_ffff) as u64, 0xff, 23, 150))
}

const LIMBS: usize = 40;

struct Big {
    size: usize,
    base: [u32; LIMBS],
}

impl Clone for Big {
    fn clone(&self) -> Big {
        *self
    }
}
impl Copy for Big {}

impl Big {
    fn from_u64(value: u64) -> Big {
        let mut big = Big { size: 0, base: [0; LIMBS] };
        let mut rest = value;
        while rest > 0 {
            big.base[big.size] = rest as u32;
            rest >>= 32;
            big.size += 1;
        }
        big
    }

    fn add(&mut self, other: &Big) {
        let size = if self.size > other.size { self.size } else { other.size };
        let mut carry = 0u64;
        let mut i = 0;
        while i < size {
            let sum = self.base[i] as u64 + other.base[i] as u64 + carry;
            self.base[i] = sum as u32;
            carry = sum >> 32;
            i += 1;
        }
        self.size = size;
        if carry != 0 {
            self.base[size] = carry as u32;
            self.size = size + 1;
        }
    }

    fn sub(&mut self, other: &Big) {
        let mut borrow = 0u64;
        let mut i = 0;
        while i < self.size {
            let subtrahend = other.base[i] as u64 + borrow;
            let minuend = self.base[i] as u64;
            if minuend >= subtrahend {
                self.base[i] = (minuend - subtrahend) as u32;
                borrow = 0;
            } else {
                self.base[i] = (minuend + (1u64 << 32) - subtrahend) as u32;
                borrow = 1;
            }
            i += 1;
        }
        while self.size > 0 && self.base[self.size - 1] == 0 {
            self.size -= 1;
        }
    }

    fn mul_small(&mut self, factor: u32) {
        let mut carry = 0u64;
        let mut i = 0;
        while i < self.size {
            let product = self.base[i] as u64 * factor as u64 + carry;
            self.base[i] = product as u32;
            carry = product >> 32;
            i += 1;
        }
        if carry != 0 {
            self.base[self.size] = carry as u32;
            self.size += 1;
        }
    }

    fn mul_pow2(&mut self, bits: usize) {
        if self.size == 0 {
            return;
        }
        let words = bits / 32;
        let shift = (bits % 32) as u32;
        let mut i = self.size;
        while i > 0 {
            i -= 1;
            self.base[i + words] = self.base[i];
        }
        let mut j = 0;
        while j < words {
            self.base[j] = 0;
            j += 1;
        }
        self.size += words;
        if shift > 0 {
            let mut carry = 0u32;
            let mut k = words;
            while k < self.size {
                let limb = self.base[k];
                self.base[k] = (limb << shift) | carry;
                carry = limb >> (32 - shift);
                k += 1;
            }
            if carry != 0 {
                self.base[self.size] = carry;
                self.size += 1;
            }
        }
    }

    fn mul_pow10(&mut self, n: usize) {
        let mut left = n;
        while left >= 9 {
            self.mul_small(1_000_000_000);
            left -= 9;
        }
        let mut factor = 1u32;
        while left > 0 {
            factor *= 10;
            left -= 1;
        }
        self.mul_small(factor);
    }

    fn compare(&self, other: &Big) -> Ordering {
        if self.size != other.size {
            return if self.size < other.size { Ordering::Less } else { Ordering::Greater };
        }
        let mut i = self.size;
        while i > 0 {
            i -= 1;
            if self.base[i] != other.base[i] {
                return if self.base[i] < other.base[i] { Ordering::Less } else { Ordering::Greater };
            }
        }
        Ordering::Equal
    }

    fn sum(&self, other: &Big) -> Big {
        let mut sum = *self;
        sum.add(other);
        sum
    }
}

// floor(2^32 * log10(2)) makes this exact or one too small, which the callers fix up
fn estimate_scaling_factor(mant: u64, exp: i32) -> i32 {
    let nbits = 64 - (mant - 1).leading_zeros() as i64;
    (((nbits + exp as i64) * 1292913986) >> 32) as i32
}

struct Scales {
    one: Big,
    two: Big,
    four: Big,
    eight: Big,
}

impl Scales {
    fn new(scale: &Big) -> Scales {
        let mut two = *scale;
        two.mul_pow2(1);
        let mut four = *scale;
        four.mul_pow2(2);
        let mut eight = *scale;
        eight.mul_pow2(3);
        Scales { one: *scale, two, four, eight }
    }

    fn digit(&self, mant: &mut Big) -> u8 {
        let mut digit = 0;
        if mant.compare(&self.eight) != Ordering::Less {
            mant.sub(&self.eight);
            digit += 8;
        }
        if mant.compare(&self.four) != Ordering::Less {
            mant.sub(&self.four);
            digit += 4;
        }
        if mant.compare(&self.two) != Ordering::Less {
            mant.sub(&self.two);
            digit += 2;
        }
        if mant.compare(&self.one) != Ordering::Less {
            mant.sub(&self.one);
            digit += 1;
        }
        digit
    }
}

fn round_up(digits: &mut [u8]) -> bool {
    let mut i = digits.len();
    while i > 0 {
        i -= 1;
        if digits[i] != b'9' {
            digits[i] += 1;
            let mut j = i + 1;
            while j < digits.len() {
                digits[j] = b'0';
                j += 1;
            }
            return false;
        }
    }
    if !digits.is_empty() {
        digits[0] = b'1';
        let mut j = 1;
        while j < digits.len() {
            digits[j] = b'0';
            j += 1;
        }
    }
    true
}

fn scaled(d: &Decoded, k: i32) -> (Big, Big, Big, Big) {
    let mut mant = Big::from_u64(d.mant);
    let mut minus = Big::from_u64(d.minus);
    let mut plus = Big::from_u64(d.plus);
    let mut scale = Big::from_u64(1);
    if d.exp < 0 {
        scale.mul_pow2((-d.exp) as usize);
    } else {
        mant.mul_pow2(d.exp as usize);
        minus.mul_pow2(d.exp as usize);
        plus.mul_pow2(d.exp as usize);
    }
    if k >= 0 {
        scale.mul_pow10(k as usize);
    } else {
        mant.mul_pow10((-k) as usize);
        minus.mul_pow10((-k) as usize);
        plus.mul_pow10((-k) as usize);
    }
    (mant, minus, plus, scale)
}

// Shortest digits that read back as the same value; returns (digits, k) for 0.d1d2... * 10^k
fn format_shortest(d: &Decoded, buf: &mut [u8; 17]) -> (usize, i32) {
    let mut k = estimate_scaling_factor(d.mant + d.plus, d.exp);
    let (mut mant, mut minus, mut plus, scale) = scaled(d, k);
    let rounding = if d.inclusive { Ordering::Greater } else { Ordering::Equal };
    if scale.compare(&mant.sum(&plus)) < rounding {
        k += 1;
    } else {
        mant.mul_small(10);
        minus.mul_small(10);
        plus.mul_small(10);
    }
    let scales = Scales::new(&scale);
    let mut len = 0;
    let mut down;
    let mut up;
    loop {
        buf[len] = b'0' + scales.digit(&mut mant);
        len += 1;
        down = mant.compare(&minus) < rounding;
        up = scale.compare(&mant.sum(&plus)) < rounding;
        if down || up {
            break;
        }
        mant.mul_small(10);
        minus.mul_small(10);
        plus.mul_small(10);
    }
    let mut twice = mant;
    twice.mul_pow2(1);
    if up && (!down || twice.compare(&scale) != Ordering::Less) && round_up(&mut buf[..len]) {
        len = 1;
        k += 1;
    }
    (len, k)
}

// Correctly rounded (half to even) digits down to the 10^limit position, at most buf.len() of them
fn format_exact(d: &Decoded, buf: &mut [u8], limit: i32) -> (usize, i32) {
    let mut k = estimate_scaling_factor(d.mant, d.exp);
    let (mut mant, _, _, scale) = scaled(d, k);
    if mant.compare(&scale) != Ordering::Less {
        k += 1;
    } else {
        mant.mul_small(10);
    }
    let mut len = if k < limit {
        0
    } else if ((k - limit) as usize) < buf.len() {
        (k - limit) as usize
    } else {
        buf.len()
    };
    let scales = Scales::new(&scale);
    let mut i = 0;
    while i < len {
        buf[i] = b'0' + scales.digit(&mut mant);
        mant.mul_small(10);
        i += 1;
    }
    if len > 0 || k == limit {
        let mut half = scale;
        half.mul_small(5);
        let order = mant.compare(&half);
        let odd = len > 0 && (buf[len - 1] & 1) == 1;
        if (order == Ordering::Greater || (order == Ordering::Equal && odd)) && round_up(&mut buf[..len]) {
            k += 1;
            if k > limit && len < buf.len() {
                buf[len] = if len == 0 { b'1' } else { b'0' };
                len += 1;
            }
        }
    }
    (len, k)
}

fn digits_to_dec_str<'a>(buf: &'a [u8], exp: i32, frac_digits: usize, parts: &mut Parts<'a>) {
    if exp <= 0 {
        let zeros = (-exp) as usize;
        parts.push(Part::Copy(b"0."));
        parts.push(Part::Zero(zeros));
        parts.push(Part::Copy(buf));
        if frac_digits > buf.len() && frac_digits - buf.len() > zeros {
            parts.push(Part::Zero(frac_digits - buf.len() - zeros));
        }
    } else {
        let exp = exp as usize;
        if exp < buf.len() {
            parts.push(Part::Copy(&buf[..exp]));
            parts.push(Part::Copy(b"."));
            parts.push(Part::Copy(&buf[exp..]));
            if frac_digits > buf.len() - exp {
                parts.push(Part::Zero(frac_digits - (buf.len() - exp)));
            }
        } else {
            parts.push(Part::Copy(buf));
            parts.push(Part::Zero(exp - buf.len()));
            if frac_digits > 0 {
                parts.push(Part::Copy(b"."));
                parts.push(Part::Zero(frac_digits));
            }
        }
    }
}

fn digits_to_exp_str<'a>(buf: &'a [u8], exp: i32, min_digits: usize, upper: bool, parts: &mut Parts<'a>) {
    parts.push(Part::Copy(&buf[..1]));
    if buf.len() > 1 || min_digits > 1 {
        parts.push(Part::Copy(b"."));
        parts.push(Part::Copy(&buf[1..]));
        if min_digits > buf.len() {
            parts.push(Part::Zero(min_digits - buf.len()));
        }
    }
    let exp = exp - 1;
    if exp < 0 {
        parts.push(Part::Copy(if upper { b"E-" } else { b"e-" }));
        parts.push(Part::Num((-exp) as u16));
    } else {
        parts.push(Part::Copy(if upper { b"E" } else { b"e" }));
        parts.push(Part::Num(exp as u16));
    }
}

fn zero_dec(frac_digits: usize, parts: &mut Parts<'_>) {
    if frac_digits > 0 {
        parts.push(Part::Copy(b"0."));
        parts.push(Part::Zero(frac_digits));
    } else {
        parts.push(Part::Copy(b"0"));
    }
}

fn sign(f: &Formatter<'_>, negative: bool, decoded: &FullDecoded) -> &'static str {
    match *decoded {
        FullDecoded::Nan => "",
        _ => {
            if negative {
                "-"
            } else if f.sign_plus() {
                "+"
            } else {
                ""
            }
        }
    }
}

fn special<'a>(decoded: &FullDecoded, parts: &mut Parts<'a>) -> bool {
    match *decoded {
        FullDecoded::Nan => parts.push(Part::Copy(b"NaN")),
        FullDecoded::Infinite => parts.push(Part::Copy(b"inf")),
        _ => return false,
    }
    true
}

const EXACT_DIGITS: usize = 1024;

fn decimal_shortest(f: &mut Formatter<'_>, negative: bool, decoded: FullDecoded, frac_digits: usize) -> Result {
    let mut buf = [0u8; 17];
    let mut parts = Parts::new();
    let sign = sign(f, negative, &decoded);
    if !special(&decoded, &mut parts) {
        match decoded {
            FullDecoded::Finite(d) => {
                let (len, exp) = format_shortest(&d, &mut buf);
                digits_to_dec_str(&buf[..len], exp, frac_digits, &mut parts);
            }
            _ => zero_dec(frac_digits, &mut parts),
        }
    }
    f.pad_formatted_parts(&Formatted { sign, parts })
}

fn decimal_exact(f: &mut Formatter<'_>, negative: bool, decoded: FullDecoded, frac_digits: usize) -> Result {
    let mut buf = [0u8; EXACT_DIGITS];
    let mut parts = Parts::new();
    let sign = sign(f, negative, &decoded);
    if !special(&decoded, &mut parts) {
        match decoded {
            FullDecoded::Finite(d) => {
                let limit = if frac_digits < 0x8000 { -(frac_digits as i32) } else { -0x8000 };
                let (len, exp) = format_exact(&d, &mut buf, limit);
                if exp <= limit {
                    zero_dec(frac_digits, &mut parts);
                } else {
                    digits_to_dec_str(&buf[..len], exp, frac_digits, &mut parts);
                }
            }
            _ => zero_dec(frac_digits, &mut parts),
        }
    }
    f.pad_formatted_parts(&Formatted { sign, parts })
}

fn exponential_shortest(f: &mut Formatter<'_>, negative: bool, decoded: FullDecoded, upper: bool) -> Result {
    let mut buf = [0u8; 17];
    let mut parts = Parts::new();
    let sign = sign(f, negative, &decoded);
    if !special(&decoded, &mut parts) {
        match decoded {
            FullDecoded::Finite(d) => {
                let (len, exp) = format_shortest(&d, &mut buf);
                digits_to_exp_str(&buf[..len], exp, 0, upper, &mut parts);
            }
            _ => parts.push(Part::Copy(if upper { b"0E0" } else { b"0e0" })),
        }
    }
    f.pad_formatted_parts(&Formatted { sign, parts })
}

fn exponential_exact(f: &mut Formatter<'_>, negative: bool, decoded: FullDecoded, precision: usize, upper: bool) -> Result {
    let mut buf = [0u8; EXACT_DIGITS];
    let mut parts = Parts::new();
    let sign = sign(f, negative, &decoded);
    let digits = precision + 1;
    if !special(&decoded, &mut parts) {
        match decoded {
            FullDecoded::Finite(d) => {
                let available = if digits < EXACT_DIGITS { digits } else { EXACT_DIGITS };
                let (len, exp) = format_exact(&d, &mut buf[..available], -0x4000_0000);
                digits_to_exp_str(&buf[..len], exp, digits, upper, &mut parts);
            }
            _ => {
                if digits > 1 {
                    parts.push(Part::Copy(b"0."));
                    parts.push(Part::Zero(digits - 1));
                } else {
                    parts.push(Part::Copy(b"0"));
                }
                parts.push(Part::Copy(if upper { b"E0" } else { b"e0" }));
            }
        }
    }
    f.pad_formatted_parts(&Formatted { sign, parts })
}

macro_rules! floating {
    ($($ty:ident $decode:ident),*) => {
        $(
        impl Debug for $ty {
            fn fmt(&self, f: &mut Formatter<'_>) -> Result {
                let (negative, decoded) = $decode(*self);
                if let Some(precision) = f.precision() {
                    return decimal_exact(f, negative, decoded, precision);
                }
                let abs = self.abs();
                if (abs != 0.0 && abs < 1e-4) || abs >= 1e16 {
                    exponential_shortest(f, negative, decoded, false)
                } else {
                    decimal_shortest(f, negative, decoded, 1)
                }
            }
        }

        impl Display for $ty {
            fn fmt(&self, f: &mut Formatter<'_>) -> Result {
                let (negative, decoded) = $decode(*self);
                match f.precision() {
                    Some(precision) => decimal_exact(f, negative, decoded, precision),
                    None => decimal_shortest(f, negative, decoded, 0),
                }
            }
        }

        impl LowerExp for $ty {
            fn fmt(&self, f: &mut Formatter<'_>) -> Result {
                let (negative, decoded) = $decode(*self);
                match f.precision() {
                    Some(precision) => exponential_exact(f, negative, decoded, precision, false),
                    None => exponential_shortest(f, negative, decoded, false),
                }
            }
        }

        impl UpperExp for $ty {
            fn fmt(&self, f: &mut Formatter<'_>) -> Result {
                let (negative, decoded) = $decode(*self);
                match f.precision() {
                    Some(precision) => exponential_exact(f, negative, decoded, precision, true),
                    None => exponential_shortest(f, negative, decoded, true),
                }
            }
        }
        )*
    };
}

floating! { f32 decode_f32, f64 decode_f64 }
