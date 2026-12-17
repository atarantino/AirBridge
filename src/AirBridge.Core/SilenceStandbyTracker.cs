using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace AirBridge.Core;

public enum SilenceStandbyAction { None, EnterStandby, Resume }

public static class PcmSignalDetector
{
    public const int PeakThreshold = 10;

    public static bool ContainsSignal(ReadOnlySpan<byte> s16LePcm)
    {
        if (!BitConverter.IsLittleEndian)
        {
            for (var offset = 0; offset + 1 < s16LePcm.Length; offset += sizeof(short))
            {
                var sample = System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(s16LePcm.Slice(offset, sizeof(short)));
                if (sample >= PeakThreshold || sample <= -PeakThreshold) return true;
            }
            return false;
        }

        var samples = MemoryMarshal.Cast<byte, short>(s16LePcm);
        var index = 0;
        if (Vector256.IsHardwareAccelerated && samples.Length >= Vector256<short>.Count)
        {
            var posThreshold = Vector256.Create((short)PeakThreshold);
            var negThreshold = Vector256.Create((short)-PeakThreshold);
            ref var first = ref MemoryMarshal.GetReference(samples);
            var limit = samples.Length - Vector256<short>.Count;
            for (; index <= limit; index += Vector256<short>.Count)
            {
                var chunk = Vector256.LoadUnsafe(ref first, (nuint)index);
                var active = Vector256.GreaterThanOrEqual(chunk, posThreshold) |
                             Vector256.LessThanOrEqual(chunk, negThreshold);
                if (active != Vector256<short>.Zero) return true;
            }
        }
        else if (Vector128.IsHardwareAccelerated && samples.Length >= Vector128<short>.Count)
        {
            var posThreshold = Vector128.Create((short)PeakThreshold);
            var negThreshold = Vector128.Create((short)-PeakThreshold);
            ref var first = ref MemoryMarshal.GetReference(samples);
            var limit = samples.Length - Vector128<short>.Count;
            for (; index <= limit; index += Vector128<short>.Count)
            {
                var chunk = Vector128.LoadUnsafe(ref first, (nuint)index);
                var active = Vector128.GreaterThanOrEqual(chunk, posThreshold) |
                             Vector128.LessThanOrEqual(chunk, negThreshold);
                if (active != Vector128<short>.Zero) return true;
            }
        }

        for (; index < samples.Length; index++)
            if (samples[index] >= PeakThreshold || samples[index] <= -PeakThreshold) return true;
        return false;
    }
}

/// <summary>Pure 20 ms silence timer used by the live shared pump.</summary>
public sealed class SilenceStandbyTracker
{
    private const int TicksPerSecond = 1000 / 20;
    private readonly object _gate = new();
    private int _silentTicks;
    private bool _triggered;
    private bool _enabled = true;
    private int _seconds = 60;

    public bool Enabled { get { lock (_gate) return _enabled; } }
    public int Seconds { get { lock (_gate) return _seconds; } }

    public void Configure(bool enabled, int seconds)
    {
        if (seconds is < 10 or > 600) throw new ArgumentOutOfRangeException(nameof(seconds));
        lock (_gate)
        {
            _enabled = enabled;
            _seconds = seconds;
            ResetCore();
        }
    }

    public SilenceStandbyAction Observe(bool containsSignal, bool routeActive, bool isStandby, bool suppressed = false)
    {
        lock (_gate)
        {
            if (!_enabled || !routeActive || suppressed)
            {
                ResetCore();
                return SilenceStandbyAction.None;
            }
            if (isStandby)
            {
                if (containsSignal)
                {
                    ResetCore();
                    return SilenceStandbyAction.Resume;
                }
                return SilenceStandbyAction.None;
            }
            if (containsSignal)
            {
                ResetCore();
                return SilenceStandbyAction.None;
            }
            if (_triggered) return SilenceStandbyAction.None;
            _silentTicks++;
            if (_silentTicks < _seconds * TicksPerSecond) return SilenceStandbyAction.None;
            _triggered = true;
            return SilenceStandbyAction.EnterStandby;
        }
    }

    public void Reset()
    {
        lock (_gate) ResetCore();
    }

    private void ResetCore()
    {
        _silentTicks = 0;
        _triggered = false;
    }
}
