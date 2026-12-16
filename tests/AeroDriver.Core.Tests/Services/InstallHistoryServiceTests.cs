using System.Text.Json;
using AeroDriver.Core.Models;
using AeroDriver.Core.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AeroDriver.Core.Tests.Services;

/// <summary>
/// InstallHistoryService は追記のみの JSONL。設計上いちばん重要な性質は
/// 「途中まで書かれた行があっても、それ以外の履歴を失わない」こと。
/// </summary>
public class InstallHistoryServiceTests : IDisposable
{
    private readonly List<string> _tempFiles = new();

    private InstallHistoryService Create(out string path)
    {
        path = Path.Combine(Path.GetTempPath(), $"test_history_{Guid.NewGuid():N}.jsonl");
        _tempFiles.Add(path);
        return new InstallHistoryService(NullLogger<InstallHistoryService>.Instance, path);
    }

    private static InstallHistoryEntry Entry(string device, string toVersion, bool success = true) => new()
    {
        TimestampUtc = DateTime.UtcNow,
        DeviceId = $"PCI\\{device}",
        DeviceName = device,
        ToVersion = toVersion,
        Success = success,
        Result = success ? "Success" : "InstallerFailed",
    };

    [Fact]
    public async Task GetHistory_NoFile_ReturnsEmpty()
    {
        var sut = Create(out _);
        (await sut.GetHistoryAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Record_ThenGetHistory_RoundTripsFields()
    {
        var sut = Create(out _);
        await sut.RecordAsync(new InstallHistoryEntry
        {
            TimestampUtc = new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc),
            DeviceId = "PCI\\VEN_10DE&DEV_2204",
            DeviceName = "Test GPU",
            HardwareId = "PCI\\VEN_10DE&DEV_2204",
            FromVersion = "31.0.15.3667",
            ToVersion = "32.0.15.7270",
            UpdateSource = "Windows Update Agent",
            Result = "Success",
            Success = true,
            RestorePointSequence = 42,
            BackupCreated = true,
        });

        var all = await sut.GetHistoryAsync();

        all.Should().HaveCount(1);
        var e = all[0];
        e.DeviceName.Should().Be("Test GPU");
        e.FromVersion.Should().Be("31.0.15.3667");
        e.ToVersion.Should().Be("32.0.15.7270");
        e.RestorePointSequence.Should().Be(42);
        e.BackupCreated.Should().BeTrue();
        e.TimestampUtc.Should().Be(new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc));
    }

    [Fact]
    public async Task GetHistory_ReturnsNewestFirst()
    {
        var sut = Create(out _);
        await sut.RecordAsync(Entry("First", "1.0"));
        await sut.RecordAsync(Entry("Second", "2.0"));
        await sut.RecordAsync(Entry("Third", "3.0"));

        var all = await sut.GetHistoryAsync();

        all.Select(e => e.DeviceName).Should().ContainInOrder("Third", "Second", "First");
    }

    [Fact]
    public async Task GetHistory_RespectsLimit()
    {
        var sut = Create(out _);
        for (int i = 0; i < 5; i++)
            await sut.RecordAsync(Entry($"Device{i}", $"{i}.0"));

        (await sut.GetHistoryAsync(limit: 2)).Should().HaveCount(2);
        (await sut.GetHistoryAsync(limit: 0)).Should().HaveCount(5);
    }

    [Fact]
    public async Task GetHistory_TornFinalLine_KeepsEarlierEntries()
    {
        // JSONL を選んだ理由そのものの回帰テスト:
        // 電源断等で最後の行が途中までしか書かれていなくても、それ以前の履歴は失われない
        var sut = Create(out var path);
        await sut.RecordAsync(Entry("Good1", "1.0"));
        await sut.RecordAsync(Entry("Good2", "2.0"));

        // 書き込み途中を模して、閉じていないJSONを追記する
        await File.AppendAllTextAsync(path, "{\"DeviceName\":\"Torn\",\"ToVer");

        var all = await sut.GetHistoryAsync();

        all.Should().HaveCount(2, "壊れた行だけを読み飛ばし、健全な履歴は保持されるべき");
        all.Select(e => e.DeviceName).Should().ContainInOrder("Good2", "Good1");
    }

    [Fact]
    public async Task GetHistory_CorruptLineInMiddle_KeepsSurroundingEntries()
    {
        var sut = Create(out var path);
        await sut.RecordAsync(Entry("Before", "1.0"));
        await File.AppendAllTextAsync(path, "this is not json at all\n");
        await sut.RecordAsync(Entry("After", "2.0"));

        var all = await sut.GetHistoryAsync();

        all.Should().HaveCount(2);
        all.Select(e => e.DeviceName).Should().ContainInOrder("After", "Before");
    }

    [Fact]
    public async Task Record_FailuresAreAlsoRecorded()
    {
        // 失敗も証跡。「何を試して何が駄目だったか」が後から分かる必要がある
        var sut = Create(out _);
        await sut.RecordAsync(Entry("Bad Driver", "9.9", success: false));

        var all = await sut.GetHistoryAsync();

        all.Should().HaveCount(1);
        all[0].Success.Should().BeFalse();
        all[0].Result.Should().Be("InstallerFailed");
    }

    [Fact]
    public async Task Record_ConcurrentWrites_ProduceIntactLines()
    {
        // 追記は _writeLock で直列化される。行が混ざると全件パースできなくなる
        var sut = Create(out _);

        await Task.WhenAll(Enumerable.Range(0, 20)
            .Select(i => sut.RecordAsync(Entry($"Device{i}", $"{i}.0"))));

        var all = await sut.GetHistoryAsync();
        all.Should().HaveCount(20, "並行追記でも行が破損してはいけない");
    }

    [Fact]
    public async Task GetHistory_OversizedFile_ReturnsNewestBoundedTail()
    {
        // install-history.jsonl は利用者プロファイル配下にあり、非昇格プロセスでも差し込める。
        // 上限なしで全行読むと昇格済みプロセスのメモリを圧迫できるため、異常に大きい
        // ファイルでは末尾(新しい側)の bounded window だけを復元する
        var sut = Create(out var path);
        var written = 0;
        var sb = new System.Text.StringBuilder();
        while (sb.Length < InstallHistoryService.MaxHistoryReadBytes + 4096)
        {
            sb.Append(JsonSerializer.Serialize(Entry($"Device{written:D8}", "1.0"))).Append('\n');
            written++;
        }
        await File.WriteAllTextAsync(path, sb.ToString());

        var entries = await sut.GetHistoryAsync();

        (entries.Count > 0).Should().BeTrue();
        entries.Count.Should().BeLessThan(written, "読み込みは全件ではなく末尾の上限範囲に制限されるべき");
        entries[0].DeviceName.Should().Be($"Device{written - 1:D8}", "最新の行は末尾にあるため失われてはいけない");
        entries.Select(e => e.DeviceName).Should().NotContain("Device00000000", "古い先頭側は上限の外に落ちる");
    }

    [Fact]
    public async Task GetHistory_HugeSingleLine_DoesNotHideFollowingNewestEntry()
    {
        // DeviceName 等は WMI/更新元由来で長さが未検証。1行だけで読み込み上限を超える
        // 異常行があっても、続く新しい正常行は末尾窗口に入る限り復元できるべき
        var sut = Create(out var path);
        var hugeDevice = new string('x', (int)InstallHistoryService.MaxHistoryReadBytes + 1024);
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(Entry(hugeDevice, "1.0")) + "\n");
        await File.AppendAllTextAsync(path, JsonSerializer.Serialize(Entry("SmallNewest", "2.0")) + "\n");

        var entries = await sut.GetHistoryAsync();

        entries.Should().HaveCount(1);
        entries[0].DeviceName.Should().Be("SmallNewest");
    }

    [Fact]
    public async Task Record_PreexistingOversizedFile_TrimsWithoutReadingWholeFileAndKeepsNewest()
    {
        // 既存の切り詰めは「5 MiB 超なら新しい側を残す」安全網だが、切り詰め自身が
        // 全行読みだと巨大ファイルを直す途中にメモリを使い切る。バイト上限付きで
        // 末尾を残すことを間接的に検証する
        var sut = Create(out var path);
        var written = 0;
        var sb = new System.Text.StringBuilder();
        while (sb.Length < InstallHistoryService.MaxFileSizeBytes + 4096)
        {
            sb.Append(JsonSerializer.Serialize(Entry($"seq-{written:D8}", "1.0"))).Append('\n');
            written++;
        }
        await File.WriteAllTextAsync(path, sb.ToString());
        var before = new FileInfo(path).Length;

        await sut.RecordAsync(Entry("Newest", "9.9"));

        var after = new FileInfo(path).Length;
        after.Should().BeLessThan(before);
        after.Should().BeLessThan(InstallHistoryService.MaxFileSizeBytes,
            "末尾 2.5 MiB へ切り詰めてから1件追記するため、通常の1件サイズでは再び 5 MiB を超えない");

        var entries = await sut.GetHistoryAsync();
        (entries.Count > 0).Should().BeTrue();
        entries[0].DeviceName.Should().Be("Newest");
        entries.Select(e => e.DeviceName).Should().NotContain("seq-00000000");
    }

    public void Dispose()
    {
        foreach (var f in _tempFiles)
        {
            try { File.Delete(f); } catch (IOException) { }
        }
    }
}
