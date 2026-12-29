use core::any::Any;
use core::fmt;
use core::intrinsics;
use core::mem;
use core::panic::{Location, PanicInfo};
use core::ptr;

use crate::boxed::Box;
use crate::format;
use crate::io;
use crate::panic::PanicHookInfo;
use crate::thread;

type Payload = Box<dyn Any + Send>;
type Hook = Box<dyn Fn(&PanicHookInfo<'_>) + Sync + Send + 'static>;

// Plain statics are enough while std cannot start a thread
static mut PANICS: usize = 0;
static mut IS_IN_HOOK: bool = false;
static mut HOOK: Option<Hook> = None;

pub fn is_panicking() -> bool {
    unsafe { PANICS != 0 }
}

pub fn replace_hook(hook: Option<Hook>) -> Option<Hook> {
    if is_panicking() {
        panic!("cannot modify the panic hook from a panicking thread");
    }
    unsafe { mem::replace(&mut HOOK, hook) }
}

fn report(message: fmt::Arguments<'_>, location: &Location<'_>) {
    io::report(format_args!("\nthread 'main' panicked at {}:\n{}\n", location, message));
}

pub fn default_hook(info: &PanicHookInfo<'_>) {
    if let Some(location) = info.location() {
        report(format_args!("{}", info.payload_as_str().unwrap_or("Box<dyn Any>")), location);
    }
}

fn abort_unwinding() -> ! {
    io::report(format_args!("thread caused non-unwinding panic. aborting.\n"));
    intrinsics::abort()
}

#[lang = "panic_impl"]
fn begin_panic(info: &PanicInfo<'_>) -> ! {
    let message = info.message();
    let location = match info.location() {
        Some(location) => location,
        None => intrinsics::abort(),
    };
    unsafe {
        if IS_IN_HOOK {
            io::report(format_args!("panicked at {}:\n{}\nthread panicked while processing panic. aborting.\n", location, message));
            intrinsics::abort();
        }
        // A panic that ends the program may come from a failed allocation, so it is reported without one
        if !info.can_unwind() && HOOK.is_none() {
            report(format_args!("{}", message), location);
            abort_unwinding();
        }
    }
    match message.as_str() {
        Some(text) => begin(text, location, info.can_unwind()),
        None => begin(format!("{}", message), location, info.can_unwind()),
    }
}

pub fn begin<M: Any + Send>(payload: M, location: &Location<'_>, can_unwind: bool) -> ! {
    unsafe {
        PANICS += 1;
        IS_IN_HOOK = true;
        let info = PanicHookInfo::new(&payload, location);
        match &HOOK {
            Some(hook) => (**hook)(&info),
            None => default_hook(&info),
        }
        IS_IN_HOOK = false;
    }
    if !can_unwind {
        abort_unwinding();
    }
    raise(Box::new(payload))
}

pub fn resume(payload: Payload) -> ! {
    unsafe { PANICS += 1 };
    raise(payload)
}

struct Attempt<F, R> {
    body: Option<F>,
    result: Option<thread::Result<R>>,
}

pub fn catch<F: FnOnce() -> R, R>(body: F) -> thread::Result<R> {
    fn run<F: FnOnce() -> R, R>(data: *mut u8) {
        let attempt = unsafe { &mut *(data as *mut Attempt<F, R>) };
        if let Some(body) = attempt.body.take() {
            attempt.result = Some(Ok(body()));
        }
    }

    fn rescue<F: FnOnce() -> R, R>(data: *mut u8, exception: *mut u8) {
        let attempt = unsafe { &mut *(data as *mut Attempt<F, R>) };
        attempt.result = Some(Err(unsafe { take_payload(exception as *mut Header) }));
        unsafe { PANICS -= 1 };
    }

    let mut attempt = Attempt { body: Some(body), result: None };
    unsafe { intrinsics::catch_unwind(run::<F, R>, &mut attempt as *mut Attempt<F, R> as *mut u8, rescue::<F, R>) };
    match attempt.result {
        Some(result) => result,
        None => intrinsics::abort(),
    }
}

#[lang = "start"]
fn start(main: fn()) -> i32 {
    match catch(main) {
        Ok(()) => 0,
        Err(_) => 101,
    }
}

// "MOZ\0RUST"
const CLASS: u64 = 0x4d4f5a00_52555354;

#[cfg(all(target_os = "windows", target_arch = "x86_64"))]
const PRIVATE_WORDS: usize = 6;
#[cfg(all(not(target_os = "windows"), target_arch = "x86_64"))]
const PRIVATE_WORDS: usize = 2;
#[cfg(any(target_arch = "x86", target_arch = "riscv64", target_arch = "riscv32", target_arch = "aarch64", target_arch = "arm"))]
const PRIVATE_WORDS: usize = 2;
#[cfg(not(any(target_arch = "x86_64", target_arch = "x86", target_arch = "riscv64", target_arch = "riscv32", target_arch = "aarch64", target_arch = "arm")))]
const PRIVATE_WORDS: usize = 3;

#[repr(C)]
struct Header {
    class: u64,
    cleanup: extern "C" fn(i32, *mut Header),
    private: [usize; PRIVATE_WORDS],
}

#[repr(C)]
struct Exception {
    header: Header,
    payload: Payload,
}

fn fail(message: &str) -> ! {
    io::report(format_args!("fatal runtime error: {}, aborting\n", message));
    intrinsics::abort()
}

// Another language deletes an exception it caught through this
extern "C" fn discard(_reason: i32, _header: *mut Header) {
    fail("Rust panics must be rethrown")
}

fn raise(payload: Payload) -> ! {
    let exception = Exception { header: Header { class: CLASS, cleanup: discard, private: [0; PRIVATE_WORDS] }, payload };
    let header = Box::into_raw(Box::new(exception)) as *mut Header;
    unsafe { throw(header) };
    fail("failed to initiate panic")
}

unsafe fn take_payload(header: *mut Header) -> Payload {
    unsafe {
        if (*header).class != CLASS {
            _Unwind_DeleteException(header);
            fail("Rust cannot catch foreign exceptions");
        }
        Box::into_inner(Box::from_raw(header as *mut Exception)).payload
    }
}

unsafe extern "C" {
    fn _Unwind_DeleteException(header: *mut Header);
}

// The tables have no entry for a call that must not unwind
fn stop_unwinding(header: *mut Header) -> ! {
    if unsafe { PANICS } > 1 {
        core::panicking::panic_in_cleanup()
    }
    core::panicking::panic_cannot_unwind(header as *mut u8)
}

#[cfg(any(target_arch = "x86_64", target_arch = "x86", target_arch = "riscv64", target_arch = "riscv32", target_arch = "aarch64", target_arch = "arm"))]
mod tables {
    use super::Header;

    #[cfg(any(target_arch = "riscv64", target_arch = "riscv32"))]
    const REGISTERS: (i32, i32) = (10, 11);
    #[cfg(target_arch = "x86")]
    const REGISTERS: (i32, i32) = (0, 2);
    #[cfg(not(any(target_arch = "riscv64", target_arch = "riscv32", target_arch = "x86")))]
    const REGISTERS: (i32, i32) = (0, 1);

    const FATAL_PHASE1_ERROR: i32 = 3;
    const HANDLER_FOUND: i32 = 6;
    const INSTALL_CONTEXT: i32 = 7;
    const CONTINUE_UNWIND: i32 = 8;

    const SEARCH_PHASE: i32 = 1;
    const FORCE_UNWIND: i32 = 8;

    const OMITTED: i32 = 0xff;

    unsafe extern "C-unwind" {
        fn _Unwind_RaiseException(header: *mut Header) -> i32;
    }

    unsafe extern "C" {
        fn _Unwind_GetLanguageSpecificData(context: *mut u8) -> *const u8;
        fn _Unwind_GetRegionStart(context: *mut u8) -> usize;
        fn _Unwind_GetIPInfo(context: *mut u8, is_before_instruction: *mut i32) -> usize;
        fn _Unwind_SetGR(context: *mut u8, register: i32, value: usize);
        fn _Unwind_SetIP(context: *mut u8, value: usize);
        fn __unwind_read_uleb(place: *mut *const u8) -> usize;
        fn __unwind_read_sleb(place: *mut *const u8) -> isize;
        fn __unwind_read_encoded(place: *mut *const u8, encoding: i32, base: usize) -> usize;
    }

    pub unsafe fn throw(header: *mut Header) {
        unsafe { _Unwind_RaiseException(header) };
    }

    unsafe fn read_byte(place: &mut *const u8) -> i32 {
        unsafe {
            let value = **place;
            *place = place.add(1);
            value as i32
        }
    }

    unsafe fn personality(version: i32, actions: i32, header: *mut Header, context: *mut u8) -> i32 {
        if version != 1 {
            return FATAL_PHASE1_ERROR;
        }

        unsafe {
            let mut place = _Unwind_GetLanguageSpecificData(context);
            if place.is_null() {
                return CONTINUE_UNWIND;
            }
            let function = _Unwind_GetRegionStart(context);
            let mut is_before_instruction = 0;
            let mut pc = _Unwind_GetIPInfo(context, &mut is_before_instruction) - function;
            if is_before_instruction == 0 {
                pc -= 1;
            }

            let mut pad_base = function;
            let encoding = read_byte(&mut place);
            if encoding != OMITTED {
                pad_base = __unwind_read_encoded(&mut place, encoding, 0);
            }
            if read_byte(&mut place) != OMITTED {
                __unwind_read_uleb(&mut place);
            }
            let encoding = read_byte(&mut place);
            let length = __unwind_read_uleb(&mut place);
            let actions_table = place.add(length);

            let mut is_covered = false;
            let mut landing_pad = 0;
            let mut action = 0;
            while !is_covered && (place as usize) < actions_table as usize {
                let start = __unwind_read_encoded(&mut place, encoding, 0);
                let length = __unwind_read_encoded(&mut place, encoding, 0);
                landing_pad = __unwind_read_encoded(&mut place, encoding, 0);
                action = __unwind_read_uleb(&mut place);
                if pc < start {
                    break;
                }
                is_covered = pc - start < length;
            }

            if !is_covered {
                super::stop_unwinding(header);
            }
            if landing_pad == 0 {
                return CONTINUE_UNWIND;
            }

            // The only clause of a Rust function catches everything
            let mut selector = 0;
            if action != 0 && actions & FORCE_UNWIND == 0 {
                let mut entry = actions_table.add(action - 1);
                loop {
                    let filter = __unwind_read_sleb(&mut entry);
                    let next = entry;
                    let distance = __unwind_read_sleb(&mut entry);
                    if filter > 0 {
                        selector = filter as usize;
                        break;
                    }
                    if distance == 0 {
                        break;
                    }
                    entry = next.offset(distance);
                }
            }
            if actions & SEARCH_PHASE != 0 {
                return if selector == 0 { CONTINUE_UNWIND } else { HANDLER_FOUND };
            }

            _Unwind_SetGR(context, REGISTERS.0, header as usize);
            _Unwind_SetGR(context, REGISTERS.1, selector);
            _Unwind_SetIP(context, pad_base + landing_pad);
            INSTALL_CONTEXT
        }
    }

    #[cfg(not(all(target_os = "windows", target_arch = "x86_64")))]
    #[lang = "eh_personality"]
    #[unsafe(no_mangle)]
    extern "C" fn rust_eh_personality(version: i32, actions: i32, _class: u64, header: *mut Header, context: *mut u8) -> i32 {
        unsafe { personality(version, actions, header, context) }
    }

    #[cfg(all(target_os = "windows", target_arch = "x86_64"))]
    extern "C" fn itanium_personality(version: i32, actions: i32, _class: u64, header: *mut Header, context: *mut u8) -> i32 {
        unsafe { personality(version, actions, header, context) }
    }

    #[cfg(all(target_os = "windows", target_arch = "x86_64"))]
    unsafe extern "C-unwind" {
        fn _GCC_specific_handler(record: *mut u8, frame: *mut u8, original: *mut u8, dispatcher: *mut u8,
            personality: extern "C" fn(i32, i32, u64, *mut Header, *mut u8) -> i32) -> i32;
    }

    // Windows x64 calls the personality through its own interface, and the unwinder leaves from within it
    #[cfg(all(target_os = "windows", target_arch = "x86_64"))]
    #[lang = "eh_personality"]
    #[unsafe(no_mangle)]
    extern "C-unwind" fn rust_eh_personality(record: *mut u8, frame: *mut u8, original: *mut u8, dispatcher: *mut u8) -> i32 {
        unsafe { _GCC_specific_handler(record, frame, original, dispatcher, itanium_personality) }
    }
}

// The register bytecode finds the landing pads itself and asks the language only what its personality would decide
#[cfg(not(any(target_arch = "x86_64", target_arch = "x86", target_arch = "riscv64", target_arch = "riscv32", target_arch = "aarch64", target_arch = "arm")))]
mod tables {
    use super::Header;

    #[repr(C)]
    struct Language {
        can_catch: extern "C" fn(*mut Header, *const u8) -> i32,
        terminate: extern "C" fn(*mut Header),
    }

    static LANGUAGE: Language = Language { can_catch, terminate };

    unsafe extern "C-unwind" {
        fn __unwind_raise(header: *mut Header, language: *const Language) -> i32;
    }

    extern "C" fn can_catch(_header: *mut Header, _clause: *const u8) -> i32 {
        0
    }

    extern "C" fn terminate(header: *mut Header) {
        super::stop_unwinding(header)
    }

    pub unsafe fn throw(header: *mut Header) {
        const FATAL_PHASE1_ERROR: i32 = 3;
        if unsafe { __unwind_raise(header, &LANGUAGE) } == FATAL_PHASE1_ERROR {
            super::stop_unwinding(header);
        }
    }

    #[lang = "eh_personality"]
    #[unsafe(no_mangle)]
    extern "C" fn rust_eh_personality() {}
}

use tables::throw;
