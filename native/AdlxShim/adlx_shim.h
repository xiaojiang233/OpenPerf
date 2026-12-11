#pragma once
#include <cstdint>

struct AdlxSample {
    std::uint32_t capabilities;
    float watts;
    float temperature_c;
    float clock_mhz;
    std::uint32_t power_kind;
};
static_assert(sizeof(AdlxSample) == 20);

struct AdlxAdapterSample {
    std::uint64_t luid;
    std::uint32_t integrated, power_kind;
    float usage, core_mhz, memory_mhz, temperature, hotspot, fan_rpm, fan_percent, watts;
    std::uint32_t memory_used_mb, memory_total_mb;
};
static_assert(sizeof(AdlxAdapterSample) == 56);

// The sensor thread owns each context and makes all calls. Samples are copied into caller-owned memory.
extern "C" {
__declspec(dllexport) void* __cdecl openperf_adlx_open();
__declspec(dllexport) int __cdecl openperf_adlx_sample(void* context, int include_power, AdlxSample* output);
__declspec(dllexport) int __cdecl openperf_adlx_sample_v2(void* context, std::uint32_t groups,
    AdlxAdapterSample* output, std::uint32_t sample_size, std::uint32_t capacity);
__declspec(dllexport) void __cdecl openperf_adlx_close(void* context);
}
