#include <stdlib.h>
#include <string.h>
#include <unwind.h>
#if defined(__linux__)
#include <link.h>
#endif

void _Unwind_DeleteException(struct _Unwind_Exception* exception)
{
    if (exception->exception_cleanup != NULL)
        exception->exception_cleanup(_URC_FOREIGN_EXCEPTION_CAUGHT, exception);
}

_Unwind_Reason_Code _Unwind_Resume_or_Rethrow(struct _Unwind_Exception* exception)
{
    return _Unwind_RaiseException(exception);
}

#if defined(__x86_64__) || defined(__i386__) || defined(__riscv) || defined(__aarch64__) || defined(__arm__)

// Encoded values

#define __ENCODING_OMIT 0xff
#define __ENCODING_INDIRECT 0x80

uintptr_t __unwind_read_uleb(const uint8_t** place)
{
    uintptr_t result = 0;
    unsigned shift = 0;
    uint8_t byte;
    do
    {
        byte = *(*place)++;
        if (shift < sizeof(result) * 8)
            result |= (uintptr_t)(byte & 0x7f) << shift;
        shift += 7;
    } while ((byte & 0x80) != 0);
    return result;
}

intptr_t __unwind_read_sleb(const uint8_t** place)
{
    uintptr_t result = 0;
    unsigned shift = 0;
    uint8_t byte;
    do
    {
        byte = *(*place)++;
        if (shift < sizeof(result) * 8)
            result |= (uintptr_t)(byte & 0x7f) << shift;
        shift += 7;
    } while ((byte & 0x80) != 0);
    if ((byte & 0x40) != 0 && shift < sizeof(result) * 8)
        result |= ~(uintptr_t)0 << shift;
    return (intptr_t)result;
}

#define __READ(type) \
    do \
    { \
        type value; \
        memcpy(&value, start, sizeof(value)); \
        *place += sizeof(value); \
        result = (uintptr_t)value; \
    } while (0)

uintptr_t __unwind_read_encoded(const uint8_t** place, int encoding, uintptr_t base)
{
    const uint8_t* start = *place;
    uintptr_t result = 0;
    if (encoding == __ENCODING_OMIT)
        return 0;

    if (encoding == 0x50)
    {
        const uintptr_t* aligned = (const uintptr_t*)(((uintptr_t)start + sizeof(uintptr_t) - 1) & ~(sizeof(uintptr_t) - 1));
        *place = (const uint8_t*)(aligned + 1);
        return *aligned;
    }

    switch (encoding & 0x0f)
    {
        case 0x00: __READ(uintptr_t); break;
        case 0x01: result = __unwind_read_uleb(place); break;
        case 0x02: __READ(uint16_t); break;
        case 0x03: __READ(uint32_t); break;
        case 0x04: __READ(uint64_t); break;
        case 0x09: result = (uintptr_t)__unwind_read_sleb(place); break;
        case 0x0a: __READ(int16_t); break;
        case 0x0b: __READ(int32_t); break;
        case 0x0c: __READ(int64_t); break;
        default: abort();
    }

    if (result == 0)
        return 0;
    switch (encoding & 0x70)
    {
        case 0x00: break;
        case 0x10: result += (uintptr_t)start; break;
        default: result += base; break;
    }
    return (encoding & __ENCODING_INDIRECT) != 0 ? *(const uintptr_t*)result : result;
}

#endif

#if defined(_WIN64) && defined(__x86_64__)

// The operating system unwinds, and asks the handlers of the frames what to do

#define __STATUS_THROW 0x20474343
#define __STATUS_UNWIND 0x21474343
#define __EXCEPTION_NONCONTINUABLE 0x01
#define __EXCEPTION_UNWIND 0x06
#define __EXCEPTION_TARGET_UNWIND 0x20
#define __EXCEPTION_CONTINUE_EXECUTION (-1)
#define __CONTINUE_SEARCH 1
#define __CONTEXT_ALL 0x10001f

struct __exception_record
{
    uint32_t code;
    uint32_t flags;
    struct __exception_record* next;
    void* address;
    uint32_t count;
    uintptr_t information[15];
};

struct __machine_context
{
    _Alignas(16) uint64_t home[6];
    uint32_t flags;
    uint8_t before[0x88 - 0x34];
    uint64_t rdx;
    uint64_t rbx;
    uint64_t rsp;
    uint8_t after[1232 - 0xa0];
};

struct __history_table
{
    uint64_t words[27];
};

struct __runtime_function
{
    uint32_t begin;
    uint32_t end;
    uint32_t unwind;
};

struct __dispatcher_context
{
    uintptr_t pc;
    uintptr_t image;
    const struct __runtime_function* function;
    uintptr_t frame;
    uintptr_t target;
    struct __machine_context* context;
    void* handler;
    void* handler_data;
    struct __history_table* history;
};

struct __exception_pointers
{
    struct __exception_record* record;
    struct __machine_context* context;
};

typedef int __exception_filter(struct __exception_pointers* exception);

extern void (*__imp_RaiseException)(uint32_t code, uint32_t flags, uint32_t count, const uintptr_t* arguments);
extern void (*__imp_RtlCaptureContext)(struct __machine_context* context);
extern void (*__imp_RtlUnwindEx)(void* frame, void* target, struct __exception_record* record, void* result, struct __machine_context* context, struct __history_table* history);
extern __exception_filter* (*__imp_SetUnhandledExceptionFilter)(__exception_filter* filter);

struct _Unwind_Context
{
    _Unwind_Word results[2];
    struct __dispatcher_context* dispatcher;
    uintptr_t pc;
};

static __exception_filter* next_filter;
static int has_filter;

// Lets the function that raised an exception nobody handles go on, which then ends the program its own way
static int filter_unhandled(struct __exception_pointers* exception)
{
    if (exception->record->code == __STATUS_THROW)
        return __EXCEPTION_CONTINUE_EXECUTION;
    return next_filter == NULL ? 0 : next_filter(exception);
}

_Unwind_Reason_Code _Unwind_RaiseException(struct _Unwind_Exception* exception)
{
    if (!has_filter)
    {
        has_filter = 1;
        next_filter = __imp_SetUnhandledExceptionFilter(filter_unhandled);
    }

    memset(exception->private_, 0, sizeof(exception->private_));
    uintptr_t argument = (uintptr_t)exception;
    __imp_RaiseException(__STATUS_THROW, 0, 1, &argument);
    return _URC_END_OF_STACK;
}

void _Unwind_Resume(struct _Unwind_Exception* exception)
{
    struct __exception_record record;
    struct __machine_context context;
    struct __history_table history;
    memset(&record, 0, sizeof(record));
    memset(&history, 0, sizeof(history));
    record.code = __STATUS_THROW;
    record.flags = __EXCEPTION_NONCONTINUABLE;
    record.count = 4;
    record.information[0] = (uintptr_t)exception;
    record.information[1] = exception->private_[1];
    record.information[2] = exception->private_[2];
    record.information[3] = exception->private_[3];
    context.flags = __CONTEXT_ALL;
    __imp_RtlCaptureContext(&context);
    __imp_RtlUnwindEx((void*)exception->private_[1], (void*)exception->private_[2], &record, exception, &context, &history);
    abort();
}

// Runs a personality function for a frame as the operating system would run a handler
int _GCC_specific_handler(
    struct __exception_record* record, void* frame, struct __machine_context* original, struct __dispatcher_context* dispatcher, _Unwind_Personality_Fn personality)
{
    struct _Unwind_Exception* exception = (struct _Unwind_Exception*)record->information[0];

    // The way to the landing pad restores only the first result
    if ((record->flags & __EXCEPTION_TARGET_UNWIND) != 0)
    {
        dispatcher->context->rdx = record->information[3];
        return __CONTINUE_SEARCH;
    }

    // A cleanup stopped the unwinding at its frame, which goes on from there after the landing
    if (record->code == __STATUS_UNWIND)
    {
        if ((record->flags & __EXCEPTION_UNWIND) == 0 && record->information[1] == (uintptr_t)frame)
        {
            __imp_RtlUnwindEx(frame, (void*)record->information[2], record, exception, original, dispatcher->history);
            abort();
        }

        return __CONTINUE_SEARCH;
    }

    if (record->code != __STATUS_THROW)
        return __CONTINUE_SEARCH;

    struct _Unwind_Context context = { { 0, 0 }, dispatcher, dispatcher->pc };
    if ((record->flags & __EXCEPTION_UNWIND) != 0)
    {
        _Unwind_Reason_Code reason = personality(1, _UA_CLEANUP_PHASE, exception->exception_class, exception, &context);
        if (reason == _URC_CONTINUE_UNWIND)
            return __CONTINUE_SEARCH;
        if (reason != _URC_INSTALL_CONTEXT)
            abort();

        record->count = 4;
        record->information[1] = (uintptr_t)frame;
        record->information[2] = context.pc;
        record->information[3] = context.results[1];
        __imp_RaiseException(__STATUS_UNWIND, __EXCEPTION_NONCONTINUABLE, 4, record->information);
        abort();
    }

    _Unwind_Reason_Code reason = personality(1, _UA_SEARCH_PHASE, exception->exception_class, exception, &context);
    if (reason == _URC_CONTINUE_UNWIND)
        return __CONTINUE_SEARCH;
    if (reason != _URC_HANDLER_FOUND || personality(1, _UA_CLEANUP_PHASE | _UA_HANDLER_FRAME, exception->exception_class, exception, &context) != _URC_INSTALL_CONTEXT)
        abort();

    exception->private_[1] = record->information[1] = (uintptr_t)frame;
    exception->private_[2] = record->information[2] = context.pc;
    exception->private_[3] = record->information[3] = context.results[1];
    record->count = 4;
    __imp_RtlUnwindEx(frame, (void*)context.pc, record, exception, original, dispatcher->history);
    abort();
    return __CONTINUE_SEARCH;
}

_Unwind_Word _Unwind_GetGR(struct _Unwind_Context* context, int index)
{
    return context->results[index];
}

void _Unwind_SetGR(struct _Unwind_Context* context, int index, _Unwind_Word value)
{
    context->results[index] = value;
}

_Unwind_Word _Unwind_GetCFA(struct _Unwind_Context* context)
{
    return context->dispatcher->context->rsp;
}

void* _Unwind_GetLanguageSpecificData(struct _Unwind_Context* context)
{
    return context->dispatcher->handler_data;
}

_Unwind_Ptr _Unwind_GetRegionStart(struct _Unwind_Context* context)
{
    return context->dispatcher->image + context->dispatcher->function->begin;
}

_Unwind_Ptr _Unwind_GetIPInfo(struct _Unwind_Context* context, int* is_before_instruction)
{
    *is_before_instruction = 0;
    return context->pc;
}

#elif defined(_WIN32) && (defined(__aarch64__) || defined(__arm__))

// There are no unwind tables for these targets, so no exception finds a handler

struct _Unwind_Context
{
    uintptr_t pc;
};

_Unwind_Reason_Code _Unwind_RaiseException(struct _Unwind_Exception* exception)
{
    return _URC_END_OF_STACK;
}

void _Unwind_Resume(struct _Unwind_Exception* exception)
{
    abort();
}

_Unwind_Word _Unwind_GetGR(struct _Unwind_Context* context, int index)
{
    return 0;
}

void _Unwind_SetGR(struct _Unwind_Context* context, int index, _Unwind_Word value)
{
}

_Unwind_Word _Unwind_GetCFA(struct _Unwind_Context* context)
{
    return 0;
}

void* _Unwind_GetLanguageSpecificData(struct _Unwind_Context* context)
{
    return NULL;
}

_Unwind_Ptr _Unwind_GetRegionStart(struct _Unwind_Context* context)
{
    return 0;
}

_Unwind_Ptr _Unwind_GetIPInfo(struct _Unwind_Context* context, int* is_before_instruction)
{
    *is_before_instruction = 0;
    return context->pc;
}

#elif defined(__x86_64__) || defined(__i386__) || defined(__riscv) || defined(__aarch64__) || defined(__arm__)

// The numbers DWARF gives the registers
#if defined(__x86_64__)
#define __STACK_POINTER 7
#elif defined(__i386__)
#define __STACK_POINTER 4
#elif defined(__riscv)
#define __STACK_POINTER 2
#define __FIRST_FLOATING 32
#elif defined(__aarch64__)
#define __STACK_POINTER 31
#define __FIRST_FLOATING 64
#else
#define __STACK_POINTER 13
#define __FIRST_FLOATING 256
#endif

#if defined(__riscv_float_abi_single)
#define __FLOATING_SIZE 4
#else
#define __FLOATING_SIZE 8
#endif

#define __GENERAL_COUNT 32
#define __RULE_COUNT 64

// The assembly below knows the layout of the registers
struct _Unwind_Context
{
    uintptr_t general[__GENERAL_COUNT];
    uint64_t floating[32][2];
    uintptr_t pc;
    uintptr_t start;
    const void* data;
    int is_before_instruction;
};

enum
{
    __RULE_SAME,
    __RULE_UNDEFINED,
    __RULE_OFFSET,
    __RULE_VALUE_OFFSET,
    __RULE_REGISTER,
    __RULE_EXPRESSION,
    __RULE_VALUE_EXPRESSION
};

struct __rule
{
    intptr_t value;
    int kind;
};

// How to find the registers of the caller. The expression replaces the register and the offset of the frame if there is one
struct __row
{
    struct __rule rules[__RULE_COUNT];
    const uint8_t* expression;
    intptr_t offset;
    uintptr_t base;
};

struct __entry
{
    uintptr_t start;
    uintptr_t length;
    const void* data;
    _Unwind_Personality_Fn personality;
    const uint8_t* common;
    const uint8_t* common_end;
    const uint8_t* program;
    const uint8_t* program_end;
    uintptr_t code_alignment;
    intptr_t data_alignment;
    uintptr_t return_register;
    int pointer_encoding;
    int is_augmented;
    int is_signal;
};

struct __frame
{
    struct __entry entry;
    struct __row row;
    uintptr_t argument_size;
};

// The linker gives each module its own
extern const uint8_t __GNU_EH_FRAME_HDR[];

#if defined(__x86_64__)

#define __CAPTURE(context) \
    __asm__ volatile( \
        "mov qword ptr[%[to] + 24], rbx\n" \
        "mov qword ptr[%[to] + 48], rbp\n" \
        "mov qword ptr[%[to] + 56], rsp\n" \
        "mov qword ptr[%[to] + 96], r12\n" \
        "mov qword ptr[%[to] + 104], r13\n" \
        "mov qword ptr[%[to] + 112], r14\n" \
        "mov qword ptr[%[to] + 120], r15" \
        : : [to] "r"(context) : "memory")

static void enter(struct _Unwind_Context* context)
{
    __asm__ volatile(
        "mov rbx, qword ptr[rsi + 24]\n"
        "mov rbp, qword ptr[rsi + 48]\n"
        "mov r12, qword ptr[rsi + 96]\n"
        "mov r13, qword ptr[rsi + 104]\n"
        "mov r14, qword ptr[rsi + 112]\n"
        "mov r15, qword ptr[rsi + 120]\n"
        "mov rsp, qword ptr[rsi + 56]\n"
        "jmp rcx"
        : : "{rsi}"(context), "{rcx}"(context->pc), "{rax}"(context->general[0]), "{rdx}"(context->general[1]) : "memory");
}

#elif defined(__i386__)

#define __CAPTURE(context) \
    __asm__ volatile( \
        "mov dword ptr[%[to] + 12], ebx\n" \
        "mov dword ptr[%[to] + 16], esp\n" \
        "mov dword ptr[%[to] + 20], ebp\n" \
        "mov dword ptr[%[to] + 24], esi\n" \
        "mov dword ptr[%[to] + 28], edi" \
        : : [to] "r"(context) : "memory")

static void enter(struct _Unwind_Context* context)
{
    __asm__ volatile(
        "mov ebx, dword ptr[esi + 12]\n"
        "mov ebp, dword ptr[esi + 20]\n"
        "mov edi, dword ptr[esi + 28]\n"
        "mov esp, dword ptr[esi + 16]\n"
        "mov esi, dword ptr[esi + 24]\n"
        "jmp ecx"
        : : "{esi}"(context), "{ecx}"(context->pc), "{eax}"(context->general[0]), "{edx}"(context->general[2]) : "memory");
}

#elif defined(__riscv)

#if __riscv_xlen == 64
#define __STORE(register, place) "sd " #register ", " #place "\n"
#define __LOAD(register, place) "ld " #register ", " #place "\n"
#define __SAVED_REGISTERS(M) \
    M(sp, 16(t1)) M(s0, 64(t1)) M(s1, 72(t1)) M(s2, 144(t1)) M(s3, 152(t1)) M(s4, 160(t1)) M(s5, 168(t1)) \
    M(s6, 176(t1)) M(s7, 184(t1)) M(s8, 192(t1)) M(s9, 200(t1)) M(s10, 208(t1)) M(s11, 216(t1))
#define __SAVED_FLOATING(M) \
    M(fs0, 384(t1)) M(fs1, 400(t1)) M(fs2, 544(t1)) M(fs3, 560(t1)) M(fs4, 576(t1)) M(fs5, 592(t1)) \
    M(fs6, 608(t1)) M(fs7, 624(t1)) M(fs8, 640(t1)) M(fs9, 656(t1)) M(fs10, 672(t1)) M(fs11, 688(t1))
#else
#define __STORE(register, place) "sw " #register ", " #place "\n"
#define __LOAD(register, place) "lw " #register ", " #place "\n"
#define __SAVED_REGISTERS(M) \
    M(sp, 8(t1)) M(s0, 32(t1)) M(s1, 36(t1)) M(s2, 72(t1)) M(s3, 76(t1)) M(s4, 80(t1)) M(s5, 84(t1)) \
    M(s6, 88(t1)) M(s7, 92(t1)) M(s8, 96(t1)) M(s9, 100(t1)) M(s10, 104(t1)) M(s11, 108(t1))
#define __SAVED_FLOATING(M) \
    M(fs0, 256(t1)) M(fs1, 272(t1)) M(fs2, 416(t1)) M(fs3, 432(t1)) M(fs4, 448(t1)) M(fs5, 464(t1)) \
    M(fs6, 480(t1)) M(fs7, 496(t1)) M(fs8, 512(t1)) M(fs9, 528(t1)) M(fs10, 544(t1)) M(fs11, 560(t1))
#endif

#if defined(__riscv_float_abi_double)
#define __STORE_FLOATING(register, place) "fsd " #register ", " #place "\n"
#define __LOAD_FLOATING(register, place) "fld " #register ", " #place "\n"
#elif defined(__riscv_float_abi_single)
#define __STORE_FLOATING(register, place) "fsw " #register ", " #place "\n"
#define __LOAD_FLOATING(register, place) "flw " #register ", " #place "\n"
#else
#define __STORE_FLOATING(register, place)
#define __LOAD_FLOATING(register, place)
#endif

#define __CAPTURE(context) \
    __asm__ volatile("mv t1, %[to]\n" __SAVED_REGISTERS(__STORE) __SAVED_FLOATING(__STORE_FLOATING) "nop" : : [to] "r"(context) : "t1", "memory")

static void enter(struct _Unwind_Context* context)
{
    __asm__ volatile(
        __SAVED_FLOATING(__LOAD_FLOATING)
        __SAVED_REGISTERS(__LOAD)
        "jr t0"
        : : "{t1}"(context), "{t0}"(context->pc), "{a0}"(context->general[10]), "{a1}"(context->general[11]) : "memory");
}

#elif defined(__aarch64__)

#define __STORE(register, offset) "str " #register ", [%[to], #" #offset "]\n"
#define __LOAD(register, offset) "ldr " #register ", [x9, #" #offset "]\n"
#define __SAVED_REGISTERS(M) \
    M(x19, 152) M(x20, 160) M(x21, 168) M(x22, 176) M(x23, 184) M(x24, 192) M(x25, 200) M(x26, 208) M(x27, 216) M(x28, 224) M(x29, 232) \
    M(d8, 384) M(d9, 400) M(d10, 416) M(d11, 432) M(d12, 448) M(d13, 464) M(d14, 480) M(d15, 496)

#define __CAPTURE(context) \
    do \
    { \
        uintptr_t stack; \
        __asm__ volatile(__SAVED_REGISTERS(__STORE) "mov %[stack], sp" : [stack] "=&r"(stack) : [to] "r"(context) : "memory"); \
        (context)->general[__STACK_POINTER] = stack; \
    } while (0)

static void enter(struct _Unwind_Context* context)
{
    __asm__ volatile(
        __SAVED_REGISTERS(__LOAD)
        "ldr x11, [x9, #248]\n"
        "mov sp, x11\n"
        "br x10"
        : : "{x9}"(context), "{x10}"(context->pc), "{x0}"(context->general[0]), "{x1}"(context->general[1]) : "memory");
}

#else

#define __STORE(register, offset) "str " #register ", [%[to], #" #offset "]\n"
#define __LOAD(register, offset) "ldr " #register ", [r3, #" #offset "]\n"
#define __SAVED_REGISTERS(M) M(r4, 16) M(r5, 20) M(r6, 24) M(r7, 28) M(r8, 32) M(r9, 36) M(r10, 40) M(r11, 44)
#if defined(__SOFTFP__)
#define __STORE_FLOATING(register, offset)
#define __LOAD_FLOATING(register, offset)
#else
#define __STORE_FLOATING(register, offset) "vstr " #register ", [%[to], #" #offset "]\n"
#define __LOAD_FLOATING(register, offset) "vldr " #register ", [r3, #" #offset "]\n"
#endif
#define __SAVED_FLOATING(M) M(d8, 256) M(d9, 272) M(d10, 288) M(d11, 304) M(d12, 320) M(d13, 336) M(d14, 352) M(d15, 368)

#define __CAPTURE(context) \
    __asm__ volatile(__SAVED_REGISTERS(__STORE) __SAVED_FLOATING(__STORE_FLOATING) "str sp, [%[to], #52]" : : [to] "r"(context) : "memory")

static void enter(struct _Unwind_Context* context)
{
    __asm__ volatile(
        __SAVED_FLOATING(__LOAD_FLOATING)
        __SAVED_REGISTERS(__LOAD)
        "ldr sp, [r3, #52]\n"
        "bx r2"
        : : "{r3}"(context), "{r2}"(context->pc), "{r0}"(context->general[0]), "{r1}"(context->general[1]) : "memory");
}

#endif

// Finding the entry of a function

static const uint8_t* read_length(const uint8_t* place, const uint8_t** end)
{
    uintptr_t length = __unwind_read_encoded(&place, 0x03, 0);
    if (length == 0xffffffff)
        length = __unwind_read_encoded(&place, 0x04, 0);
    *end = place + length;
    return place;
}

// Reads what the functions of a unit share, and tells how the pointer to their exception tables is encoded
static int read_common(const uint8_t* place, struct __entry* entry)
{
    int data_encoding = __ENCODING_OMIT;
    place = read_length(place, &entry->common_end) + sizeof(int32_t);
    uint8_t version = *place++;
    const char* augmentation = (const char*)place;
    place += strlen(augmentation) + 1;
    entry->code_alignment = __unwind_read_uleb(&place);
    entry->data_alignment = __unwind_read_sleb(&place);
    entry->return_register = version == 1 ? *place++ : __unwind_read_uleb(&place);
    if (*augmentation == 'z')
    {
        uintptr_t size = __unwind_read_uleb(&place);
        const uint8_t* end = place + size;
        entry->is_augmented = 1;
        while (*++augmentation != 0)
        {
            switch (*augmentation)
            {
                case 'R':
                    entry->pointer_encoding = *place++;
                    break;
                case 'L':
                    data_encoding = *place++;
                    break;
                case 'P':
                {
                    int encoding = *place++;
                    entry->personality = (_Unwind_Personality_Fn)__unwind_read_encoded(&place, encoding, 0);
                    break;
                }
                case 'S':
                    entry->is_signal = 1;
                    break;
            }
        }
        place = end;
    }

    entry->common = place;
    return data_encoding;
}

static void read_entry(const uint8_t* place, struct __entry* entry)
{
    memset(entry, 0, sizeof(*entry));
    place = read_length(place, &entry->program_end);
    const uint8_t* distance = place;
    int data_encoding = read_common(distance - __unwind_read_encoded(&place, 0x03, 0), entry);
    entry->start = __unwind_read_encoded(&place, entry->pointer_encoding, 0);
    entry->length = __unwind_read_encoded(&place, entry->pointer_encoding & 0x0f, 0);
    if (entry->is_augmented)
    {
        uintptr_t size = __unwind_read_uleb(&place);
        const uint8_t* end = place + size;
        entry->data = (const void*)__unwind_read_encoded(&place, data_encoding, 0);
        place = end;
    }
    entry->program = place;
}

// Looks into the sorted table of a module
static int search_table(const uint8_t* header, uintptr_t pc, struct __entry* entry)
{
    const int sorted_table = 0x3b;
    if (header[0] != 1 || header[3] != sorted_table)
        return 0;

    const uint8_t* place = header + 4;
    uintptr_t base = (uintptr_t)header;
    __unwind_read_encoded(&place, header[1], base);
    size_t count = __unwind_read_encoded(&place, header[2], base);
    const int32_t* first = (const int32_t*)place;
    if (count == 0)
        return 0;

    while (count > 1)
    {
        size_t half = count / 2;
        if (base + (uintptr_t)(intptr_t)first[2 * half] <= pc)
        {
            first += 2 * half;
            count -= half;
        }
        else
        {
            count = half;
        }
    }

    read_entry(header + first[1], entry);
    return pc - entry->start < entry->length;
}

#if defined(__linux__)

struct __module_query
{
    uintptr_t pc;
    struct __entry* entry;
    int is_found;
};

static int search_module(struct dl_phdr_info* info, size_t size, void* data)
{
    struct __module_query* query = data;
    const uint8_t* header = NULL;
    int is_inside = 0;
    for (int i = 0; i < info->dlpi_phnum; i++)
    {
        const ElfW(Phdr)* segment = &info->dlpi_phdr[i];
        uintptr_t start = info->dlpi_addr + segment->p_vaddr;
        if (segment->p_type == PT_GNU_EH_FRAME)
            header = (const uint8_t*)start;
        else if (segment->p_type == PT_LOAD && query->pc - start < segment->p_memsz)
            is_inside = 1;
    }

    if (is_inside && header != NULL)
        query->is_found = search_table(header, query->pc, query->entry);
    return is_inside;
}

#endif

static int find_entry(uintptr_t pc, struct __entry* entry)
{
    if (search_table(__GNU_EH_FRAME_HDR, pc, entry))
        return 1;
#if defined(__linux__)
    struct __module_query query = { pc, entry, 0 };
    dl_iterate_phdr(search_module, &query);
    return query.is_found;
#else
    return 0;
#endif
}

// Running the rules of a function

static intptr_t evaluate(const uint8_t* place, const struct _Unwind_Context* context, intptr_t initial)
{
    enum { limit = 64 };
    intptr_t stack[limit];
    intptr_t* top = stack;
    uintptr_t size = __unwind_read_uleb(&place);
    const uint8_t* end = place + size;
    *top = initial;
    while (place < end)
    {
        uint8_t operation = *place++;
        intptr_t value = *top;
        if (top == stack + limit - 1)
            abort();
        if (operation >= 0x30 && operation <= 0x4f)
        {
            *++top = operation - 0x30;
            continue;
        }

        if (operation >= 0x70 && operation <= 0x8f)
        {
            *++top = (intptr_t)context->general[operation - 0x70] + __unwind_read_sleb(&place);
            continue;
        }

        switch (operation)
        {
            case 0x03: *++top = (intptr_t)__unwind_read_encoded(&place, 0x00, 0); break;
            case 0x06: *top = *(const intptr_t*)value; break;
            case 0x08: *++top = *place++; break;
            case 0x09: *++top = (int8_t)*place++; break;
            case 0x0a: *++top = (intptr_t)__unwind_read_encoded(&place, 0x02, 0); break;
            case 0x0b: *++top = (intptr_t)__unwind_read_encoded(&place, 0x0a, 0); break;
            case 0x0c: *++top = (intptr_t)__unwind_read_encoded(&place, 0x03, 0); break;
            case 0x0d: *++top = (intptr_t)__unwind_read_encoded(&place, 0x0b, 0); break;
            case 0x0e: *++top = (intptr_t)__unwind_read_encoded(&place, 0x04, 0); break;
            case 0x0f: *++top = (intptr_t)__unwind_read_encoded(&place, 0x0c, 0); break;
            case 0x10: *++top = (intptr_t)__unwind_read_uleb(&place); break;
            case 0x11: *++top = __unwind_read_sleb(&place); break;
            case 0x12: *++top = value; break;
            case 0x13: top--; break;
            case 0x14: value = top[-1]; *++top = value; break;
            case 0x16: *top = top[-1]; top[-1] = value; break;
            case 0x1a: *--top &= value; break;
            case 0x1c: *--top -= value; break;
            case 0x1e: *--top *= value; break;
            case 0x1f: *top = -value; break;
            case 0x20: *top = ~value; break;
            case 0x21: *--top |= value; break;
            case 0x22: *--top += value; break;
            case 0x23: *top += (intptr_t)__unwind_read_uleb(&place); break;
            case 0x24: top--; *top = (intptr_t)((uintptr_t)*top << value); break;
            case 0x25: top--; *top = (intptr_t)((uintptr_t)*top >> value); break;
            case 0x26: *--top >>= value; break;
            case 0x27: *--top ^= value; break;
            case 0x29: top--; *top = *top == value; break;
            case 0x2a: top--; *top = *top >= value; break;
            case 0x2b: top--; *top = *top > value; break;
            case 0x2c: top--; *top = *top <= value; break;
            case 0x2d: top--; *top = *top < value; break;
            case 0x2e: top--; *top = *top != value; break;
            case 0x96: break;
            default: abort();
        }
    }
    return *top;
}

// Gives the slot of a register, or NULL for one that no function has to save
static struct __rule* get_rule(struct __row* row, uintptr_t number)
{
    if (number < __GENERAL_COUNT)
        return &row->rules[number];
#if defined(__FIRST_FLOATING)
    if (number - __FIRST_FLOATING < __RULE_COUNT - __GENERAL_COUNT)
        return &row->rules[__GENERAL_COUNT + number - __FIRST_FLOATING];
#endif
    return NULL;
}

static void set_rule(struct __row* row, uintptr_t number, int kind, intptr_t value)
{
    struct __rule* rule = get_rule(row, number);
    if (rule == NULL)
        return;
    rule->kind = kind;
    rule->value = value;
}

static void reset_rule(struct __row* row, uintptr_t number, struct __row* initial)
{
    struct __rule* rule = get_rule(initial, number);
    if (rule != NULL)
        set_rule(row, number, rule->kind, rule->value);
}

// Follows the changes of the row up to an address and then returns NULL. A remembered row has a call of its own that returns where the row comes back
static const uint8_t* execute(const uint8_t* place, const uint8_t* end, struct __frame* frame, struct __row* initial, uintptr_t* current, uintptr_t pc)
{
    struct __row* row = &frame->row;
    const struct __entry* entry = &frame->entry;
    while (place < end)
    {
        uint8_t instruction = *place++;
        uintptr_t number = instruction & 0x3f;
        uintptr_t advance = 0;
        intptr_t offset;
        if (instruction >= 0xc0)
        {
            reset_rule(row, number, initial);
            continue;
        }

        if (instruction >= 0x80)
        {
            offset = (intptr_t)__unwind_read_uleb(&place) * entry->data_alignment;
            set_rule(row, number, __RULE_OFFSET, offset);
            continue;
        }

        if (instruction >= 0x40)
            instruction = 0x40;
        switch (instruction)
        {
            case 0x00:
                break;
            case 0x01:
                *current = __unwind_read_encoded(&place, entry->pointer_encoding, 0);
                break;
            case 0x02:
                advance = *place++;
                break;
            case 0x03:
                advance = __unwind_read_encoded(&place, 0x02, 0);
                break;
            case 0x04:
                advance = __unwind_read_encoded(&place, 0x03, 0);
                break;
            case 0x05:
            case 0x14:
                number = __unwind_read_uleb(&place);
                offset = (intptr_t)__unwind_read_uleb(&place) * entry->data_alignment;
                set_rule(row, number, instruction == 0x05 ? __RULE_OFFSET : __RULE_VALUE_OFFSET, offset);
                break;
            case 0x06:
                reset_rule(row, __unwind_read_uleb(&place), initial);
                break;
            case 0x07:
                set_rule(row, __unwind_read_uleb(&place), __RULE_UNDEFINED, 0);
                break;
            case 0x08:
                set_rule(row, __unwind_read_uleb(&place), __RULE_SAME, 0);
                break;
            case 0x09:
                number = __unwind_read_uleb(&place);
                set_rule(row, number, __RULE_REGISTER, (intptr_t)__unwind_read_uleb(&place));
                break;
            case 0x0a:
            {
                struct __row remembered = *row;
                place = execute(place, end, frame, initial, current, pc);
                if (place == NULL)
                    return NULL;
                *row = remembered;
                break;
            }
            case 0x0b:
                return place;
            case 0x0c:
                row->base = __unwind_read_uleb(&place);
                row->offset = (intptr_t)__unwind_read_uleb(&place);
                row->expression = NULL;
                break;
            case 0x0d:
                row->base = __unwind_read_uleb(&place);
                row->expression = NULL;
                break;
            case 0x0e:
                row->offset = (intptr_t)__unwind_read_uleb(&place);
                break;
            case 0x0f:
                row->expression = place;
                number = __unwind_read_uleb(&place);
                place += number;
                break;
            case 0x10:
            case 0x16:
                number = __unwind_read_uleb(&place);
                set_rule(row, number, instruction == 0x10 ? __RULE_EXPRESSION : __RULE_VALUE_EXPRESSION, (intptr_t)place);
                number = __unwind_read_uleb(&place);
                place += number;
                break;
            case 0x11:
            case 0x15:
                number = __unwind_read_uleb(&place);
                offset = __unwind_read_sleb(&place) * entry->data_alignment;
                set_rule(row, number, instruction == 0x11 ? __RULE_OFFSET : __RULE_VALUE_OFFSET, offset);
                break;
            case 0x12:
                row->base = __unwind_read_uleb(&place);
                row->offset = __unwind_read_sleb(&place) * entry->data_alignment;
                row->expression = NULL;
                break;
            case 0x13:
                row->offset = __unwind_read_sleb(&place) * entry->data_alignment;
                break;
            case 0x2e:
                frame->argument_size = __unwind_read_uleb(&place);
                break;
            case 0x40:
                advance = number;
                break;
            default:
                abort();
        }

        *current += advance * entry->code_alignment;
        if (*current > pc)
            return NULL;
    }
    return NULL;
}

static int find_frame(struct _Unwind_Context* context, struct __frame* frame, uintptr_t pc, uintptr_t limit)
{
    struct __entry* entry = &frame->entry;
    memset(frame, 0, sizeof(*frame));
    if (!find_entry(pc, entry))
        return 0;

    struct __row initial;
    uintptr_t current = entry->start;
    execute(entry->common, entry->common_end, frame, &frame->row, &current, limit);
    initial = frame->row;
    execute(entry->program, entry->program_end, frame, &initial, &current, limit);
    context->start = entry->start;
    context->data = entry->data;
    return 1;
}

// Goes on to the caller of a function, whose frame it finds as well
static int step(struct _Unwind_Context* context, struct __frame* frame)
{
    const struct _Unwind_Context callee = *context;
    const struct __row* row = &frame->row;
    uintptr_t base = row->expression != NULL ? (uintptr_t)evaluate(row->expression, &callee, 0) : callee.general[row->base] + (uintptr_t)row->offset;
    context->general[__STACK_POINTER] = base;
    for (int i = 0; i < __RULE_COUNT; i++)
    {
        const struct __rule* rule = &row->rules[i];
        uintptr_t place = 0;
        uintptr_t value = 0;
        switch (rule->kind)
        {
            case __RULE_OFFSET: place = base + (uintptr_t)rule->value; break;
            case __RULE_VALUE_OFFSET: value = base + (uintptr_t)rule->value; break;
            case __RULE_REGISTER: value = callee.general[rule->value]; break;
            case __RULE_EXPRESSION: place = (uintptr_t)evaluate((const uint8_t*)rule->value, &callee, (intptr_t)base); break;
            case __RULE_VALUE_EXPRESSION: value = (uintptr_t)evaluate((const uint8_t*)rule->value, &callee, (intptr_t)base); break;
            default: continue;
        }

        if (i < __GENERAL_COUNT)
            context->general[i] = place != 0 ? *(const uintptr_t*)place : value;
        else if (place != 0)
            memcpy(context->floating[i - __GENERAL_COUNT], (const void*)place, __FLOATING_SIZE);
    }

    if (row->rules[frame->entry.return_register].kind == __RULE_UNDEFINED)
        return 0;
    context->pc = context->general[frame->entry.return_register];
    context->is_before_instruction = frame->entry.is_signal;

    // The address behind a call can belong to the next function already
    uintptr_t pc = context->pc - (context->is_before_instruction ? 0 : 1);
    return context->pc != 0 && find_frame(context, frame, pc, pc);
}

// The rules at the end of the function that captures its registers also hold where it does so
#define __START(context, frame, function) \
    do \
    { \
        __CAPTURE(context); \
        if (!find_frame(context, frame, (uintptr_t)(function), ~(uintptr_t)0)) \
            abort(); \
    } while (0)

__attribute__((noinline)) _Unwind_Reason_Code _Unwind_RaiseException(struct _Unwind_Exception* exception)
{
    struct _Unwind_Context context;
    struct __frame frame;
    __START(&context, &frame, &_Unwind_RaiseException);
    exception->private_1 = 0;
    while (step(&context, &frame))
    {
        if (frame.entry.personality == NULL)
            continue;
        _Unwind_Reason_Code reason = frame.entry.personality(1, _UA_SEARCH_PHASE, exception->exception_class, exception, &context);
        if (reason == _URC_CONTINUE_UNWIND)
            continue;
        if (reason != _URC_HANDLER_FOUND)
            return _URC_FATAL_PHASE1_ERROR;
        exception->private_2 = context.general[__STACK_POINTER];
        _Unwind_Resume(exception);
    }
    return _URC_END_OF_STACK;
}

// Goes on to the next frame with something to do, up to the one that handles the exception
__attribute__((noinline)) void _Unwind_Resume(struct _Unwind_Exception* exception)
{
    struct _Unwind_Context context;
    struct __frame frame;
    __START(&context, &frame, &_Unwind_Resume);
    while (step(&context, &frame))
    {
        int is_handler = context.general[__STACK_POINTER] == exception->private_2;
        if (frame.entry.personality != NULL)
        {
            _Unwind_Action actions = _UA_CLEANUP_PHASE | (is_handler ? _UA_HANDLER_FRAME : 0);
            _Unwind_Reason_Code reason = frame.entry.personality(1, actions, exception->exception_class, exception, &context);
            if (reason == _URC_INSTALL_CONTEXT)
            {
                context.general[__STACK_POINTER] += frame.argument_size;
                enter(&context);
            }

            if (reason != _URC_CONTINUE_UNWIND)
                abort();
        }

        if (is_handler)
            abort();
    }
    abort();
}

_Unwind_Word _Unwind_GetGR(struct _Unwind_Context* context, int index)
{
    return context->general[index];
}

void _Unwind_SetGR(struct _Unwind_Context* context, int index, _Unwind_Word value)
{
    context->general[index] = value;
}

_Unwind_Word _Unwind_GetCFA(struct _Unwind_Context* context)
{
    return context->general[__STACK_POINTER];
}

void* _Unwind_GetLanguageSpecificData(struct _Unwind_Context* context)
{
    return (void*)context->data;
}

_Unwind_Ptr _Unwind_GetRegionStart(struct _Unwind_Context* context)
{
    return context->start;
}

_Unwind_Ptr _Unwind_GetIPInfo(struct _Unwind_Context* context, int* is_before_instruction)
{
    *is_before_instruction = context->is_before_instruction;
    return context->pc;
}

#else

// The register machine owns the frames and answers questions about them, a negative one about the caller of a frame
intptr_t __unwind_query(intptr_t frame, intptr_t index);
void __unwind_land(intptr_t frame, void* exception, intptr_t selector);

#define __SITE_TERMINATES 1
#define __SITE_HAS_CLEANUP 2
#define __SITE_CLAUSE_SHIFT 2

// What only the language that raises an exception knows, in place of the personality routines of other targets
struct __unwind_language
{
    int (*can_catch)(void* exception, const void* type);
    void (*terminate)(void* exception);
};

_Unwind_Reason_Code __unwind_raise(struct _Unwind_Exception* exception, const struct __unwind_language* language)
{
    exception->private_3 = (_Unwind_Word)language;
    for (intptr_t frame = __unwind_query(0, -1); frame != 0; frame = __unwind_query(frame, -1))
    {
        intptr_t site = __unwind_query(frame, 0);
        if (site == __SITE_TERMINATES)
            return _URC_FATAL_PHASE1_ERROR;
        for (intptr_t i = 0; i < site >> __SITE_CLAUSE_SHIFT; i++)
        {
            const void* type = (const void*)__unwind_query(frame, 2 * i + 1);
            if (type != NULL && (language == NULL || !language->can_catch(exception, type)))
                continue;
            exception->private_1 = (_Unwind_Word)frame;
            exception->private_2 = (_Unwind_Word)__unwind_query(frame, 2 * i + 2);
            _Unwind_Resume(exception);
        }
    }
    return _URC_END_OF_STACK;
}

_Unwind_Reason_Code _Unwind_RaiseException(struct _Unwind_Exception* exception)
{
    return __unwind_raise(exception, NULL);
}

void _Unwind_Resume(struct _Unwind_Exception* exception)
{
    for (intptr_t frame = __unwind_query(0, -1); frame != 0; frame = __unwind_query(frame, -1))
    {
        intptr_t site = __unwind_query(frame, 0);
        if (site == __SITE_TERMINATES)
            break;
        if (frame == (intptr_t)exception->private_1)
            __unwind_land(frame, exception, (intptr_t)exception->private_2);
        if ((site & __SITE_HAS_CLEANUP) != 0)
            __unwind_land(frame, exception, 0);
    }

    const struct __unwind_language* language = (const struct __unwind_language*)exception->private_3;
    if (language != NULL)
        language->terminate(exception);
    abort();
}

#endif

#if defined(__x86_64__) || defined(__i386__) || defined(__riscv) || defined(__aarch64__) || defined(__arm__)

_Unwind_Ptr _Unwind_GetIP(struct _Unwind_Context* context)
{
    return context->pc;
}

void _Unwind_SetIP(struct _Unwind_Context* context, _Unwind_Ptr value)
{
    context->pc = value;
}

// Nothing here is relative to the start of the data or the text
_Unwind_Ptr _Unwind_GetDataRelBase(struct _Unwind_Context* context)
{
    return 0;
}

_Unwind_Ptr _Unwind_GetTextRelBase(struct _Unwind_Context* context)
{
    return 0;
}

#endif
