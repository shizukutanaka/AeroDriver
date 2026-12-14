using System.Net;
using System.Net.Http.Headers;
using AeroDriver.Core.Services;
using FluentAssertions;
using Xunit;

namespace AeroDriver.Core.Tests.Helpers;

public class ResumableFileDownloaderTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Queue<Func<HttpRequestMessage, HttpResponseMessage>> _responses;
        public List<string?> RangeHeaders { get; } = new();
        public int Calls { get; private set; }

        public StubHandler(params Func<HttpRequestMessage, HttpResponseMessage>[] responses)
            => _responses = new Queue<Func<HttpRequestMessage, HttpResponseMessage>>(responses);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            RangeHeaders.Add(request.Headers.Range?.ToString());
            if (_responses.Count == 0)
                throw new InvalidOperationException("Unexpected extra HTTP request");
            return Task.FromResult(_responses.Dequeue()(request));
        }
    }

    private static HttpResponseMessage TruncatedFullResponse(byte[] full, int bytesToSend)
    {
        var content = new ByteArrayContent(full.Take(bytesToSend).ToArray());
        content.Headers.ContentLength = full.Length;
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private static HttpResponseMessage PartialResponse(byte[] full, long start)
    {
        var bytes = full.Skip((int)start).ToArray();
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentLength = bytes.Length;
        content.Headers.ContentRange = new ContentRangeHeaderValue(start, full.Length - 1, full.Length);
        return new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content };
    }

    [Fact]
    public async Task DownloadAsync_TruncatedBody_ResumesFromExistingLength()
    {
        var full = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
        using var handler = new StubHandler(
            _ => TruncatedFullResponse(full, 10),
            _ => PartialResponse(full, 10));
        using var client = new HttpClient(handler);
        var path = Path.Combine(Path.GetTempPath(), $"download_{Guid.NewGuid():N}.bin");

        var result = await ResumableFileDownloader.DownloadAsync(
            client, "https://example.com/driver.cab", path,
            maxBytes: 1024, cancellationToken: default, firstRetryDelay: TimeSpan.Zero);

        result.Success.Should().BeTrue();
        result.Attempts.Should().Be(2);
        result.UsedResume.Should().BeTrue();
        Convert.ToHexString(await File.ReadAllBytesAsync(path)).Should().Be(Convert.ToHexString(full));
        handler.RangeHeaders[1].Should().Be("bytes=10-");
    }

    [Fact]
    public async Task DownloadAsync_ServerIgnoresRange_RestartsCleanly()
    {
        var full = Enumerable.Range(0, 24).Select(i => (byte)(i + 3)).ToArray();
        using var handler = new StubHandler(
            _ => TruncatedFullResponse(full, 8),
            _ =>
            {
                var content = new ByteArrayContent(full);
                content.Headers.ContentLength = full.Length;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            });
        using var client = new HttpClient(handler);
        var path = Path.Combine(Path.GetTempPath(), $"download_{Guid.NewGuid():N}.bin");

        var result = await ResumableFileDownloader.DownloadAsync(
            client, "https://example.com/driver.cab", path,
            maxBytes: 1024, cancellationToken: default, firstRetryDelay: TimeSpan.Zero);

        result.Success.Should().BeTrue();
        result.Attempts.Should().Be(2);
        result.UsedResume.Should().BeTrue();
        Convert.ToHexString(await File.ReadAllBytesAsync(path)).Should().Be(Convert.ToHexString(full));
    }

    [Fact]
    public async Task DownloadAsync_HttpClientTimeoutWithoutCallerCancellation_IsRetried()
    {
        var full = new byte[] { 9, 8, 7, 6 };
        using var handler = new StubHandler(
            _ => throw new TaskCanceledException("HTTP client timeout"),
            _ =>
            {
                var content = new ByteArrayContent(full);
                content.Headers.ContentLength = full.Length;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            });
        using var client = new HttpClient(handler);
        var path = Path.Combine(Path.GetTempPath(), $"download_{Guid.NewGuid():N}.bin");

        var result = await ResumableFileDownloader.DownloadAsync(
            client, "https://example.com/driver.cab", path,
            maxBytes: 1024, cancellationToken: default, firstRetryDelay: TimeSpan.Zero);

        result.Success.Should().BeTrue();
        result.Attempts.Should().Be(2);
        handler.Calls.Should().Be(2);
    }

    [Fact]
    public async Task DownloadAsync_NotSuccessStatus_DoesNotRetry()
    {
        using var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        using var client = new HttpClient(handler);
        var path = Path.Combine(Path.GetTempPath(), $"download_{Guid.NewGuid():N}.bin");

        var result = await ResumableFileDownloader.DownloadAsync(
            client, "https://example.com/driver.cab", path,
            maxBytes: 1024, cancellationToken: default, firstRetryDelay: TimeSpan.Zero);

        result.Success.Should().BeFalse();
        result.Attempts.Should().Be(1);
        handler.Calls.Should().Be(1);
    }

    [Fact]
    public async Task DownloadAsync_TransientFailures_StopAtAttemptLimit()
    {
        using var handler = new StubHandler(
            _ => throw new HttpRequestException("network error"),
            _ => throw new HttpRequestException("network error"),
            _ => throw new HttpRequestException("network error"));
        using var client = new HttpClient(handler);
        var path = Path.Combine(Path.GetTempPath(), $"download_{Guid.NewGuid():N}.bin");

        var result = await ResumableFileDownloader.DownloadAsync(
            client, "https://example.com/driver.cab", path,
            maxBytes: 1024, cancellationToken: default, firstRetryDelay: TimeSpan.Zero);

        result.Success.Should().BeFalse();
        result.Attempts.Should().Be(3);
        handler.Calls.Should().Be(3);
    }

    [Fact]
    public async Task DownloadAsync_DeclaredLengthOverLimit_FailsBeforeWriting()
    {
        var content = new ByteArrayContent(new byte[] { 1 });
        content.Headers.ContentLength = 100;
        using var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        using var client = new HttpClient(handler);
        var path = Path.Combine(Path.GetTempPath(), $"download_{Guid.NewGuid():N}.bin");

        var result = await ResumableFileDownloader.DownloadAsync(
            client, "https://example.com/driver.cab", path,
            maxBytes: 50, cancellationToken: default, firstRetryDelay: TimeSpan.Zero);

        result.Success.Should().BeFalse();
        result.Attempts.Should().Be(1);
        File.Exists(path).Should().BeFalse();
    }
}
