use core::alloc::Layout;
use core::any::Any;
use core::cmp::Ordering;
use core::fmt;
use core::mem;
use core::ops::{Deref, DerefMut};
use core::panic::UnwindSafe;
use core::ptr;

use crate::alloc::{alloc, dealloc, handle_alloc_error};

#[lang = "owned_box"]
pub struct Box<T: ?Sized>(*const T);

unsafe impl<T: Send + ?Sized> Send for Box<T> {}
unsafe impl<T: Sync + ?Sized> Sync for Box<T> {}
impl<T: UnwindSafe + ?Sized> UnwindSafe for Box<T> {}

impl<T> Box<T> {
    pub fn new(x: T) -> Box<T> {
        let layout = Layout::new::<T>();
        let pointer = if layout.size() == 0 {
            layout.align() as *mut T
        } else {
            let raw = unsafe { alloc(layout) };
            if raw.is_null() {
                handle_alloc_error(layout);
            }
            raw as *mut T
        };
        unsafe { ptr::write(pointer, x) };
        Box(pointer)
    }

    pub fn into_inner(boxed: Box<T>) -> T {
        let raw = Box::into_raw(boxed);
        let value = unsafe { ptr::read(raw) };
        let layout = Layout::new::<T>();
        if layout.size() != 0 {
            unsafe { dealloc(raw as *mut u8, layout) };
        }
        value
    }
}

impl<T: ?Sized> Box<T> {
    pub unsafe fn from_raw(raw: *mut T) -> Box<T> {
        Box(raw)
    }

    pub fn into_raw(boxed: Box<T>) -> *mut T {
        let raw = boxed.0 as *mut T;
        mem::forget(boxed);
        raw
    }

    pub fn leak<'a>(boxed: Box<T>) -> &'a mut T {
        unsafe { &mut *Box::into_raw(boxed) }
    }
}

impl<T: ?Sized> Deref for Box<T> {
    type Target = T;

    fn deref(&self) -> &T {
        unsafe { &*self.0 }
    }
}

impl<T: ?Sized> DerefMut for Box<T> {
    fn deref_mut(&mut self) -> &mut T {
        unsafe { &mut *(self.0 as *mut T) }
    }
}

// Frees the allocation of a box once its content is dropped, even when that panics
struct Allocation<T: ?Sized>(*mut Box<T>);

impl<T: ?Sized> Drop for Allocation<T> {
    fn drop(&mut self) {
        unsafe { box_free(self.0) };
    }
}

impl<T: ?Sized> Drop for Box<T> {
    fn drop(&mut self) {
        let _allocation = Allocation(self as *mut Box<T>);
        unsafe { ptr::drop_in_place(self.0 as *mut T) };
    }
}

// Frees the allocation of a box whose content is already dropped or moved out
#[lang = "box_free"]
unsafe fn box_free<T: ?Sized>(boxed: *mut Box<T>) {
    unsafe {
        let raw = (*boxed).0;
        let layout = Layout::for_value(&*raw);
        if layout.size() != 0 {
            dealloc(raw as *mut u8, layout);
        }
    }
}

impl<T: Clone> Clone for Box<T> {
    fn clone(&self) -> Box<T> {
        Box::new((**self).clone())
    }
}

impl<T: Default> Default for Box<T> {
    fn default() -> Box<T> {
        Box::new(T::default())
    }
}

impl<T> From<T> for Box<T> {
    fn from(value: T) -> Box<T> {
        Box::new(value)
    }
}

impl<T: ?Sized + PartialEq> PartialEq for Box<T> {
    fn eq(&self, other: &Box<T>) -> bool {
        **self == **other
    }
}

impl<T: ?Sized + Eq> Eq for Box<T> {}

impl<T: ?Sized + PartialOrd> PartialOrd for Box<T> {
    fn partial_cmp(&self, other: &Box<T>) -> Option<Ordering> {
        (**self).partial_cmp(&**other)
    }
}

impl<T: ?Sized + Ord> Ord for Box<T> {
    fn cmp(&self, other: &Box<T>) -> Ordering {
        (**self).cmp(&**other)
    }
}

impl<T: ?Sized + fmt::Display> fmt::Display for Box<T> {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        fmt::Display::fmt(&**self, f)
    }
}

impl<T: ?Sized + fmt::Debug> fmt::Debug for Box<T> {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        fmt::Debug::fmt(&**self, f)
    }
}

impl<I: Iterator + ?Sized> Iterator for Box<I> {
    type Item = I::Item;

    fn next(&mut self) -> Option<I::Item> {
        (**self).next()
    }
}

macro_rules! downcast_impls {
    ($($object:ty),*) => {
        $(
            impl Box<$object> {
                pub fn downcast<T: Any>(self) -> Result<Box<T>, Self> {
                    if (*self).is::<T>() { Ok(unsafe { Box::from_raw(Box::into_raw(self) as *mut T) }) } else { Err(self) }
                }
            }
        )*
    };
}

downcast_impls! { dyn Any, dyn Any + Send, dyn Any + Send + Sync }
