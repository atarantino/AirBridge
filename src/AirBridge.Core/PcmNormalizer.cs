using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace AirBridge.Core;

/// <summary>Stateful streaming conversion to 44.1 kHz, signed 16-bit little-endian stereo PCM.</summary>
public sealed class PcmNormalizer
{
    private const float Int16ToFloatScale = 1f / 32768f;
    private readonly int _inputRate;
    private readonly int _channels;
    private double _sourcePosition;
    private bool _hasPreviousFrame;
    private float _previousLeft;
    private float _previousRight;
    // Capture uses one normalizer serially, so every buffer, including the
    // returned PCM, is reused across packets instead of allocated per packet.
    private float[] _inputSamples = [];
    private float[] _stereoSamples = [];
    private float[] _resampledSamples = [];
    private byte[] _output = [];

    public PcmNormalizer(int inputRate, int channels)
    {
        if (inputRate <= 0) throw new ArgumentOutOfRangeException(nameof(inputRate));
        if (channels <= 0) throw new ArgumentOutOfRangeException(nameof(channels));
        _inputRate = inputRate;
        _channels = channels;
    }

    /// <summary>Converts one packet. The result is valid only until the next conversion on this instance.</summary>
    public ReadOnlySpan<byte> ConvertFloat32(ReadOnlySpan<byte> input) => ConvertSamples(MemoryMarshal.Cast<byte, float>(input));

    /// <summary>Converts one packet. The result is valid only until the next conversion on this instance.</summary>
    public ReadOnlySpan<byte> ConvertInt16(ReadOnlySpan<byte> input)
    {
        var values = MemoryMarshal.Cast<byte, short>(input);
        var samples = Scratch(ref _inputSamples, values.Length);
        ConvertInt16ToFloat(values, samples);
        return ConvertSamples(samples);
    }

    private ReadOnlySpan<byte> ConvertSamples(ReadOnlySpan<float> samples)
    {
        var frames = samples.Length / _channels;
        if (frames == 0) return [];

        if (_channels == 2)
        {
            if (_inputRate == 44100 && _sourcePosition == 0d)
                return ConvertStereo44100(samples, frames);
            return ConvertStereoResampled(samples, frames);
        }

        var offset = _hasPreviousFrame ? 1 : 0;
        var withPrevious = Scratch(ref _stereoSamples, (frames + offset) * 2);
        if (_hasPreviousFrame)
        {
            withPrevious[0] = _previousLeft;
            withPrevious[1] = _previousRight;
        }

        if (_channels == 1)
        {
            for (var frame = 0; frame < frames; frame++)
            {
                var sample = samples[frame];
                var dest = (frame + offset) * 2;
                withPrevious[dest] = sample;
                withPrevious[dest + 1] = sample;
            }
        }
        else
        {
            for (var frame = 0; frame < frames; frame++)
            {
                var start = frame * _channels;
                var left = samples[start];
                var right = samples[start + 1];
                if (_channels > 2)
                {
                    var center = samples[start + 2] * .707f;
                    left += center;
                    right += center;
                }
                if (_channels > 4) left += samples[start + 4] * .5f;
                if (_channels > 5) right += samples[start + 5] * .5f;
                var dest = (frame + offset) * 2;
                withPrevious[dest] = left * 0.5f;
                withPrevious[dest + 1] = right * 0.5f;
            }
        }

        _previousLeft = withPrevious[^2];
        _previousRight = withPrevious[^1];
        _hasPreviousFrame = true;

        var totalFrames = frames + offset;
        var step = _inputRate / 44100d;
        var outputBytes = Scratch(ref _output, (int)(frames / step + 2) * 2 * sizeof(short));
        var output = MemoryMarshal.Cast<byte, short>(outputBytes);
        var outputCount = ResampleStereoBuffer(withPrevious, totalFrames, step, output);
        return outputBytes[..(outputCount * sizeof(short))];
    }

    private ReadOnlySpan<byte> ConvertStereo44100(ReadOnlySpan<float> samples, int frames)
    {
        var outputFrames = _hasPreviousFrame ? frames : frames - 1;
        var outputBytes = Scratch(ref _output, Math.Max(0, outputFrames) * 2 * sizeof(short));
        var output = MemoryMarshal.Cast<byte, short>(outputBytes);
        var outIndex = 0;

        if (_hasPreviousFrame)
        {
            output[0] = ToInt16(_previousLeft);
            output[1] = ToInt16(_previousRight);
            outIndex = 2;
        }

        var directSamples = (frames - 1) * 2;
        if (directSamples > 0)
            ConvertFloatToInt16Span(samples[..directSamples], output[outIndex..]);

        var lastStart = (frames - 1) * 2;
        _previousLeft = samples[lastStart];
        _previousRight = samples[lastStart + 1];
        _hasPreviousFrame = true;
        return outputBytes[..(outputFrames * 2 * sizeof(short))];
    }

    private ReadOnlySpan<byte> ConvertStereoResampled(ReadOnlySpan<float> samples, int frames)
    {
        var offset = _hasPreviousFrame ? 1 : 0;
        var totalFrames = frames + offset;
        var step = _inputRate / 44100d;
        var maxOutputSamples = (int)(frames / step + 2) * 2;
        var resampled = Scratch(ref _resampledSamples, maxOutputSamples);
        var outputCount = 0;
        var position = _sourcePosition;

        if (_hasPreviousFrame)
        {
            var prevL = _previousLeft;
            var prevR = _previousRight;
            var nextL = samples[0];
            var nextR = samples[1];
            var deltaL = nextL - prevL;
            var deltaR = nextR - prevR;
            while (position < 1d && position + 1d < totalFrames)
            {
                var fraction = (float)position;
                resampled[outputCount] = prevL + (deltaL * fraction);
                resampled[outputCount + 1] = prevR + (deltaR * fraction);
                outputCount += 2;
                position += step;
            }
        }

        if (position + 1d < totalFrames)
        {
            ref var srcRef = ref MemoryMarshal.GetReference(samples);
            ref var dstRef = ref MemoryMarshal.GetReference(resampled);
            var limit = totalFrames - 1d;
            while (position < limit)
            {
                var index = (int)position;
                var fraction = (float)(position - index);
                var baseIndex = (nuint)((index - offset) * 2);
                var aL = Unsafe.Add(ref srcRef, baseIndex);
                var aR = Unsafe.Add(ref srcRef, baseIndex + 1);
                var bL = Unsafe.Add(ref srcRef, baseIndex + 2);
                var bR = Unsafe.Add(ref srcRef, baseIndex + 3);
                Unsafe.Add(ref dstRef, (nuint)outputCount) = aL + ((bL - aL) * fraction);
                Unsafe.Add(ref dstRef, (nuint)(outputCount + 1)) = aR + ((bR - aR) * fraction);
                outputCount += 2;
                position += step;
            }
        }

        _sourcePosition = position - (totalFrames - 1);
        var lastStart = (frames - 1) * 2;
        _previousLeft = samples[lastStart];
        _previousRight = samples[lastStart + 1];
        _hasPreviousFrame = true;

        var outputBytes = Scratch(ref _output, outputCount * sizeof(short));
        ConvertFloatToInt16Span(resampled[..outputCount], MemoryMarshal.Cast<byte, short>(outputBytes));
        return outputBytes;
    }

    private int ResampleStereoBuffer(ReadOnlySpan<float> withPrevious, int totalFrames, double step, Span<short> output)
    {
        var resampled = Scratch(ref _resampledSamples, output.Length);
        var outputCount = 0;
        var position = _sourcePosition;
        var limit = totalFrames - 1d;
        ref var srcRef = ref MemoryMarshal.GetReference(withPrevious);
        ref var dstRef = ref MemoryMarshal.GetReference(resampled);
        while (position < limit)
        {
            var index = (int)position;
            var fraction = (float)(position - index);
            var baseIndex = (nuint)(index * 2);
            var aL = Unsafe.Add(ref srcRef, baseIndex);
            var aR = Unsafe.Add(ref srcRef, baseIndex + 1);
            var bL = Unsafe.Add(ref srcRef, baseIndex + 2);
            var bR = Unsafe.Add(ref srcRef, baseIndex + 3);
            Unsafe.Add(ref dstRef, (nuint)outputCount) = aL + ((bL - aL) * fraction);
            Unsafe.Add(ref dstRef, (nuint)(outputCount + 1)) = aR + ((bR - aR) * fraction);
            outputCount += 2;
            position += step;
        }
        _sourcePosition = position - (totalFrames - 1);
        ConvertFloatToInt16Span(resampled[..outputCount], output[..outputCount]);
        return outputCount;
    }

    private static void ConvertInt16ToFloat(ReadOnlySpan<short> values, Span<float> samples)
    {
        var i = 0;
        if (Avx2.IsSupported && values.Length >= 8)
        {
            var scale = Vector256.Create(Int16ToFloatScale);
            ref var src = ref MemoryMarshal.GetReference(values);
            ref var dst = ref MemoryMarshal.GetReference(samples);
            var limit = values.Length - 8;
            for (; i <= limit; i += 8)
            {
                var s16 = Vector128.LoadUnsafe(ref src, (nuint)i);
                var i32 = Avx2.ConvertToVector256Int32(s16);
                var f32 = Avx.ConvertToVector256Single(i32) * scale;
                f32.StoreUnsafe(ref dst, (nuint)i);
            }
        }
        for (; i < values.Length; i++) samples[i] = values[i] * Int16ToFloatScale;
    }

    private static void ConvertFloatToInt16Span(ReadOnlySpan<float> src, Span<short> dst)
    {
        var i = 0;
        if (Avx2.IsSupported && src.Length >= 16)
        {
            var negOne = Vector256.Create(-1f);
            var posOne = Vector256.Create(1f);
            var zero = Vector256<float>.Zero;
            var negScale = Vector256.Create(32768f);
            var posScale = Vector256.Create(32767f);
            ref var srcRef = ref MemoryMarshal.GetReference(src);
            ref var dstRef = ref MemoryMarshal.GetReference(dst);
            var limit = src.Length - 16;
            for (; i <= limit; i += 16)
            {
                var v0 = Vector256.LoadUnsafe(ref srcRef, (nuint)i);
                var c0 = Vector256.Min(Vector256.Max(v0, negOne), posOne);
                var s0 = Vector256.ConditionalSelect(Vector256.LessThan(v0, zero), negScale, posScale);
                var i0 = Avx.ConvertToVector256Int32(Avx.RoundToNearestInteger(c0 * s0));

                var v1 = Vector256.LoadUnsafe(ref srcRef, (nuint)(i + 8));
                var c1 = Vector256.Min(Vector256.Max(v1, negOne), posOne);
                var s1 = Vector256.ConditionalSelect(Vector256.LessThan(v1, zero), negScale, posScale);
                var i1 = Avx.ConvertToVector256Int32(Avx.RoundToNearestInteger(c1 * s1));

                var packed = Avx2.PackSignedSaturate(i0, i1);
                var ordered = Avx2.Permute4x64(packed.AsInt64(), 0b11_01_10_00).AsInt16();
                ordered.StoreUnsafe(ref dstRef, (nuint)i);
            }
        }
        else if (Sse41.IsSupported && src.Length >= 8)
        {
            var negOne = Vector128.Create(-1f);
            var posOne = Vector128.Create(1f);
            var zero = Vector128<float>.Zero;
            var negScale = Vector128.Create(32768f);
            var posScale = Vector128.Create(32767f);
            ref var srcRef = ref MemoryMarshal.GetReference(src);
            ref var dstRef = ref MemoryMarshal.GetReference(dst);
            var limit = src.Length - 8;
            for (; i <= limit; i += 8)
            {
                var v0 = Vector128.LoadUnsafe(ref srcRef, (nuint)i);
                var c0 = Vector128.Min(Vector128.Max(v0, negOne), posOne);
                var s0 = Vector128.ConditionalSelect(Vector128.LessThan(v0, zero), negScale, posScale);
                var i0 = Sse2.ConvertToVector128Int32(Sse41.RoundToNearestInteger(c0 * s0));

                var v1 = Vector128.LoadUnsafe(ref srcRef, (nuint)(i + 4));
                var c1 = Vector128.Min(Vector128.Max(v1, negOne), posOne);
                var s1 = Vector128.ConditionalSelect(Vector128.LessThan(v1, zero), negScale, posScale);
                var i1 = Sse2.ConvertToVector128Int32(Sse41.RoundToNearestInteger(c1 * s1));

                Sse2.PackSignedSaturate(i0, i1).StoreUnsafe(ref dstRef, (nuint)i);
            }
        }

        for (; i < src.Length; i++) dst[i] = ToInt16(src[i]);
    }

    private static Span<T> Scratch<T>(ref T[] buffer, int length)
    {
        if (buffer.Length < length) buffer = new T[length];
        return buffer.AsSpan(0, length);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static short ToInt16(float value) =>
        (short)MathF.Round(Math.Clamp(value, -1f, 1f) * (value < 0f ? 32768f : 32767f));
}
