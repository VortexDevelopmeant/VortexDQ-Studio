using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;

namespace VortexDQStudio.Studio;

/// <summary>
/// Measures this PC's upload speed by sending random (incompressible) data to the VortexDQ
/// speed-test endpoint and timing it here, so the measurement covers the creator's own line.
/// </summary>
public static class UploadSpeedTest
{
    public static readonly Uri DefaultEndpoint = new("https://vortexdq.com/v1/speedtest");

    /// <summary>Upload speed in kilobits per second. Takes at most about <paramref name="budget"/>.</summary>
    public static async Task<int> MeasureAsync(Uri? endpoint = null, TimeSpan? budget = null, HttpMessageHandler? handler = null, CancellationToken cancellationToken = default)
    {
        endpoint ??= DefaultEndpoint;
        var limit = budget ?? TimeSpan.FromSeconds(6);
        using var http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        http.Timeout = limit + TimeSpan.FromSeconds(10);

        // Warm-up: opens the connection (TLS, TCP slow start) so the timed run measures throughput.
        await SendAsync(http, endpoint, 256 << 10, limit, cancellationToken).ConfigureAwait(false);
        var (bytes, elapsed) = await SendAsync(http, endpoint, 24 << 20, limit, cancellationToken).ConfigureAwait(false);
        if (bytes < 64 << 10 || elapsed <= TimeSpan.Zero)
        {
            throw new InvalidOperationException("The upload test did not send enough data to measure.");
        }

        return (int)Math.Min(int.MaxValue, bytes * 8 / elapsed.TotalMilliseconds);
    }

    private static async Task<(long Bytes, TimeSpan Elapsed)> SendAsync(HttpClient http, Uri endpoint, long size, TimeSpan limit, CancellationToken cancellationToken)
    {
        var content = new CountingContent(size);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(limit);
        var started = Stopwatch.GetTimestamp();
        try
        {
            using var response = await http.PostAsync(endpoint, content, deadline.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                throw new InvalidOperationException("Upload tests are limited to a few per minute. Try again shortly.");
            }

            response.EnsureSuccessStatusCode();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Time budget reached: what was sent so far is the measurement (a slow line).
        }

        return (content.Sent, Stopwatch.GetElapsedTime(started));
    }

    private sealed class CountingContent(long size) : HttpContent
    {
        private long _sent;

        public long Sent => Interlocked.Read(ref _sent);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            await SerializeToStreamAsync(stream, context, CancellationToken.None).ConfigureAwait(false);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            var chunk = RandomNumberGenerator.GetBytes(64 << 10);
            long remaining = size;
            while (remaining > 0)
            {
                var count = (int)Math.Min(chunk.Length, remaining);
                await stream.WriteAsync(chunk.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                remaining -= count;
                Interlocked.Add(ref _sent, count);
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = size;
            return true;
        }
    }
}
