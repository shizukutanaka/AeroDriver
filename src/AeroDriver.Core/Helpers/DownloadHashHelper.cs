using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace AeroDriver.Core.Helpers
{
    /// <summary>
    /// ドライバーダウンロードの期待ハッシュ抽出と照合。
    /// Windows Update の配布 URL はファイル名末尾に 40/64 桁の 16 進ダイジェストを
    /// 持つことがあるため、利用できる場合は適用前の完全性ゲートとして使う。
    /// </summary>
    internal static class DownloadHashHelper
    {
        private const int HashReadChunkBytes = 81920;

        /// <summary>
        /// URL の最後のファイル名にある `_<hex>` 形式のダイジェストを取り出す。
        /// 40桁は SHA-1、64桁は SHA-256 として扱う。それ以外は採用しない。
        /// </summary>
        internal static bool TryExtractWindowsUpdateHash(
            string url, out string algorithm, out string hashHex)
        {
            algorithm = string.Empty;
            hashHex = string.Empty;

            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
            var lastSegment = uri.Segments.LastOrDefault();
            if (string.IsNullOrEmpty(lastSegment)) return false;

            var fileName = Uri.UnescapeDataString(lastSegment.Trim('/'));
            var stem = Path.GetFileNameWithoutExtension(fileName);
            var separator = stem.LastIndexOf('_');
            if (separator < 0 || separator + 1 >= stem.Length) return false;

            var candidate = stem[(separator + 1)..];
            if (candidate.Length == 40 && IsHex(candidate))
            {
                algorithm = "SHA1";
                hashHex = candidate;
                return true;
            }
            if (candidate.Length == 64 && IsHex(candidate))
            {
                algorithm = "SHA256";
                hashHex = candidate;
                return true;
            }
            return false;
        }

        internal static bool IsHex(string value)
            => value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F');

        internal static bool IsValidHashForAlgorithm(string algorithm, string hashHex)
        {
            var expectedLength = algorithm.Equals("SHA1", StringComparison.OrdinalIgnoreCase) ? 40
                : algorithm.Equals("SHA256", StringComparison.OrdinalIgnoreCase) ? 64
                : 0;
            return expectedLength != 0 && hashHex.Length == expectedLength && IsHex(hashHex);
        }

        /// <summary>
        /// 指定された期待ハッシュをすべて照合する。期待値が1つでも不正/不一致なら false。
        /// 期待値が両方とも無い場合だけ true（このゲートを適用しない）を返す。
        /// </summary>
        internal static async Task<bool> VerifyExpectedHashesAsync(
            string filePath, string? expectedSha256, string? expectedSha1, CancellationToken ct)
        {
            var wantSha256 = expectedSha256 != null;
            var wantSha1 = expectedSha1 != null;
            if (!wantSha256 && !wantSha1) return true;

            if (wantSha256 && !IsValidHashForAlgorithm("SHA256", expectedSha256!)) return false;
            if (wantSha1 && !IsValidHashForAlgorithm("SHA1", expectedSha1!)) return false;

            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: HashReadChunkBytes, useAsync: true);
            using var sha256 = wantSha256 ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
            using var sha1 = wantSha1 ? IncrementalHash.CreateHash(HashAlgorithmName.SHA1) : null;

            var buffer = new byte[HashReadChunkBytes];
            int read;
            while ((read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                sha256?.AppendData(buffer, 0, read);
                sha1?.AppendData(buffer, 0, read);
            }

            if (sha256 != null &&
                !string.Equals(Convert.ToHexString(sha256.GetHashAndReset()), expectedSha256,
                    StringComparison.OrdinalIgnoreCase))
                return false;
            if (sha1 != null &&
                !string.Equals(Convert.ToHexString(sha1.GetHashAndReset()), expectedSha1,
                    StringComparison.OrdinalIgnoreCase))
                return false;
            return true;
        }
    }
}
