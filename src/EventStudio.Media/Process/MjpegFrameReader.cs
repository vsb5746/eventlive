namespace EventStudio.Media.Process;

/// <summary>
/// Splits an MJPEG byte stream (FFmpeg <c>-f mjpeg pipe:1</c>) into JPEG frames using the
/// SOI (FF D8) / EOI (FF D9) markers. Inside entropy-coded data 0xFF is always byte-stuffed,
/// so FF D9 only appears at the real end of image.
/// </summary>
public sealed class MjpegFrameReader
{
    private const int MaxFrameBytes = 8 * 1024 * 1024;
    private readonly MemoryStream _frame = new();
    private bool _inFrame;
    private byte _prev;

    /// <summary>Feeds bytes; invokes <paramref name="onFrame"/> for each complete JPEG.</summary>
    public void Feed(ReadOnlySpan<byte> data, Action<byte[]> onFrame)
    {
        foreach (var b in data)
        {
            if (!_inFrame)
            {
                if (_prev == 0xFF && b == 0xD8)
                {
                    _inFrame = true;
                    _frame.SetLength(0);
                    _frame.WriteByte(0xFF);
                    _frame.WriteByte(0xD8);
                }
                _prev = b;
                continue;
            }

            _frame.WriteByte(b);
            if (_prev == 0xFF && b == 0xD9)
            {
                onFrame(_frame.ToArray());
                _inFrame = false;
                _prev = 0;
                continue;
            }
            if (_frame.Length > MaxFrameBytes)
            {
                _inFrame = false; // corrupt stream: resync on next SOI
            }
            _prev = b;
        }
    }

    public async Task PumpAsync(Stream source, Action<byte[]> onFrame, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        int n;
        while ((n = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            Feed(buffer.AsSpan(0, n), onFrame);
        }
    }
}
