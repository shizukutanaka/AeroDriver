using System;
using System.Buffers;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

namespace AeroDriver.Core.Services
{
    /// <summary>
    /// ドライバー本体を途中再開・上限回数つき間隔再試行・サイズ上限つきで取得する。
    /// 失敗時に残った部分ファイルを消さず、次回要求に Range を付けることで
    /// サーバーが対応する場合は続きから取得する。Range を無視した 200 応答では
    /// 安全のため最初から取り直す。
    /// </summary>
    internal static class ResumableFileDownloader
    {
        internal const int MaxDownloadAttempts = 3;
        private const int DownloadChunkBytes = 81920;
        internal static readonly TimeSpan DefaultFirstRetryDelay = TimeSpan.FromSeconds(2);

        internal static async Task<ResumableDownloadResult> DownloadAsync(
            HttpClient httpClient,
            string url,
            string destinationPath,
            long maxBytes,
            CancellationToken cancellationToken,
            TimeSpan? firstRetryDelay = null)
        {
            ArgumentNullException.ThrowIfNull(httpClient);
            if (string.IsNullOrWhiteSpace(url)) throw new ArgumentException("URL が必要です", nameof(url));
            if (string.IsNullOrWhiteSpace(destinationPath)) throw new ArgumentException("保存先が必要です", nameof(destinationPath));
            if (maxBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));

            var retryDelay = firstRetryDelay ?? DefaultFirstRetryDelay;
            long offset = ExistingLength(destinationPath);
            var usedResume = offset > 0;
            string? lastError = null;

            for (var attempt = 1; attempt <= MaxDownloadAttempts; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, url);
                    if (offset > 0)
                        request.Headers.Range = new RangeHeaderValue(offset, null);

                    using var response = await httpClient.SendAsync(
                        request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);

                    if (!response.IsSuccessStatusCode)
                    {
                        lastError = $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}";
                        if (!IsTransient(response.StatusCode) || attempt == MaxDownloadAttempts)
                            return Failure(lastError, attempt, usedResume);
                    }
                    else
                    {
                        var append = false;
                        if (response.StatusCode == HttpStatusCode.PartialContent)
                        {
                            var range = response.Content.Headers.ContentRange;
                            if (range?.From != offset)
                            {
                                return Failure(
                                    $"部分応答の開始位置が不一致です(期待 {offset}, 実際 {range?.From?.ToString() ?? "不明"})",
                                    attempt, usedResume);
                            }
                            append = offset > 0;
                        }
                        else if (response.StatusCode == HttpStatusCode.OK)
                        {
                            // Range を理解しない/無視するサーバー。部分ファイルに継ぎ足すと
                            // 壊れるため、今回の応答に合わせて最初から取り直す
                            append = false;
                            offset = 0;
                        }
                        else
                        {
                            return Failure($"予期しない成功ステータスです: {(int)response.StatusCode}", attempt, usedResume);
                        }

                        long? declaredLength = response.Content.Headers.ContentLength;
                        if (declaredLength.HasValue && offset + declaredLength.Value > maxBytes)
                        {
                            return Failure(
                                $"ダウンロードサイズが上限を超えています({offset + declaredLength.Value} > {maxBytes})",
                                attempt, usedResume);
                        }

                        var writeOffset = append ? offset : 0;
                        var mode = append ? FileMode.Append : FileMode.Create;
                        long received = 0;
                        var buffer = ArrayPool<byte>.Shared.Rent(DownloadChunkBytes);
                        try
                        {
                            using var output = new FileStream(destinationPath, mode, FileAccess.Write, FileShare.None,
                                bufferSize: DownloadChunkBytes, useAsync: true);
                            using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                            int read;
                            while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                            {
                                if (writeOffset + received + read > maxBytes)
                                {
                                    return Failure(
                                        $"ダウンロードサイズが上限 {maxBytes} バイトを超えました",
                                        attempt, usedResume);
                                }
                                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                                received += read;
                            }
                        }
                        finally
                        {
                            ArrayPool<byte>.Shared.Return(buffer);
                        }

                        if (declaredLength.HasValue && received != declaredLength.Value)
                        {
                            offset = ExistingLength(destinationPath);
                            usedResume = usedResume || offset > 0;
                            lastError = $"応答が途中で終了しました({received}/{declaredLength.Value} バイト)";
                            if (attempt == MaxDownloadAttempts)
                                return Failure(lastError, attempt, usedResume);
                        }
                        else
                        {
                            return new ResumableDownloadResult
                            {
                                Success = true,
                                Attempts = attempt,
                                BytesWritten = writeOffset + received,
                                UsedResume = usedResume,
                            };
                        }
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                // HttpClient.Timeout 等ユーザー要求ではない途中切断は OperationCanceledException
                // (多くは TaskCanceledException) として観測される。呼び出し側の ct が
                // キャンセルされていない限り、ネットワーク障害として間隔つき再試行に回す
                catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
                {
                    offset = ExistingLength(destinationPath);
                    usedResume = usedResume || offset > 0;
                    lastError = ex.Message;
                    if (attempt == MaxDownloadAttempts)
                        return Failure(lastError, attempt, usedResume);
                }

                var delayTicks = retryDelay.Ticks * attempt;
                if (delayTicks > 0)
                {
                    await Task.Delay(TimeSpan.FromTicks(delayTicks), cancellationToken).ConfigureAwait(false);
                }
            }

            return Failure(lastError ?? "不明なダウンロード失敗", MaxDownloadAttempts, usedResume);
        }

        private static ResumableDownloadResult Failure(string error, int attempts, bool usedResume)
            => new()
            {
                Success = false,
                Attempts = attempts,
                UsedResume = usedResume,
                Error = error,
            };

        private static long ExistingLength(string path)
            => File.Exists(path) ? new FileInfo(path).Length : 0;

        private static bool IsTransient(HttpStatusCode statusCode)
            => statusCode == HttpStatusCode.RequestTimeout
               || statusCode == HttpStatusCode.TooManyRequests
               || (int)statusCode >= 500;
    }

    internal sealed class ResumableDownloadResult
    {
        public bool Success { get; init; }
        public int Attempts { get; init; }
        public long BytesWritten { get; init; }
        public bool UsedResume { get; init; }
        public string? Error { get; init; }
    }
}
