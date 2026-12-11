#include "adlx_shim.h"
#include <algorithm>
#include <array>
#include <cmath>
#include <limits>

namespace {
constexpr auto missing = std::numeric_limits<float>::quiet_NaN();
constexpr AdlxSample unavailable{0, missing, missing, missing, 0};
}

#ifdef OPENPERF_USE_ADLX
#include <memory>
#include <new>
#include "ADLXHelper.h"
#include "IPerformanceMonitoring.h"
#include "IPerformanceMonitoring3.h"
#include "ISystem2.h"

namespace {
using namespace adlx;

// The SDK success macro may evaluate its argument more than once.
bool succeeded(ADLX_RESULT result) { return ADLX_SUCCEEDED(result); }

struct Adapter {
    IADLXGPUPtr gpu;
    IADLXGPUMetricsSupportPtr support;
    bool integrated = false;
    bool board_power = false;
    bool device_power = false;
    std::uint64_t luid = 0;
    std::uint32_t total_mb = UINT32_MAX;
};

struct Context {
    // Members release in reverse order. The helper unloads the driver last.
    ADLXHelper helper;
    IADLXPerformanceMonitoringServicesPtr service;
    std::array<Adapter, 4> adapters;
    std::uint32_t count = 0;
    std::uint32_t primary = 0;

    bool initialize() {
        if (!succeeded(helper.Initialize()))
            return false;

        auto* system = helper.GetSystemServices();
        IADLXGPUListPtr devices;
        if (!system || !succeeded(system->GetGPUs(&devices)) || !devices ||
            !succeeded(system->GetPerformanceMonitoringServices(&service)) || !service)
            return false;

        for (adlx_uint i = 0; i < devices->Size() && count < adapters.size(); ++i) {
            Adapter& gpu = adapters[count];
            if (!succeeded(devices->At(i, &gpu.gpu)) || !gpu.gpu)
                continue;
            ADLX_GPU_TYPE type = GPUTYPE_UNDEFINED;
            gpu.gpu->Type(&type);
            gpu.integrated = type == GPUTYPE_INTEGRATED;
            if (type == GPUTYPE_DISCRETE && adapters[primary].integrated)
                primary = count;
            adlx_uint total;
            if (succeeded(gpu.gpu->TotalVRAM(&total)))
                gpu.total_mb = total;
            IADLXGPU2Ptr gpu2(gpu.gpu);
            ADLX_LUID id{};
            if (gpu2 && succeeded(gpu2->LUID(&id))) {
                gpu.luid = (static_cast<std::uint64_t>(static_cast<std::uint32_t>(id.highPart)) << 32) |
                    static_cast<std::uint32_t>(id.lowPart);
            }
            if (succeeded(service->GetSupportedGPUMetrics(gpu.gpu, &gpu.support)) && gpu.support) {
                gpu.board_power = supported(*gpu.support, &IADLXGPUMetricsSupport::IsSupportedGPUTotalBoardPower);
                gpu.device_power = supported(*gpu.support, &IADLXGPUMetricsSupport::IsSupportedGPUPower);
            }
            ++count;
        }
        return count != 0;
    }

    static bool supported(IADLXGPUMetricsSupport& support,
        ADLX_RESULT (ADLX_STD_CALL IADLXGPUMetricsSupport::*query)(adlx_bool*)) {
        adlx_bool value = false;
        return succeeded((support.*query)(&value)) && value;
    }
};

template<class T, class Fn>
float read_value(Fn read) {
    T value{};
    return succeeded(read(&value)) && std::isfinite(static_cast<double>(value))
        ? static_cast<float>(value) : missing;
}

AdlxAdapterSample sample(Context& context, Adapter& gpu, std::uint32_t groups) {
    AdlxAdapterSample output{gpu.luid, gpu.integrated ? 1u : 0u, 0,
        missing, missing, missing, missing, missing, missing, missing, missing, UINT32_MAX, gpu.total_mb};
    IADLXGPUMetricsPtr metrics;
    if (!succeeded(context.service->GetCurrentGPUMetrics(gpu.gpu, &metrics)) || !metrics)
        return output;

    if (groups & 16) {
        output.usage = read_value<adlx_double>([&](auto p) { return metrics->GPUUsage(p); });
        output.core_mhz = read_value<adlx_int>([&](auto p) { return metrics->GPUClockSpeed(p); });
        output.memory_mhz = read_value<adlx_int>([&](auto p) { return metrics->GPUVRAMClockSpeed(p); });
        adlx_int used{};
        if (succeeded(metrics->GPUVRAM(&used)) && used >= 0)
            output.memory_used_mb = static_cast<std::uint32_t>(used);
    }
    if (groups & 32) {
        output.temperature = read_value<adlx_double>([&](auto p) { return metrics->GPUTemperature(p); });
        output.hotspot = read_value<adlx_double>([&](auto p) { return metrics->GPUHotspotTemperature(p); });
        output.fan_rpm = read_value<adlx_int>([&](auto p) { return metrics->GPUFanSpeed(p); });
        IADLXGPUMetrics3Ptr extended(metrics);
        if (extended)
            output.fan_percent = read_value<adlx_int>([&](auto p) { return extended->GPUFanDuty(p); });
    }
    if ((groups & 64) && (gpu.board_power || gpu.device_power)) {
        output.watts = read_value<adlx_double>([&](auto p) {
            return gpu.board_power ? metrics->GPUTotalBoardPower(p) : metrics->GPUPower(p);
        });
        if (std::isfinite(output.watts) && output.watts >= 0)
            output.power_kind = gpu.board_power ? 1 : 2;
        else
            output.watts = missing;
    }
    return output;
}
}

void* __cdecl openperf_adlx_open() try {
    // The caller owns the context on its sensor thread. SDK interfaces release before driver shutdown.
    auto context = std::unique_ptr<Context>(new (std::nothrow) Context());
    if (!context || !context->initialize())
        return nullptr;
    return context.release();
} catch (...) {
    return nullptr;
}

int __cdecl openperf_adlx_sample(void* handle, int include_power, AdlxSample* output) try {
    // Output points to caller storage for this synchronous call. The metrics reference stays local.
    if (!output)
        return 0;
    *output = unavailable;
    auto* context = static_cast<Context*>(handle);
    if (!context)
        return 0;
    auto data = sample(*context, context->adapters[context->primary], 48u | (include_power ? 64u : 0u));
    output->watts = data.watts;
    output->temperature_c = data.temperature;
    output->clock_mhz = data.core_mhz;
    output->power_kind = data.power_kind;
    if (std::isfinite(data.watts)) output->capabilities |= 2;
    if (std::isfinite(data.temperature)) output->capabilities |= 16;
    if (std::isfinite(data.core_mhz)) output->capabilities |= 32;
    return 1;
} catch (...) {
    return 0;
}

int __cdecl openperf_adlx_sample_v2(void* handle, std::uint32_t groups, AdlxAdapterSample* output,
    std::uint32_t sample_size, std::uint32_t capacity) try {
    auto* context = static_cast<Context*>(handle);
    if (!context || !output || sample_size != sizeof(AdlxAdapterSample))
        return 0;
    // Caller owns the array; SDK references never leave the sensor thread.
    std::uint32_t count = (std::min)(capacity, context->count);
    for (std::uint32_t i = 0; i < count; ++i)
        output[i] = sample(*context, context->adapters[i], groups);
    return static_cast<int>(count);
} catch (...) {
    return 0;
}

void __cdecl openperf_adlx_close(void* handle) { delete static_cast<Context*>(handle); }

#else
void* __cdecl openperf_adlx_open() { return nullptr; }
int __cdecl openperf_adlx_sample(void*, int, AdlxSample* output) {
    if (output) *output = unavailable;
    return 0;
}
int __cdecl openperf_adlx_sample_v2(void*, std::uint32_t, AdlxAdapterSample*, std::uint32_t, std::uint32_t) { return 0; }
void __cdecl openperf_adlx_close(void*) {}
#endif
