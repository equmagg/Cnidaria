#include <exception>
#include <stdexcept>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <typeinfo>
#include <unwind.h>
#if defined(__linux__)
#include <pthread.h>
#endif
#include <__move>

// Type information

namespace __cxxabiv1
{
class __fundamental_type_info : public std::type_info
{
public:
    ~__fundamental_type_info() override;
};

class __array_type_info : public std::type_info
{
public:
    ~__array_type_info() override;
};

class __function_type_info : public std::type_info
{
public:
    ~__function_type_info() override;

    bool __is_function_p() const override;
};

class __enum_type_info : public std::type_info
{
public:
    ~__enum_type_info() override;
};

class __pointer_type_info : public std::type_info
{
public:
    static constexpr unsigned const_mask = 1;
    static constexpr unsigned cv_mask = 3;
    static constexpr unsigned noexcept_mask = 64;

    ~__pointer_type_info() override;

    bool __is_pointer_p() const override;
    bool __do_catch(const std::type_info* thrown, void** object, unsigned outer) const override;

    unsigned flags;
    const std::type_info* pointee;
};

class __pointer_to_member_type_info : public std::type_info
{
public:
    ~__pointer_to_member_type_info() override;

    bool __do_catch(const std::type_info* thrown, void** object, unsigned outer) const override;

    unsigned flags;
    const std::type_info* pointee;
    const std::type_info* context;
};

// A place in an object, which a virtual base and an offset describe even without the object
struct __upcast_result
{
    const __class_type_info* virtual_base;
    ptrdiff_t offset;
    const char* object;
    bool is_public;
    bool is_found;
    bool is_ambiguous;
};

// Collects what a dynamic_cast can lead to
struct __cast_search
{
    // Counts the objects of the wanted class by the first two of them
    struct __candidate
    {
        const char* object;
        bool is_public;
        bool is_ambiguous;

        void add(const char* found, bool is_reached)
        {
            if (object == nullptr)
            {
                object = found;
                is_public = is_reached;
            }
            else if (object == found)
            {
                is_public = is_public || is_reached;
            }
            else
            {
                is_ambiguous = true;
            }
        }

        bool is_usable() const { return object != nullptr && is_public && !is_ambiguous; }
    };

    const char* source;
    const std::type_info* source_type;
    const std::type_info* target_type;
    bool is_source_public;
    __candidate derived;
    __candidate any;
};

// A step into an object, along with the object of the wanted class it is inside of
struct __cast_place
{
    const char* object;
    bool is_public;
    const char* target;
    bool is_target_public;
};

class __class_type_info : public std::type_info
{
public:
    ~__class_type_info() override;

    bool __do_catch(const std::type_info* thrown, void** object, unsigned outer) const override;
    bool __do_upcast(const __class_type_info* target, void** object) const override;
    virtual void __do_upcast(const __class_type_info* target, const __upcast_result& place, __upcast_result& result) const;
    virtual void __search(__cast_search& search, __cast_place place) const;

protected:
    void __visit(__cast_search& search, __cast_place& place) const;
};

class __si_class_type_info : public __class_type_info
{
public:
    ~__si_class_type_info() override;

    void __do_upcast(const __class_type_info* target, const __upcast_result& place, __upcast_result& result) const override;
    void __search(__cast_search& search, __cast_place place) const override;

    const __class_type_info* base;
};

struct __base_class_type_info
{
    const __class_type_info* type;
    intptr_t place;

    ptrdiff_t offset() const { return place >> 8; }
    bool is_virtual() const { return (place & 1) != 0; }
    bool is_public() const { return (place & 2) != 0; }
};

class __vmi_class_type_info : public __class_type_info
{
public:
    ~__vmi_class_type_info() override;

    void __do_upcast(const __class_type_info* target, const __upcast_result& place, __upcast_result& result) const override;
    void __search(__cast_search& search, __cast_place place) const override;

    unsigned flags;
    unsigned base_count;
    __base_class_type_info bases[1];
};

__fundamental_type_info::~__fundamental_type_info() = default;
__array_type_info::~__array_type_info() = default;
__function_type_info::~__function_type_info() = default;
__enum_type_info::~__enum_type_info() = default;
__pointer_type_info::~__pointer_type_info() = default;
__pointer_to_member_type_info::~__pointer_to_member_type_info() = default;
__class_type_info::~__class_type_info() = default;
__si_class_type_info::~__si_class_type_info() = default;
__vmi_class_type_info::~__vmi_class_type_info() = default;

bool __function_type_info::__is_function_p() const { return true; }
bool __pointer_type_info::__is_pointer_p() const { return true; }

static bool is_fundamental(const std::type_info& type, const char* name) noexcept { return strcmp(type.name(), name) == 0; }

// The lowest bit of the level tells that all pointers so far are constant, the others count them
bool __pointer_type_info::__do_catch(const std::type_info* thrown, void** object, unsigned outer) const
{
    if (*this == *thrown)
        return true;
    if (is_fundamental(*thrown, "Dn"))
    {
        *object = nullptr;
        return true;
    }

    if (!thrown->__is_pointer_p() || (outer & 1) == 0)
        return false;

    const __pointer_type_info* source = static_cast<const __pointer_type_info*>(thrown);
    if (((flags & ~source->flags) & noexcept_mask) != 0 || ((source->flags & ~flags) & ~noexcept_mask) != 0)
        return false;
    if (outer < 2 && is_fundamental(*pointee, "v"))
        return !source->pointee->__is_function_p();
    if ((flags & const_mask) == 0)
        outer &= ~1u;
    return pointee->__do_catch(source->pointee, object, outer + 2);
}

// The level starts where classes no longer convert to their bases
bool __pointer_to_member_type_info::__do_catch(const std::type_info* thrown, void** object, unsigned outer) const
{
    static constexpr ptrdiff_t null_data = -1, null_function[2] = {};

    if (*this == *thrown)
        return true;
    if (is_fundamental(*thrown, "Dn"))
    {
        *object = const_cast<ptrdiff_t*>(pointee->__is_function_p() ? null_function : &null_data);
        return true;
    }

    if (typeid(*thrown) != typeid(*this) || (outer & 1) == 0)
        return false;

    const __pointer_to_member_type_info* source = static_cast<const __pointer_to_member_type_info*>(thrown);
    if (((flags & ~source->flags) & __pointer_type_info::noexcept_mask) != 0 || ((source->flags & ~flags) & __pointer_type_info::cv_mask) != 0 || !(*context == *source->context))
        return false;
    if ((flags & __pointer_type_info::const_mask) == 0)
        outer &= ~1u;
    return pointee->__do_catch(source->pointee, object, outer + 4);
}

bool __class_type_info::__do_catch(const std::type_info* thrown, void** object, unsigned outer) const
{
    if (*this == *thrown)
        return true;
    return outer < 4 && thrown->__do_upcast(this, object);
}

bool __class_type_info::__do_upcast(const __class_type_info* target, void** object) const
{
    __upcast_result place{nullptr, 0, static_cast<const char*>(*object), true, false, false};
    __upcast_result result{};
    __do_upcast(target, place, result);
    if (!result.is_found || result.is_ambiguous || !result.is_public)
        return false;
    *object = const_cast<char*>(result.object);
    return true;
}

void __class_type_info::__do_upcast(const __class_type_info* target, const __upcast_result& place, __upcast_result& result) const
{
    if (!(*this == *target))
        return;
    if (!result.is_found)
    {
        result = place;
        result.is_found = true;
    }
    else if (result.virtual_base == place.virtual_base && result.offset == place.offset)
    {
        result.is_public = result.is_public || place.is_public;
    }
    else
    {
        result.is_ambiguous = true;
    }
}

void __si_class_type_info::__do_upcast(const __class_type_info* target, const __upcast_result& place, __upcast_result& result) const
{
    if (*this == *target)
        __class_type_info::__do_upcast(target, place, result);
    else
        base->__do_upcast(target, place, result);
}

void __vmi_class_type_info::__do_upcast(const __class_type_info* target, const __upcast_result& place, __upcast_result& result) const
{
    if (*this == *target)
    {
        __class_type_info::__do_upcast(target, place, result);
        return;
    }

    for (unsigned i = 0; i < base_count; i++)
    {
        const __base_class_type_info& base = bases[i];
        __upcast_result next = place;
        next.is_public = place.is_public && base.is_public();

        // The table of the object tells where its virtual bases are
        ptrdiff_t offset = base.offset();
        if (base.is_virtual())
        {
            next.virtual_base = base.type;
            next.offset = 0;
            offset = place.object == nullptr ? 0 : *reinterpret_cast<const ptrdiff_t*>(*reinterpret_cast<const char* const*>(place.object) + offset);
        }
        else
        {
            next.offset += offset;
        }

        if (place.object != nullptr)
            next.object += offset;
        base.type->__do_upcast(target, next, result);
    }
}

void __class_type_info::__visit(__cast_search& search, __cast_place& place) const
{
    if (*this == *search.target_type)
    {
        search.any.add(place.object, place.is_public);
        place.target = place.object;
        place.is_target_public = true;
    }
    else if (place.object == search.source && *this == *search.source_type)
    {
        search.is_source_public = search.is_source_public || place.is_public;
        if (place.target != nullptr)
            search.derived.add(place.target, place.is_target_public);
    }
}

void __class_type_info::__search(__cast_search& search, __cast_place place) const { __visit(search, place); }

void __si_class_type_info::__search(__cast_search& search, __cast_place place) const
{
    __visit(search, place);
    base->__search(search, place);
}

void __vmi_class_type_info::__search(__cast_search& search, __cast_place place) const
{
    __visit(search, place);
    for (unsigned i = 0; i < base_count; i++)
    {
        const __base_class_type_info& base = bases[i];
        ptrdiff_t offset = base.offset();
        if (base.is_virtual())
            offset = *reinterpret_cast<const ptrdiff_t*>(*reinterpret_cast<const char* const*>(place.object) + offset);
        base.type->__search(search, {place.object + offset, place.is_public && base.is_public(), place.target, place.is_target_public && base.is_public()});
    }
}

// The hint is the distance between the two classes if that is fixed, or -2 when the wanted one does not derive from the other
extern "C" void* __dynamic_cast(const void* object, const __class_type_info* source, const __class_type_info* target, ptrdiff_t hint)
{
    // In front of the table are the distance to the whole object and its type
    const char* start = static_cast<const char*>(object);
    const void* const* table = *static_cast<const void* const* const*>(object);
    ptrdiff_t distance = reinterpret_cast<ptrdiff_t>(table[-2]);
    const char* whole = start + distance;
    const __class_type_info* type = static_cast<const __class_type_info*>(table[-1]);
    if (hint >= 0 && hint == -distance && *type == *target)
        return const_cast<char*>(whole);

    __cast_search search{start, source, target, false, {}, {}};
    type->__search(search, {whole, true, nullptr, false});
    if (search.derived.is_usable())
        return const_cast<char*>(search.derived.object);
    return search.is_source_public && search.any.is_usable() ? const_cast<char*>(search.any.object) : nullptr;
}

extern "C" [[noreturn]] void __cxa_bad_cast() { throw std::bad_cast(); }
extern "C" [[noreturn]] void __cxa_bad_typeid() { throw std::bad_typeid(); }
}

namespace std
{
type_info::~type_info() = default;

bool type_info::operator==(const type_info& other) const noexcept
{
    return _name == other._name || (_name[0] != '*' && strcmp(_name, other._name) == 0);
}

bool type_info::before(const type_info& other) const noexcept
{
    return _name[0] == '*' && other._name[0] == '*' ? _name < other._name : strcmp(_name, other._name) < 0;
}

size_t type_info::hash_code() const noexcept
{
    size_t hash = 5381;
    for (const char* letter = name(); *letter != 0; letter++)
        hash = hash * 33 + static_cast<unsigned char>(*letter);
    return hash;
}

bool type_info::__is_pointer_p() const { return false; }
bool type_info::__is_function_p() const { return false; }
bool type_info::__do_catch(const type_info* thrown, void**, unsigned) const { return *this == *thrown; }
bool type_info::__do_upcast(const __cxxabiv1::__class_type_info*, void**) const { return false; }
}

// Exceptions

namespace __cxxabiv1
{
// Lies in front of the exception object. Other implementations of the ABI read the same members
struct __cxa_exception
{
    std::type_info* type;
    void (*destroy)(void*);
    void (*unexpected_handler)();
    std::terminate_handler terminate_handler;
    __cxa_exception* next;

    // Counts the handlers that are running, below zero once one of them throws the exception again
    int handler_count;

    // What the search found for the frame that handles the exception
    int selector;
    const uint8_t* action;
    const uint8_t* data;
    _Unwind_Ptr landing_pad;
    void* object;

    _Unwind_Exception header;
};

struct __cxa_refcounted_exception
{
    int references;
    __cxa_exception exception;
};

// Throws the object of another exception again, and has the members up to the header at the same distance from it
struct __cxa_dependent_exception
{
    void* primary;
    void (*reserved)(void*);
    void (*unexpected_handler)();
    std::terminate_handler terminate_handler;
    __cxa_exception* next;
    int handler_count;
    int selector;
    const uint8_t* action;
    const uint8_t* data;
    _Unwind_Ptr landing_pad;
    void* object;

    _Unwind_Exception header;
};

static_assert(sizeof(__cxa_dependent_exception) == sizeof(__cxa_exception));

struct __cxa_eh_globals
{
    __cxa_exception* caught;
    unsigned uncaught;
};
}

using namespace __cxxabiv1;

extern "C"
{
void __cxa_add_reference(int* count);
int __cxa_remove_reference(int* count);
__cxa_eh_globals* __cxa_get_globals() noexcept;
[[noreturn]] void __cxa_call_terminate(void* header) noexcept;
int __cxa_can_catch(void* header, const void* type) noexcept;

struct __unwind_language
{
    int (*can_catch)(void*, const void*);
    void (*terminate)(void*);
};

_Unwind_Reason_Code __unwind_raise(_Unwind_Exception* header, const __unwind_language* language);
}

namespace
{
// "GNUCC++" and a last byte that tells the dependent exceptions apart
constexpr _Unwind_Exception_Class primary_class = 0x474e5543432b2b00;
constexpr _Unwind_Exception_Class dependent_class = primary_class + 1;

std::terminate_handler handler;

// Lets the lack of memory be reported when there is none for the exception
alignas(16) char reserve[sizeof(__cxa_refcounted_exception) + 128];
int reserve_count = 1;

bool is_native(_Unwind_Exception_Class kind) noexcept { return (kind & ~static_cast<_Unwind_Exception_Class>(1)) == primary_class; }

__cxa_exception* exception_of(_Unwind_Exception* header) noexcept { return reinterpret_cast<__cxa_exception*>(header + 1) - 1; }
__cxa_refcounted_exception* record_of(void* object) noexcept { return static_cast<__cxa_refcounted_exception*>(object) - 1; }

void* object_of(__cxa_exception* exception) noexcept
{
    return exception->header.exception_class == dependent_class ? reinterpret_cast<__cxa_dependent_exception*>(exception)->primary : exception + 1;
}

const std::type_info* type_of(__cxa_exception* exception) noexcept { return record_of(object_of(exception))->exception.type; }

void* allocate_record(size_t size) noexcept
{
    void* memory = malloc(size);
    if (memory == nullptr)
    {
        if (size > sizeof(reserve) || __cxa_remove_reference(&reserve_count) != 0)
            std::terminate();
        memory = reserve;
    }

    memset(memory, 0, size);
    return memory;
}

void free_record(void* record) noexcept
{
    if (record == reserve)
        __cxa_add_reference(&reserve_count);
    else
        free(record);
}

void release(void* object) noexcept
{
    __cxa_refcounted_exception* record = record_of(object);
    if (__cxa_remove_reference(&record->references) != 0)
        return;
    if (record->exception.destroy != nullptr)
        record->exception.destroy(object);
    free_record(record);
}

void clean_primary(_Unwind_Reason_Code, _Unwind_Exception* header) { release(header + 1); }

void clean_dependent(_Unwind_Reason_Code, _Unwind_Exception* header)
{
    __cxa_dependent_exception* exception = reinterpret_cast<__cxa_dependent_exception*>(header + 1) - 1;
    void* primary = exception->primary;
    free_record(exception);
    release(primary);
}

[[noreturn]] void raise(_Unwind_Exception* header)
{
    __cxa_get_globals()->uncaught++;
#if defined(__x86_64__) || defined(__i386__) || defined(__riscv) || defined(__aarch64__) || defined(__arm__)
    _Unwind_RaiseException(header);
#else
    static const __unwind_language language = {__cxa_can_catch, __cxa_call_terminate};
    __unwind_raise(header, &language);
#endif
    __cxa_call_terminate(header);
}

// Tells whether a handler for a type takes an exception, and gives the object as that type
bool can_catch(const std::type_info* wanted, __cxa_exception* exception, void*& object) noexcept
{
    const std::type_info* thrown = type_of(exception);
    void* result = object_of(exception);
    if (thrown->__is_pointer_p())
        result = *static_cast<void**>(result);
    if (!wanted->__do_catch(thrown, &result, 1))
        return false;
    object = result;
    return true;
}
}

extern "C"
{
#if defined(__linux__)
static pthread_key_t globals_key;
static pthread_once_t globals_once = PTHREAD_ONCE_INIT;

static void create_globals_key() { pthread_key_create(&globals_key, free); }

__cxa_eh_globals* __cxa_get_globals() noexcept
{
    pthread_once(&globals_once, create_globals_key);
    void* globals = pthread_getspecific(globals_key);
    if (globals == nullptr)
    {
        globals = calloc(1, sizeof(__cxa_eh_globals));
        if (globals == nullptr)
            abort();
        pthread_setspecific(globals_key, globals);
    }
    return static_cast<__cxa_eh_globals*>(globals);
}
#else
__cxa_eh_globals* __cxa_get_globals() noexcept
{
    static __cxa_eh_globals globals;
    return &globals;
}
#endif

__cxa_eh_globals* __cxa_get_globals_fast() noexcept { return __cxa_get_globals(); }

void* __cxa_allocate_exception(size_t size) noexcept
{
    return static_cast<__cxa_refcounted_exception*>(allocate_record(sizeof(__cxa_refcounted_exception) + size)) + 1;
}

void __cxa_free_exception(void* object) noexcept { free_record(record_of(object)); }

[[noreturn]] void __cxa_throw(void* object, std::type_info* type, void (*destroy)(void*))
{
    __cxa_refcounted_exception* record = record_of(object);
    record->references = 1;
    record->exception.type = type;
    record->exception.destroy = destroy;
    record->exception.header.exception_class = primary_class;
    record->exception.header.exception_cleanup = clean_primary;
    raise(&record->exception.header);
}

// The exception stays in the list of the caught ones until its handlers have ended
[[noreturn]] void __cxa_rethrow()
{
    __cxa_eh_globals* globals = __cxa_get_globals();
    __cxa_exception* caught = globals->caught;
    if (caught == nullptr)
        std::terminate();
    if (is_native(caught->header.exception_class))
        caught->handler_count = -caught->handler_count;
    else
        globals->caught = nullptr;
    raise(&caught->header);
}

void* __cxa_get_exception_ptr(void* header) noexcept
{
    return exception_of(static_cast<_Unwind_Exception*>(header))->object;
}

void* __cxa_begin_catch(void* header) noexcept
{
    __cxa_eh_globals* globals = __cxa_get_globals();
    __cxa_exception* caught = exception_of(static_cast<_Unwind_Exception*>(header));
    if (!is_native(caught->header.exception_class))
    {
        // Nothing in the exceptions of others can hold the list together
        if (globals->caught != nullptr)
            std::terminate();
        globals->caught = caught;
        return nullptr;
    }

    caught->handler_count = (caught->handler_count < 0 ? -caught->handler_count : caught->handler_count) + 1;
    if (globals->caught != caught)
    {
        caught->next = globals->caught;
        globals->caught = caught;
    }

    globals->uncaught--;
    return caught->object;
}

void __cxa_end_catch()
{
    __cxa_eh_globals* globals = __cxa_get_globals();
    __cxa_exception* caught = globals->caught;
    if (caught == nullptr)
        return;
    if (!is_native(caught->header.exception_class))
    {
        globals->caught = nullptr;
        _Unwind_DeleteException(&caught->header);
        return;
    }

    bool is_rethrown = caught->handler_count < 0;
    caught->handler_count += is_rethrown ? 1 : -1;
    if (caught->handler_count != 0)
        return;
    globals->caught = caught->next;
    if (!is_rethrown)
        _Unwind_DeleteException(&caught->header);
}

std::type_info* __cxa_current_exception_type() noexcept
{
    __cxa_exception* caught = __cxa_get_globals()->caught;
    return caught == nullptr || !is_native(caught->header.exception_class) ? nullptr : const_cast<std::type_info*>(type_of(caught));
}

// The exception counts as caught while the program ends, so that a handler can look at it
[[noreturn]] void __cxa_call_terminate(void* header) noexcept
{
    __cxa_begin_catch(header);
    std::terminate();
}

// A function threw something that its exception specification of old does not list
[[noreturn]] void __cxa_call_unexpected(void* header) { __cxa_call_terminate(header); }

int __cxa_can_catch(void* header, const void* type) noexcept
{
    __cxa_exception* thrown = exception_of(static_cast<_Unwind_Exception*>(header));
    return can_catch(static_cast<const std::type_info*>(type), thrown, thrown->object);
}
}

// Personality

#if defined(__x86_64__) || defined(__i386__) || defined(__riscv) || defined(__aarch64__) || defined(__arm__)

extern "C"
{
uintptr_t __unwind_read_uleb(const uint8_t** place);
intptr_t __unwind_read_sleb(const uint8_t** place);
uintptr_t __unwind_read_encoded(const uint8_t** place, int encoding, uintptr_t base);
}

namespace
{
#if defined(__riscv)
constexpr int exception_register = 10, selector_register = 11;
#elif defined(__i386__)
constexpr int exception_register = 0, selector_register = 2;
#else
constexpr int exception_register = 0, selector_register = 1;
#endif

constexpr int omitted_encoding = 0xff;

struct handler_table
{
    explicit handler_table(const uint8_t* place, _Unwind_Context* context) : function(_Unwind_GetRegionStart(context)), pad_base(function)
    {
        int encoding = *place++;
        if (encoding != omitted_encoding)
            pad_base = __unwind_read_encoded(&place, encoding, 0);
        type_encoding = *place++;
        if (type_encoding != omitted_encoding)
        {
            uintptr_t distance = __unwind_read_uleb(&place);
            types = place + distance;
        }

        site_encoding = *place++;
        uintptr_t length = __unwind_read_uleb(&place);
        sites = place;
        actions = place + length;
    }

    const std::type_info* type(intptr_t filter) const
    {
        static const uint8_t sizes[] = {sizeof(void*), 0, 2, 4, 8};
        const uint8_t* place = types - filter * sizes[type_encoding & 7];
        return reinterpret_cast<const std::type_info*>(__unwind_read_encoded(&place, type_encoding, 0));
    }

    uintptr_t function;
    uintptr_t pad_base;
    const uint8_t* types = nullptr;
    const uint8_t* sites;
    const uint8_t* actions;
    int type_encoding;
    int site_encoding;
};

// Tells whether the exception is one that an exception specification of old allows
bool is_listed(const handler_table& table, intptr_t filter, __cxa_exception* exception) noexcept
{
    const uint8_t* place = table.types - filter - 1;
    while (uintptr_t entry = __unwind_read_uleb(&place))
    {
        void* object;
        if (exception != nullptr && can_catch(table.type(static_cast<intptr_t>(entry)), exception, object))
            return true;
    }
    return false;
}
}

extern "C" _Unwind_Reason_Code __gxx_personality_v0(int version, _Unwind_Action actions, _Unwind_Exception_Class kind, _Unwind_Exception* header, _Unwind_Context* context)
{
    if (version != 1)
        return _URC_FATAL_PHASE1_ERROR;

    __cxa_exception* exception = is_native(kind) ? exception_of(header) : nullptr;
    _Unwind_Ptr landing_pad = 0;
    intptr_t selector = 0;
    if ((actions & _UA_HANDLER_FRAME) != 0 && exception != nullptr)
    {
        landing_pad = exception->landing_pad;
        selector = exception->selector;
    }
    else
    {
        const uint8_t* data = static_cast<const uint8_t*>(_Unwind_GetLanguageSpecificData(context));
        if (data == nullptr)
            return _URC_CONTINUE_UNWIND;

        int is_before_instruction = 0;
        handler_table table(data, context);
        uintptr_t pc = _Unwind_GetIPInfo(context, &is_before_instruction) - table.function;
        if (!is_before_instruction)
            pc--;

        // Only a call that must not throw is missing among the sorted ranges
        bool is_covered = false;
        uintptr_t action = 0;
        for (const uint8_t* place = table.sites; place < table.actions && !is_covered;)
        {
            uintptr_t start = __unwind_read_encoded(&place, table.site_encoding, 0);
            uintptr_t length = __unwind_read_encoded(&place, table.site_encoding, 0);
            landing_pad = __unwind_read_encoded(&place, table.site_encoding, 0);
            action = __unwind_read_uleb(&place);
            if (pc < start)
                break;
            is_covered = pc - start < length;
        }

        if (!is_covered)
            __cxa_call_terminate(header);
        if (landing_pad == 0)
            return _URC_CONTINUE_UNWIND;
        landing_pad += table.pad_base;

        void* object = exception == nullptr ? nullptr : object_of(exception);
        bool is_handler = false;
        for (const uint8_t* place = action == 0 ? nullptr : table.actions + action - 1; place != nullptr && !is_handler;)
        {
            selector = __unwind_read_sleb(&place);
            const uint8_t* next = place;
            intptr_t distance = __unwind_read_sleb(&place);
            if (selector > 0)
            {
                const std::type_info* type = table.type(selector);
                is_handler = (actions & _UA_FORCE_UNWIND) == 0 && (type == nullptr || (exception != nullptr && can_catch(type, exception, object)));
            }
            else if (selector < 0)
            {
                is_handler = (actions & _UA_FORCE_UNWIND) == 0 && !is_listed(table, selector, exception);
            }

            place = distance == 0 ? nullptr : next + distance;
        }

        if ((actions & _UA_SEARCH_PHASE) != 0)
        {
            if (!is_handler)
                return _URC_CONTINUE_UNWIND;
            if (exception != nullptr)
            {
                exception->selector = static_cast<int>(selector);
                exception->data = data;
                exception->landing_pad = landing_pad;
                exception->object = object;
            }
            return _URC_HANDLER_FOUND;
        }

        if (!is_handler)
            selector = 0;
    }

    _Unwind_SetGR(context, exception_register, reinterpret_cast<uintptr_t>(header));
    _Unwind_SetGR(context, selector_register, static_cast<uintptr_t>(selector));
    _Unwind_SetIP(context, landing_pad);
    return _URC_INSTALL_CONTEXT;
}

#if defined(_WIN64) && defined(__x86_64__)
extern "C"
{
int _GCC_specific_handler(void* record, void* frame, void* original, void* dispatcher, _Unwind_Personality_Fn personality);

int __gxx_personality_seh0(void* record, void* frame, void* original, void* dispatcher)
{
    return _GCC_specific_handler(record, frame, original, dispatcher, __gxx_personality_v0);
}
}
#endif

#endif

// Reporting

#if defined(__CNIDARIA_FILES)
#define __REPORT(...) fprintf(stderr, __VA_ARGS__)
#else
#define __REPORT(...) printf(__VA_ARGS__)
#endif

namespace
{
class type_name
{
public:
    explicit type_name(const char* mangled) noexcept
    {
        const char* place = mangled;
        if (!append_type(place) || *place != 0)
        {
            _length = 0;
            append(mangled, strlen(mangled));
        }
    }

    const char* text() const noexcept { return _text; }

private:
    void append(const char* text, size_t length) noexcept
    {
        if (length > sizeof(_text) - 1 - _length)
            length = sizeof(_text) - 1 - _length;
        memcpy(_text + _length, text, length);
        _length += length;
        _text[_length] = 0;
    }

    void append(const char* text) noexcept { append(text, strlen(text)); }

    bool append_source_name(const char*& place) noexcept
    {
        size_t length = 0;
        while (*place >= '0' && *place <= '9')
            length = length * 10 + static_cast<size_t>(*place++ - '0');
        if (length == 0 || length > strlen(place))
            return false;
        if (length >= 8 && memcmp(place, "_GLOBAL_", 8) == 0)
            append("(anonymous namespace)");
        else
            append(place, length);
        place += length;
        return true;
    }

    bool append_nested_name(const char*& place) noexcept
    {
        for (bool is_first = true; *place != 'E'; is_first = false)
        {
            if (!is_first)
                append("::");
            if (is_first && place[0] == 'S' && place[1] == 't')
            {
                place += 2;
                append("std");
            }
            else if (!append_source_name(place))
            {
                return false;
            }
        }
        place++;
        return true;
    }

    // Names what programs usually throw, others keep their mangled name
    bool append_type(const char*& place) noexcept
    {
        static const struct { char code; const char* name; } builtins[] = {
            {'v', "void"}, {'w', "wchar_t"}, {'b', "bool"}, {'c', "char"}, {'a', "signed char"}, {'h', "unsigned char"},
            {'s', "short"}, {'t', "unsigned short"}, {'i', "int"}, {'j', "unsigned int"}, {'l', "long"}, {'m', "unsigned long"},
            {'x', "long long"}, {'y', "unsigned long long"}, {'f', "float"}, {'d', "double"}, {'e', "long double"}};
        const char* suffix = *place == 'P' ? "*" : *place == 'K' ? " const" : nullptr;
        if (suffix != nullptr)
        {
            place++;
            if (!append_type(place))
                return false;
            append(suffix);
            return true;
        }

        if (*place == 'N')
            return append_nested_name(++place);
        if (*place == 'S' && place[1] == 't')
        {
            place += 2;
            append("std::");
            return append_source_name(place);
        }

        for (const auto& builtin : builtins)
        {
            if (builtin.code != *place)
                continue;
            place++;
            append(builtin.name);
            return true;
        }
        return append_source_name(place);
    }

    size_t _length = 0;
    char _text[256] = {};
};

[[noreturn]] void report_exception() noexcept
{
    static bool is_reporting;
    if (is_reporting)
    {
        __REPORT("terminate called recursively\n");
        abort();
    }

    is_reporting = true;
    if (__cxa_get_globals()->caught == nullptr)
    {
        __REPORT("terminate called without an active exception\n");
        abort();
    }

    if (const std::type_info* type = __cxa_current_exception_type())
        __REPORT("terminate called after throwing an instance of '%s'\n", type_name(type->name()).text());
    else
        __REPORT("terminate called after throwing a foreign exception\n");

    try
    {
        throw;
    }
    catch (const std::exception& exception)
    {
        __REPORT("  what():  %s\n", exception.what());
    }
    catch (...)
    {
    }
    abort();
}
}

namespace std
{
void terminate() noexcept
{
    get_terminate()();
    abort();
}

terminate_handler set_terminate(terminate_handler next) noexcept
{
    terminate_handler previous = get_terminate();
    handler = next;
    return previous;
}

terminate_handler get_terminate() noexcept { return handler == nullptr ? report_exception : handler; }

int uncaught_exceptions() noexcept { return static_cast<int>(__cxa_get_globals()->uncaught); }

void exception_ptr::retain() const noexcept
{
    if (_object != nullptr)
        __cxa_add_reference(&record_of(_object)->references);
}

void exception_ptr::release() noexcept
{
    if (_object != nullptr)
        ::release(_object);
}

exception_ptr current_exception() noexcept
{
    __cxa_exception* caught = __cxa_get_globals()->caught;
    return caught == nullptr || !is_native(caught->header.exception_class) ? exception_ptr() : exception_ptr(object_of(caught));
}

// Several threads can throw the same object, so each gets an exception of its own
void rethrow_exception(exception_ptr pointer)
{
    void* object = pointer._object;
    if (object == nullptr)
        terminate();

    __cxa_dependent_exception* exception = static_cast<__cxa_dependent_exception*>(allocate_record(sizeof(__cxa_dependent_exception)));
    exception->primary = object;
    exception->header.exception_class = dependent_class;
    exception->header.exception_cleanup = clean_dependent;
    __cxa_add_reference(&record_of(object)->references);
    pointer = nullptr;
    raise(&exception->header);
}

__exception_text::__exception_text(const char* text)
{
    size_t size = strlen(text) + 1;
    int* count = static_cast<int*>(::operator new(sizeof(int) + size));
    *count = 1;
    _text = reinterpret_cast<char*>(count + 1);
    memcpy(_text, text, size);
}

__exception_text::__exception_text(const __exception_text& other) noexcept : _text(other._text) { __cxa_add_reference(reinterpret_cast<int*>(_text) - 1); }

__exception_text& __exception_text::operator=(const __exception_text& other) noexcept
{
    __exception_text copy(other);
    char* text = _text;
    _text = copy._text;
    copy._text = text;
    return *this;
}

__exception_text::~__exception_text()
{
    int* count = reinterpret_cast<int*>(_text) - 1;
    if (__cxa_remove_reference(count) == 0)
        ::operator delete(count);
}

void __throw_length_error(const char* where) { throw length_error(where); }
void __throw_out_of_range(const char* where) { throw out_of_range(where); }
void __throw_invalid_argument(const char* where) { throw invalid_argument(where); }
}
