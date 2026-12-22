#include <stdlib.h>

void* operator new(size_t size)
{
    void* memory = malloc(size != 0 ? size : 1);
    if (memory == nullptr)
        abort();
    return memory;
}

void* operator new[](size_t size)
{
    return operator new(size);
}

void operator delete(void* memory) noexcept
{
    free(memory);
}

void operator delete[](void* memory) noexcept
{
    operator delete(memory);
}

void operator delete(void* memory, size_t) noexcept
{
    operator delete(memory);
}

void operator delete[](void* memory, size_t) noexcept
{
    operator delete[](memory);
}
