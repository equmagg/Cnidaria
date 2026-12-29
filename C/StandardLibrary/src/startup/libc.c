#include <errno.h>
#include <stdlib.h>
#if defined(__linux__)
#include <link.h>
#endif

int __libc_argc;
char** __libc_argv;
char** environ;
int __libc_initialized;

#if defined(__linux__)

void __pthread_main_init(void);

static const uintptr_t* __libc_auxv;
static const struct dl_phdr_info* __libc_modules;
static size_t __libc_module_count;

// ld.so tells what it has loaded in front of the initializers
void __libc_set_modules(const struct dl_phdr_info* modules, size_t count)
{
    __libc_modules = modules;
    __libc_module_count = count;
}

// Without ld.so there is only the program, which the kernel describes
static int __libc_find_program(struct dl_phdr_info* program)
{
    const uintptr_t* entry = __libc_auxv;
    int index;

    program->dlpi_addr = 0;
    program->dlpi_name = "";
    program->dlpi_phdr = 0;
    program->dlpi_phnum = 0;
    if (entry == 0)
        return 0;
    for (; entry[0] != AT_NULL; entry = entry + 2)
    {
        if (entry[0] == AT_PHDR)
            program->dlpi_phdr = (const ElfW(Phdr)*)entry[1];
        else if (entry[0] == AT_PHNUM)
            program->dlpi_phnum = (ElfW(Half))entry[1];
    }
    if (program->dlpi_phdr == 0)
        return 0;
    for (index = 0; index < program->dlpi_phnum; index++)
    {
        if (program->dlpi_phdr[index].p_type == PT_PHDR)
            program->dlpi_addr = (ElfW(Addr))program->dlpi_phdr - program->dlpi_phdr[index].p_vaddr;
    }
    return 1;
}

int dl_iterate_phdr(int (*callback)(struct dl_phdr_info* info, size_t size, void* data), void* data)
{
    struct dl_phdr_info info;
    size_t index;
    int result = 0;

    if (__libc_modules == 0)
        return __libc_find_program(&info) ? callback(&info, sizeof(info), data) : 0;
    for (index = 0; index < __libc_module_count && result == 0; index++)
    {
        info = __libc_modules[index];
        result = callback(&info, sizeof(info), data);
    }
    return result;
}

#else

static int __libc_errno;

int* __errno_location(void)
{
    return &__libc_errno;
}

#endif

void __libc_init(int argc, char** argv, char** envp)
{
    if (__libc_initialized != 0)
        return;
#if defined(__linux__)
    __pthread_main_init();
    if (envp != 0)
    {
        char** end = envp;
        while (*end != 0)
            end = end + 1;
        __libc_auxv = (const uintptr_t*)(end + 1);
    }
#endif
    __libc_argc = argc;
    __libc_argv = argv;
    environ = envp;
    __libc_initialized = 1;
}

#if defined(__linux__)
// What a C program's _start calls, as with glibc: returning from main is calling exit with its value
int __libc_start_main(int (*main)(int, char**, char**), int argc, char** argv, void (*init)(void), void (*fini)(void),
    void (*rtld_fini)(void), void* stack_end)
{
    char** envp = argv + argc + 1;
    int status;
    (void)init;
    (void)fini;
    (void)rtld_fini;
    (void)stack_end;
    __libc_init(argc, argv, envp);
    status = main(argc, argv, envp);
    exit(status);
    return status;
}
#endif
