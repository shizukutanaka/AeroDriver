using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using AeroDriver.Core.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AeroDriver.Core.Tests.Services;

public class VulnerableDriverBlocklistTests : IDisposable
{
    private readonly List<string> _tempFiles = new();

    [Fact]
    public async Task IsKnownVulnerable_HashInList_ReturnsTrue()
    {
        var driverFile = CreateTempFile("malicious driver bytes");
        var sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(driverFile)));

        var blocklist = CreateWithJson($$"""
            [{"KnownVulnerableSamples":[{"SHA256":"{{sha256}}"}]}]
            """);

        (await blocklist.IsKnownVulnerableAsync(driverFile)).Should().BeTrue();
    }

    [Fact]
    public async Task IsKnownVulnerable_MatchIsCaseInsensitive()
    {
        var driverFile = CreateTempFile("malicious driver bytes");
        var sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(driverFile))).ToLowerInvariant();

        var blocklist = CreateWithJson($$"""
            [{"KnownVulnerableSamples":[{"SHA256":"{{sha256}}"}]}]
            """);

        (await blocklist.IsKnownVulnerableAsync(driverFile)).Should().BeTrue();
    }

    [Fact]
    public async Task IsKnownVulnerable_HashNotInList_ReturnsFalse()
    {
        var driverFile = CreateTempFile("perfectly benign driver");

        var blocklist = CreateWithJson("""
            [{"KnownVulnerableSamples":[{"SHA256":"0000000000000000000000000000000000000000000000000000000000000000"}]}]
            """);

        (await blocklist.IsKnownVulnerableAsync(driverFile)).Should().BeFalse();
    }

    [Fact]
    public async Task IsKnownVulnerable_CorruptJson_FailsOpenWithoutThrowing()
    {
        var driverFile = CreateTempFile("some driver");
        var blocklist = CreateWithJson("this is { not json ]");

        Func<Task> act = () => blocklist.IsKnownVulnerableAsync(driverFile);

        await act.Should().NotThrowAsync();
        (await blocklist.IsKnownVulnerableAsync(driverFile)).Should().BeFalse();
    }

    [Fact]
    public async Task IsKnownVulnerable_CacheLargerThanLimit_FailsOpenWithoutUsingContainedHash()
    {
        var driverFile = CreateTempFile("oversized cache regression driver");
        var sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(driverFile)));
        var json = $$"""[{"KnownVulnerableSamples":[{"SHA256":"{{sha256}}"}]}]""";

        // ダウンロード側と同じ 64 MiB を 1 バイト超えるキャッシュ。JSON の後ろの空白は
        // JSON として有効なので、上限がなければ収録ハッシュで照合が True になる。
        var cacheFile = await CreatePaddedCacheFileAsync(json, VulnerableDriverBlocklist.MaxBlocklistBytes + 1);
        var blocklist = new TestableBlocklist(
            NullLogger<VulnerableDriverBlocklist>.Instance,
            new HttpClient(new NotImplementedHandler()),
            cacheFile);

        Func<Task> act = () => blocklist.IsKnownVulnerableAsync(driverFile);

        await act.Should().NotThrowAsync();
        (await blocklist.IsKnownVulnerableAsync(driverFile)).Should().BeFalse();
    }

    [Fact]
    public async Task IsKnownVulnerable_OversizedStaleCacheAfterDownloadFailure_FailsOpenWithoutUsingContainedHash()
    {
        var driverFile = CreateTempFile("oversized fallback cache regression driver");
        var sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(driverFile)));
        var json = $$"""[{"KnownVulnerableSamples":[{"SHA256":"{{sha256}}"}]}]""";
        var cacheFile = await CreatePaddedCacheFileAsync(json, VulnerableDriverBlocklist.MaxBlocklistBytes + 1);
        File.SetLastWriteTimeUtc(cacheFile, DateTime.UtcNow.AddDays(-8));

        // キャッシュが古いため一度ダウンロードを試し、失敗後のフォールバック読み込みでも
        // 同じ上限が効くことを確認する(読み込み経路が2本ある P-01 の再発防止)。
        var handler = new SequencedHandler(new string?[] { null });
        var blocklist = new TestableBlocklist(
            NullLogger<VulnerableDriverBlocklist>.Instance,
            new HttpClient(handler),
            cacheFile);

        Func<Task> act = () => blocklist.IsKnownVulnerableAsync(driverFile);

        await act.Should().NotThrowAsync();
        (await blocklist.IsKnownVulnerableAsync(driverFile)).Should().BeFalse();
        handler.CallCount.Should().Be(1);
    }

    [Fact]
    public async Task IsKnownVulnerable_MalformedJsonShapes_FailOpenWithoutThrowing()
    {
        var driverFile = CreateTempFile("some driver");
        var malformedShapes = new[]
        {
            "{}",
            "123",
            "[123]",
            """[{"KnownVulnerableSamples":[123]}]""",
        };

        foreach (var json in malformedShapes)
        {
            var blocklist = CreateWithJson(json);

            Func<Task> act = () => blocklist.IsKnownVulnerableAsync(driverFile);

            await act.Should().NotThrowAsync();
            (await blocklist.IsKnownVulnerableAsync(driverFile)).Should().BeFalse();
        }

        var sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(driverFile)));
        var validBlocklist = CreateWithJson($$"""
            [{"KnownVulnerableSamples":[{"SHA256":"{{sha256}}"}]}]
            """);

        (await validBlocklist.IsKnownVulnerableAsync(driverFile)).Should().BeTrue();
    }

    [Fact]
    public async Task IsKnownVulnerable_EntriesWithoutSamples_AreSkipped()
    {
        var driverFile = CreateTempFile("some driver");
        var sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(driverFile)));

        // KnownVulnerableSamples 欠落・SHA256欠落・長さ不正が混在してもクラッシュせず有効エントリのみ照合する
        var blocklist = CreateWithJson($$"""
            [
              {"Id":"no-samples"},
              {"KnownVulnerableSamples":[{"MD5":"abc"}]},
              {"KnownVulnerableSamples":[{"SHA256":"tooshort"}]},
              {"KnownVulnerableSamples":[{"SHA256":"{{sha256}}"}]}
            ]
            """);

        (await blocklist.IsKnownVulnerableAsync(driverFile)).Should().BeTrue();
    }

    // テスト用: キャッシュファイルにJSONを直接書き込んで使う（protected コンストラクタでキャッシュパスを注入する）
    private VulnerableDriverBlocklist CreateWithJson(string json)
    {
        var cacheFile = Path.Combine(Path.GetTempPath(), $"test_loldrivers_{Guid.NewGuid():N}.json");
        File.WriteAllText(cacheFile, json);
        File.SetLastWriteTimeUtc(cacheFile, DateTime.UtcNow);
        _tempFiles.Add(cacheFile);

        return new TestableBlocklist(
            NullLogger<VulnerableDriverBlocklist>.Instance,
            new HttpClient(new NotImplementedHandler()),
            cacheFile);
    }

    private async Task<string> CreatePaddedCacheFileAsync(string json, long totalBytes)
    {
        var cacheFile = Path.Combine(Path.GetTempPath(), $"test_loldrivers_{Guid.NewGuid():N}.json");
        _tempFiles.Add(cacheFile);

        var jsonBytes = Encoding.UTF8.GetBytes(json);
        if (jsonBytes.Length > totalBytes)
            throw new ArgumentOutOfRangeException(nameof(totalBytes));

        await using (var stream = new FileStream(cacheFile, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                         bufferSize: 81920, useAsync: true))
        {
            await stream.WriteAsync(jsonBytes);
            var remaining = totalBytes - jsonBytes.Length;
            var padding = new byte[81920];
            Array.Fill(padding, (byte)' ');
            while (remaining > 0)
            {
                var write = (int)Math.Min(remaining, padding.Length);
                await stream.WriteAsync(padding.AsMemory(0, write));
                remaining -= write;
            }
        }

        File.SetLastWriteTimeUtc(cacheFile, DateTime.UtcNow);
        return cacheFile;
    }

    private string CreateTempFile(string content)
    {
        var path = Path.Combine(Path.GetTempPath(), $"test_driver_{Guid.NewGuid():N}.sys");
        File.WriteAllText(path, content);
        _tempFiles.Add(path);
        return path;
    }

    public void Dispose()
    {
        foreach (var file in _tempFiles)
        {
            try { File.Delete(file); } catch (IOException) { }
        }
    }

    private sealed class TestableBlocklist : VulnerableDriverBlocklist
    {
        public TestableBlocklist(
            Microsoft.Extensions.Logging.ILogger<VulnerableDriverBlocklist> logger,
            HttpClient client,
            string cacheFile)
            : base(logger, client, cacheFile) { }
    }

    private sealed class NotImplementedHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
            => throw new NotImplementedException("テスト中はHTTPを呼んではいけません");
    }

    // ── フェイルオープン(空集合)が短TTLで再試行されることの回帰テスト ──

    [Fact]
    public async Task IsKnownVulnerable_FailOpenEmptySet_IsRetriedAfterShortTtl()
    {
        var driverFile = CreateTempFile("some driver bytes");
        var sha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(driverFile)));

        // キャッシュファイルは作らない → ダウンロード経路に入る
        var cacheFile = Path.Combine(Path.GetTempPath(), $"test_loldrivers_{Guid.NewGuid():N}.json");
        _tempFiles.Add(cacheFile);

        // 1回目: 失敗(→フェイルオープンの空集合)、2回目: 当該ハッシュを含む有効なJSON
        var handler = new SequencedHandler(new[]
        {
            null,
            $$"""[{"KnownVulnerableSamples":[{"SHA256":"{{sha}}"}]}]""",
        });

        var clock = new MutableClock(DateTime.UtcNow);
        var blocklist = new ClockableBlocklist(
            NullLogger<VulnerableDriverBlocklist>.Instance, new HttpClient(handler), cacheFile, clock);

        // 1回目: ダウンロード失敗 → 空集合で照合スキップ → false
        (await blocklist.IsKnownVulnerableAsync(driverFile)).Should().BeFalse();
        handler.CallCount.Should().Be(1);

        // 短TTL(15分)未満: 空集合がまだ有効 → 再ダウンロードしない
        clock.Now = clock.Now.AddMinutes(10);
        (await blocklist.IsKnownVulnerableAsync(driverFile)).Should().BeFalse();
        handler.CallCount.Should().Be(1);

        // 短TTL超過: 再ロードされ、2回目のレスポンスで照合が復活する
        clock.Now = clock.Now.AddMinutes(10);
        (await blocklist.IsKnownVulnerableAsync(driverFile)).Should().BeTrue();
        handler.CallCount.Should().Be(2);
    }

    [Fact]
    public async Task IsKnownVulnerable_SuccessfulLoad_IsNotRefetchedWithinCacheLifetime()
    {
        var driverFile = CreateTempFile("some driver bytes");
        var sha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(driverFile)));

        var cacheFile = Path.Combine(Path.GetTempPath(), $"test_loldrivers_{Guid.NewGuid():N}.json");
        _tempFiles.Add(cacheFile);

        // 1回目で成功。2回目以降が呼ばれたら失敗させて「再取得していない」ことを検出する
        var handler = new SequencedHandler(new[]
        {
            $$"""[{"KnownVulnerableSamples":[{"SHA256":"{{sha}}"}]}]""",
        });

        var clock = new MutableClock(DateTime.UtcNow);
        var blocklist = new ClockableBlocklist(
            NullLogger<VulnerableDriverBlocklist>.Instance, new HttpClient(handler), cacheFile, clock);

        (await blocklist.IsKnownVulnerableAsync(driverFile)).Should().BeTrue();

        // 空集合ではないので短TTLは適用されない(7日以内は再取得しない)
        clock.Now = clock.Now.AddHours(6);
        (await blocklist.IsKnownVulnerableAsync(driverFile)).Should().BeTrue();
        handler.CallCount.Should().Be(1);
    }

    private sealed class MutableClock
    {
        public DateTime Now;
        public MutableClock(DateTime now) => Now = now;
    }

    private sealed class ClockableBlocklist : VulnerableDriverBlocklist
    {
        private readonly MutableClock _clock;

        public ClockableBlocklist(
            Microsoft.Extensions.Logging.ILogger<VulnerableDriverBlocklist> logger,
            HttpClient client, string cacheFile, MutableClock clock)
            : base(logger, client, cacheFile) => _clock = clock;

        protected override DateTime UtcNow => _clock.Now;
    }

    /// <summary>指定シーケンスを順に返す。要素が null の呼び出しは例外を投げる(ダウンロード失敗の再現)。</summary>
    private sealed class SequencedHandler : HttpMessageHandler
    {
        private readonly string?[] _responses;
        public int CallCount { get; private set; }

        public SequencedHandler(string?[] responses) => _responses = responses;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var index = CallCount;
            CallCount++;
            var body = index < _responses.Length ? _responses[index] : null;
            if (body == null)
                throw new HttpRequestException("simulated download failure");

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body),
            });
        }
    }
}
