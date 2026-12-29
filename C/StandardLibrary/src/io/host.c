#include <stddef.h>
#include <stdio.h>

#if !defined(__CNIDARIA_FILES)

#define __HOST_CHUNK 240

void __printf(const char* text);

// The host decodes every chunk on its own, so a code point that a chunk or call would split waits here
static char __host_carry[3];
static int __host_carry_length;

static int __host_unfinished_length(const char* text, int length)
{
    int back = 0;
    int lead;
    int needed;
    while (back < 3 && back < length && ((unsigned char)text[length - 1 - back] & 0xc0) == 0x80)
        back = back + 1;
    if (back == length)
        return 0;
    lead = (unsigned char)text[length - 1 - back];
    needed = lead >= 0xf5 || lead < 0xc2 ? 1 : lead >= 0xf0 ? 4 : lead >= 0xe0 ? 3 : 2;
    return back + 1 < needed ? back + 1 : 0;
}

// Passes output on to the intrinsic of the virtual machine, which has none for input. A definition in the program replaces this one
long __host_io(int stream, void* data, size_t size)
{
    const char* source = (const char*)data;
    char chunk[__HOST_CHUNK + 1];
    size_t taken = 0;

    if (stream == 0)
        return 0;

    while (taken < size)
    {
        int length = 0;
        int ready;
        while (length < __host_carry_length)
        {
            chunk[length] = __host_carry[length];
            length = length + 1;
        }
        while (length < __HOST_CHUNK && taken < size)
        {
            // A zero would end the text early
            if (source[taken] != 0)
            {
                chunk[length] = source[taken];
                length = length + 1;
            }
            taken = taken + 1;
        }

        ready = length - __host_unfinished_length(chunk, length);
        __host_carry_length = 0;
        while (ready + __host_carry_length < length)
        {
            __host_carry[__host_carry_length] = chunk[ready + __host_carry_length];
            __host_carry_length = __host_carry_length + 1;
        }

        chunk[ready] = 0;
        if (ready != 0)
            __printf(chunk);
    }
    return (long)size;
}

#endif
