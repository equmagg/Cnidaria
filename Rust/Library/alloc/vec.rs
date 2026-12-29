use core::alloc::Layout;
use core::borrow::{Borrow, BorrowMut};
use core::cmp::Ordering;
use core::fmt;
use core::iter::{DoubleEndedIterator, ExactSizeIterator, Extend, FromIterator, IntoIterator, Iterator};
use core::mem;
use core::ops::{Deref, DerefMut, Index, IndexMut};
use core::panic::UnwindSafe;
use core::ptr;
use core::slice::{self, SliceIndex};

use crate::alloc::{alloc, dealloc, handle_alloc_error, realloc};

pub struct Vec<T> {
    buf: *const T,
    cap: usize,
    len: usize,
}

unsafe impl<T: Send> Send for Vec<T> {}
unsafe impl<T: Sync> Sync for Vec<T> {}
impl<T: UnwindSafe> UnwindSafe for Vec<T> {}

// Frees the elements' memory once they are dropped, even when one of them panics
struct Allocation<T> {
    buf: *const T,
    cap: usize,
}

impl<T> Drop for Allocation<T> {
    fn drop(&mut self) {
        if self.cap != 0 && mem::size_of::<T>() != 0 {
            unsafe { dealloc(self.buf as *mut u8, Vec::<T>::layout(self.cap)) };
        }
    }
}

// The elements a filter has not kept, between those it has and those it has yet to see, closed up even when it panics
struct Gap<'a, T> {
    vec: &'a mut Vec<T>,
    start: usize,
    end: usize,
    len: usize,
}

impl<'a, T> Gap<'a, T> {
    fn at(vec: &'a mut Vec<T>, index: usize) -> Self {
        let len = vec.len;
        vec.len = 0;
        Gap { vec, start: index, end: index, len }
    }

    // Moves past the next element and keeps it, or drops it as part of the gap
    unsafe fn advance(&mut self, keep: bool) {
        let base = self.vec.as_mut_ptr();
        self.end += 1;
        unsafe {
            let item = base.add(self.end - 1);
            if !keep {
                ptr::drop_in_place(item);
                return;
            }
            if self.start + 1 != self.end {
                ptr::copy_nonoverlapping(item, base.add(self.start), 1);
            }
        }
        self.start += 1;
    }
}

impl<T> Drop for Gap<'_, T> {
    fn drop(&mut self) {
        let base = self.vec.as_mut_ptr();
        let rest = self.len - self.end;
        if self.start != self.end {
            unsafe { ptr::copy(base.add(self.end), base.add(self.start), rest) };
        }
        self.vec.len = self.start + rest;
    }
}

impl<T> Vec<T> {
    pub fn new() -> Vec<T> {
        let cap = if mem::size_of::<T>() == 0 { usize::MAX } else { 0 };
        Vec { buf: mem::align_of::<T>() as *const T, cap, len: 0 }
    }

    pub fn with_capacity(capacity: usize) -> Vec<T> {
        let mut vec = Vec::new();
        vec.reserve_exact(capacity);
        vec
    }

    pub fn capacity(&self) -> usize {
        self.cap
    }

    pub fn len(&self) -> usize {
        self.len
    }

    pub fn is_empty(&self) -> bool {
        self.len == 0
    }

    pub fn as_ptr(&self) -> *const T {
        self.buf
    }

    pub fn as_mut_ptr(&mut self) -> *mut T {
        self.buf as *mut T
    }

    pub fn as_slice(&self) -> &[T] {
        unsafe { slice::from_raw_parts(self.buf, self.len) }
    }

    pub fn as_mut_slice(&mut self) -> &mut [T] {
        unsafe { slice::from_raw_parts_mut(self.buf as *mut T, self.len) }
    }

    pub unsafe fn set_len(&mut self, new_len: usize) {
        self.len = new_len;
    }

    pub fn reserve(&mut self, additional: usize) {
        let Some(required) = self.len.checked_add(additional) else {
            capacity_overflow()
        };
        if required <= self.cap {
            return;
        }
        let doubled = self.cap.saturating_mul(2);
        let capacity = if doubled > required { doubled } else { required };
        self.grow_to(if capacity < 4 { 4 } else { capacity });
    }

    pub fn reserve_exact(&mut self, additional: usize) {
        let Some(required) = self.len.checked_add(additional) else {
            capacity_overflow()
        };
        if required > self.cap {
            self.grow_to(required);
        }
    }

    pub fn shrink_to_fit(&mut self) {
        if mem::size_of::<T>() == 0 || self.cap == self.len {
            return;
        }
        if self.len == 0 {
            unsafe { dealloc(self.buf as *mut u8, Vec::<T>::layout(self.cap)) };
            self.buf = mem::align_of::<T>() as *const T;
            self.cap = 0;
            return;
        }
        let raw = unsafe { realloc(self.buf as *mut u8, Vec::<T>::layout(self.cap), self.len * mem::size_of::<T>()) };
        if raw.is_null() {
            handle_alloc_error(Vec::<T>::layout(self.len));
        }
        self.buf = raw as *const T;
        self.cap = self.len;
    }

    fn layout(capacity: usize) -> Layout {
        unsafe { Layout::from_size_align_unchecked(capacity * mem::size_of::<T>(), mem::align_of::<T>()) }
    }

    fn grow_to(&mut self, capacity: usize) {
        let Ok(layout) = Layout::array::<T>(capacity) else {
            capacity_overflow()
        };
        if layout.size() > isize::MAX as usize {
            capacity_overflow();
        }
        let raw = if self.cap == 0 {
            unsafe { alloc(layout) }
        } else {
            unsafe { realloc(self.buf as *mut u8, Vec::<T>::layout(self.cap), layout.size()) }
        };
        if raw.is_null() {
            handle_alloc_error(layout);
        }
        self.buf = raw as *const T;
        self.cap = capacity;
    }

    pub fn push(&mut self, value: T) {
        if self.len == self.cap {
            self.reserve(1);
        }
        unsafe { ptr::write(self.as_mut_ptr().add(self.len), value) };
        self.len += 1;
    }

    pub fn pop(&mut self) -> Option<T> {
        if self.len == 0 {
            return None;
        }
        self.len -= 1;
        unsafe { Some(ptr::read(self.buf.add(self.len))) }
    }

    pub fn truncate(&mut self, len: usize) {
        if len >= self.len {
            return;
        }
        let tail = self.len - len;
        self.len = len;
        unsafe { ptr::drop_in_place(slice::from_raw_parts_mut(self.as_mut_ptr().add(len), tail) as *mut [T]) };
    }

    pub fn clear(&mut self) {
        self.truncate(0);
    }

    #[track_caller]
    pub fn insert(&mut self, index: usize, element: T) {
        let len = self.len;
        if index > len {
            panic!("insertion index (is {index}) should be <= len (is {len})");
        }
        if len == self.cap {
            self.reserve(1);
        }
        unsafe {
            let slot = self.as_mut_ptr().add(index);
            ptr::copy(slot, slot.add(1), len - index);
            ptr::write(slot, element);
        }
        self.len = len + 1;
    }

    #[track_caller]
    pub fn remove(&mut self, index: usize) -> T {
        let len = self.len;
        if index >= len {
            panic!("removal index (is {index}) should be < len (is {len})");
        }
        unsafe {
            let slot = self.as_mut_ptr().add(index);
            let value = ptr::read(slot);
            ptr::copy(slot.add(1), slot, len - index - 1);
            self.len = len - 1;
            value
        }
    }

    #[track_caller]
    pub fn swap_remove(&mut self, index: usize) -> T {
        let len = self.len;
        if index >= len {
            panic!("swap_remove index (is {index}) should be < len (is {len})");
        }
        unsafe {
            let base = self.as_mut_ptr();
            let value = ptr::read(base.add(index));
            ptr::copy(base.add(len - 1), base.add(index), 1);
            self.len = len - 1;
            value
        }
    }

    pub fn retain<F: FnMut(&T) -> bool>(&mut self, mut f: F) {
        self.retain_mut(|item| f(item));
    }

    pub fn retain_mut<F: FnMut(&mut T) -> bool>(&mut self, mut f: F) {
        let base = self.as_mut_ptr();
        let mut gap = Gap::at(self, 0);
        while gap.end < gap.len {
            unsafe {
                let keep = f(&mut *base.add(gap.end));
                gap.advance(keep);
            }
        }
    }

    pub fn dedup_by<F: FnMut(&mut T, &mut T) -> bool>(&mut self, mut same_bucket: F) {
        if self.len <= 1 {
            return;
        }
        let base = self.as_mut_ptr();
        let mut gap = Gap::at(self, 1);
        while gap.end < gap.len {
            unsafe {
                let is_duplicate = same_bucket(&mut *base.add(gap.end), &mut *base.add(gap.start - 1));
                gap.advance(!is_duplicate);
            }
        }
    }

    pub fn dedup(&mut self)
    where
        T: PartialEq,
    {
        self.dedup_by(|a, b| *a == *b);
    }

    pub fn append(&mut self, other: &mut Vec<T>) {
        let count = other.len;
        self.reserve(count);
        unsafe {
            ptr::copy_nonoverlapping(other.as_ptr(), self.as_mut_ptr().add(self.len), count);
            other.len = 0;
        }
        self.len += count;
    }

    #[track_caller]
    pub fn split_off(&mut self, at: usize) -> Vec<T> {
        let len = self.len;
        if at > len {
            panic!("`at` split index (is {at}) should be <= len (is {len})");
        }
        let mut other = Vec::with_capacity(len - at);
        unsafe {
            ptr::copy_nonoverlapping(self.as_ptr().add(at), other.as_mut_ptr(), len - at);
            other.len = len - at;
        }
        self.len = at;
        other
    }

    pub fn extend_from_slice(&mut self, other: &[T])
    where
        T: Clone,
    {
        self.reserve(other.len());
        for item in other {
            self.push(item.clone());
        }
    }

    pub fn resize(&mut self, new_len: usize, value: T)
    where
        T: Clone,
    {
        if new_len <= self.len {
            self.truncate(new_len);
            return;
        }
        self.reserve(new_len - self.len);
        while self.len + 1 < new_len {
            self.push(value.clone());
        }
        self.push(value);
    }

    pub fn resize_with<F: FnMut() -> T>(&mut self, new_len: usize, mut f: F) {
        if new_len <= self.len {
            self.truncate(new_len);
            return;
        }
        self.reserve(new_len - self.len);
        while self.len < new_len {
            self.push(f());
        }
    }
}

#[track_caller]
fn capacity_overflow() -> ! {
    panic!("capacity overflow")
}

#[doc(hidden)]
pub fn from_array<T, const N: usize>(array: [T; N]) -> Vec<T> {
    Vec::from(array)
}

pub fn from_elem<T: Clone>(elem: T, n: usize) -> Vec<T> {
    let mut vec = Vec::with_capacity(n);
    vec.resize(n, elem);
    vec
}

impl<T> Drop for Vec<T> {
    fn drop(&mut self) {
        let _allocation = Allocation { buf: self.buf, cap: self.cap };
        unsafe { ptr::drop_in_place(self.as_mut_slice() as *mut [T]) };
    }
}

impl<T> Deref for Vec<T> {
    type Target = [T];

    fn deref(&self) -> &[T] {
        self.as_slice()
    }
}

impl<T> DerefMut for Vec<T> {
    fn deref_mut(&mut self) -> &mut [T] {
        self.as_mut_slice()
    }
}

impl<T, I: SliceIndex<[T]>> Index<I> for Vec<T> {
    type Output = I::Output;

    fn index(&self, index: I) -> &I::Output {
        Index::index(self.as_slice(), index)
    }
}

impl<T, I: SliceIndex<[T]>> IndexMut<I> for Vec<T> {
    fn index_mut(&mut self, index: I) -> &mut I::Output {
        IndexMut::index_mut(self.as_mut_slice(), index)
    }
}

impl<T> Borrow<[T]> for Vec<T> {
    fn borrow(&self) -> &[T] {
        self.as_slice()
    }
}

impl<T> BorrowMut<[T]> for Vec<T> {
    fn borrow_mut(&mut self) -> &mut [T] {
        self.as_mut_slice()
    }
}

impl<T: Clone> Clone for Vec<T> {
    fn clone(&self) -> Vec<T> {
        self.as_slice().to_vec()
    }
}

impl<T> Default for Vec<T> {
    fn default() -> Vec<T> {
        Vec::new()
    }
}

impl<T: PartialEq> PartialEq for Vec<T> {
    fn eq(&self, other: &Vec<T>) -> bool {
        self.as_slice() == other.as_slice()
    }
}

impl<T: PartialEq> PartialEq<[T]> for Vec<T> {
    fn eq(&self, other: &[T]) -> bool {
        self.as_slice() == other
    }
}

impl<'a, T: PartialEq> PartialEq<&'a [T]> for Vec<T> {
    fn eq(&self, other: &&'a [T]) -> bool {
        self.as_slice() == *other
    }
}

impl<T: PartialEq, const N: usize> PartialEq<[T; N]> for Vec<T> {
    fn eq(&self, other: &[T; N]) -> bool {
        self.as_slice() == other.as_slice()
    }
}

impl<T: Eq> Eq for Vec<T> {}

impl<T: PartialOrd> PartialOrd for Vec<T> {
    fn partial_cmp(&self, other: &Vec<T>) -> Option<Ordering> {
        self.as_slice().partial_cmp(other.as_slice())
    }
}

impl<T: Ord> Ord for Vec<T> {
    fn cmp(&self, other: &Vec<T>) -> Ordering {
        self.as_slice().cmp(other.as_slice())
    }
}

impl<T: fmt::Debug> fmt::Debug for Vec<T> {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        fmt::Debug::fmt(self.as_slice(), f)
    }
}

impl<T, const N: usize> From<[T; N]> for Vec<T> {
    fn from(array: [T; N]) -> Vec<T> {
        let mut vec = Vec::with_capacity(N);
        for item in array {
            vec.push(item);
        }
        vec
    }
}

impl<'a, T: Clone> From<&'a [T]> for Vec<T> {
    fn from(items: &'a [T]) -> Vec<T> {
        items.to_vec()
    }
}

impl<T> FromIterator<T> for Vec<T> {
    fn from_iter<I: IntoIterator<Item = T>>(iter: I) -> Vec<T> {
        let mut vec = Vec::new();
        vec.extend(iter);
        vec
    }
}

impl<T> Extend<T> for Vec<T> {
    fn extend<I: IntoIterator<Item = T>>(&mut self, iter: I) {
        for item in iter {
            self.push(item);
        }
    }
}

impl<'a, T: Copy + 'a> Extend<&'a T> for Vec<T> {
    fn extend<I: IntoIterator<Item = &'a T>>(&mut self, iter: I) {
        for item in iter {
            self.push(*item);
        }
    }
}

pub struct IntoIter<T> {
    buf: *const T,
    cap: usize,
    front: usize,
    back: usize,
}

unsafe impl<T: Send> Send for IntoIter<T> {}
unsafe impl<T: Sync> Sync for IntoIter<T> {}
impl<T: UnwindSafe> UnwindSafe for IntoIter<T> {}

impl<T> IntoIterator for Vec<T> {
    type Item = T;
    type IntoIter = IntoIter<T>;

    fn into_iter(self) -> IntoIter<T> {
        let iter = IntoIter { buf: self.buf, cap: self.cap, front: 0, back: self.len };
        mem::forget(self);
        iter
    }
}

impl<'a, T> IntoIterator for &'a Vec<T> {
    type Item = &'a T;
    type IntoIter = slice::Iter<'a, T>;

    fn into_iter(self) -> slice::Iter<'a, T> {
        self.as_slice().iter()
    }
}

impl<'a, T> IntoIterator for &'a mut Vec<T> {
    type Item = &'a mut T;
    type IntoIter = slice::IterMut<'a, T>;

    fn into_iter(self) -> slice::IterMut<'a, T> {
        self.as_mut_slice().iter_mut()
    }
}

impl<T> IntoIter<T> {
    pub fn as_slice(&self) -> &[T] {
        unsafe { slice::from_raw_parts(self.buf.add(self.front), self.back - self.front) }
    }
}

impl<T: fmt::Debug> fmt::Debug for IntoIter<T> {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_tuple("IntoIter").field(&self.as_slice()).finish()
    }
}

impl<T> Iterator for IntoIter<T> {
    type Item = T;

    fn next(&mut self) -> Option<T> {
        if self.front == self.back {
            return None;
        }
        self.front += 1;
        unsafe { Some(ptr::read(self.buf.add(self.front - 1))) }
    }

    fn size_hint(&self) -> (usize, Option<usize>) {
        (self.back - self.front, Some(self.back - self.front))
    }
}

impl<T> DoubleEndedIterator for IntoIter<T> {
    fn next_back(&mut self) -> Option<T> {
        if self.front == self.back {
            return None;
        }
        self.back -= 1;
        unsafe { Some(ptr::read(self.buf.add(self.back))) }
    }
}

impl<T> ExactSizeIterator for IntoIter<T> {}

impl<T> Drop for IntoIter<T> {
    fn drop(&mut self) {
        let _allocation = Allocation { buf: self.buf, cap: self.cap };
        unsafe {
            let rest = slice::from_raw_parts_mut(self.buf.add(self.front) as *mut T, self.back - self.front);
            ptr::drop_in_place(rest as *mut [T]);
        }
    }
}
