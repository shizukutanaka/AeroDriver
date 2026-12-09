using AeroDriver.Core.Services;
using FluentAssertions;
using Xunit;

namespace AeroDriver.Core.Tests.Services;

/// <summary>
/// BackupService の pnputil 出力読み取り（上限付き読み取り）のテストです。
/// OS 依存なし・ネットワーク不要（pnputil 実プロセスは起動しません）。
/// 読み取りの実体は PnpUtilDriverSource の上限付きヘルパーで、ここでは
/// BackupService 側の上限値（単一パッケージ操作向けの小さな上限）と
/// 両ストリームの配線を固定します。
/// </summary>
public class BackupServicePnpUtilStreamTests
{
    /// <summary>
    /// 指定した文字数をオンデマンドで供給するリーダー。巨大な文字列を
    /// 実体化せずに上限超過のケースを検証するために使います。
    /// EOF まで読まれたかどうか（読み捨てが最後まで行われたか）も記録します。
    /// </summary>
    private sealed class GeneratingReader : TextReader
    {
        private long _remaining;

        public GeneratingReader(long totalChars) => _remaining = totalChars;

        public bool ReachedEnd { get; private set; }

        public override ValueTask<int> ReadAsync(
            Memory<char> buffer, CancellationToken cancellationToken = default)
        {
            if (_remaining <= 0)
            {
                ReachedEnd = true;
                return new ValueTask<int>(0);
            }
            var count = (int)Math.Min(buffer.Length, _remaining);
            buffer.Span[..count].Fill('x');
            _remaining -= count;
            return new ValueTask<int>(count);
        }
    }

    /// <summary>
    /// 最初の読み取りがゲート（相手側ストリームの読み取り開始）を通るまで
    /// 進まないリーダー。stdout を読み切ってから stderr を読み始める実装だと
    /// このゲートが永遠に開かず、並行読みの退行を検出できます。
    /// </summary>
    private sealed class GatedReader : TextReader
    {
        private readonly string _content;
        private readonly Task _gate;
        private readonly Action _onFirstRead;
        private int _position;
        private bool _gatePassed;

        public GatedReader(string content, Task gate, Action onFirstRead)
        {
            _content = content;
            _gate = gate;
            _onFirstRead = onFirstRead;
        }

        public override async ValueTask<int> ReadAsync(
            Memory<char> buffer, CancellationToken cancellationToken = default)
        {
            if (!_gatePassed)
            {
                _onFirstRead();
                await _gate.ConfigureAwait(false);
                _gatePassed = true;
            }
            if (_position >= _content.Length) return 0;
            var count = Math.Min(buffer.Length, _content.Length - _position);
            _content.AsSpan(_position, count).CopyTo(buffer.Span);
            _position += count;
            return count;
        }
    }

    /// <summary>
    /// キャンセルされるまで読み取りが完了しないリーダー。キャンセルが
    /// 握りつぶされずに伝播すること（CLAUDE.md 規則3）の確認に使います。
    /// </summary>
    private sealed class BlockingReader : TextReader
    {
        public override async ValueTask<int> ReadAsync(
            Memory<char> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            return 0;
        }
    }

    [Fact]
    public async Task ReadProcessStreamsAsync_BelowLimits_ReturnsBothStreams()
    {
        using var stdoutReader = new StringReader("exported successfully");
        using var stderrReader = new StringReader(string.Empty);

        var (output, error, errorOverflowed) = await BackupService.ReadProcessStreamsAsync(
            stdoutReader, stderrReader, CancellationToken.None);

        output.Should().Be("exported successfully");
        error.Should().Be(string.Empty);
        errorOverflowed.Should().BeFalse();
    }

    [Fact]
    public async Task ReadProcessStreamsAsync_StdoutExactlyAtLimit_ReturnsFullContent()
    {
        var stdoutReader = new GeneratingReader(BackupService.MaxPnpUtilOutputChars);
        using var stderrReader = new StringReader(string.Empty);

        var (output, _, _) = await BackupService.ReadProcessStreamsAsync(
            stdoutReader, stderrReader, CancellationToken.None);

        output.Length.Should().Be(BackupService.MaxPnpUtilOutputChars);
        stdoutReader.ReachedEnd.Should().BeTrue();
    }

    [Fact]
    public async Task ReadProcessStreamsAsync_StdoutOverLimit_ThrowsInsteadOfReturningPartialContent()
    {
        var stdoutReader = new GeneratingReader(BackupService.MaxPnpUtilOutputChars + 1L);
        using var stderrReader = new StringReader(string.Empty);

        Func<Task> act = async () => await BackupService.ReadProcessStreamsAsync(
            stdoutReader, stderrReader, CancellationToken.None);

        // 途中までの出力を正常な結果として扱わず、専用例外で失敗させる
        await act.Should().ThrowAsync<PnpUtilOutputTooLargeException>();
    }

    [Fact]
    public async Task ReadProcessStreamsAsync_StderrOverLimit_RetainsCapFlagsOverflowAndDrainsToEnd()
    {
        using var stdoutReader = new StringReader("ok");
        var stderrReader = new GeneratingReader(BackupService.MaxPnpUtilErrorChars + 5000L);

        var (output, error, errorOverflowed) = await BackupService.ReadProcessStreamsAsync(
            stdoutReader, stderrReader, CancellationToken.None);

        output.Should().Be("ok");
        error.Length.Should().Be(BackupService.MaxPnpUtilErrorChars);
        errorOverflowed.Should().BeTrue();
        // 上限を超えても読み捨てを最後まで続けないと、書き手（子プロセス）が
        // パイプ詰まりで止まる。EOF まで読まれたことを確認する
        stderrReader.ReachedEnd.Should().BeTrue();
    }

    [Fact]
    public async Task ReadProcessStreamsAsync_ReadsBothStreamsConcurrently()
    {
        var stderrReadStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var stdoutReader = new GatedReader(
            "standard output",
            gate: stderrReadStarted.Task,
            onFirstRead: () => { });
        using var stderrReader = new GatedReader(
            "standard error",
            gate: Task.CompletedTask,
            onFirstRead: () => stderrReadStarted.TrySetResult());

        var readTask = BackupService.ReadProcessStreamsAsync(
            stdoutReader, stderrReader, CancellationToken.None);

        // stdout の読み取りが stderr の読み取り開始を待つ構成のため、
        // 逐次読み（片方を読み切ってから他方）ではここでタイムアウトする
        var completed = await Task.WhenAny(readTask, Task.Delay(TimeSpan.FromSeconds(10)));
        completed.Should().Be(readTask, "stdout と stderr は並行に読まれるべきです");

        var (output, error, errorOverflowed) = await readTask;
        output.Should().Be("standard output");
        error.Should().Be("standard error");
        errorOverflowed.Should().BeFalse();
    }

    [Fact]
    public async Task ReadProcessStreamsAsync_Cancelled_PropagatesOperationCanceled()
    {
        using var stdoutReader = new BlockingReader();
        using var stderrReader = new StringReader(string.Empty);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        Func<Task> act = async () => await BackupService.ReadProcessStreamsAsync(
            stdoutReader, stderrReader, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }
}
