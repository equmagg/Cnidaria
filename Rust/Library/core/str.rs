use crate::clone::Clone;
use crate::cmp::{Ord, Ordering, PartialOrd};
use crate::iter::{DoubleEndedIterator, ExactSizeIterator, Iterator};
use crate::ops::{FnMut, Index, IndexMut, Range, RangeFrom, RangeFull, RangeInclusive, RangeTo, RangeToInclusive};
use crate::slice::SliceIndex;

pub trait FromStr: Sized {
    type Err;
    fn from_str(s: &str) -> Result<Self, Self::Err>;
}

impl str {
    pub const fn len(&self) -> usize {
        self.as_bytes().len()
    }

    pub const fn is_empty(&self) -> bool {
        self.len() == 0
    }

    pub const fn as_bytes(&self) -> &[u8] {
        unsafe { crate::intrinsics::transmute(self) }
    }

    pub unsafe fn as_bytes_mut(&mut self) -> &mut [u8] {
        unsafe { crate::intrinsics::transmute(self) }
    }

    pub fn get<I: SliceIndex<str>>(&self, index: I) -> Option<&I::Output> {
        index.get(self)
    }

    pub fn get_mut<I: SliceIndex<str>>(&mut self, index: I) -> Option<&mut I::Output> {
        index.get_mut(self)
    }

    pub const fn as_ptr(&self) -> *const u8 {
        self.as_bytes().as_ptr()
    }

    pub fn parse<F: FromStr>(&self) -> Result<F, F::Err> {
        F::from_str(self)
    }


    pub fn chars(&self) -> Chars<'_> {
        Chars { bytes: self.as_bytes(), front: 0, back: self.len() }
    }

    pub fn char_indices(&self) -> CharIndices<'_> {
        CharIndices { chars: self.chars() }
    }

    pub fn bytes(&self) -> Bytes<'_> {
        Bytes { iter: self.as_bytes().iter() }
    }

    #[track_caller]
    pub fn split_at(&self, mid: usize) -> (&str, &str) {
        assert!(self.is_char_boundary(mid), "failed to slice string");
        (&self[..mid], &self[mid..])
    }

    pub fn split<P: Pattern>(&self, pat: P) -> Split<'_, P> {
        Split { haystack: self, start: 0, search: 0, pattern: pat, finished: false }
    }

    pub fn splitn<P: Pattern>(&self, n: usize, pat: P) -> SplitN<'_, P> {
        SplitN { inner: self.split(pat), count: n }
    }

    pub fn split_whitespace(&self) -> SplitWhitespace<'_> {
        SplitWhitespace { inner: self.split(Whitespace) }
    }

    pub fn lines(&self) -> Lines<'_> {
        Lines { rest: self }
    }

    pub fn split_once<P: Pattern>(&self, delimiter: P) -> Option<(&str, &str)> {
        let mut delimiter = delimiter;
        let (start, end) = find_from(self, &mut delimiter, 0)?;
        Some((&self[..start], &self[end..]))
    }

    pub fn rsplit_once<P: Pattern>(&self, delimiter: P) -> Option<(&str, &str)> {
        let mut delimiter = delimiter;
        let (start, end) = rfind_before(self, &mut delimiter, self.len())?;
        Some((&self[..start], &self[end..]))
    }

    pub fn find<P: Pattern>(&self, pat: P) -> Option<usize> {
        let mut pat = pat;
        match find_from(self, &mut pat, 0) {
            Some((start, _)) => Some(start),
            None => None,
        }
    }

    pub fn rfind<P: Pattern>(&self, pat: P) -> Option<usize> {
        let mut pat = pat;
        match rfind_before(self, &mut pat, self.len()) {
            Some((start, _)) => Some(start),
            None => None,
        }
    }

    pub fn contains<P: Pattern>(&self, pat: P) -> bool {
        self.find(pat).is_some()
    }

    pub fn starts_with<P: Pattern>(&self, pat: P) -> bool {
        let mut pat = pat;
        pat.match_at(self, 0).is_some()
    }

    pub fn ends_with<P: Pattern>(&self, pat: P) -> bool {
        let mut pat = pat;
        pat.match_before(self, self.len()).is_some()
    }

    pub fn strip_prefix<P: Pattern>(&self, prefix: P) -> Option<&str> {
        let mut prefix = prefix;
        match prefix.match_at(self, 0) {
            Some(n) => Some(&self[n..]),
            None => None,
        }
    }

    pub fn strip_suffix<P: Pattern>(&self, suffix: P) -> Option<&str> {
        let mut suffix = suffix;
        match suffix.match_before(self, self.len()) {
            Some(n) => Some(&self[..self.len() - n]),
            None => None,
        }
    }

    pub fn trim_start_matches<P: Pattern>(&self, pat: P) -> &str {
        let mut pat = pat;
        let mut start = 0;
        while let Some(n) = pat.match_at(self, start) {
            if n == 0 {
                break;
            }
            start += n;
        }
        &self[start..]
    }

    pub fn trim_end_matches<P: Pattern>(&self, pat: P) -> &str {
        let mut pat = pat;
        let mut end = self.len();
        while let Some(n) = pat.match_before(self, end) {
            if n == 0 {
                break;
            }
            end -= n;
        }
        &self[..end]
    }

    pub fn trim_matches<P: Pattern + Clone>(&self, pat: P) -> &str {
        self.trim_start_matches(pat.clone()).trim_end_matches(pat)
    }

    pub fn trim(&self) -> &str {
        self.trim_start_matches(Whitespace).trim_end_matches(Whitespace)
    }

    pub fn trim_start(&self) -> &str {
        self.trim_start_matches(Whitespace)
    }

    pub fn trim_end(&self) -> &str {
        self.trim_end_matches(Whitespace)
    }

    pub fn is_ascii(&self) -> bool {
        self.bytes().all(|b| b < 0x80)
    }

    pub fn eq_ignore_ascii_case(&self, other: &str) -> bool {
        let (a, b) = (self.as_bytes(), other.as_bytes());
        if a.len() != b.len() {
            return false;
        }
        let mut i = 0;
        while i < a.len() {
            if a[i].to_ascii_lowercase() != b[i].to_ascii_lowercase() {
                return false;
            }
            i += 1;
        }
        true
    }

    pub fn make_ascii_uppercase(&mut self) {
        let bytes = unsafe { self.as_bytes_mut() };
        let mut i = 0;
        while i < bytes.len() {
            bytes[i] = bytes[i].to_ascii_uppercase();
            i += 1;
        }
    }

    pub fn make_ascii_lowercase(&mut self) {
        let bytes = unsafe { self.as_bytes_mut() };
        let mut i = 0;
        while i < bytes.len() {
            bytes[i] = bytes[i].to_ascii_lowercase();
            i += 1;
        }
    }

    pub fn is_char_boundary(&self, index: usize) -> bool {
        index == 0 || index == self.len() || index < self.len() && (self.as_bytes()[index] as i8) >= -0x40
    }
}

impl PartialEq for str {
    fn eq(&self, other: &str) -> bool {
        self.as_bytes() == other.as_bytes()
    }
}

impl Eq for str {}

impl PartialOrd for str {
    fn partial_cmp(&self, other: &str) -> Option<Ordering> {
        Some(self.cmp(other))
    }
}

impl Ord for str {
    fn cmp(&self, other: &str) -> Ordering {
        self.as_bytes().cmp(other.as_bytes())
    }
}

// The char starting at byte index of valid UTF-8, with its encoded length
fn decode(bytes: &[u8], index: usize) -> (char, usize) {
    let b0 = bytes[index] as u32;
    let (value, len) = if b0 < 0x80 {
        (b0, 1)
    } else if b0 < 0xE0 {
        ((b0 & 0x1F) << 6 | (bytes[index + 1] as u32 & 0x3F), 2)
    } else if b0 < 0xF0 {
        ((b0 & 0x0F) << 12 | (bytes[index + 1] as u32 & 0x3F) << 6 | (bytes[index + 2] as u32 & 0x3F), 3)
    } else {
        ((b0 & 0x07) << 18 | (bytes[index + 1] as u32 & 0x3F) << 12 | (bytes[index + 2] as u32 & 0x3F) << 6 | (bytes[index + 3] as u32 & 0x3F), 4)
    };
    (unsafe { crate::mem::transmute::<u32, char>(value) }, len)
}

// The char ending at byte index end of valid UTF-8, with its encoded length
fn decode_before(bytes: &[u8], end: usize) -> (char, usize) {
    let mut start = end - 1;
    while (bytes[start] as i8) < -0x40 {
        start -= 1;
    }
    decode(bytes, start)
}

pub trait Pattern: Sized {
    // The length of a match starting at byte index at, which is a char boundary
    fn match_at(&mut self, haystack: &str, at: usize) -> Option<usize>;
    // The length of a match ending at byte index end, which is a char boundary
    fn match_before(&mut self, haystack: &str, end: usize) -> Option<usize>;
}

impl Pattern for char {
    fn match_at(&mut self, haystack: &str, at: usize) -> Option<usize> {
        if at >= haystack.len() {
            return None;
        }
        let (c, len) = decode(haystack.as_bytes(), at);
        if c == *self { Some(len) } else { None }
    }

    fn match_before(&mut self, haystack: &str, end: usize) -> Option<usize> {
        if end == 0 {
            return None;
        }
        let (c, len) = decode_before(haystack.as_bytes(), end);
        if c == *self { Some(len) } else { None }
    }
}

impl<'b> Pattern for &'b str {
    fn match_at(&mut self, haystack: &str, at: usize) -> Option<usize> {
        if haystack.as_bytes()[at..].starts_with(self.as_bytes()) { Some(self.len()) } else { None }
    }

    fn match_before(&mut self, haystack: &str, end: usize) -> Option<usize> {
        if haystack.as_bytes()[..end].ends_with(self.as_bytes()) { Some(self.len()) } else { None }
    }
}

impl<'b> Pattern for &'b [char] {
    fn match_at(&mut self, haystack: &str, at: usize) -> Option<usize> {
        if at >= haystack.len() {
            return None;
        }
        let (c, len) = decode(haystack.as_bytes(), at);
        if self.contains(&c) { Some(len) } else { None }
    }

    fn match_before(&mut self, haystack: &str, end: usize) -> Option<usize> {
        if end == 0 {
            return None;
        }
        let (c, len) = decode_before(haystack.as_bytes(), end);
        if self.contains(&c) { Some(len) } else { None }
    }
}

impl<F: FnMut(char) -> bool> Pattern for F {
    fn match_at(&mut self, haystack: &str, at: usize) -> Option<usize> {
        if at >= haystack.len() {
            return None;
        }
        let (c, len) = decode(haystack.as_bytes(), at);
        if self(c) { Some(len) } else { None }
    }

    fn match_before(&mut self, haystack: &str, end: usize) -> Option<usize> {
        if end == 0 {
            return None;
        }
        let (c, len) = decode_before(haystack.as_bytes(), end);
        if self(c) { Some(len) } else { None }
    }
}

struct Whitespace;

impl Clone for Whitespace {
    fn clone(&self) -> Whitespace {
        Whitespace
    }
}

impl Pattern for Whitespace {
    fn match_at(&mut self, haystack: &str, at: usize) -> Option<usize> {
        if at >= haystack.len() {
            return None;
        }
        let (c, len) = decode(haystack.as_bytes(), at);
        if c.is_whitespace() { Some(len) } else { None }
    }

    fn match_before(&mut self, haystack: &str, end: usize) -> Option<usize> {
        if end == 0 {
            return None;
        }
        let (c, len) = decode_before(haystack.as_bytes(), end);
        if c.is_whitespace() { Some(len) } else { None }
    }
}

// The first match starting at or after byte index from, which may be past the end
fn find_from<P: Pattern>(haystack: &str, pattern: &mut P, from: usize) -> Option<(usize, usize)> {
    let mut at = from;
    while at <= haystack.len() {
        if let Some(n) = pattern.match_at(haystack, at) {
            return Some((at, at + n));
        }
        if at == haystack.len() {
            break;
        }
        at += decode(haystack.as_bytes(), at).1;
    }
    None
}

fn rfind_before<P: Pattern>(haystack: &str, pattern: &mut P, to: usize) -> Option<(usize, usize)> {
    let mut end = to;
    loop {
        if let Some(n) = pattern.match_before(haystack, end) {
            return Some((end - n, end));
        }
        if end == 0 {
            return None;
        }
        end -= decode_before(haystack.as_bytes(), end).1;
    }
}

pub struct Chars<'a> {
    bytes: &'a [u8],
    front: usize,
    back: usize,
}

impl<'a> Chars<'a> {
    pub fn as_str(&self) -> &'a str {
        let bytes: &'a [u8] = self.bytes;
        unsafe { from_utf8_unchecked(&bytes[self.front..self.back]) }
    }
}

impl<'a> Iterator for Chars<'a> {
    type Item = char;

    fn next(&mut self) -> Option<char> {
        if self.front == self.back {
            return None;
        }
        let (c, len) = decode(self.bytes, self.front);
        self.front += len;
        Some(c)
    }

    fn size_hint(&self) -> (usize, Option<usize>) {
        let len = self.back - self.front;
        ((len + 3) / 4, Some(len))
    }
}

impl<'a> DoubleEndedIterator for Chars<'a> {
    fn next_back(&mut self) -> Option<char> {
        if self.front == self.back {
            return None;
        }
        let (c, len) = decode_before(self.bytes, self.back);
        self.back -= len;
        Some(c)
    }
}

pub struct CharIndices<'a> {
    chars: Chars<'a>,
}

impl<'a> Iterator for CharIndices<'a> {
    type Item = (usize, char);

    fn next(&mut self) -> Option<(usize, char)> {
        let index = self.chars.front;
        let c = self.chars.next()?;
        Some((index, c))
    }

    fn size_hint(&self) -> (usize, Option<usize>) {
        self.chars.size_hint()
    }
}

impl<'a> DoubleEndedIterator for CharIndices<'a> {
    fn next_back(&mut self) -> Option<(usize, char)> {
        let c = self.chars.next_back()?;
        Some((self.chars.back, c))
    }
}

pub struct Bytes<'a> {
    iter: crate::slice::Iter<'a, u8>,
}

impl<'a> Iterator for Bytes<'a> {
    type Item = u8;

    fn next(&mut self) -> Option<u8> {
        match self.iter.next() {
            Some(b) => Some(*b),
            None => None,
        }
    }

    fn size_hint(&self) -> (usize, Option<usize>) {
        self.iter.size_hint()
    }
}

impl<'a> DoubleEndedIterator for Bytes<'a> {
    fn next_back(&mut self) -> Option<u8> {
        match self.iter.next_back() {
            Some(b) => Some(*b),
            None => None,
        }
    }
}

impl<'a> ExactSizeIterator for Bytes<'a> {}

pub struct Split<'a, P: Pattern> {
    haystack: &'a str,
    start: usize,
    search: usize,
    pattern: P,
    finished: bool,
}

impl<'a, P: Pattern> Iterator for Split<'a, P> {
    type Item = &'a str;

    fn next(&mut self) -> Option<&'a str> {
        if self.finished {
            return None;
        }
        let haystack: &'a str = self.haystack;
        match find_from(haystack, &mut self.pattern, self.search) {
            Some((start, end)) => {
                let piece = &haystack[self.start..start];
                self.start = end;
                // An empty match advances the search by a char so that the next one is found after it
                self.search = if start < end { end } else if end < haystack.len() { end + decode(haystack.as_bytes(), end).1 } else { end + 1 };
                Some(piece)
            }
            None => {
                self.finished = true;
                Some(&haystack[self.start..])
            }
        }
    }
}

pub struct SplitN<'a, P: Pattern> {
    inner: Split<'a, P>,
    count: usize,
}

impl<'a, P: Pattern> Iterator for SplitN<'a, P> {
    type Item = &'a str;

    fn next(&mut self) -> Option<&'a str> {
        match self.count {
            0 => None,
            1 => {
                self.count = 0;
                if self.inner.finished {
                    return None;
                }
                self.inner.finished = true;
                let haystack: &'a str = self.inner.haystack;
                Some(&haystack[self.inner.start..])
            }
            _ => {
                self.count -= 1;
                self.inner.next()
            }
        }
    }
}

pub struct SplitWhitespace<'a> {
    inner: Split<'a, Whitespace>,
}

impl<'a> Iterator for SplitWhitespace<'a> {
    type Item = &'a str;

    fn next(&mut self) -> Option<&'a str> {
        loop {
            let piece = self.inner.next()?;
            if !piece.is_empty() {
                return Some(piece);
            }
        }
    }
}

pub struct Lines<'a> {
    rest: &'a str,
}

impl<'a> Iterator for Lines<'a> {
    type Item = &'a str;

    fn next(&mut self) -> Option<&'a str> {
        let rest: &'a str = self.rest;
        if rest.is_empty() {
            return None;
        }
        match rest.find('\n') {
            Some(end) => {
                self.rest = &rest[end + 1..];
                let line = &rest[..end];
                Some(match line.strip_suffix('\r') {
                    Some(stripped) => stripped,
                    None => line,
                })
            }
            None => {
                self.rest = "";
                Some(rest)
            }
        }
    }
}

pub struct Utf8Error {
    valid_up_to: usize,
}

impl Utf8Error {
    pub fn valid_up_to(&self) -> usize {
        self.valid_up_to
    }
}

impl Clone for Utf8Error {
    fn clone(&self) -> Utf8Error {
        *self
    }
}
impl Copy for Utf8Error {}

impl crate::fmt::Debug for Utf8Error {
    fn fmt(&self, f: &mut crate::fmt::Formatter<'_>) -> crate::fmt::Result {
        f.debug_struct("Utf8Error").field("valid_up_to", &self.valid_up_to).finish()
    }
}

impl crate::fmt::Display for Utf8Error {
    fn fmt(&self, f: &mut crate::fmt::Formatter<'_>) -> crate::fmt::Result {
        write!(f, "invalid utf-8 sequence starting at index {}", self.valid_up_to)
    }
}

fn utf8_width(bytes: &[u8], at: usize) -> usize {
    let first = bytes[at];
    let (width, low, high) = match first {
        0x00..=0x7F => return 1,
        0xC2..=0xDF => (2, 0x80, 0xBF),
        0xE0 => (3, 0xA0, 0xBF),
        0xED => (3, 0x80, 0x9F),
        0xE1..=0xEF => (3, 0x80, 0xBF),
        0xF0 => (4, 0x90, 0xBF),
        0xF4 => (4, 0x80, 0x8F),
        0xF1..=0xF3 => (4, 0x80, 0xBF),
        _ => return 0,
    };
    if at + width > bytes.len() || bytes[at + 1] < low || bytes[at + 1] > high {
        return 0;
    }
    let mut i = 2;
    while i < width {
        if bytes[at + i] & 0xC0 != 0x80 {
            return 0;
        }
        i += 1;
    }
    width
}

pub fn from_utf8(bytes: &[u8]) -> Result<&str, Utf8Error> {
    let mut at = 0;
    while at < bytes.len() {
        let width = utf8_width(bytes, at);
        if width == 0 {
            return Err(Utf8Error { valid_up_to: at });
        }
        at += width;
    }
    Ok(unsafe { from_utf8_unchecked(bytes) })
}

pub const unsafe fn from_utf8_unchecked(bytes: &[u8]) -> &str {
    unsafe { crate::intrinsics::transmute(bytes) }
}

pub unsafe fn from_utf8_unchecked_mut(bytes: &mut [u8]) -> &mut str {
    unsafe { crate::intrinsics::transmute(bytes) }
}

#[cold]
#[track_caller]
fn slice_failed(s: &str, begin: usize, end: usize) -> ! {
    const SHOWN: usize = 256;

    let mut shown = s.len();
    if shown > SHOWN {
        shown = SHOWN;
        while !s.is_char_boundary(shown) {
            shown -= 1;
        }
    }
    let (text, ellipsis) = (&s[..shown], if shown < s.len() { "[...]" } else { "" });

    if begin > s.len() || end > s.len() {
        let index = if begin > s.len() { begin } else { end };
        panic!("byte index {index} is out of bounds of `{text}`{ellipsis}");
    }
    if begin > end {
        panic!("begin <= end ({begin} <= {end}) when slicing `{text}`{ellipsis}");
    }

    let index = if !s.is_char_boundary(begin) { begin } else { end };
    let mut start = index;
    while !s.is_char_boundary(start) {
        start -= 1;
    }
    let Some(ch) = s[start..].chars().next() else { panic!() };
    let range = start..start + ch.len_utf8();
    panic!("byte index {index} is not a char boundary; it is inside {ch:?} (bytes {range:?}) of `{text}`{ellipsis}")
}

impl SliceIndex<str> for Range<usize> {
    type Output = str;

    fn get(self, slice: &str) -> Option<&str> {
        if self.start <= self.end && slice.is_char_boundary(self.start) && slice.is_char_boundary(self.end) {
            Some(unsafe { from_utf8_unchecked(&slice.as_bytes()[self]) })
        } else {
            None
        }
    }

    fn get_mut(self, slice: &mut str) -> Option<&mut str> {
        if self.start <= self.end && slice.is_char_boundary(self.start) && slice.is_char_boundary(self.end) {
            Some(unsafe { from_utf8_unchecked_mut(&mut slice.as_bytes_mut()[self]) })
        } else {
            None
        }
    }

    fn index(self, slice: &str) -> &str {
        let (start, end) = (self.start, self.end);
        match self.get(slice) {
            Some(s) => s,
            None => slice_failed(slice, start, end),
        }
    }

    fn index_mut(self, slice: &mut str) -> &mut str {
        if !slice.is_char_boundary(self.start) || !slice.is_char_boundary(self.end) || self.start > self.end {
            slice_failed(slice, self.start, self.end);
        }
        unsafe { from_utf8_unchecked_mut(&mut slice.as_bytes_mut()[self]) }
    }
}

impl SliceIndex<str> for RangeTo<usize> {
    type Output = str;

    fn get(self, slice: &str) -> Option<&str> {
        (0..self.end).get(slice)
    }

    fn get_mut(self, slice: &mut str) -> Option<&mut str> {
        (0..self.end).get_mut(slice)
    }

    fn index(self, slice: &str) -> &str {
        (0..self.end).index(slice)
    }

    fn index_mut(self, slice: &mut str) -> &mut str {
        (0..self.end).index_mut(slice)
    }
}

impl SliceIndex<str> for RangeFrom<usize> {
    type Output = str;

    fn get(self, slice: &str) -> Option<&str> {
        (self.start..slice.len()).get(slice)
    }

    fn get_mut(self, slice: &mut str) -> Option<&mut str> {
        let len = slice.len();
        (self.start..len).get_mut(slice)
    }

    fn index(self, slice: &str) -> &str {
        (self.start..slice.len()).index(slice)
    }

    fn index_mut(self, slice: &mut str) -> &mut str {
        let len = slice.len();
        (self.start..len).index_mut(slice)
    }
}

impl SliceIndex<str> for RangeFull {
    type Output = str;

    fn get(self, slice: &str) -> Option<&str> {
        Some(slice)
    }

    fn get_mut(self, slice: &mut str) -> Option<&mut str> {
        Some(slice)
    }

    fn index(self, slice: &str) -> &str {
        slice
    }

    fn index_mut(self, slice: &mut str) -> &mut str {
        slice
    }
}

impl SliceIndex<str> for RangeInclusive<usize> {
    type Output = str;

    fn get(self, slice: &str) -> Option<&str> {
        if self.end == usize::MAX { None } else { crate::slice::exclusive(self).get(slice) }
    }

    fn get_mut(self, slice: &mut str) -> Option<&mut str> {
        if self.end == usize::MAX { None } else { crate::slice::exclusive(self).get_mut(slice) }
    }

    fn index(self, slice: &str) -> &str {
        if self.end == usize::MAX {
            crate::panicking::panic("attempted to index str up to maximum usize");
        }
        crate::slice::exclusive(self).index(slice)
    }

    fn index_mut(self, slice: &mut str) -> &mut str {
        if self.end == usize::MAX {
            crate::panicking::panic("attempted to index str up to maximum usize");
        }
        crate::slice::exclusive(self).index_mut(slice)
    }
}

impl SliceIndex<str> for RangeToInclusive<usize> {
    type Output = str;

    fn get(self, slice: &str) -> Option<&str> {
        (0..=self.end).get(slice)
    }

    fn get_mut(self, slice: &mut str) -> Option<&mut str> {
        (0..=self.end).get_mut(slice)
    }

    fn index(self, slice: &str) -> &str {
        (0..=self.end).index(slice)
    }

    fn index_mut(self, slice: &mut str) -> &mut str {
        (0..=self.end).index_mut(slice)
    }
}

impl<I: SliceIndex<str>> Index<I> for str {
    type Output = I::Output;

    fn index(&self, index: I) -> &I::Output {
        index.index(self)
    }
}

impl<I: SliceIndex<str>> IndexMut<I> for str {
    fn index_mut(&mut self, index: I) -> &mut I::Output {
        index.index_mut(self)
    }
}
