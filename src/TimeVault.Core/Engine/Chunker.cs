namespace TimeVault.Core.Engine;

/// <summary>
/// Content-defined chunking (FastCDC-style gear hash). When a big file changes in one place,
/// only the chunks around the change are new – the rest is deduplicated against older snapshots.
/// </summary>
public static class Chunker
{
    public const int MinSize = 256 * 1024;
    public const int AvgSize = 1024 * 1024;
    public const int MaxSize = 4 * 1024 * 1024;

    // Masks on the high bits (they depend on the last 64 bytes). More bits before the average size = harder to cut.
    private const ulong MaskS = ((1UL << 22) - 1) << 42;
    private const ulong MaskL = ((1UL << 18) - 1) << 46;

    private static readonly ulong[] Gear = BuildGear();

    private static ulong[] BuildGear()
    {
        // Deterministic table (SplitMix64) – must never change, otherwise dedup against old backups breaks.
        var t = new ulong[256];
        ulong x = 0x54696D655661756CUL; // "TimeVaul"
        for (int i = 0; i < 256; i++)
        {
            x += 0x9E3779B97F4A7C15UL;
            ulong z = x;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            t[i] = z ^ (z >> 31);
        }
        return t;
    }

    /// <summary>Length of the next chunk at the start of <paramref name="data"/>. Only valid when data holds MaxSize bytes or the rest of the file.</summary>
    public static int CutPoint(ReadOnlySpan<byte> data)
    {
        int n = data.Length;
        if (n <= MinSize) return n;
        if (n > MaxSize) n = MaxSize;
        int normal = Math.Min(AvgSize, n);
        ulong h = 0;
        int i = MinSize;
        for (; i < normal; i++)
        {
            h = (h << 1) + Gear[data[i]];
            if ((h & MaskS) == 0) return i + 1;
        }
        for (; i < n; i++)
        {
            h = (h << 1) + Gear[data[i]];
            if ((h & MaskL) == 0) return i + 1;
        }
        return n;
    }

    /// <summary>Splits a stream into chunks; the callback gets a span valid only during the call.</summary>
    public static void Split(Stream input, Action<ReadOnlyMemory<byte>> onChunk, CancellationToken ct = default)
    {
        var buffer = new byte[MaxSize];
        int filled = 0;
        bool eof = false;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            while (!eof && filled < buffer.Length)
            {
                int r = input.Read(buffer, filled, buffer.Length - filled);
                if (r == 0) eof = true; else filled += r;
            }
            if (filled == 0) return;
            int cut = CutPoint(buffer.AsSpan(0, filled));
            onChunk(buffer.AsMemory(0, cut));
            Buffer.BlockCopy(buffer, cut, buffer, 0, filled - cut);
            filled -= cut;
            if (eof && filled == 0) return;
        }
    }
}
