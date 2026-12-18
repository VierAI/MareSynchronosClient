namespace MareSynchronos.Services.TextureCap;

/// <summary>
/// 1.15.6.442: pure GPU texture-memory estimator from a Penumbra/Lumina .tex header.
/// Computes the unpadded GPU subresource allocation in bytes for the full stored mip chain
/// (<c>MipCount</c> levels from 0 to <c>MipCount - 1</c>) in the texture's native format:
///  - Block-compressed formats (BC1, BC2, BC3, BC4, BC5, BC6H, BC7): 4x4 pixel blocks with a
///    minimum of 1 block per side (8 bytes/block for BC1/BC4; 16 bytes/block for BC2/BC3/BC5/BC6H/BC7).
///  - Uncompressed formats (L8/A8, 16-bit, 32-bit RGBA/BGRA/R32F/R16G16F/depth, 64-bit, 128-bit):
///    width * height * bytes-per-pixel.
///  - 3D textures: mip depth halves each level (min 1).
///  - Cubemaps: 6 faces (multiplied by ArraySize when ArraySize &gt; 1 for cubemap arrays).
///  - 2D texture arrays: multiplied by ArraySize (min 1).
/// Vendor-specific GPU page/tiling alignment overhead and D3D11 format promotion (e.g. L8 -&gt; BGRA8)
/// are intentionally excluded so the estimate is deterministic across GPUs.
/// </summary>
public static class TexGpuSizeEstimator
{
    public const int MaxDimension = 16384;
    public const int MaxDepth = 2048;
    public const int MaxMipCount = 13;

    // 1.15.6.442: Lumina TexFile.Attribute texture-type flags.
    public const uint TextureType1D = 0x400000;
    public const uint TextureType2D = 0x800000;
    public const uint TextureType3D = 0x1000000;
    public const uint TextureTypeCube = 0x2000000;
    public const uint TextureType2DArray = 0x10000000;
    public const uint TextureTypeMask = 0x13C00000;

    /// <summary>Bytes for a single 2D slice at one mip level, or -1 for an unsupported format.</summary>
    public static long SliceBytes(uint format, int width, int height)
    {
        if (width <= 0 || height <= 0) return -1;
        long w = width;
        long h = height;
        long blocksW = (w + 3) / 4;
        long blocksH = (h + 3) / 4;
        long blocks = blocksW * blocksH;
        return format switch
        {
            // Block-compressed (4x4 blocks, min 1x1 block)
            0x3420 or 0x6120 => blocks * 8,                                         // BC1 (DXT1), BC4
            0x3430 or 0x3431 or 0x6230 or 0x6330 or 0x6432 => blocks * 16,          // BC2 (DXT3), BC3 (DXT5), BC5, BC6H, BC7
            // Uncompressed integer / float / depth formats
            0x1130 or 0x1131 => w * h,                                              // L8, A8 (1 BPP)
            0x1440 or 0x1441 or 0x4140 or 0x5140 => w * h * 2,                      // B4G4R4A4, B5G5R5A1, D16, Shadow16 (2 BPP)
            0x1450 or 0x1451 or 0x1452 or 0x2150 or 0x2250 or 0x4250 or 0x5150 => w * h * 4, // BGRA8, BGRX8, ARGB8, R32F, R16G16F, D24S8, Shadow24 (4 BPP)
            0x2260 or 0x2460 => w * h * 8,                                          // R32G32F, R16G16B16A16F (8 BPP)
            0x2470 => w * h * 16,                                                   // R32G32B32A32F (16 BPP)
            _ => -1,
        };
    }

    /// <summary>
    /// Estimate GPU memory in bytes from parsed <see cref="TexMipTrimmer.TexInfo"/>.
    /// Returns -1 when type, dimensions, mip count or format are invalid/unsupported.
    /// </summary>
    public static long Estimate(TexMipTrimmer.TexInfo info)
    {
        var type = info.Attribute & TextureTypeMask;
        bool is1D = type == TextureType1D;
        bool is2D = type == TextureType2D;
        bool is3D = type == TextureType3D;
        bool isCube = type == TextureTypeCube;
        bool is2DArray = type == TextureType2DArray;
        if (!is1D && !is2D && !is3D && !isCube && !is2DArray) return -1;

        if (info.Width <= 0 || info.Width > MaxDimension) return -1;
        int height = is1D ? (info.Height <= 0 ? 1 : info.Height) : info.Height;
        if (height <= 0 || height > MaxDimension) return -1;
        if (is1D && height > 1) return -1;
        if (info.MipCount < 1 || info.MipCount > MaxMipCount) return -1;

        int depth = 1;
        if (is3D)
        {
            if (info.Depth <= 0 || info.Depth > MaxDepth) return -1;
            depth = info.Depth;
        }
        else if (info.Depth > 1)
        {
            // Non-3D textures should have Depth 0 or 1; reject obviously corrupted headers.
            return -1;
        }

        if (SliceBytes(info.Format, 1, 1) < 0) return -1;

        long slices = isCube
            ? 6L * Math.Max(1, info.ArraySize)
            : is2DArray
                ? Math.Max(1, info.ArraySize)
                : 1L;

        long perSlice = 0;
        for (int i = 0; i < info.MipCount; i++)
        {
            int w = Math.Max(1, info.Width >> i);
            int h = is1D ? 1 : Math.Max(1, height >> i);
            int d = is3D ? Math.Max(1, depth >> i) : 1;
            long level = SliceBytes(info.Format, w, h);
            if (level <= 0) return -1;
            try
            {
                perSlice = checked(perSlice + checked(level * d));
            }
            catch (OverflowException)
            {
                return -1;
            }
        }

        try
        {
            return checked(perSlice * slices);
        }
        catch (OverflowException)
        {
            return -1;
        }
    }

    /// <summary>
    /// Parse an 80-byte .tex header and estimate GPU memory in bytes.
    /// Rejects buffers shorter than <see cref="TexMipTrimmer.HeaderSize"/> or headers with invalid mip offsets.
    /// </summary>
    public static bool TryEstimateFromHeader(ReadOnlySpan<byte> header, out long gpuBytes)
    {
        gpuBytes = 0;
        if (header.Length < TexMipTrimmer.HeaderSize) return false;
        var info = TexMipTrimmer.ParseHeader(header);
        // 1.15.6.442: sanity-check first mip offset when populated (must not point inside the 80-byte header).
        uint firstMipOffset = BitConverter.ToUInt32(header.Slice(28, 4));
        if (firstMipOffset != 0 && firstMipOffset < TexMipTrimmer.HeaderSize) return false;

        var est = Estimate(info);
        if (est <= 0) return false;
        gpuBytes = est;
        return true;
    }

    /// <summary>Reads only the 80-byte header from <paramref name="path"/> (stack buffer, zero heap allocation).</summary>
    public static bool TryEstimateFromFile(string path, out long gpuBytes)
    {
        gpuBytes = 0;
        if (string.IsNullOrEmpty(path)) return false;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            Span<byte> buf = stackalloc byte[TexMipTrimmer.HeaderSize];
            int total = 0;
            while (total < buf.Length)
            {
                int n = fs.Read(buf[total..]);
                if (n <= 0) return false;
                total += n;
            }
            return TryEstimateFromHeader(buf, out gpuBytes);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Returns estimated GPU texture bytes from the .tex header, falling back to <paramref name="fallbackFileSize"/>
    /// (or actual file length if negative) when the header cannot be read or parsed.
    /// </summary>
    public static long EstimateFileOrFallback(string path, long fallbackFileSize = -1)
    {
        if (TryEstimateFromFile(path, out var gpuBytes)) return gpuBytes;
        if (fallbackFileSize >= 0) return fallbackFileSize;
        try
        {
            var fi = new FileInfo(path);
            return fi.Exists ? Math.Max(0, fi.Length) : 0;
        }
        catch
        {
            return 0;
        }
    }
}
