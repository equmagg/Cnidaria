#ifndef __SYS_UTSNAME_H
#define __SYS_UTSNAME_H

#if defined(__cplusplus)
extern "C" {
#endif

struct utsname
{
    char sysname[65];
    char nodename[65];
    char release[65];
    char version[65];
    char machine[65];
    char domainname[65];
};

#if defined(__linux__)
int uname(struct utsname* name);
#endif

#if defined(__cplusplus)
}
#endif

#endif
