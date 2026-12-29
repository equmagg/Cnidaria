#include <stdatomic.h>
#include <stdlib.h>
#if defined(__linux__)
#include <pthread.h>
#endif

// The compiler tests the first byte itself before it calls any of the functions below
struct __cxa_guard
{
    _Atomic unsigned char is_initialized;
    unsigned char is_running;
};

#if defined(__linux__)
static pthread_mutex_t __guard_mutex = PTHREAD_MUTEX_INITIALIZER;
static pthread_cond_t __guard_change = PTHREAD_COND_INITIALIZER;
#endif

// One thread initializes the variable while the others wait for it to succeed or give up
int __cxa_guard_acquire(long long* address)
{
    struct __cxa_guard* guard = (struct __cxa_guard*)address;
#if defined(__linux__)
    pthread_mutex_lock(&__guard_mutex);
    while (guard->is_running)
        pthread_cond_wait(&__guard_change, &__guard_mutex);
#endif
    int is_first = !guard->is_initialized;
    guard->is_running = (unsigned char)is_first;
#if defined(__linux__)
    pthread_mutex_unlock(&__guard_mutex);
#endif
    return is_first;
}

static void __finish_guard(struct __cxa_guard* guard, int is_initialized)
{
#if defined(__linux__)
    pthread_mutex_lock(&__guard_mutex);
#endif
    guard->is_running = 0;
    if (is_initialized)
        atomic_store_explicit(&guard->is_initialized, 1, memory_order_release);
#if defined(__linux__)
    pthread_mutex_unlock(&__guard_mutex);
    pthread_cond_broadcast(&__guard_change);
#endif
}

void __cxa_guard_release(long long* address)
{
    __finish_guard((struct __cxa_guard*)address, 1);
}

void __cxa_guard_abort(long long* address)
{
    __finish_guard((struct __cxa_guard*)address, 0);
}

// Any thread can change the counts of shared pointers
void __cxa_add_reference(volatile int* count)
{
    atomic_fetch_add_explicit(count, 1, memory_order_relaxed);
}

int __cxa_remove_reference(volatile int* count)
{
    return atomic_fetch_sub_explicit(count, 1, memory_order_acq_rel) - 1;
}

int __cxa_add_reference_if_alive(volatile int* count)
{
    int current = atomic_load_explicit(count, memory_order_relaxed);
    while (current != 0)
    {
        if (atomic_compare_exchange_weak_explicit(count, &current, current + 1, memory_order_relaxed, memory_order_relaxed))
            return current + 1;
    }
    return 0;
}

void __cxa_pure_virtual(void)
{
    abort();
}
