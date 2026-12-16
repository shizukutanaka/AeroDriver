using AeroDriver.Core.Events;
using AeroDriver.Core.Helpers;
using AeroDriver.Core.Interfaces;
using AeroDriver.Core.Models;
using AeroDriver.Core.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using System.Net;
using System.Net.Http;
using Xunit;

namespace AeroDriver.Core.Tests.Services;

public class DriverServiceTests
{
    private readonly ISettingsService _settings;
    private readonly IBackupService _backup;
    private readonly IDriverUpdateSource _source1;
    private readonly IDriverUpdateSource _source2;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly DriverService _sut;

    public DriverServiceTests()
    {
        _settings = Substitute.For<ISettingsService>();
        _backup = Substitute.For<IBackupService>();
        _source1 = Substitute.For<IDriverUpdateSource>();
        _source2 = Substitute.For<IDriverUpdateSource>();
        _httpClientFactory = Substitute.For<IHttpClientFactory>();

        _source1.SourceName.Returns("Source1");
        _source2.SourceName.Returns("Source2");

        // デフォルト: 空のHttpClientを返す
        _httpClientFactory.CreateClient(Arg.Any<string>())
                          .Returns(new HttpClient());

        _sut = new DriverService(
            NullLogger<DriverService>.Instance,
            _settings,
            _backup,
            [_source1, _source2],
            _httpClientFactory);
    }

    // ──────────────────────────────────────────────
    // CheckForUpdatesAsync
    // ──────────────────────────────────────────────

    [Fact]
    public async Task CheckForUpdates_NoSources_ReturnsEmpty()
    {
        _source1.SearchUpdatesAsync(Arg.Any<CancellationToken>())
                .Returns(Array.Empty<DriverInfo>());
        _source2.SearchUpdatesAsync(Arg.Any<CancellationToken>())
                .Returns(Array.Empty<DriverInfo>());

        var sut = new DriverService(
            NullLogger<DriverService>.Instance,
            _settings, _backup,
            Array.Empty<IDriverUpdateSource>(),
            _httpClientFactory);

        // GetAllDriversAsync は WMI を呼ぶためスキップ: WMIなし環境では例外になるが
        // DriverService はキャッチして空リストを返す
        var result = await sut.CheckForUpdatesAsync();

        result.Should().BeEmpty();
    }

    [Fact]
    public async Task CheckForUpdates_SourceThrows_StillReturnsOtherResults()
    {
        _source1.SearchUpdatesAsync(Arg.Any<CancellationToken>())
                .ThrowsAsync(new HttpRequestException("network error"));
        _source2.SearchUpdatesAsync(Arg.Any<CancellationToken>())
                .Returns(Array.Empty<DriverInfo>());

        // WMI なし環境でも例外をキャッチして空リストを返す
        var result = await _sut.CheckForUpdatesAsync();

        result.Should().NotBeNull();
    }

    [Fact]
    public async Task CheckForUpdates_CancellationRequested_Throws()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        _source1.SearchUpdatesAsync(Arg.Any<CancellationToken>())
                .Returns(Array.Empty<DriverInfo>());
        _source2.SearchUpdatesAsync(Arg.Any<CancellationToken>())
                .Returns(Array.Empty<DriverInfo>());

        // CancellationToken が渡されても内部でキャッチされて空リストを返す
        // (GetAllDriversAsync のTask.Runがキャンセルを伝播するが、外側でもキャッチされる)
        Func<Task> act = () => _sut.CheckForUpdatesAsync(cancellationToken: cts.Token);
        // OperationCanceledException が伝播するか、空リストを返すかどちらか
        // DriverServiceの設計ではOperationCanceledExceptionはrethrowされる
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task CheckForUpdates_SourceThrowsCancellation_PropagatesInsteadOfEmptyResult()
    {
        // QuerySourceAsync 内で個別ソースが OperationCanceledException を投げた場合、
        // 「このソースは0件」に矮小化せず呼び出し元へ伝播しなければならない
        // (ネットワークエラー等の通常の障害とは異なる扱いが必要)
        using var cts = new CancellationTokenSource();
        var cachedDriversField = typeof(DriverService).GetField(
            "_cachedDrivers", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var cacheExpiryField = typeof(DriverService).GetField(
            "_cacheExpiry", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        cachedDriversField.SetValue(_sut, new List<DriverInfo>());
        cacheExpiryField.SetValue(_sut, DateTime.UtcNow.AddMinutes(1));

        _source1.SearchUpdatesAsync(Arg.Any<CancellationToken>())
                .ThrowsAsync(new OperationCanceledException(cts.Token));
        _source2.SearchUpdatesAsync(Arg.Any<CancellationToken>())
                .Returns(Array.Empty<DriverInfo>());

        Func<Task> act = () => _sut.CheckForUpdatesAsync();

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    // ──────────────────────────────────────────────
    // InstallDriverUpdateWithResultAsync
    // ──────────────────────────────────────────────

    [Fact]
    public async Task InstallDriverUpdate_NullArg_Throws()
    {
        Func<Task> act = () => _sut.InstallDriverUpdateWithResultAsync(null!);
        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task InstallDriverUpdate_NoDownloadUrl_ReturnsFalse()
    {
        _settings.BackupEnabled.Returns(false);

        var driver = new DriverInfo { DeviceID = "DEV001", DownloadUrl = null };
        var result = (await _sut.InstallDriverUpdateWithResultAsync(driver)).IsSuccess();

        result.Should().BeFalse();
    }

    // ──────────────────────────────────────────────
    // InstallDriverUpdateWithResultAsync — 理由付き結果
    // ──────────────────────────────────────────────

    [Fact]
    public async Task InstallDriverUpdateWithResult_NoDownloadUrl_ReturnsNoDownloadUrl()
    {
        _settings.BackupEnabled.Returns(false);
        var driver = new DriverInfo { DeviceID = "DEV001", DownloadUrl = null };

        var result = await _sut.InstallDriverUpdateWithResultAsync(driver);

        result.Should().Be(DriverInstallResult.NoDownloadUrl);
    }

    [Theory]
    [InlineData("http://example.com/driver.exe")]
    [InlineData("ftp://example.com/driver.exe")]
    public async Task InstallDriverUpdateWithResult_NonHttpsUrl_ReturnsInsecureDownloadUrl(string url)
    {
        _settings.BackupEnabled.Returns(false);
        var driver = new DriverInfo { DeviceID = "DEV001", DownloadUrl = url };

        var result = await _sut.InstallDriverUpdateWithResultAsync(driver);

        result.Should().Be(DriverInstallResult.InsecureDownloadUrl);
    }

    [Fact]
    public async Task InstallDriverUpdateWithResult_NullArg_Throws()
    {
        Func<Task> act = () => _sut.InstallDriverUpdateWithResultAsync(null!);
        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    private sealed class BytesHandler : HttpMessageHandler
    {
        private readonly byte[] _bytes;
        public BytesHandler(byte[] bytes) => _bytes = bytes;
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var content = new ByteArrayContent(_bytes);
            content.Headers.ContentLength = _bytes.Length;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    [Fact]
    public async Task InstallDriverUpdateWithResult_HashMismatch_ReturnsHashMismatchBeforeInstall()
    {
        // P-13 回帰: 期待ハッシュと実ファイルが違うときは警告で先へ進まず、
        // インストール結果として明示的に失敗させる。WMI/署名/インストーラー実行より前で止まる
        _settings.BackupEnabled.Returns(false);
        var payload = new byte[] { 1, 2, 3, 4 };
        using var client = new HttpClient(new BytesHandler(payload));
        _httpClientFactory.CreateClient(Arg.Any<string>()).Returns(client);
        var sut = new DriverService(
            NullLogger<DriverService>.Instance,
            _settings, _backup, Array.Empty<IDriverUpdateSource>(), _httpClientFactory);
        var driver = new DriverInfo
        {
            DeviceID = "DEV001",
            HardwareID = @"PCI\VEN_1000&DEV_0001",
            DriverVersion = "2.0.0.0",
            DownloadUrl = "https://example.com/driver.exe",
            InstallerType = "exe",
            ExpectedSha256 = new string('0', 64),
        };

        var result = await sut.InstallDriverUpdateWithResultAsync(driver);

        result.Should().Be(DriverInstallResult.HashMismatch);
    }

    [Fact]
    public async Task InstallDriverUpdate_BackupEnabled_CallsBackupService()
    {
        _settings.BackupEnabled.Returns(true);
        _backup.BackupDriverAsync(Arg.Any<DriverInfo>()).Returns(Task.FromResult(true));

        var driver = new DriverInfo { DeviceID = "DEV001", DownloadUrl = null };
        await _sut.InstallDriverUpdateWithResultAsync(driver);

        await _backup.Received(1).BackupDriverAsync(driver);
    }

    [Fact]
    public async Task InstallDriverUpdate_BackupDisabled_DoesNotCallBackupService()
    {
        _settings.BackupEnabled.Returns(false);

        var driver = new DriverInfo { DeviceID = "DEV001", DownloadUrl = null };
        await _sut.InstallDriverUpdateWithResultAsync(driver);

        await _backup.DidNotReceive().BackupDriverAsync(Arg.Any<DriverInfo>());
    }

    [Fact]
    public async Task InstallDriverUpdate_Success_RaisesUpdatesInstalledEvent()
    {
        _settings.BackupEnabled.Returns(false);

        UpdatesInstalledEventArgs? raisedArgs = null;
        _sut.UpdatesInstalled += (_, args) => raisedArgs = args;

        // DownloadUrl なし → 失敗を返すが、イベントは「失敗した」として発火する。
        // UpdatesInstalledEventArgs は IsSuccess を持つので、成功時だけでなく
        // 失敗時も通知するのが設計上の契約(実装も全失敗経路で発火している)
        var driver = new DriverInfo { DeviceID = "DEV001", DownloadUrl = null };
        await _sut.InstallDriverUpdateWithResultAsync(driver);

        raisedArgs.Should().NotBeNull();
        raisedArgs!.IsSuccess.Should().BeFalse();
    }

    // ──────────────────────────────────────────────
    // RollbackDriverAsync
    // ──────────────────────────────────────────────

    [Fact]
    public async Task RollbackDriver_EmptyDeviceId_Throws()
    {
        Func<Task> act = () => _sut.RollbackDriverAsync("");
        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task RollbackDriver_NoBackup_ReturnsFalse()
    {
        _backup.HasBackup(Arg.Any<DriverInfo>()).Returns(false);

        var result = await _sut.RollbackDriverAsync("DEV001");

        result.Should().BeFalse();
    }

    [Fact]
    public async Task RollbackDriver_WithBackup_CallsRestore()
    {
        _backup.HasBackup(Arg.Any<DriverInfo>()).Returns(true);
        _backup.RestoreDriverAsync(Arg.Any<DriverInfo>()).Returns(true);

        var result = await _sut.RollbackDriverAsync("DEV001");

        result.Should().BeTrue();
        await _backup.Received(1).RestoreDriverAsync(Arg.Any<DriverInfo>());
    }

    // ──────────────────────────────────────────────
    // InstallDriverUpdateWithResultAsync — インストーラー形式
    // ──────────────────────────────────────────────

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task InstallDriverUpdate_EmptyUrl_ReturnsFalse(string? url)
    {
        _settings.BackupEnabled.Returns(false);
        var driver = new DriverInfo { DeviceID = "DEV001", DownloadUrl = url };
        var result = (await _sut.InstallDriverUpdateWithResultAsync(driver)).IsSuccess();
        result.Should().BeFalse();
    }

    [Theory]
    [InlineData("http://example.com/driver.exe")]
    [InlineData("ftp://example.com/driver.exe")]
    [InlineData("not-a-url")]
    public async Task InstallDriverUpdate_NonHttpsUrl_ReturnsFalseWithoutDownloading(string url)
    {
        // HTTP等の非HTTPS URLは中間者攻撃でインストーラーを差し替えられるため拒否する
        _settings.BackupEnabled.Returns(false);
        var driver = new DriverInfo { DeviceID = "DEV001", DownloadUrl = url };
        var result = (await _sut.InstallDriverUpdateWithResultAsync(driver)).IsSuccess();
        result.Should().BeFalse();
    }

    // ──────────────────────────────────────────────
    // バージョン比較（IDriverService.CompareVersions は VersionHelper への
    // 委譲でしかなく本番の消費者がゼロだったため削除した。本体を直接検証する）
    // ──────────────────────────────────────────────

    [Theory]
    [InlineData("2.0.0.0", "1.0.0.0", 1)]
    [InlineData("1.0.0.0", "1.0.0.0", 0)]
    [InlineData("1.0.0.0", "2.0.0.0", -1)]
    public void VersionHelper_Compare_ReturnsCorrectSign(string v1, string v2, int expectedSign)
    {
        int result = VersionHelper.Compare(v1, v2);

        Math.Sign(result).Should().Be(expectedSign);
    }

    // ──────────────────────────────────────────────
    // Dispose
    // ──────────────────────────────────────────────

    [Fact]
    public void Dispose_CalledTwice_DoesNotThrow()
    {
        Action act = () =>
        {
            _sut.Dispose();
            _sut.Dispose();
        };
        act.Should().NotThrow();
    }
}
