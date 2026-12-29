#[rustc_intrinsic]
pub fn abort() -> !;

// Tells whether the body panicked, in which case the handler got the exception
#[rustc_intrinsic]
pub unsafe fn catch_unwind(body: fn(*mut u8), data: *mut u8, handler: fn(*mut u8, *mut u8)) -> i32;

#[rustc_intrinsic]
pub fn caller_location() -> &'static crate::panic::Location<'static>;

#[rustc_intrinsic]
pub fn type_id<T: ?Sized>() -> (u64, u64);

#[rustc_intrinsic]
pub fn size_of<T>() -> usize;

#[rustc_intrinsic]
pub fn align_of<T>() -> usize;

#[rustc_intrinsic]
pub fn needs_drop<T: ?Sized>() -> bool;

#[rustc_intrinsic]
pub unsafe fn size_of_val<T: ?Sized>(ptr: *const T) -> usize;

#[rustc_intrinsic]
pub unsafe fn align_of_val<T: ?Sized>(ptr: *const T) -> usize;

#[rustc_intrinsic]
pub unsafe fn transmute<Src, Dst>(src: Src) -> Dst;

#[rustc_intrinsic]
pub unsafe fn read_via_copy<T>(pointer: *const T) -> T;

#[rustc_intrinsic]
pub unsafe fn write_via_move<T>(pointer: *mut T, value: T);

#[rustc_intrinsic]
pub unsafe fn offset<T>(pointer: *const T, count: isize) -> *const T;

#[rustc_intrinsic]
pub fn black_box<T>(value: T) -> T;

#[rustc_intrinsic]
pub fn slice_len<T>(slice: &[T]) -> usize;

#[rustc_intrinsic]
pub fn add_with_overflow<T>(x: T, y: T) -> (T, bool);

#[rustc_intrinsic]
pub fn sub_with_overflow<T>(x: T, y: T) -> (T, bool);

#[rustc_intrinsic]
pub fn mul_with_overflow<T>(x: T, y: T) -> (T, bool);

#[rustc_intrinsic]
pub fn sqrtf32(x: f32) -> f32;

#[rustc_intrinsic]
pub fn floorf32(x: f32) -> f32;

#[rustc_intrinsic]
pub fn ceilf32(x: f32) -> f32;

#[rustc_intrinsic]
pub fn roundf32(x: f32) -> f32;

#[rustc_intrinsic]
pub fn truncf32(x: f32) -> f32;

#[rustc_intrinsic]
pub fn fabsf32(x: f32) -> f32;

#[rustc_intrinsic]
pub fn expf32(x: f32) -> f32;

#[rustc_intrinsic]
pub fn exp2f32(x: f32) -> f32;

#[rustc_intrinsic]
pub fn logf32(x: f32) -> f32;

#[rustc_intrinsic]
pub fn log2f32(x: f32) -> f32;

#[rustc_intrinsic]
pub fn log10f32(x: f32) -> f32;

#[rustc_intrinsic]
pub fn powf32(x: f32, y: f32) -> f32;

#[rustc_intrinsic]
pub fn fmaf32(x: f32, y: f32, z: f32) -> f32;

#[rustc_intrinsic]
pub fn copysignf32(x: f32, y: f32) -> f32;

#[rustc_intrinsic]
pub fn minnumf32(x: f32, y: f32) -> f32;

#[rustc_intrinsic]
pub fn maxnumf32(x: f32, y: f32) -> f32;

#[rustc_intrinsic]
pub fn sqrtf64(x: f64) -> f64;

#[rustc_intrinsic]
pub fn floorf64(x: f64) -> f64;

#[rustc_intrinsic]
pub fn ceilf64(x: f64) -> f64;

#[rustc_intrinsic]
pub fn roundf64(x: f64) -> f64;

#[rustc_intrinsic]
pub fn truncf64(x: f64) -> f64;

#[rustc_intrinsic]
pub fn fabsf64(x: f64) -> f64;

#[rustc_intrinsic]
pub fn expf64(x: f64) -> f64;

#[rustc_intrinsic]
pub fn exp2f64(x: f64) -> f64;

#[rustc_intrinsic]
pub fn logf64(x: f64) -> f64;

#[rustc_intrinsic]
pub fn log2f64(x: f64) -> f64;

#[rustc_intrinsic]
pub fn log10f64(x: f64) -> f64;

#[rustc_intrinsic]
pub fn powf64(x: f64, y: f64) -> f64;

#[rustc_intrinsic]
pub fn fmaf64(x: f64, y: f64, z: f64) -> f64;

#[rustc_intrinsic]
pub fn copysignf64(x: f64, y: f64) -> f64;

#[rustc_intrinsic]
pub fn minnumf64(x: f64, y: f64) -> f64;

#[rustc_intrinsic]
pub fn maxnumf64(x: f64, y: f64) -> f64;
