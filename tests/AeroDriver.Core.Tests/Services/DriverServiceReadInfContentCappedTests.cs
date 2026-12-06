using AeroDriver.Core.Services;
using FluentAssertions;
using Xunit;

namespace AeroDriver.Core.Tests.Services;

public class DriverServiceReadInfContentCappedTests
{
    private static string WriteTempInf(string content)
    {
        var path = Path.Combine(Path.GetTempPath(), $"test_inf_{Guid.NewGuid():N}.inf");
        File.WriteAllText(path, content);
        return path;
    }

    private static void DeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (IOException)
        {
            // テスト用一時ファイルの後始末失敗は結果に影響させない
        }
    }

    [Fact]
    public void ReadInfContentCapped_BelowLimit_ReturnsExactFullContentWithoutMarker()
    {
        var expected = "[Version]\nSignature=\"$WINDOWS NT$\"\n; 日本語コメント\n";
        var path = WriteTempInf(expected);

        try
        {
            DriverService.ReadInfContentCapped(path).Should().Be(expected);
        }
        finally
        {
            DeleteQuietly(path);
        }
    }

    [Fact]
    public void ReadInfContentCapped_ExactlyAtLimit_ReturnsFullContentWithoutMarker()
    {
        var expected = new string('x', DriverService.MaxInfContentBytes);
        var path = WriteTempInf(expected);

        try
        {
            DriverService.ReadInfContentCapped(path).Should().Be(expected);
        }
        finally
        {
            DeleteQuietly(path);
        }
    }

    [Fact]
    public void ReadInfContentCapped_OverLimit_ReturnsCappedPrefixWithTruncationMarker()
    {
        var path = WriteTempInf(new string('x', DriverService.MaxInfContentBytes + 1));

        try
        {
            var result = DriverService.ReadInfContentCapped(path);

            result.Should().NotBeNull();
            result!.Length.Should().Be(
                DriverService.MaxInfContentBytes + DriverService.InfContentTruncatedMarker.Length);
            result.EndsWith(DriverService.InfContentTruncatedMarker, StringComparison.Ordinal)
                  .Should().BeTrue();
            result.Should().Be(
                new string('x', DriverService.MaxInfContentBytes) + DriverService.InfContentTruncatedMarker);
        }
        finally
        {
            DeleteQuietly(path);
        }
    }

    [Fact]
    public void ReadInfContentCapped_MissingFile_ReturnsNull()
    {
        var missing = Path.Combine(Path.GetTempPath(), $"missing_inf_{Guid.NewGuid():N}.inf");

        DriverService.ReadInfContentCapped(missing).Should().BeNull();
    }
}
