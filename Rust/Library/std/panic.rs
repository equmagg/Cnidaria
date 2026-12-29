use core::any::Any;
use core::fmt;

use crate::boxed::Box;
use crate::panicking;
use crate::string::String;
use crate::thread;

pub use core::panic::{AssertUnwindSafe, Location, RefUnwindSafe, UnwindSafe};

pub struct PanicHookInfo<'a> {
    payload: &'a (dyn Any + Send),
    location: &'a Location<'a>,
}

pub type PanicInfo<'a> = PanicHookInfo<'a>;

impl<'a> PanicHookInfo<'a> {
    pub(crate) fn new(payload: &'a (dyn Any + Send), location: &'a Location<'a>) -> Self {
        PanicHookInfo { payload, location }
    }

    pub fn payload(&self) -> &(dyn Any + Send) {
        self.payload
    }

    pub fn payload_as_str(&self) -> Option<&str> {
        if let Some(text) = self.payload.downcast_ref::<&'static str>() {
            Some(*text)
        } else if let Some(text) = self.payload.downcast_ref::<String>() {
            Some(text.as_str())
        } else {
            None
        }
    }

    pub fn location(&self) -> Option<&Location<'_>> {
        Some(self.location)
    }
}

impl fmt::Debug for PanicHookInfo<'_> {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("PanicHookInfo").field("payload", &self.payload).field("location", self.location).finish()
    }
}

impl fmt::Display for PanicHookInfo<'_> {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(f, "panicked at {}:", self.location)?;
        match self.payload_as_str() {
            Some(text) => write!(f, "\n{}", text),
            None => Ok(()),
        }
    }
}

pub fn catch_unwind<F: FnOnce() -> R + UnwindSafe, R>(f: F) -> thread::Result<R> {
    panicking::catch(f)
}

pub fn resume_unwind(payload: Box<dyn Any + Send>) -> ! {
    panicking::resume(payload)
}

#[track_caller]
pub fn panic_any<M: 'static + Any + Send>(msg: M) -> ! {
    panicking::begin(msg, Location::caller(), true)
}

pub fn set_hook(hook: Box<dyn Fn(&PanicHookInfo<'_>) + Sync + Send + 'static>) {
    drop(panicking::replace_hook(Some(hook)));
}

pub fn take_hook() -> Box<dyn Fn(&PanicHookInfo<'_>) + Sync + Send + 'static> {
    match panicking::replace_hook(None) {
        Some(hook) => hook,
        None => Box::new(panicking::default_hook),
    }
}
