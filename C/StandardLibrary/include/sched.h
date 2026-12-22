#ifndef __SCHED_H
#define __SCHED_H

#include <sys/types.h>
#include <time.h>

#if defined(__cplusplus)
extern "C" {
#endif

int sched_yield(void);

#if defined(__cplusplus)
}
#endif

#endif
