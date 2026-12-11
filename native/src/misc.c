#include "common.h"

#ifndef SS_BUILD_FLAGS
#define SS_BUILD_FLAGS "?"
#endif

int ss_abi_version(void) { return SS_ABI_VERSION; }

const char *ss_build_info(void)
{
#ifdef _OPENMP
#define SS_OMP "openmp"
#else
#define SS_OMP "no-openmp"
#endif
    return "sandsim_c gcc " __VERSION__ " " SS_OMP " flags: " SS_BUILD_FLAGS;
}

int ss_max_threads(void)
{
#ifdef _OPENMP
    return omp_get_max_threads();
#else
    return 1;
#endif
}
