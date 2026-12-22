use crate::clone::Clone;
use crate::cmp::PartialOrd;
use crate::iter::{DoubleEndedIterator, ExactSizeIterator, Iterator};
use crate::mem;
use crate::ops::{Range, RangeFrom, RangeInclusive};

pub trait Step: Clone + PartialOrd + Sized {
    // The number of successor steps from start to end, exact when it fits a usize
    fn steps_between(start: &Self, end: &Self) -> (usize, Option<usize>);
    fn forward(start: Self, count: usize) -> Self;
    fn backward(start: Self, count: usize) -> Self;
}

macro_rules! step_integer_impls {
    ($($t:ty => $u:ty),*) => {
        $(
            impl Step for $t {
                fn steps_between(start: &$t, end: &$t) -> (usize, Option<usize>) {
                    if *start <= *end {
                        let steps = (*end).wrapping_sub(*start) as $u as usize;
                        (steps, Some(steps))
                    } else {
                        (0, Some(0))
                    }
                }

                fn forward(start: $t, count: usize) -> $t {
                    start.wrapping_add(count as $t)
                }

                fn backward(start: $t, count: usize) -> $t {
                    start.wrapping_sub(count as $t)
                }
            }
        )*
    };
}

step_integer_impls!(u8 => u8, u16 => u16, u32 => u32, u64 => u64, usize => usize, i8 => u8, i16 => u16, i32 => u32, i64 => u64, isize => usize);

macro_rules! step_wide_integer_impls {
    ($($t:ty => $u:ty),*) => {
        $(
            impl Step for $t {
                fn steps_between(start: &$t, end: &$t) -> (usize, Option<usize>) {
                    if *start <= *end {
                        let steps = (*end).wrapping_sub(*start) as $u;
                        if steps <= usize::MAX as $u { (steps as usize, Some(steps as usize)) } else { (usize::MAX, None) }
                    } else {
                        (0, Some(0))
                    }
                }

                fn forward(start: $t, count: usize) -> $t {
                    start.wrapping_add(count as $t)
                }

                fn backward(start: $t, count: usize) -> $t {
                    start.wrapping_sub(count as $t)
                }
            }
        )*
    };
}

step_wide_integer_impls!(u128 => u128, i128 => u128);

impl Step for char {
    fn steps_between(start: &char, end: &char) -> (usize, Option<usize>) {
        let (start, end) = (*start as u32, *end as u32);
        if start <= end {
            let mut steps = end - start;
            if start < 0xD800 && 0xE000 <= end {
                steps -= 0x800;
            }
            (steps as usize, Some(steps as usize))
        } else {
            (0, Some(0))
        }
    }

    fn forward(start: char, count: usize) -> char {
        let mut value = start as u32 + count as u32;
        if (start as u32) < 0xD800 && 0xD800 <= value {
            value += 0x800;
        }
        unsafe { mem::transmute::<u32, char>(value) }
    }

    fn backward(start: char, count: usize) -> char {
        let mut value = start as u32 - count as u32;
        if 0xE000 <= (start as u32) && value < 0xE000 {
            value -= 0x800;
        }
        unsafe { mem::transmute::<u32, char>(value) }
    }
}

impl<A: Step> Iterator for Range<A> {
    type Item = A;

    fn next(&mut self) -> Option<A> {
        if self.start < self.end {
            let next = Step::forward(self.start.clone(), 1);
            Some(mem::replace(&mut self.start, next))
        } else {
            None
        }
    }

    fn size_hint(&self) -> (usize, Option<usize>) {
        Step::steps_between(&self.start, &self.end)
    }
}

impl<A: Step> DoubleEndedIterator for Range<A> {
    fn next_back(&mut self) -> Option<A> {
        if self.start < self.end {
            self.end = Step::backward(self.end.clone(), 1);
            Some(self.end.clone())
        } else {
            None
        }
    }
}

impl<A: Step> ExactSizeIterator for Range<A> {}

impl<A: Step> Iterator for RangeFrom<A> {
    type Item = A;

    fn next(&mut self) -> Option<A> {
        let next = Step::forward(self.start.clone(), 1);
        Some(mem::replace(&mut self.start, next))
    }

    fn size_hint(&self) -> (usize, Option<usize>) {
        (usize::MAX, None)
    }
}

impl<A: Step> Iterator for RangeInclusive<A> {
    type Item = A;

    fn next(&mut self) -> Option<A> {
        if self.exhausted || !(self.start <= self.end) {
            return None;
        }
        if self.start < self.end {
            let next = Step::forward(self.start.clone(), 1);
            Some(mem::replace(&mut self.start, next))
        } else {
            self.exhausted = true;
            Some(self.start.clone())
        }
    }

    fn size_hint(&self) -> (usize, Option<usize>) {
        if self.exhausted || !(self.start <= self.end) {
            return (0, Some(0));
        }
        let (steps, exact) = Step::steps_between(&self.start, &self.end);
        (steps.wrapping_add(1), match exact { Some(n) if n < usize::MAX => Some(n + 1), _ => None })
    }
}

impl<A: Step> DoubleEndedIterator for RangeInclusive<A> {
    fn next_back(&mut self) -> Option<A> {
        if self.exhausted || !(self.start <= self.end) {
            return None;
        }
        if self.start < self.end {
            let previous = Step::backward(self.end.clone(), 1);
            Some(mem::replace(&mut self.end, previous))
        } else {
            self.exhausted = true;
            Some(self.end.clone())
        }
    }
}

impl<A: Step> ExactSizeIterator for RangeInclusive<A> {}
