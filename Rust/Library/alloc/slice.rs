pub use core::slice::*;

use core::borrow::Borrow;

use crate::string::String;
use crate::vec::Vec;

impl<T> [T] {
    pub fn to_vec(&self) -> Vec<T>
    where
        T: Clone,
    {
        let mut vec = Vec::with_capacity(self.len());
        for item in self {
            vec.push(item.clone());
        }
        vec
    }

    pub fn concat(&self) -> String
    where
        T: Borrow<str>,
    {
        self.join("")
    }

    pub fn join(&self, separator: &str) -> String
    where
        T: Borrow<str>,
    {
        let mut result = String::new();
        for (i, item) in self.iter().enumerate() {
            if i != 0 {
                result.push_str(separator);
            }
            result.push_str(item.borrow());
        }
        result
    }
}
