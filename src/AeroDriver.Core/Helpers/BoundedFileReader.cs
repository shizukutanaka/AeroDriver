using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AeroDriver.Core.Helpers
{
    /// <summary>
    /// ローカルファイルを「読み込み中の累計バイト数でも」上限付きで読むヘルパー。
    /// 事前にファイルサイズだけを検査すると、検査後に別プロセスがファイルを伸長した場合に
    /// 上限を超えてメモリへ展開される。設定や履歴は利用者のプロファイル配下にあり、
    /// 昇格した本プロセスが読むまでに同じ利用者の非昇格プロセスが差し込めるため、
    /// 「自分が書いたはず」という前提だけに依存しない。
    /// </summary>
    internal static class BoundedFileReader
    {
        /// <summary>
        /// UTF-8 テキストを <paramref name="maxBytes"/> バイトまで読む。
        /// 上限を超えた場合は null を返す。UTF-8 BOM は <see cref="File.ReadAllText(string)"/> と同様に除去する。
        /// </summary>
        public static string? ReadUtf8Bounded(string path, long maxBytes)
        {
            if (maxBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
            if (maxBytes >= int.MaxValue - 1) throw new ArgumentOutOfRangeException(nameof(maxBytes));

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buffer = new byte[(int)maxBytes + 1];
            var offset = 0;

            while (true)
            {
                var read = stream.Read(buffer, offset, buffer.Length - offset);
                if (read == 0) break;
                offset += read;
                // maxBytes + 1 バイト目まで読めた = 上限超過。これ以上展開しない
                if (offset == buffer.Length) return null;
            }

            var start = HasUtf8Bom(buffer, offset) ? 3 : 0;
            return Encoding.UTF8.GetString(buffer, start, offset - start);
        }

        /// <summary>
        /// UTF-8 の行区切りテキストを、ファイル末尾から最大 <paramref name="maxBytes"/> バイトだけ読む。
        /// 追記型ログでは新しい行ほど末尾にあるため、異常に大きなファイルでも
        /// 監査上いちばん重要な最新側をメモリ上限付きで復元できる。
        /// 先頭が行の途中だった場合はその partial line を捨てる。
        /// </summary>
        public static async Task<IReadOnlyList<string>> ReadUtf8TailLinesBoundedAsync(
            string path, long maxBytes, CancellationToken cancellationToken)
        {
            if (maxBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
            if (maxBytes >= int.MaxValue - 1) throw new ArgumentOutOfRangeException(nameof(maxBytes));

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 81920, useAsync: true);
            var length = stream.Length;
            if (length == 0) return Array.Empty<string>();

            var bytesToRead = (int)Math.Min(length, maxBytes);
            var start = length - bytesToRead;

            // 開始位置が行頭かどうかを1バイト手前で判定する。行頭でなければ、
            // 最初の区切りまでは前行の断片なので JSONL として解釈させない
            var dropFirstLine = false;
            if (start > 0)
            {
                stream.Position = start - 1;
                dropFirstLine = stream.ReadByte() != '\n';
            }

            stream.Position = start;
            var buffer = new byte[bytesToRead];
            var offset = 0;
            while (offset < buffer.Length)
            {
                var read = await stream.ReadAsync(
                    buffer.AsMemory(offset, buffer.Length - offset), cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0) break;
                offset += read;
            }

            var decodeStart = start == 0 && HasUtf8Bom(buffer, offset) ? 3 : 0;
            var text = Encoding.UTF8.GetString(buffer, decodeStart, offset - decodeStart);
            var split = text.Split('\n');
            // ReadLine 系の API と同じく、末尾の改行そのものは余分な空行として数えない
            var lineCount = split.Length;
            if (lineCount > 0 && split[lineCount - 1].Length == 0) lineCount--;

            var lines = new List<string>(lineCount);
            for (var i = dropFirstLine ? 1 : 0; i < lineCount; i++)
            {
                var line = split[i];
                if (line.EndsWith("\r", StringComparison.Ordinal)) line = line[..^1];
                lines.Add(line);
            }
            return lines;
        }

        /// <summary>
        /// UTF-8 テキストを <paramref name="maxBytes"/> バイトまで非同期で読む。
        /// 上限を超えた場合は null を返す。UTF-8 BOM は <see cref="File.ReadAllText(string)"/> と同様に除去する。
        /// </summary>
        public static async Task<string?> ReadUtf8BoundedAsync(
            string path, long maxBytes, CancellationToken cancellationToken)
        {
            if (maxBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
            if (maxBytes >= int.MaxValue - 1) throw new ArgumentOutOfRangeException(nameof(maxBytes));

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 81920, useAsync: true);
            var buffer = new byte[(int)maxBytes + 1];
            var offset = 0;

            while (true)
            {
                var read = await stream.ReadAsync(
                    buffer.AsMemory(offset, buffer.Length - offset), cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0) break;
                offset += read;
                // maxBytes + 1 バイト目まで読めた = 上限超過。これ以上展開しない
                if (offset == buffer.Length) return null;
            }

            var start = HasUtf8Bom(buffer, offset) ? 3 : 0;
            return Encoding.UTF8.GetString(buffer, start, offset - start);
        }

        private static bool HasUtf8Bom(byte[] buffer, int length) =>
            length >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF;
    }
}
