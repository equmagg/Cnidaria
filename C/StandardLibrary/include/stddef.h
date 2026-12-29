#ifndef __STDDEF_H
#define __STDDEF_H

#if defined(_WIN64)
typedef unsigned long long size_t;
typedef long long ptrdiff_t;
#elif defined(__SIZEOF_POINTER__) && __SIZEOF_POINTER__ == 4
typedef unsigned int size_t;
typedef int ptrdiff_t;
#else
typedef unsigned long size_t;
typedef long ptrdiff_t;
#endif

#if !defined(__cplusplus)
#if defined(_WIN32)
typedef unsigned short wchar_t;
#elif defined(__arm__) || defined(__aarch64__)
typedef unsigned int wchar_t;
#else
typedef int wchar_t;
#endif
#endif

typedef struct { long long __integer; long double __floating; } max_align_t;

#define offsetof(type, member) __builtin_offsetof(type, member)

#ifndef NULL
#if defined(__cplusplus)
#define NULL __null
#else
#define NULL ((void*)0)
#endif
#endif

#endif
