// Every inclusion follows the current state of NDEBUG
#undef assert
#if defined(NDEBUG)
#define assert(...) ((void)0)
#elif defined(__cplusplus)
#define assert(...) (static_cast<bool>(__VA_ARGS__) ? (void)0 : __assert_fail(#__VA_ARGS__, __FILE__, __LINE__, __func__))
#else
#define assert(...) ((__VA_ARGS__) ? (void)0 : __assert_fail(#__VA_ARGS__, __FILE__, __LINE__, __func__))
#endif

#ifndef __ASSERT_H
#define __ASSERT_H

#if defined(__cplusplus)
extern "C" {
#endif

void __assert_fail(const char* condition, const char* file, unsigned int line, const char* function);

#if defined(__cplusplus)
}
#endif

#endif
