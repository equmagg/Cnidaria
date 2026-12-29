#include <stdatomic.h>
#include <stddef.h>
#include <stdint.h>
#include <string.h>
#if defined(__linux__)
#include <sched.h>
#endif

// The functions of libatomic that compiled code calls where the target has no short sequence of instructions

typedef unsigned char __atomic_byte;
typedef unsigned short __atomic_half;
typedef long long __atomic_wide;

// Every image of a process has to take the same lock for an object, so these belong to the C library alone
static atomic_flag __atomic_locks[64];

static atomic_flag* __atomic_lock(const volatile void* address)
{
    atomic_flag* lock = &__atomic_locks[((uintptr_t)address >> 3) % (sizeof(__atomic_locks) / sizeof(__atomic_locks[0]))];
    while (atomic_flag_test_and_set_explicit(lock, memory_order_acquire))
    {
#if defined(__linux__)
        sched_yield();
#endif
    }
    return lock;
}

static void __atomic_unlock(atomic_flag* lock)
{
    atomic_flag_clear_explicit(lock, memory_order_release);
}

int __atomic_is_lock_free(size_t size, const volatile void* address)
{
    return (size == 1 || size == 2 || size == 4 || size == 8 && ATOMIC_LLONG_LOCK_FREE != 0) && (uintptr_t)address % size == 0;
}

void __atomic_load(size_t size, const volatile void* address, void* result, int order)
{
    atomic_flag* lock = __atomic_lock(address);
    memcpy(result, (const void*)address, size);
    __atomic_unlock(lock);
}

void __atomic_store(size_t size, volatile void* address, const void* value, int order)
{
    atomic_flag* lock = __atomic_lock(address);
    memcpy((void*)address, value, size);
    __atomic_unlock(lock);
}

void __atomic_exchange(size_t size, volatile void* address, const void* value, void* result, int order)
{
    atomic_flag* lock = __atomic_lock(address);
    memcpy(result, (const void*)address, size);
    memcpy((void*)address, value, size);
    __atomic_unlock(lock);
}

int __atomic_compare_exchange(size_t size, volatile void* address, void* expected, const void* desired, int success, int failure)
{
    atomic_flag* lock = __atomic_lock(address);
    int is_expected = memcmp((const void*)address, expected, size) == 0;
    if (is_expected)
        memcpy((void*)address, desired, size);
    else
        memcpy(expected, (const void*)address, size);
    __atomic_unlock(lock);
    return is_expected;
}

#if defined(__riscv)

// Only words have instructions, so the others change the word around them

#define NARROW_WORD(address) ((volatile unsigned int*)((uintptr_t)(address) & ~(uintptr_t)3))
#define NARROW_SHIFT(address) ((unsigned int)((uintptr_t)(address) & 3) * 8)

#define DEFINE_NARROW_UPDATE(name, type, size, result) \
    type __atomic_##name##_##size(volatile type* address, type value, int order) \
    { \
        volatile unsigned int* word = NARROW_WORD(address); \
        unsigned int shift = NARROW_SHIFT(address); \
        unsigned int mask = (unsigned int)(type)~0 << shift; \
        unsigned int old = __atomic_load_n(word, __ATOMIC_RELAXED); \
        while (!__atomic_compare_exchange_n(word, &old, (old & ~mask) | (unsigned int)(type)(result) << shift, 1, __ATOMIC_SEQ_CST, __ATOMIC_RELAXED)) \
            ; \
        return (type)(old >> shift); \
    }

#define DEFINE_NARROW(type, size) \
    DEFINE_NARROW_UPDATE(exchange, type, size, value) \
    DEFINE_NARROW_UPDATE(fetch_add, type, size, (old >> shift) + value) \
    type __atomic_fetch_and_##size(volatile type* address, type value, int order) \
    { \
        unsigned int shift = NARROW_SHIFT(address); \
        unsigned int kept = ~((unsigned int)(type)~0 << shift); \
        return (type)(__atomic_fetch_and(NARROW_WORD(address), kept | (unsigned int)value << shift, __ATOMIC_SEQ_CST) >> shift); \
    } \
    type __atomic_fetch_or_##size(volatile type* address, type value, int order) \
    { \
        unsigned int shift = NARROW_SHIFT(address); \
        return (type)(__atomic_fetch_or(NARROW_WORD(address), (unsigned int)value << shift, __ATOMIC_SEQ_CST) >> shift); \
    } \
    type __atomic_fetch_xor_##size(volatile type* address, type value, int order) \
    { \
        unsigned int shift = NARROW_SHIFT(address); \
        return (type)(__atomic_fetch_xor(NARROW_WORD(address), (unsigned int)value << shift, __ATOMIC_SEQ_CST) >> shift); \
    } \
    type __sync_val_compare_and_swap_##size(volatile type* address, type expected, type desired, int order) \
    { \
        volatile unsigned int* word = NARROW_WORD(address); \
        unsigned int shift = NARROW_SHIFT(address); \
        unsigned int mask = (unsigned int)(type)~0 << shift; \
        unsigned int old = __atomic_load_n(word, __ATOMIC_RELAXED); \
        do \
        { \
            if ((type)(old >> shift) != expected) \
            { \
                __atomic_thread_fence(__ATOMIC_SEQ_CST); \
                break; \
            } \
        } while (!__atomic_compare_exchange_n(word, &old, (old & ~mask) | (unsigned int)desired << shift, 1, __ATOMIC_SEQ_CST, __ATOMIC_RELAXED)); \
        return (type)(old >> shift); \
    }

DEFINE_NARROW(__atomic_byte, 1)
DEFINE_NARROW(__atomic_half, 2)

#endif

#if __SIZEOF_POINTER__ == 4

#if defined(__i386__)

__atomic_wide __sync_val_compare_and_swap_8(volatile __atomic_wide* address, __atomic_wide expected, __atomic_wide desired, int order)
{
    unsigned int low = (unsigned int)expected, high = (unsigned int)((unsigned long long)expected >> 32);
    __asm__ volatile(
        "lock cmpxchg8b qword ptr [%[address]]"
        : [low] "+&{eax}"(low), [high] "+&{edx}"(high)
        : [address] "{esi}"(address), [desired_low] "{ebx}"((unsigned int)desired), [desired_high] "{ecx}"((unsigned int)((unsigned long long)desired >> 32))
        : "cc", "memory");
    return (__atomic_wide)((unsigned long long)high << 32 | low);
}

__atomic_wide __atomic_load_8(volatile __atomic_wide* address, int order)
{
    // An exchange would write, which constants do not allow
    union { double value; __atomic_wide bits; } cell;
    __asm__ volatile("movsd %[value], qword ptr [%[address]]" : [value] "={xmm0}"(cell.value) : [address] "r"(address) : "memory");
    return cell.bits;
}

#elif defined(__arm__)

__atomic_wide __sync_val_compare_and_swap_8(volatile __atomic_wide* address, __atomic_wide expected, __atomic_wide desired, int order)
{
    unsigned int low, high, failed;
    __atomic_thread_fence(__ATOMIC_SEQ_CST);
    do
    {
        // ldrexd r2, r3, [r0]
        __asm__ volatile(".word 0xe1b02f9f" : [low] "={r2}"(low), [high] "={r3}"(high) : [address] "{r0}"(address) : "memory");
        if (low != (unsigned int)expected || high != (unsigned int)((unsigned long long)expected >> 32))
            break;
        // strexd r1, r2, r3, [r0]
        __asm__ volatile(
            ".word 0xe1a01f92"
            : [failed] "=&{r1}"(failed)
            : [address] "{r0}"(address), [low] "{r2}"((unsigned int)desired), [high] "{r3}"((unsigned int)((unsigned long long)desired >> 32))
            : "memory");
    } while (failed != 0);
    __atomic_thread_fence(__ATOMIC_SEQ_CST);
    return (__atomic_wide)((unsigned long long)high << 32 | low);
}

__atomic_wide __atomic_load_8(volatile __atomic_wide* address, int order)
{
    unsigned int low, high;
    // ldrexd r2, r3, [r0]
    __asm__ volatile(".word 0xe1b02f9f" : [low] "={r2}"(low), [high] "={r3}"(high) : [address] "{r0}"(address) : "memory");
    __atomic_thread_fence(__ATOMIC_SEQ_CST);
    return (__atomic_wide)((unsigned long long)high << 32 | low);
}

#else

__atomic_wide __sync_val_compare_and_swap_8(volatile __atomic_wide* address, __atomic_wide expected, __atomic_wide desired, int order)
{
    atomic_flag* lock = __atomic_lock(address);
    __atomic_wide old = *address;
    if (old == expected)
        *address = desired;
    __atomic_unlock(lock);
    return old;
}

__atomic_wide __atomic_load_8(volatile __atomic_wide* address, int order)
{
    atomic_flag* lock = __atomic_lock(address);
    __atomic_wide value = *address;
    __atomic_unlock(lock);
    return value;
}

#endif

#define DEFINE_WIDE_UPDATE(name, result) \
    __atomic_wide __atomic_##name##_8(volatile __atomic_wide* address, __atomic_wide value, int order) \
    { \
        __atomic_wide old = __atomic_load_8(address, __ATOMIC_RELAXED); \
        for (;;) \
        { \
            __atomic_wide found = __sync_val_compare_and_swap_8(address, old, (__atomic_wide)(result), order); \
            if (found == old) \
                return old; \
            old = found; \
        } \
    }

DEFINE_WIDE_UPDATE(exchange, value)
DEFINE_WIDE_UPDATE(fetch_add, (unsigned long long)old + (unsigned long long)value)
DEFINE_WIDE_UPDATE(fetch_and, old & value)
DEFINE_WIDE_UPDATE(fetch_or, old | value)
DEFINE_WIDE_UPDATE(fetch_xor, old ^ value)

void __atomic_store_8(volatile __atomic_wide* address, __atomic_wide value, int order)
{
    __atomic_exchange_8(address, value, order);
}

#endif
