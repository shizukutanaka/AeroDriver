using AeroDriver.Core.Services;
using FluentAssertions;
using Xunit;

namespace AeroDriver.Core.Tests.Services;

/// <summary>
/// PnpUtilDriverSource のプロセス出力読み取り（上限付き読み取り）のテストです。
/// OS 依存なし・ネットワーク不要（pnputil 実プロセスは起動しません）。
/// </summary>
public class PnpUtilDriverSourceStreamTests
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

    [Fact]
    public async Task ReadToEndCappedAsync_BelowLimit_ReturnsFullContent()
    {
        using var reader = new StringReader("abc\r\ndef");

        var result = await PnpUtilDriverSource.ReadToEndCappedAsync(
            reader, maxChars: 100, CancellationToken.None);

        result.Should().Be("abc\r\ndef");
    }

    [Fact]
    public async Task ReadToEndCappedAsync_ExactlyAtLimit_ReturnsFullContent()
    {
        var content = new string('a', 100);
        using var reader = new StringReader(content);

        var result = await PnpUtilDriverSource.ReadToEndCappedAsync(
            reader, maxChars: 100, CancellationToken.None);

        result.Should().Be(content);
    }

    [Fact]
    public async Task ReadToEndCappedAsync_OverLimit_ThrowsInsteadOfReturningPartialContent()
    {
        using var reader = new StringReader(new string('a', 101));

        Func<Task> act = async () => await PnpUtilDriverSource.ReadToEndCappedAsync(
            reader, maxChars: 100, CancellationToken.None);

        // 途中までの内容を正常な結果として返さず、専用例外で失敗させる
        await act.Should().ThrowAsync<PnpUtilOutputTooLargeException>();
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
    public async Task ReadToEndCappedAsync_Cancelled_PropagatesOperationCanceled()
    {
        using var reader = new BlockingReader();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        Func<Task> act = async () => await PnpUtilDriverSource.ReadToEndCappedAsync(
            reader, maxChars: 100, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task ReadToEndCappedDrainingAsync_BelowLimit_ReturnsFullContentWithoutOverflow()
    {
        using var reader = new StringReader("error text");

        var (text, overflowed) = await PnpUtilDriverSource.ReadToEndCappedDrainingAsync(
            reader, maxChars: 100, CancellationToken.None);

        text.Should().Be("error text");
        overflowed.Should().BeFalse();
    }

    [Fact]
    public async Task ReadToEndCappedDrainingAsync_OverLimit_RetainsPrefixFlagsOverflowAndDrainsToEnd()
    {
        var reader = new GeneratingReader(totalChars: 250);

        var (text, overflowed) = await PnpUtilDriverSource.ReadToEndCappedDrainingAsync(
            reader, maxChars: 100, CancellationToken.None);

        text.Should().Be(new string('x', 100));
        overflowed.Should().BeTrue();
        // 上限を超えても読み捨てを最後まで続けないと、書き手（子プロセス）が
        // パイプ詰まりで止まる。EOF まで読まれたことを確認する
        reader.ReachedEnd.Should().BeTrue();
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

        var readTask = PnpUtilDriverSource.ReadProcessStreamsAsync(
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
    public async Task ReadProcessStreamsAsync_StdoutOverProductionLimit_Throws()
    {
        var stdoutReader = new GeneratingReader(PnpUtilDriverSource.MaxPnpUtilOutputChars + 1L);
        using var stderrReader = new StringReader(string.Empty);

        Func<Task> act = async () => await PnpUtilDriverSource.ReadProcessStreamsAsync(
            stdoutReader, stderrReader, CancellationToken.None);

        await act.Should().ThrowAsync<PnpUtilOutputTooLargeException>();
    }

    [Fact]
    public async Task ReadProcessStreamsAsync_StderrOverProductionLimit_RetainsCapAndFlagsOverflow()
    {
        using var stdoutReader = new StringReader("ok");
        var stderrReader = new GeneratingReader(PnpUtilDriverSource.MaxPnpUtilErrorChars + 5000L);

        var (output, error, errorOverflowed) = await PnpUtilDriverSource.ReadProcessStreamsAsync(
            stdoutReader, stderrReader, CancellationToken.None);

        output.Should().Be("ok");
        error.Length.Should().Be(PnpUtilDriverSource.MaxPnpUtilErrorChars);
        errorOverflowed.Should().BeTrue();
        stderrReader.ReachedEnd.Should().BeTrue();
    }
}
