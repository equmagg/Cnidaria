pub use core::fmt::*;

use crate::string::String;

pub fn format(args: Arguments<'_>) -> String {
    let mut output = String::new();
    let _ = Write::write_fmt(&mut output, args);
    output
}
