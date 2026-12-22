use core::fmt;

#[cfg(target_os = "linux")]
use core::arch::asm;

#[cfg(all(target_os = "linux", target_arch = "x86_64"))]
unsafe fn write(descriptor: i32, data: *const u8, len: usize) -> isize {
    let result: isize;
    unsafe {
        asm!("syscall", inlateout("rax") 1isize => result, in("rdi") descriptor as isize, in("rsi") data, in("rdx") len,
            lateout("rcx") _, lateout("r11") _, options(nostack));
    }
    result
}

#[cfg(all(target_os = "linux", target_arch = "x86_64"))]
pub fn exit(code: i32) -> ! {
    unsafe { asm!("syscall", in("rax") 231isize, in("rdi") code as isize, options(noreturn, nostack)) }
}

#[cfg(all(target_os = "linux", target_arch = "x86"))]
unsafe fn write(descriptor: i32, data: *const u8, len: usize) -> isize {
    let result: isize;
    unsafe {
        asm!("int 0x80", inlateout("eax") 4isize => result, in("ebx") descriptor as isize, in("ecx") data, in("edx") len, options(nostack));
    }
    result
}

#[cfg(all(target_os = "linux", target_arch = "x86"))]
pub fn exit(code: i32) -> ! {
    unsafe { asm!("int 0x80", in("eax") 252isize, in("ebx") code as isize, options(noreturn, nostack)) }
}

#[cfg(all(target_os = "linux", target_arch = "aarch64"))]
unsafe fn write(descriptor: i32, data: *const u8, len: usize) -> isize {
    let result: isize;
    unsafe {
        asm!("svc 0", inlateout("x0") descriptor as isize => result, in("x1") data, in("x2") len, in("x8") 64isize, options(nostack));
    }
    result
}

#[cfg(all(target_os = "linux", target_arch = "aarch64"))]
pub fn exit(code: i32) -> ! {
    unsafe { asm!("svc 0", in("x0") code as isize, in("x8") 94isize, options(noreturn, nostack)) }
}

#[cfg(all(target_os = "linux", target_arch = "arm"))]
unsafe fn write(descriptor: i32, data: *const u8, len: usize) -> isize {
    let result: isize;
    unsafe {
        asm!("svc 0", inlateout("r0") descriptor as isize => result, in("r1") data, in("r2") len, in("r7") 4isize, options(nostack));
    }
    result
}

#[cfg(all(target_os = "linux", target_arch = "arm"))]
pub fn exit(code: i32) -> ! {
    unsafe { asm!("svc 0", in("r0") code as isize, in("r7") 248isize, options(noreturn, nostack)) }
}

#[cfg(all(target_os = "linux", any(target_arch = "riscv64", target_arch = "riscv32")))]
unsafe fn write(descriptor: i32, data: *const u8, len: usize) -> isize {
    let result: isize;
    unsafe {
        asm!("ecall", inlateout("a0") descriptor as isize => result, in("a1") data, in("a2") len, in("a7") 64isize, options(nostack));
    }
    result
}

#[cfg(all(target_os = "linux", any(target_arch = "riscv64", target_arch = "riscv32")))]
pub fn exit(code: i32) -> ! {
    unsafe { asm!("ecall", in("a0") code as isize, in("a7") 94isize, options(noreturn, nostack)) }
}

#[cfg(target_os = "windows")]
unsafe extern "C" {
    #[link_name = "write"]
    fn c_write(descriptor: i32, data: *const u8, len: usize) -> isize;
    #[link_name = "exit"]
    fn c_exit(code: i32) -> !;
}

#[cfg(target_os = "windows")]
unsafe fn write(descriptor: i32, data: *const u8, len: usize) -> isize {
    unsafe { c_write(descriptor, data, len) }
}

#[cfg(not(any(target_os = "linux", target_os = "windows")))]
unsafe extern "C" {
    fn putchar(character: i32) -> i32;
    #[link_name = "exit"]
    fn c_exit(code: i32) -> !;
}

// Without an OS the C library's console is the only output, and it keeps partial UTF-8 sequences between calls
#[cfg(not(any(target_os = "linux", target_os = "windows")))]
unsafe fn write(_descriptor: i32, data: *const u8, len: usize) -> isize {
    let mut i = 0;
    while i < len {
        if unsafe { putchar(*data.add(i) as i32) } < 0 {
            return -1;
        }
        i += 1;
    }
    len as isize
}

#[cfg(not(target_os = "linux"))]
pub fn exit(code: i32) -> ! {
    unsafe { c_exit(code) }
}

pub fn write_all(descriptor: i32, bytes: &[u8]) -> fmt::Result {
    let mut done = 0;
    while done < bytes.len() {
        let written = unsafe { write(descriptor, bytes.as_ptr().add(done), bytes.len() - done) };
        if written <= 0 {
            return Err(fmt::Error);
        }
        done += written as usize;
    }
    Ok(())
}
