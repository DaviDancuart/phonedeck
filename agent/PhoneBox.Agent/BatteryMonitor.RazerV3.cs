using System.Collections.Concurrent;
#if WINDOWS
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
#endif

namespace PhoneBox.Agent;

/// <summary>
/// Razer BlackShark V3 (not the Pro) on its 2.4 GHz HyperSpeed receiver: 64-byte reports with id 0x02 on the
/// vendor collection 0xFF14. Protocol facts from Synapse USB captures published in
/// https://github.com/HeyOkay/HaloBattery/issues/292 and /issues/367, confirmed by
/// https://github.com/DillanCidral/Joule/pull/36 and https://github.com/openrazer/openrazer/pull/2794.
/// Only the battery (0x21) and charging (0x2A) reads are sent. Asking every couple of seconds is reported to drop
/// the radio link, so a receiver is asked at most once every five minutes, answered or not.
/// The headset on its USB cable (0x0579) is left out: the sources disagree on the frame it takes.
/// </summary>
public sealed partial class BatteryMonitor
{
    internal const int RazerBlackSharkV3Pid = 0x057A;
    internal const long RazerV3AskIntervalMs = 5 * 60_000;

    internal static byte[] BuildRazerV3QueryFrame(byte cmdId)
    {
        var buf = new byte[RazerPaReportLength];
        buf[0] = RazerPaReportId;
        buf[2] = 0x60;
        buf[6] = 0x04;
        buf[9] = 0x80; // through the wireless receiver
        buf[10] = cmdId;
        byte crc = 0;
        for (int i = 0; i < 62; i++) crc ^= buf[i];
        buf[62] = crc;
        return buf;
    }

    /// <summary>The one-byte value of the reply to <paramref name="cmdId"/>, or null for any other report.</summary>
    internal static byte? ParseRazerV3Reply(ReadOnlySpan<byte> report, byte cmdId)
    {
        if (report.Length < RazerPaReportLength) return null;
        if (report[0] != RazerPaReportId || report[1] != 0x02 || report[2] != 0x60) return null;
        if (report[10] != cmdId || report[11] != 0x01 || report[12] != 0x01) return null;
        return report[13];
    }

    /// <summary>Asks the battery and, only when it answers, the charging flag; anything but 0 or 1 is unknown.</summary>
    internal static (int Level, bool? Charging)? QueryRazerV3(Func<byte, byte?> ask)
    {
        if (ask(RazerPaCmdBattery) is not { } level || level is 0 or > 100) return null;
        bool? charging = ask(RazerPaCmdCharging) switch { 0 => false, 1 => true, _ => null };
        return (level, charging);
    }

#if WINDOWS
    private static readonly ConcurrentDictionary<string, (long At, DeviceBattery? Reading)> RazerV3Readings =
        new(StringComparer.OrdinalIgnoreCase);

    private static DeviceBattery? ReadRazerV3Device(string path, string physicalId, long deadline, ref string? error)
    {
        var now = Environment.TickCount64;
        if (RazerV3Readings.TryGetValue(physicalId, out var last) && now - last.At < RazerV3AskIntervalMs)
            return last.Reading;
        if (now >= deadline) return null; // nothing was sent: ask on the next scan

        // Shared read/write, so Razer Synapse keeps its own handle.
        using var handle = CreateFileW(path, 0xC0000000u, 3, IntPtr.Zero, 3, 0x40000000u, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            error ??= $"BlackShark V3 could not be opened (error {Marshal.GetLastWin32Error()})";
            return null;
        }

        DeviceBattery? reading = null;
        if (QueryRazerV3(cmd => AskRazerV3(handle, cmd, deadline)) is { } r)
        {
            // The table's name: the receiver calls itself "BlackShark V3 HID".
            var (name, kind) = RazerDeviceInfo(RazerBlackSharkV3Pid);
            reading = new DeviceBattery(name!, r.Level, kind!, r.Charging);
        }
        else error ??= "BlackShark V3 did not answer";

        RazerV3Readings[physicalId] = (now, reading);
        return reading;
    }

    private static byte? AskRazerV3(SafeFileHandle handle, byte cmdId, long deadline)
    {
        if (Environment.TickCount64 >= deadline || !WritePaOverlapped(handle, BuildRazerV3QueryFrame(cmdId), 200))
            return null;

        var replyDeadline = Math.Min(deadline, Environment.TickCount64 + 300);
        while (Environment.TickCount64 < replyDeadline)
        {
            var (reply, fatal) = ReadPaOverlapped(handle, RazerPaReportLength, 50);
            if (fatal) return null;
            if (reply is not null && ParseRazerV3Reply(reply, cmdId) is { } value) return value;
        }
        return null;
    }
#endif
}
