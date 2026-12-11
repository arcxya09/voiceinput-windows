using System.Runtime.InteropServices;

namespace RealtimeTranscription.Core;

/// <summary>Streaming windowed-sinc resampling. Positions and filter history survive callback boundaries.</summary>
public sealed class PcmResampler
{
    private readonly int inputRate;
    private readonly int outputRate;
    private float[] buffer = new float[2048];
    private int bufferStart, bufferLength;
    private long baseIndex, inputCount, outputCount;
    private bool finished;
    private readonly int half;
    private readonly Dictionary<int,(double[] Weights,double Norm)> kernels = [];
    public PcmResampler(int inputRate, int outputRate = 16000)
    {
        if (inputRate < 8000 || inputRate > 384000 || outputRate < 8000) throw new ArgumentOutOfRangeException(nameof(inputRate));
        this.inputRate = inputRate; this.outputRate = outputRate;
        // Keep at least the original 48 kHz filter's time span when downsampling
        // high-rate devices. A fixed 48-tap kernel aliases 192/384 kHz input.
        half = Math.Max(24, (int)Math.Ceiling(8.0 * inputRate / outputRate));
    }
    public short[] Add(ReadOnlySpan<float> mono, bool finish = false)
    {
        if (finished) throw new InvalidOperationException("Resampler already finished.");
        if (mono.Length > 0)
        {
            EnsureCapacity(mono.Length);
            var dest = buffer.AsSpan(bufferStart + bufferLength, mono.Length);
            for (int i = 0; i < mono.Length; i++)
            {
                float x = mono[i];
                dest[i] = float.IsFinite(x) ? Math.Clamp(x, -1f, 1f) : 0f;
            }
            bufferLength += mono.Length;
            inputCount += mono.Length;
        }
        long target = inputCount * outputRate / inputRate;
        int maxOut = (int)Math.Max(0, target - outputCount);
        if (maxOut == 0)
        {
            TrimConsumed();
            finished = finish;
            return [];
        }
        var result = new short[maxOut];
        int written = 0;
        ReadOnlySpan<float> bufSpan = buffer;
        long availableLimit = Math.Min(inputCount, baseIndex + bufferLength);
        while (outputCount < target)
        {
            long numerator = outputCount * inputRate;
            long center = numerator / outputRate;
            if (!finish && center + half >= inputCount) break;
            var kernel = Kernel((int)(numerator % outputRate));
            var weights = kernel.Weights;
            long firstK = center - half + 1;
            int tapStart = (int)Math.Max(0, baseIndex - firstK);
            int tapEnd = (int)Math.Min(weights.Length, availableLimit - firstK);
            double sum = 0;
            if (tapStart < tapEnd)
            {
                int srcBase = bufferStart + (int)(firstK - baseIndex);
                for (int tap = tapStart; tap < tapEnd; tap++)
                    sum += bufSpan[srcBase + tap] * weights[tap];
            }
            double value = kernel.Norm == 0 ? 0 : sum / kernel.Norm;
            result[written++] = (short)Math.Clamp((int)Math.Round(value * 32767), short.MinValue, short.MaxValue);
            outputCount++;
        }
        TrimConsumed();
        finished = finish;
        if (written == 0) return [];
        if (written != result.Length) Array.Resize(ref result, written);
        return result;
    }

    private void EnsureCapacity(int incoming)
    {
        if (bufferStart + bufferLength + incoming <= buffer.Length) return;
        if (bufferLength + incoming <= buffer.Length)
        {
            if (bufferLength > 0) Array.Copy(buffer, bufferStart, buffer, 0, bufferLength);
            bufferStart = 0;
            return;
        }
        int newCapacity = Math.Max(buffer.Length * 2, bufferLength + incoming);
        var next = new float[newCapacity];
        if (bufferLength > 0) Array.Copy(buffer, bufferStart, next, 0, bufferLength);
        buffer = next;
        bufferStart = 0;
    }

    private void TrimConsumed()
    {
        long retainFrom = Math.Max(0, outputCount * inputRate / outputRate - half);
        int remove = (int)Math.Min(bufferLength, Math.Max(0, retainFrom - baseIndex));
        if (remove <= 0) return;
        bufferStart += remove;
        bufferLength -= remove;
        baseIndex += remove;
        if (bufferLength == 0) bufferStart = 0;
    }

    private (double[] Weights,double Norm) Kernel(int phase)
    {
        if (kernels.TryGetValue(phase, out var cached)) return cached;
        double fraction = (double)phase / outputRate;
        double cutoff = Math.Min(1.0, (double)outputRate / inputRate) * 0.94;
        var weights = new double[2 * half];
        double norm = 0;
        for (int i = 0; i < weights.Length; i++)
        {
            double d = fraction - (i - half + 1);
            double sinc = Math.Abs(d) < 1e-12 ? cutoff : Math.Sin(Math.PI * cutoff * d) / (Math.PI * d);
            weights[i] = sinc * (0.5 + 0.5 * Math.Cos(Math.PI * d / half));
            norm += weights[i];
        }
        // Common 44.1/48/96/192/384 kHz formats use at most 160 phases.
        // Bound memory for unusual custom rates rather than caching every phase.
        var kernel = (weights, norm);
        if (kernels.Count < 512) kernels[phase] = kernel;
        return kernel;
    }
}

public sealed class PcmFramer
{
    private const int FrameBytes = 3200;
    private readonly byte[] pending = new byte[FrameBytes];
    private int pendingCount;

    public List<byte[]> Add(ReadOnlySpan<short> samples, bool finish = false)
    {
        int capacity = (pendingCount + samples.Length * 2) / FrameBytes + (finish && (pendingCount + samples.Length * 2) % FrameBytes != 0 ? 1 : 0);
        var frames = new List<byte[]>(capacity);
        if (BitConverter.IsLittleEndian)
        {
            ReadOnlySpan<byte> raw = MemoryMarshal.AsBytes(samples);
            int offset = 0;
            while (offset < raw.Length)
            {
                if (pendingCount == 0 && raw.Length - offset >= FrameBytes)
                {
                    frames.Add(raw.Slice(offset, FrameBytes).ToArray());
                    offset += FrameBytes;
                    continue;
                }
                int take = Math.Min(FrameBytes - pendingCount, raw.Length - offset);
                raw.Slice(offset, take).CopyTo(pending.AsSpan(pendingCount, take));
                pendingCount += take;
                offset += take;
                if (pendingCount == FrameBytes)
                {
                    frames.Add(pending.ToArray());
                    pendingCount = 0;
                }
            }
        }
        else
        {
            foreach (short value in samples)
            {
                pending[pendingCount++] = (byte)value;
                pending[pendingCount++] = (byte)(value >> 8);
                if (pendingCount == FrameBytes)
                {
                    frames.Add(pending.ToArray());
                    pendingCount = 0;
                }
            }
        }
        if (finish && pendingCount > 0)
        {
            frames.Add(pending.AsSpan(0, pendingCount).ToArray());
            pendingCount = 0;
        }
        return frames;
    }
}
