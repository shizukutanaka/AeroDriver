using AeroDriver.Core.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AeroDriver.Core.Tests.Services;

// IAsyncLifetime: IDisposable の非同期版（xUnit 2025 推奨）
// DisposeAsync で await が使えるため非同期クリーンアップに対応
public class SettingsServiceTests : IAsyncLifetime
{
    private readonly string _tempFile;
    private readonly SettingsService _sut;

    public SettingsServiceTests()
    {
        _tempFile = Path.Combine(Path.GetTempPath(), $"aerodriver_settings_{Guid.NewGuid():N}.json");
        _sut = new SettingsService(NullLogger<SettingsService>.Instance, _tempFile);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (File.Exists(_tempFile))
            await Task.Run(() => File.Delete(_tempFile));
    }

    [Fact]
    public void Defaults_AreReasonable()
    {
        _sut.AutoUpdateEnabled.Should().BeTrue();
        _sut.BackupEnabled.Should().BeTrue();
        _sut.IncludeBetaDrivers.Should().BeFalse();
        _sut.MaxBackupGenerations.Should().Be(3);
    }

    [Fact]
    public void Save_ThenReload_PreservesValues()
    {
        _sut.AutoUpdateEnabled = false;
        _sut.MaxBackupGenerations = 5;
        _sut.Save();

        // 新しいインスタンスで読み直す
        var reloaded = new SettingsService(NullLogger<SettingsService>.Instance, _tempFile);
        reloaded.AutoUpdateEnabled.Should().BeFalse();
        reloaded.MaxBackupGenerations.Should().Be(5);
    }

    [Fact]
    public void ResetToDefaults_RestoresDefaults()
    {
        _sut.AutoUpdateEnabled = false;
        _sut.MaxBackupGenerations = 10;
        _sut.ResetToDefaults();

        _sut.AutoUpdateEnabled.Should().BeTrue();
        _sut.MaxBackupGenerations.Should().Be(3);
    }

    [Fact]
    public void MaxBackupGenerations_CannotBeZeroOrNegative()
    {
        _sut.MaxBackupGenerations = 0;
        _sut.MaxBackupGenerations.Should().Be(1);

        _sut.MaxBackupGenerations = -5;
        _sut.MaxBackupGenerations.Should().Be(1);
    }

    [Fact]
    public void Load_InvalidMaxBackupGenerations_ClampsToOne()
    {
        File.WriteAllText(_tempFile, "{ \"MaxBackupGenerations\": 0 }");
        var zeroLoaded = new SettingsService(NullLogger<SettingsService>.Instance, _tempFile);
        zeroLoaded.MaxBackupGenerations.Should().Be(1);

        File.WriteAllText(_tempFile, "{ \"MaxBackupGenerations\": -5 }");
        var negativeLoaded = new SettingsService(NullLogger<SettingsService>.Instance, _tempFile);
        negativeLoaded.MaxBackupGenerations.Should().Be(1);
    }

    [Fact]
    public void Load_MissingFile_UsesDefaults()
    {
        // ファイルが存在しない状態でロード
        var fresh = new SettingsService(NullLogger<SettingsService>.Instance,
            Path.Combine(Path.GetTempPath(), $"nonexistent_{Guid.NewGuid():N}.json"));
        fresh.BackupEnabled.Should().BeTrue(); // デフォルト値
    }

    [Fact]
    public void Load_CorruptFile_FallsBackToDefaults()
    {
        File.WriteAllText(_tempFile, "{ invalid json !!!");
        var corrupted = new SettingsService(NullLogger<SettingsService>.Instance, _tempFile);
        corrupted.AutoUpdateEnabled.Should().BeTrue(); // デフォルト値にフォールバック
    }

    [Fact]
    public void Save_AppGeneratedFile_StaysFarBelowReadLimit()
    {
        // 設定ファイルは固定スキーマの小さな JSON である、という前提をテストで固定する。
        // 実測では現在の書き込み側が生成する最大でも Linux で約208バイト、Windows の CRLF では約216バイト(2026-12-16時点)
        _sut.AutoUpdateEnabled = false;
        _sut.IncludeBetaDrivers = false;
        _sut.BackupEnabled = false;
        _sut.CreateRestorePoint = false;
        _sut.MaxBackupGenerations = int.MaxValue;
        _sut.ThemeName = "Light";
        _sut.CultureName = "pt-BR";
        _sut.Save();

        new FileInfo(_tempFile).Length.Should().BeLessThan(1024);
        new FileInfo(_tempFile).Length.Should().BeLessThan(SettingsService.MaxSettingsFileBytes);
    }

    [Fact]
    public void Load_ValidFileBelowSizeLimit_PreservesValues()
    {
        // 上限は異常な肥大化を止めるためのもので、上限内の既存/将来の JSON まで
        // 読めなくしてはいけない。未知プロパティは従来どおり無視される
        var padding = new string('x', 32 * 1024);
        File.WriteAllText(_tempFile,
            "{ \"AutoUpdateEnabled\": false, \"MaxBackupGenerations\": 9, \"FuturePadding\": \"" + padding + "\" }");
        new FileInfo(_tempFile).Length.Should().BeLessThan(SettingsService.MaxSettingsFileBytes);

        var loaded = new SettingsService(NullLogger<SettingsService>.Instance, _tempFile);

        loaded.AutoUpdateEnabled.Should().BeFalse();
        loaded.MaxBackupGenerations.Should().Be(9);
    }

    [Fact]
    public void Load_OversizedFile_FallsBackToDefaults()
    {
        // settings.json は利用者プロファイル配下で、非昇格プロセスが差し込める。
        // 先頭が有効な JSON でも、上限を超えるファイルを全部メモリへ読んでから
        // 失敗するのではなく、上限で打ち切って既定値へフォールバックする
        var padding = new string('x', (int)SettingsService.MaxSettingsFileBytes);
        File.WriteAllText(_tempFile,
            "{ \"AutoUpdateEnabled\": false, \"FuturePadding\": \"" + padding + "\" }");
        (new FileInfo(_tempFile).Length > SettingsService.MaxSettingsFileBytes).Should().BeTrue();

        var loaded = new SettingsService(NullLogger<SettingsService>.Instance, _tempFile);

        loaded.AutoUpdateEnabled.Should().BeTrue();
        loaded.MaxBackupGenerations.Should().Be(3);
    }
}
