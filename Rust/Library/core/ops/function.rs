#[lang = "fn_once"]
pub trait FnOnce<Args> {
    type Output;
    fn call_once(self, args: Args) -> Self::Output;
}

#[lang = "fn_mut"]
pub trait FnMut<Args>: FnOnce<Args> {
    fn call_mut(&mut self, args: Args) -> <Self as FnOnce<Args>>::Output;
}

#[lang = "fn"]
pub trait Fn<Args>: FnMut<Args> {
    fn call(&self, args: Args) -> <Self as FnOnce<Args>>::Output;
}

impl<A, F: ?Sized + Fn<A>> Fn<A> for &F {
    fn call(&self, args: A) -> <F as FnOnce<A>>::Output {
        (**self).call(args)
    }
}

impl<A, F: ?Sized + Fn<A>> FnMut<A> for &F {
    fn call_mut(&mut self, args: A) -> <F as FnOnce<A>>::Output {
        (**self).call(args)
    }
}

impl<A, F: ?Sized + Fn<A>> FnOnce<A> for &F {
    type Output = <F as FnOnce<A>>::Output;
    fn call_once(self, args: A) -> <F as FnOnce<A>>::Output {
        (*self).call(args)
    }
}

impl<A, F: ?Sized + FnMut<A>> FnMut<A> for &mut F {
    fn call_mut(&mut self, args: A) -> <F as FnOnce<A>>::Output {
        (**self).call_mut(args)
    }
}

impl<A, F: ?Sized + FnMut<A>> FnOnce<A> for &mut F {
    type Output = <F as FnOnce<A>>::Output;
    fn call_once(self, args: A) -> <F as FnOnce<A>>::Output {
        (*self).call_mut(args)
    }
}
