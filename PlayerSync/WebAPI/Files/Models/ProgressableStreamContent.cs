using MareSynchronos.MareConfiguration;
using System.Net;
using System.Threading;

namespace MareSynchronos.WebAPI.Files.Models;

public class ProgressableStreamContent : StreamContent
{
    private const int _defaultBufferSize = 4096;
    private readonly int _bufferSize;
    private readonly IProgress<UploadProgress>? _progress;
    private readonly Stream _streamToWrite;
    private bool _contentConsumed;
    private readonly MareConfigService _mareConfigService;

    public ProgressableStreamContent(Stream streamToWrite, MareConfigService mareConfigService, IProgress<UploadProgress>? downloader)
        : this(streamToWrite, _defaultBufferSize, mareConfigService, downloader)
    {
    }

    public ProgressableStreamContent(Stream streamToWrite, int bufferSize, MareConfigService mareConfigService, IProgress<UploadProgress>? progress)
        : base(streamToWrite, bufferSize)
    {
        if (streamToWrite == null)
        {
            throw new ArgumentNullException(nameof(streamToWrite));
        }

        if (bufferSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(bufferSize));
        }

        _streamToWrite = streamToWrite;
        _bufferSize = bufferSize;
        _mareConfigService = mareConfigService;
        _progress = progress;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _streamToWrite.Dispose();
        }

        base.Dispose(disposing);
    }

    // HttpClient on .NET 5+ calls the CancellationToken overload. StreamContent implements
    // that itself and does not call this two-argument method, so we forward to the override below.
    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        => SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        PrepareContent();

        var buffer = new byte[_bufferSize];
        var size = _streamToWrite.Length;
        long uploaded = 0;

        using (_streamToWrite)
        try
        {
            while (true)
            {
                var length = await _streamToWrite.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                if (length <= 0)
                {
                    break;
                }

                uploaded += length;
                _progress?.Report(new UploadProgress(uploaded, size));
                await stream.WriteAsync(buffer.AsMemory(0, length), cancellationToken).ConfigureAwait(false);

                if (_mareConfigService.Current.DebugThrottleUploads)
                {
                    await Task.Delay(100, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            // What this upload actually sent goes to the usage graph once, when it ends or is cancelled.
            MareSynchronos.Services.Usage.TransferUsage.AddUpload(uploaded);
        }
    }

    protected override bool TryComputeLength(out long length)
    {
        length = _streamToWrite.Length;
        return true;
    }

    private void PrepareContent()
    {
        if (_contentConsumed)
        {
            if (_streamToWrite.CanSeek)
            {
                _streamToWrite.Position = 0;
            }
            else
            {
                throw new InvalidOperationException("The stream has already been read.");
            }
        }

        _contentConsumed = true;
    }
}