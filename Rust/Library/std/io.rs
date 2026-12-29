use crate::fmt;
use crate::sys;

const CAPACITY: usize = 512;

// Collects one print! call and hands it to the descriptor in as few writes as possible
struct Output {
    descriptor: i32,
    len: usize,
    buf: [u8; CAPACITY],
}

impl Output {
    fn flush(&mut self) -> fmt::Result {
        let result = sys::write_all(self.descriptor, &self.buf[..self.len]);
        self.len = 0;
        result
    }
}

impl fmt::Write for Output {
    fn write_str(&mut self, s: &str) -> fmt::Result {
        let bytes = s.as_bytes();
        if self.len + bytes.len() > CAPACITY {
            self.flush()?;
        }
        if bytes.len() > CAPACITY {
            return sys::write_all(self.descriptor, bytes);
        }
        self.buf[self.len..self.len + bytes.len()].copy_from_slice(bytes);
        self.len += bytes.len();
        Ok(())
    }
}

fn print_to(descriptor: i32, args: fmt::Arguments<'_>, label: &str) {
    let mut output = Output { descriptor, len: 0, buf: [0; CAPACITY] };
    let written = fmt::write(&mut output, args);
    if written.is_err() || output.flush().is_err() {
        panic!("failed printing to {}", label);
    }
}

// Tells about a panic, when nothing can be done about a failure to
pub(crate) fn report(args: fmt::Arguments<'_>) {
    let mut output = Output { descriptor: 2, len: 0, buf: [0; CAPACITY] };
    if fmt::write(&mut output, args).is_ok() {
        let _ = output.flush();
    }
}

#[doc(hidden)]
pub fn _print(args: fmt::Arguments<'_>) {
    print_to(1, args, "stdout");
}

#[doc(hidden)]
pub fn _eprint(args: fmt::Arguments<'_>) {
    print_to(2, args, "stderr");
}
