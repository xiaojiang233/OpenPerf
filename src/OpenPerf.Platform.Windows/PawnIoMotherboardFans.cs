using OpenPerf.Core.Models;

namespace OpenPerf.Platform.Windows;

/// <summary>Reads tachometer and PWM telemetry. Only config entry/exit and register address selection are written.</summary>
internal sealed class PawnIoMotherboardFans : IDisposable
{
    private static readonly ushort[] NuvotonTachometers = [0x4B0, 0x4B2, 0x4B4, 0x4B6, 0x4B8, 0x4BA, 0x4CC];
    private static readonly ushort[] NuvotonPwm = [0x001, 0x003, 0x011, 0x013, 0x015, 0x017, 0x029];
    private static readonly byte[] IteLow = [0x0D, 0x0E, 0x0F, 0x80, 0x82, 0x4C];
    private static readonly byte[] IteHigh = [0x18, 0x19, 0x1A, 0x81, 0x83, 0x4D];
    private nint _driver = -1;
    private Mutex? _isaBus;
    private bool _enabled, _attempted, _identified, _nuvoton, _iteBankSelect, _iteAlt6thFan, _iteAlt6thEnable;
    private int _base, _fanChannels, _nuvotonFamily;

    public bool IsDriverActive => _driver != -1;

    public void Configure(bool enabled)
    {
        if (enabled == _enabled)
            return;
        _enabled = enabled;
        _attempted = _identified = false;
        if (!enabled) Dispose();
    }

    public void Reload()
    {
        _attempted = _identified = false;
        Dispose();
    }

    public int Read(Span<FanChannelTelemetry> fans, int pumpChannel)
    {
        if (!_enabled || fans.IsEmpty)
            return 0;
        if (!_attempted)
        {
            _attempted = true;
            try
            {
                _driver = PawnIoModule.Open("LpcIO.bin");
                if (_driver != -1) _isaBus = new Mutex(false, @"Global\Access_ISABUS.HTP.Method");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException or WaitHandleCannotBeOpenedException)
            {
                Dispose();
            }
        }
        if (_driver == -1 || _isaBus is null)
            return 0;

        bool acquired = false;
        try
        {
            try { acquired = _isaBus.WaitOne(0); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired)
                return 0;
            if (!_identified && !Discover())
                return 0;

            int count = Math.Min(fans.Length, _fanChannels);
            int bankRegister = _nuvoton ? 0x4E : _iteBankSelect ? 0x06 : -1;
            int originalBank = 0;
            if (bankRegister >= 0 && !ReadRegister(bankRegister, out originalBank))
                return 0;

            try
            {
                if (_iteBankSelect && !WriteRegister(bankRegister, originalBank & 0x9F))
                    return 0;

                for (int i = 0; i < count; i++)
                {
                    FanChannelRole role = i == pumpChannel ? FanChannelRole.Pump
                        : i == (_nuvoton ? 1 : 0) ? FanChannelRole.Cpu : FanChannelRole.System;
                    float rpm = _nuvoton ? ReadNuvoton(i) : ReadIte(i);
                    int pwmRegister = _nuvoton ? NuvotonPwmRegister(i) : -1;
                    float pwm = pwmRegister >= 0 && ReadBanked(pwmRegister, out int pulse)
                        ? pulse * (100f / 255) : float.NaN;
                    fans[i] = new(i, role, rpm, pwm);
                }
            }
            finally
            {
                if (bankRegister >= 0)
                    _ = WriteRegister(bankRegister, originalBank);
            }
            return count;
        }
        finally
        {
            if (acquired) _isaBus.ReleaseMutex();
        }
    }

    private bool Discover()
    {
        for (int slot = 0; slot <= 1; slot++)
        {
            if (!PawnIoModule.Call(_driver, "ioctl_select_slot"u8, 1, (uint)slot, 0, false, out _))
                continue;
            int port = slot == 0 ? 0x2E : 0x4E;
            if (TryChip(port, true, slot) || TryChip(port, false, slot))
                return _identified = true;
        }
        return false;
    }

    private bool TryChip(int port, bool nuvoton, int slot)
    {
        bool entered = nuvoton
            ? PortWrite(port, 0x87) && PortWrite(port, 0x87)
            : PortWrite(port, 0x87) && PortWrite(port, 0x01) && PortWrite(port, 0x55) && PortWrite(port, slot == 0 ? 0x55 : 0xAA);
        if (!entered) return false;
        int previous = -1;
        try
        {
            if (!ConfigRead("ioctl_superio_inw"u8, 0x20, out int chip))
                return false;
            int family = chip & 0xFFF8;
            if (nuvoton
                ? NuvotonFanCount(family) == 0
                : chip is not (0x8620 or 0x8622 or 0x8625 or 0x8628 or 0x8655 or 0x8665 or 0x8686 or 0x8688 or 0x8689 or 0x8696 or 0x8721 or 0x8728 or 0x8771 or 0x8772))
                return false;

            if (!ConfigRead("ioctl_superio_inb"u8, 0x07, out int selection))
                return false;
            previous = selection;
            if (!PawnIoModule.Call(_driver, "ioctl_find_bars"u8, 0, 0, 0, false, out _) ||
                !ConfigWrite(0x07, nuvoton ? 0x0B : 0x04) ||
                !ConfigRead("ioctl_superio_inw"u8, 0x60, out int address) ||
                !ConfigRead("ioctl_superio_inw"u8, 0x60, out int confirm) || confirm != address ||
                address is < 0x100 or > 0xFFF8 || (address & 7) != 0)
                return false;
            _base = address;
            _nuvoton = nuvoton;
            _nuvotonFamily = nuvoton ? family : 0;
            _iteBankSelect = !nuvoton && chip is 0x8655 or 0x8665;
            _iteAlt6thFan = !nuvoton && chip is 0x8625 or 0x8665;
            _iteAlt6thEnable = !nuvoton && chip == 0x8665;
            _fanChannels = nuvoton ? NuvotonFanCount(family) : chip switch
            {
                0x8655 => 3,
                0x8625 or 0x8628 or 0x8665 or 0x8686 or 0x8688 or 0x8689 or 0x8696 => 6,
                _ => 5
            };
            return true;
        }
        finally
        {
            if (previous >= 0) ConfigWrite(0x07, previous);
            if (nuvoton) PortWrite(port, 0xAA);
            else ConfigWrite(0x02, 0x02);
        }
    }

    private float ReadNuvoton(int channel)
    {
        int register = _nuvotonFamily switch
        {
            0xB470 or 0xC330 => 0x656 + 2 * channel,
            0xC450 => 0x020 + 2 * channel,
            0xD440 => 0x140 + 2 * channel,
            _ => NuvotonTachometers[channel]
        };
        if (!ReadBanked(register, out int high) || !ReadBanked(register + 1, out int low))
            return float.NaN;
        if (_nuvotonFamily is 0xB470 or 0xC330 or 0xD440)
        {
            int rpm = (high << 8) | low;
            return rpm == 0xFFFF ? 0f : rpm;
        }
        return ComputeNuvoton13BitRpm(high, low);
    }

    private static int NuvotonFanCount(int family) => family switch
    {
        0xC450 => 3,
        0xB470 => 4,
        0xC330 or 0xC560 => 5,
        0xC800 or 0xC910 or 0xD120 or 0xD350 or 0xD420 => 6,
        0xD428 or 0xD450 or 0xD800 => 7,
        0xD440 => 8,
        _ => 0
    };

    private int NuvotonPwmRegister(int channel) => _nuvotonFamily switch
    {
        0xB470 or 0xC330 => -1,
        0xC450 => 0x04A + channel,
        0xD440 => 0x160 + channel,
        0xD428 or 0xD450 or 0xD800 when channel >= 5 => channel == 5 ? 0xA09 : 0xB09,
        _ => NuvotonPwm[channel]
    };

    private float ReadIte(int i)
    {
        if (i >= 3)
        {
            if (i == 5 && _iteAlt6thEnable)
            {
                if (!ReadRegister(0x0B, out int altModes) || (altModes & (1 << 3)) == 0)
                    return float.NaN;
            }
            else
            {
                if (!ReadRegister(0x0C, out int modes))
                    return float.NaN;
                int enableBit = i switch { 3 => 4, 4 => 5, 5 => 2, _ => i };
                if ((modes & (1 << enableBit)) == 0)
                    return float.NaN;
            }
        }

        byte lowReg = i == 5 && _iteAlt6thFan ? (byte)0x93 : IteLow[i];
        byte highReg = i == 5 && _iteAlt6thFan ? (byte)0x94 : IteHigh[i];
        // Reading the low register latches the matching high counter byte until it is read.
        if (!ReadRegister(lowReg, out int low) || !ReadRegister(highReg, out int high))
            return float.NaN;
        return ComputeIte16BitRpm(low, high);
    }

    internal static float ComputeIte16BitRpm(int low, int high)
    {
        int count = ((high & 0xFF) << 8) | (low & 0xFF);
        return count == 0xFFFF ? 0f : count > 0x3F ? 675_000f / count : float.NaN;
    }

    internal static float ComputeNuvoton13BitRpm(int high, int low)
    {
        int count = ((high & 0xFF) << 5) | (low & 31);
        return count == 0x1FFF ? 0f : count >= 0x15 ? 1_350_000f / count : float.NaN;
    }

    private bool ReadBanked(int register, out int value)
    {
        value = 0;
        return PortWrite(_base + 5, 0x4E) && PortWrite(_base + 6, register >> 8) &&
            ReadRegister(register & 0xFF, out value);
    }

    private bool ReadRegister(int register, out int value)
    {
        value = 0;
        return PortWrite(_base + 5, register) && ConfigRead("ioctl_pio_inb"u8, _base + 6, out value);
    }

    private bool WriteRegister(int register, int value) =>
        PortWrite(_base + 5, register) && PortWrite(_base + 6, value);

    private bool ConfigRead(ReadOnlySpan<byte> operation, int register, out int value)
    {
        bool ok = PawnIoModule.Call(_driver, operation, 1, (uint)register, 0, true, out ulong result);
        value = (int)result;
        return ok;
    }

    private bool ConfigWrite(int register, int value) =>
        PawnIoModule.Call(_driver, "ioctl_superio_outb"u8, 2, (uint)register, (uint)value, false, out _);
    private bool PortWrite(int register, int value) =>
        PawnIoModule.Call(_driver, "ioctl_pio_outb"u8, 2, (uint)register, (uint)value, false, out _);

    public void Dispose()
    {
        if (_driver != -1) WindowsDeviceIo.CloseHandle(_driver);
        _driver = -1;
        _isaBus?.Dispose();
        _isaBus = null;
    }
}
