use crate::fmt;

pub struct TypeId {
    hash: (u64, u64),
}

impl TypeId {
    pub fn of<T: ?Sized + 'static>() -> TypeId {
        TypeId { hash: crate::intrinsics::type_id::<T>() }
    }
}

impl Clone for TypeId {
    fn clone(&self) -> TypeId {
        *self
    }
}

impl Copy for TypeId {}

impl PartialEq for TypeId {
    fn eq(&self, other: &TypeId) -> bool {
        self.hash.0 == other.hash.0 && self.hash.1 == other.hash.1
    }
}

impl Eq for TypeId {}

impl fmt::Debug for TypeId {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(f, "TypeId(0x{:016x}{:016x})", self.hash.1, self.hash.0)
    }
}

pub trait Any: 'static {
    fn type_id(&self) -> TypeId;
}

impl<T: 'static + ?Sized> Any for T {
    fn type_id(&self) -> TypeId {
        TypeId::of::<T>()
    }
}

macro_rules! any_impls {
    ($($object:ty),*) => {
        $(
            impl $object {
                pub fn is<T: Any>(&self) -> bool {
                    self.type_id() == TypeId::of::<T>()
                }

                pub fn downcast_ref<T: Any>(&self) -> Option<&T> {
                    if self.is::<T>() { Some(unsafe { &*(self as *const Self as *const T) }) } else { None }
                }

                pub fn downcast_mut<T: Any>(&mut self) -> Option<&mut T> {
                    if self.is::<T>() { Some(unsafe { &mut *(self as *mut Self as *mut T) }) } else { None }
                }
            }

            impl fmt::Debug for $object {
                fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
                    f.write_str("Any { .. }")
                }
            }
        )*
    };
}

any_impls! { dyn Any, dyn Any + Send, dyn Any + Send + Sync }
