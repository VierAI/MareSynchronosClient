
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.PixelFormats;

namespace MareSynchronos.Utils;

public static class ImageTools
{
    /// <summary>
    /// 1.15.6.421 (420 audit F-1): profile pictures are only ever PNG or JPEG, so decoding is limited to those two formats
    /// (the TIFF, GIF, BMP, WebP... decoders are not reachable), to the first frame, and without metadata (no ICC/EXIF
    /// parsing). That keeps the ImageSharp 3.1.x advisories (TIFF decoders/encoder, ICC CLUT parsing, HistogramEqualization,
    /// which is never called) out of reach. ImageSharp 3.2 needs a Six Labors license key to build, so it stays on 3.1.12.
    /// </summary>
    public static readonly DecoderOptions PngJpegOnly = new()
    {
        Configuration = new Configuration(new PngConfigurationModule(), new JpegConfigurationModule()),
        MaxFrames = 1,
        SkipMetadata = true,
    };

    public static byte[] ConvertJpegToPng(ReadOnlySpan<byte> jpegBytes)
    {
        using var inputStream = new MemoryStream(jpegBytes.ToArray(), writable: false);
        using Image<Rgba32> image = Image.Load<Rgba32>(PngJpegOnly, inputStream);

        var pngEncoder = new PngEncoder
        {
            CompressionLevel = PngCompressionLevel.NoCompression,
            FilterMethod = PngFilterMethod.Adaptive,
            ColorType = PngColorType.Rgb,
            BitDepth = PngBitDepth.Bit8
        };

        using var outputStream = new MemoryStream();
        image.Save(outputStream, pngEncoder);
        return outputStream.ToArray();
    }
}




