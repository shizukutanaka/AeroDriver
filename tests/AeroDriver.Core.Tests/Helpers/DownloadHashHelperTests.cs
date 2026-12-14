using System.Security.Cryptography;
using System.Text;
using AeroDriver.Core.Helpers;
using FluentAssertions;
using Xunit;

namespace AeroDriver.Core.Tests.Helpers;

public class DownloadHashHelperTests
{
    [Fact]
    public void TryExtractWindowsUpdateHash_Sha1Suffix_ExtractsHash()
    {
        const string hash = "e19f60808bdcbfbd3c3df6be3e71ffc52e43261e";
        var ok = DownloadHashHelper.TryExtractWindowsUpdateHash(
            $"https://catalog.s.download.windowsupdate.com/c/msdownload/update/driver/drvs/2017/07/1cd6a87c-623f-4407-a52d-c31be49e925c_{hash}.cab",
            out var algorithm, out var extracted);

        ok.Should().BeTrue();
        algorithm.Should().Be("SHA1");
        extracted.Should().Be(hash);
    }

    [Fact]
    public void TryExtractWindowsUpdateHash_Sha256Suffix_ExtractsHash()
    {
        var hash = new string('a', 64);
        var ok = DownloadHashHelper.TryExtractWindowsUpdateHash(
            $"https://download.windowsupdate.com/x/package_{hash}.cab",
            out var algorithm, out var extracted);

        ok.Should().BeTrue();
        algorithm.Should().Be("SHA256");
        extracted.Should().Be(hash);
    }

    [Theory]
    [InlineData("https://example.com/package.cab")]
    [InlineData("https://example.com/package_nothex.cab")]
    [InlineData("not-a-url")]
    public void TryExtractWindowsUpdateHash_NoUsableDigest_ReturnsFalse(string url)
    {
        DownloadHashHelper.TryExtractWindowsUpdateHash(url, out _, out _).Should().BeFalse();
    }

    [Fact]
    public async Task VerifyExpectedHashes_MatchingSha256_ReturnsTrue()
    {
        var path = Path.Combine(Path.GetTempPath(), $"hash_{Guid.NewGuid():N}.bin");
        var bytes = Encoding.UTF8.GetBytes("driver payload");
        await File.WriteAllBytesAsync(path, bytes);
        var expected = Convert.ToHexString(SHA256.HashData(bytes));

        var ok = await DownloadHashHelper.VerifyExpectedHashesAsync(path, expected, null, default);

        ok.Should().BeTrue();
    }

    [Fact]
    public async Task VerifyExpectedHashes_MismatchedSha256_ReturnsFalse()
    {
        var path = Path.Combine(Path.GetTempPath(), $"hash_{Guid.NewGuid():N}.bin");
        await File.WriteAllBytesAsync(path, Encoding.UTF8.GetBytes("driver payload"));

        var ok = await DownloadHashHelper.VerifyExpectedHashesAsync(path, new string('0', 64), null, default);

        ok.Should().BeFalse();
    }

    [Fact]
    public async Task VerifyExpectedHashes_MalformedExpectedHash_FailsClosed()
    {
        var path = Path.Combine(Path.GetTempPath(), $"hash_{Guid.NewGuid():N}.bin");
        await File.WriteAllBytesAsync(path, Encoding.UTF8.GetBytes("driver payload"));

        var ok = await DownloadHashHelper.VerifyExpectedHashesAsync(path, "not-a-sha256", null, default);

        ok.Should().BeFalse();
    }

    [Fact]
    public async Task VerifyExpectedHashes_NoExpectedHash_ReturnsTrue()
    {
        var ok = await DownloadHashHelper.VerifyExpectedHashesAsync(
            Path.GetTempFileName(), null, null, default);

        ok.Should().BeTrue();
    }
}
