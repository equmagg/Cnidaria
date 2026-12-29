#ifndef _UNWIND_H
#define _UNWIND_H

#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#define __UNWIND_ALIGNED alignas(16)
#else
#define __UNWIND_ALIGNED _Alignas(16)
#endif

typedef uintptr_t _Unwind_Word;
typedef intptr_t _Unwind_Sword;
typedef uintptr_t _Unwind_Ptr;
typedef uintptr_t _Unwind_Internal_Ptr;
typedef uint64_t _Unwind_Exception_Class;

typedef enum
{
    _URC_NO_REASON = 0,
    _URC_FOREIGN_EXCEPTION_CAUGHT = 1,
    _URC_FATAL_PHASE2_ERROR = 2,
    _URC_FATAL_PHASE1_ERROR = 3,
    _URC_NORMAL_STOP = 4,
    _URC_END_OF_STACK = 5,
    _URC_HANDLER_FOUND = 6,
    _URC_INSTALL_CONTEXT = 7,
    _URC_CONTINUE_UNWIND = 8
} _Unwind_Reason_Code;

typedef int _Unwind_Action;
#define _UA_SEARCH_PHASE 1
#define _UA_CLEANUP_PHASE 2
#define _UA_HANDLER_FRAME 4
#define _UA_FORCE_UNWIND 8
#define _UA_END_OF_STACK 16

struct _Unwind_Context;
struct _Unwind_Exception;

typedef void (*_Unwind_Exception_Cleanup_Fn)(_Unwind_Reason_Code reason, struct _Unwind_Exception* exception);

struct _Unwind_Exception
{
    __UNWIND_ALIGNED _Unwind_Exception_Class exception_class;
    _Unwind_Exception_Cleanup_Fn exception_cleanup;
#if defined(_WIN64)
    _Unwind_Word private_[6];
#else
    _Unwind_Word private_1;
    _Unwind_Word private_2;
#if !(defined(__x86_64__) || defined(__i386__) || defined(__riscv) || defined(__aarch64__) || defined(__arm__))
    _Unwind_Word private_3;
#endif
#endif
};

typedef _Unwind_Reason_Code (*_Unwind_Personality_Fn)(
    int version, _Unwind_Action actions, _Unwind_Exception_Class exception_class, struct _Unwind_Exception* exception, struct _Unwind_Context* context);

_Unwind_Reason_Code _Unwind_RaiseException(struct _Unwind_Exception* exception);
_Unwind_Reason_Code _Unwind_Resume_or_Rethrow(struct _Unwind_Exception* exception);
void _Unwind_Resume(struct _Unwind_Exception* exception);
void _Unwind_DeleteException(struct _Unwind_Exception* exception);

_Unwind_Word _Unwind_GetGR(struct _Unwind_Context* context, int index);
void _Unwind_SetGR(struct _Unwind_Context* context, int index, _Unwind_Word value);
_Unwind_Ptr _Unwind_GetIP(struct _Unwind_Context* context);
_Unwind_Ptr _Unwind_GetIPInfo(struct _Unwind_Context* context, int* is_before_instruction);
void _Unwind_SetIP(struct _Unwind_Context* context, _Unwind_Ptr value);
_Unwind_Word _Unwind_GetCFA(struct _Unwind_Context* context);
void* _Unwind_GetLanguageSpecificData(struct _Unwind_Context* context);
_Unwind_Ptr _Unwind_GetRegionStart(struct _Unwind_Context* context);
_Unwind_Ptr _Unwind_GetDataRelBase(struct _Unwind_Context* context);
_Unwind_Ptr _Unwind_GetTextRelBase(struct _Unwind_Context* context);

#undef __UNWIND_ALIGNED

#ifdef __cplusplus
}
#endif

#endif
