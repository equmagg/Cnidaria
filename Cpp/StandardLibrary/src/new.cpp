#include <new>
#include <stdlib.h>

static std::new_handler handler;

static void* allocate(size_t size, size_t alignment)
{
    if (size == 0)
        size = 1;
    for (;;)
    {
        void* memory = alignment == 0 ? malloc(size) : aligned_alloc(alignment, (size + alignment - 1) / alignment * alignment);
        if (memory != nullptr || handler == nullptr)
            return memory;
        handler();
    }
}

namespace std
{
new_handler set_new_handler(new_handler next) noexcept
{
    new_handler previous = handler;
    handler = next;
    return previous;
}

new_handler get_new_handler() noexcept { return handler; }
}

void* operator new(size_t size)
{
    void* memory = allocate(size, 0);
    if (memory == nullptr)
        throw std::bad_alloc();
    return memory;
}

void* operator new(size_t size, std::align_val_t alignment)
{
    void* memory = allocate(size, static_cast<size_t>(alignment));
    if (memory == nullptr)
        throw std::bad_alloc();
    return memory;
}

void* operator new[](size_t size) { return operator new(size); }
void* operator new[](size_t size, std::align_val_t alignment) { return operator new(size, alignment); }

void* operator new(size_t size, const std::nothrow_t&) noexcept
{
    try
    {
        return operator new(size);
    }
    catch (...)
    {
        return nullptr;
    }
}

void* operator new[](size_t size, const std::nothrow_t& tag) noexcept { return operator new(size, tag); }

void operator delete(void* memory) noexcept { free(memory); }
void operator delete[](void* memory) noexcept { operator delete(memory); }
void operator delete(void* memory, size_t) noexcept { operator delete(memory); }
void operator delete[](void* memory, size_t) noexcept { operator delete[](memory); }
void operator delete(void* memory, const std::nothrow_t&) noexcept { operator delete(memory); }
void operator delete[](void* memory, const std::nothrow_t&) noexcept { operator delete[](memory); }
void operator delete(void* memory, std::align_val_t) noexcept { free(memory); }
void operator delete[](void* memory, std::align_val_t) noexcept { free(memory); }
void operator delete(void* memory, size_t, std::align_val_t) noexcept { free(memory); }
void operator delete[](void* memory, size_t, std::align_val_t) noexcept { free(memory); }
