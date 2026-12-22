#include <stdlib.h>

struct __cxa_guard
{
    _Atomic unsigned char is_initialized;
    volatile int lock;
};

#if defined(__linux__)
void __libc_lock(volatile int* word);
void __libc_unlock(volatile int* word);
#define __GUARD_LOCK(guard) __libc_lock(&(guard)->lock)
#define __GUARD_UNLOCK(guard) __libc_unlock(&(guard)->lock)
#else
#define __GUARD_LOCK(guard) ((void)0)
#define __GUARD_UNLOCK(guard) ((void)0)
#endif

// The lock stays taken while the first caller initializes the variable
int __cxa_guard_acquire(long long* address)
{
    struct __cxa_guard* guard = (struct __cxa_guard*)address;
    __GUARD_LOCK(guard);
    if (guard->is_initialized == 0)
        return 1;
    __GUARD_UNLOCK(guard);
    return 0;
}

void __cxa_guard_release(long long* address)
{
    struct __cxa_guard* guard = (struct __cxa_guard*)address;
    guard->is_initialized = 1;
    __GUARD_UNLOCK(guard);
}

void __cxa_pure_virtual(void)
{
    abort();
}
