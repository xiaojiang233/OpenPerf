using System.Buffers.Binary;
using System.Runtime.Intrinsics.X86;
using Microsoft.Win32;
using OpenPerf.Core.Models;

namespace OpenPerf.Platform.Windows;

/// <summary>Reads temperature via fixed entry points in the official signed PawnIO hardware modules.</summary>
internal sealed class PawnIoCpuTempProvider : IDisposable
{
    private static readonly Guid ThermalZone = new("4AFA3D51-74A7-11D0-BE5E-00A0C9062857");
    private const uint ReadThermalZone = 0x294090;
    private nint _driver = -1;
    private Mutex? _amdPciMutex;
    private nint[]? _thermalZones;
    private bool _enabled, _attempted, _amd;
    private float _amdOffset;

    public bool IsDriverActive => _driver != -1;

    public void Configure(bool enabled)
    {
        if (_enabled == enabled)
            return;
        _enabled = enabled;
        _attempted = false;
        if (!enabled)
            CloseDriver();
    }

    public void Reload()
    {
        _attempted = false;
        CloseDriver();
    }

    public (float Celsius, CpuTemperatureSource Source) Read()
    {
        if (_enabled && !_attempted)
        {
            _attempted = true;
            OpenDriver();
        }
        if (_driver != -1)
        {
            float temperature = _amd ? ReadAmdTemperature() : ReadIntelTemperature();
            if (InRange(temperature))
                return (temperature, CpuTemperatureSource.PawnIo);
        }

        float fallback = ReadAcpiTemperature();
        return InRange(fallback) ? (fallback, CpuTemperatureSource.AcpiThermalZone)
            : (float.NaN, CpuTemperatureSource.Unavailable);
    }

    private void OpenDriver()
    {
        if (!X86Base.IsSupported)
            return;

        var vendor = X86Base.CpuId(0, 0);
        _amd = vendor.Ebx == 0x68747541 && vendor.Edx == 0x69746e65 && vendor.Ecx == 0x444d4163;
        bool intel = vendor.Ebx == 0x756e6547 && vendor.Edx == 0x49656e69 && vendor.Ecx == 0x6c65746e;
        if (!_amd && !intel)
            return;

        int version = X86Base.CpuId(1, 0).Eax;
        int family = (version >> 8) & 0xF;
        if (family == 0xF)
            family += (version >> 20) & 0xFF;
        if (_amd && family is not (0x17 or 0x19 or 0x1A))
            return;

        string module = _amd ? "AMDFamily17.bin" : "IntelMSR.bin";
        try
        {
            _driver = PawnIoModule.Open(module);
            if (_driver == -1)
                return;

            if (_amd)
            {
                _amdPciMutex = new Mutex(false, @"Global\Access_PCI");
                using RegistryKey? cpu = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
                string brand = cpu?.GetValue("ProcessorNameString") as string ?? string.Empty;
                if (brand.Contains("1600X") || brand.Contains("1700X") || brand.Contains("1800X")) _amdOffset = -20;
                else if (brand.Contains("2700X")) _amdOffset = -10;
                else if (brand.Contains("Threadripper 19") || brand.Contains("Threadripper 29")) _amdOffset = -27;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException or WaitHandleCannotBeOpenedException)
        {
            CloseDriver();
        }
    }

    private float ReadIntelTemperature()
    {
        if (!ReadRegister("ioctl_read_msr"u8, 0x1A2, out ulong target) ||
            !ReadRegister("ioctl_read_msr"u8, 0x1B1, out ulong status) ||
            (status & (1UL << 31)) == 0)
            return float.NaN;
        return (int)((target >> 16) & 0xFF) - (int)((status >> 16) & 0x7F);
    }

    private float ReadAmdTemperature()
    {
        bool ownsMutex = false;
        try
        {
            try { ownsMutex = _amdPciMutex?.WaitOne(0) == true; }
            catch (AbandonedMutexException) { ownsMutex = true; }
            if (!ownsMutex || !ReadRegister("ioctl_read_smn"u8, 0x00059800, out ulong value))
                return float.NaN;

            uint thermal = (uint)value;
            bool rangeAdjustment = (thermal & 0x80000) != 0 || (thermal & 0x30000) == 0x30000;
            return (thermal >> 21) / 8f + (rangeAdjustment ? -49f : 0) + _amdOffset;
        }
        finally
        {
            if (ownsMutex) _amdPciMutex!.ReleaseMutex();
        }
    }

    private bool ReadRegister(ReadOnlySpan<byte> operation, uint register, out ulong value) =>
        PawnIoModule.Call(_driver, operation, 1, register, 0, true, out value);

    private float ReadAcpiTemperature()
    {
        if (_thermalZones is null)
        {
            var handles = new List<nint>();
            foreach (string path in WindowsDeviceIo.InterfacePaths(ThermalZone))
            {
                nint device = WindowsDeviceIo.Open(path, 0x80000000);
                if (device != -1) handles.Add(device);
            }
            _thermalZones = handles.ToArray();
        }

        Span<byte> request = stackalloc byte[12]; // THERMAL_WAIT_READ, immediate timeout.
        Span<byte> output = stackalloc byte[4];
        request.Clear();
        float highest = float.NegativeInfinity;
        foreach (nint zone in _thermalZones)
        {
            if (!WindowsDeviceIo.Query(zone, ReadThermalZone, request, output, out uint bytes) || bytes != output.Length)
                continue;
            float celsius = BinaryPrimitives.ReadUInt32LittleEndian(output) / 10f - 273.15f;
            if (InRange(celsius) && Math.Abs(celsius - 27.8f) > 0.15f)
                highest = Math.Max(highest, celsius);
        }
        return float.IsFinite(highest) ? highest : float.NaN;
    }

    private static bool InRange(float celsius) => celsius is >= 15 and <= 125;

    private void CloseDriver()
    {
        if (_driver != -1)
        {
            WindowsDeviceIo.CloseHandle(_driver);
            _driver = -1;
        }
        _amdPciMutex?.Dispose();
        _amdPciMutex = null;
    }

    public void Dispose()
    {
        CloseDriver();
        if (_thermalZones is not null)
            foreach (nint zone in _thermalZones)
                WindowsDeviceIo.CloseHandle(zone);
    }
}
