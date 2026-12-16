#pragma once
#include <cstdint>
// Return true to apply the per-channel levels in target. All buffers are valid only during the call.
using Decide = int (*)(void *,const char *id,const char *process,uint32_t pid,const float *current,uint32_t channels,float *target);
