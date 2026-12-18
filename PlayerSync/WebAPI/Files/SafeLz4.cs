using K4os.Compression.LZ4.Legacy;
using System.Buffers.Binary;

namespace MareSynchronos.WebAPI.Files;

/// <summary>1.15.6.440 (P3): thrown when an LZ4 payload declares or produces more bytes than allowed.</summary>
public sealed class Lz4SizeLimitExceededException : IOException
{
    public Lz4SizeLimitExceededException(long declaredOrReadBytes, long maxAllowedBytes)
        : base($"LZ4 decompressed size {declaredOrReadBytes} exceeds limit {maxAllowedBytes}")
    {
        DeclaredOrReadBytes = declaredOrReadBytes;
        MaxAllowedBytes = maxAllowedBytes;
    }

    public long DeclaredOrReadBytes { get; }
    public long MaxAllowedBytes { get; }
}

/// <summary>
/// 1.15.6.440 (P3): bounded LZ4 decompression helpers so a crafted header or stream cannot trigger a decompression
/// bomb or multi-GB allocation. Checks the 8-byte LZ4Wrapper header before allocating or decoding.
/// </summary>
public static class SafeLz4
{
    /// <summary>Hard maximum decompressed size for a single downloaded mod file when raw size is unknown (512 MiB).</summary>
    public const long HardMaxDecompressedBytes = 512L * 1024 * 1024;

    /// <summary>Maximum decompressed size for pose JSON payloads (16 MiB).</summary>
    public const long MaxPoseDecompressedBytes = 16L * 1024 * 1024;

    /// <summary>Maximum decompressed size for an MCDF header (16 MiB).</summary>
    public const long MaxMcdfHeaderBytes = 16L * 1024 * 1024;

    /// <summary>Maximum total decompressed bytes across an MCDF archive (2 GiB).</summary>
    public const long MaxMcdfTotalBytes = 2L * 1024 * 1024 * 1024;

    private const int WrapperHeaderSize = 8;

    /// <summary>1.15.6.440: slack over the server's expected raw size before a payload is rejected (the hash check still verifies
    /// the content; the slack only avoids failing a good file forever if a reported raw size is slightly off).</summary>
    public const long ExpectedSizeMinSlackBytes = 1L * 1024 * 1024;

    /// <summary>Computes the effective cap: twice expectedRawSize (at least +1 MiB) when known (&gt; 0), always bounded by hardMaxBytes.</summary>
    public static long EffectiveLimit(long expectedRawSize, long hardMaxBytes = HardMaxDecompressedBytes)
    {
        var hard = hardMaxBytes > 0 ? hardMaxBytes : HardMaxDecompressedBytes;
        if (expectedRawSize <= 0) return hard;
        var slack = Math.Max(expectedRawSize, ExpectedSizeMinSlackBytes);
        var tolerant = expectedRawSize > long.MaxValue - slack ? long.MaxValue : expectedRawSize + slack;
        return Math.Min(tolerant, hard);
    }

    /// <summary>
    /// Validates the 8-byte LZ4Wrapper header against <paramref name="expectedRawSize"/> (if &gt; 0) and
    /// <paramref name="hardMaxBytes"/> BEFORE calling <see cref="LZ4Wrapper.Unwrap(byte[], int)"/> so oversized
    /// payloads are rejected without allocating the declared output buffer.
    /// </summary>
    public static byte[] UnwrapBounded(byte[] compressed, long expectedRawSize = 0, long hardMaxBytes = HardMaxDecompressedBytes)
    {
        ArgumentNullException.ThrowIfNull(compressed);
        var limit = EffectiveLimit(expectedRawSize, hardMaxBytes);

        if (compressed.Length < WrapperHeaderSize)
            throw new InvalidDataException($"LZ4 payload too short ({compressed.Length} bytes)");

        // LZ4Wrapper 8-byte header: [0..4] = uncompressed output length (uint32 LE), [4..8] = compressed length (uint32 LE).
        long declaredOutput = BinaryPrimitives.ReadUInt32LittleEndian(compressed.AsSpan(0, 4));
        long declaredCompressed = BinaryPrimitives.ReadUInt32LittleEndian(compressed.AsSpan(4, 4));

        if (declaredOutput > limit)
            throw new Lz4SizeLimitExceededException(declaredOutput, limit);

        if (declaredOutput == 0)
            return [];

        long payloadBytes = compressed.Length - WrapperHeaderSize;
        if (declaredCompressed == 0)
        {
            if (payloadBytes < declaredOutput)
                throw new InvalidDataException($"LZ4 uncompressed payload truncated ({payloadBytes} < {declaredOutput})");
        }
        else if (payloadBytes < declaredCompressed)
        {
            throw new InvalidDataException($"LZ4 compressed payload truncated ({payloadBytes} < {declaredCompressed})");
        }

        byte[] result;
        try
        {
            result = LZ4Wrapper.Unwrap(compressed);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidDataException("Corrupt LZ4 payload", ex);
        }

        if (result.LongLength > limit)
            throw new Lz4SizeLimitExceededException(result.LongLength, limit);

        return result;
    }
}

/// <summary>
/// 1.15.6.440 (P3): wraps a decompressing stream (e.g. LZ4Stream for .mcdf import) and aborts immediately once total
/// read bytes exceed <see cref="MaxBytes"/>, without allocating the full size first.
/// </summary>
public sealed class BoundedReadStream : Stream
{
    private readonly Stream _inner;
    private readonly bool _leaveOpen;
    private long _totalRead;

    public BoundedReadStream(Stream inner, long maxBytes, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(inner);
        if (maxBytes < 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        _inner = inner;
        MaxBytes = maxBytes;
        _leaveOpen = leaveOpen;
    }

    public long MaxBytes { get; }
    public long TotalRead => _totalRead;

    public override bool CanRead => _inner.CanRead;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => _totalRead;
        set => throw new NotSupportedException();
    }

    public override void Flush() => _inner.Flush();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (count == 0) return 0;
        long remaining = MaxBytes - _totalRead;
        // Read at most remaining + 1 so we detect any extra byte past the cap without reading an unbounded chunk.
        int toRead = (int)Math.Min(count, remaining < int.MaxValue ? remaining + 1 : int.MaxValue);
        int read = _inner.Read(buffer, offset, toRead);
        if (read > 0)
        {
            _totalRead += read;
            if (_totalRead > MaxBytes)
                throw new Lz4SizeLimitExceededException(_totalRead, MaxBytes);
        }
        return read;
    }

    public override int Read(Span<byte> buffer)
    {
        if (buffer.Length == 0) return 0;
        long remaining = MaxBytes - _totalRead;
        int toRead = (int)Math.Min(buffer.Length, remaining < int.MaxValue ? remaining + 1 : int.MaxValue);
        int read = _inner.Read(buffer[..toRead]);
        if (read > 0)
        {
            _totalRead += read;
            if (_totalRead > MaxBytes)
                throw new Lz4SizeLimitExceededException(_totalRead, MaxBytes);
        }
        return read;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_leaveOpen)
            _inner.Dispose();
        base.Dispose(disposing);
    }
}
