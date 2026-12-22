pub use core::str::*;

use crate::string::String;

impl str {
    pub fn to_ascii_uppercase(&self) -> String {
        let mut result = String::from(self);
        result.make_ascii_uppercase();
        result
    }

    pub fn to_ascii_lowercase(&self) -> String {
        let mut result = String::from(self);
        result.make_ascii_lowercase();
        result
    }

    // Case maps only ASCII letters; other characters keep their case
    pub fn to_uppercase(&self) -> String {
        self.to_ascii_uppercase()
    }

    pub fn to_lowercase(&self) -> String {
        self.to_ascii_lowercase()
    }

    pub fn repeat(&self, n: usize) -> String {
        let mut result = String::with_capacity(self.len() * n);
        for _ in 0..n {
            result.push_str(self);
        }
        result
    }

    pub fn replace(&self, from: &str, to: &str) -> String {
        let mut result = String::new();
        if from.is_empty() {
            for ch in self.chars() {
                result.push_str(to);
                result.push(ch);
            }
            result.push_str(to);
            return result;
        }
        let mut rest = self;
        while let Some(at) = rest.find(from) {
            result.push_str(&rest[..at]);
            result.push_str(to);
            rest = &rest[at + from.len()..];
        }
        result.push_str(rest);
        result
    }
}
