using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using AeroDriver.Core.Interfaces;
using AeroDriver.Core.Models;
using Microsoft.Extensions.Logging;

namespace AeroDriver.Core.Services
{
    /// <summary>
    /// pnputil.exe (Windows 標準ユーティリティ) を使ってドライバーストアを列挙します。
    /// WMI と異なりドライバーストアに存在する全パッケージを取得できます。
    /// 無料・Windows 標準・管理者権限不要。
    /// <para>
    /// <b>列挙専用</b>です。ドライバーストアへの追加/削除は
    /// <see cref="DriverService"/> と <see cref="BackupService"/> が終了コードで
    /// 成否を判定する実装を持っており、そちらに一本化しています。
    /// </para>
    /// </summary>
    [SupportedOSPlatform("windows")]
    public class PnpUtilDriverSource : IDriverUpdateSource
    {
        /// <summary>
        /// pnputil の標準出力（/enum-drivers の列挙結果）として読み取る文字数の上限。
        /// 1ドライバーあたりの出力はテキスト形式で約0.5KB、XML形式でも約2KBのため、
        /// 16Mi文字はテキストで約3万件・XMLでも約8千件のドライバーに相当し、
        /// ドライバーストアが肥大化した環境でも通常は到達しない。一方で無上限の
        /// 読み取りは異常な出力を出す相手（別バイナリへの差し替え等）に対して
        /// メモリを際限なく消費するため、上限で打ち切ってエラーにする。
        /// </summary>
        internal const int MaxPnpUtilOutputChars = 16 * 1024 * 1024;

        /// <summary>
        /// pnputil の標準エラー出力として保持する文字数の上限。標準エラーは
        /// 終了コード異常時の警告ログに使う診断情報で、通常は数行しか出ない。
        /// 上限を超えた分は読み捨てて（パイプを詰まらせない）超過した事実だけを残す。
        /// </summary>
        internal const int MaxPnpUtilErrorChars = 64 * 1024;

        private const int StreamReadChunkChars = 8192;

        private readonly ILogger<PnpUtilDriverSource> _logger;

        public string SourceName => "pnputil";

        public PnpUtilDriverSource(ILogger<PnpUtilDriverSource> logger)
        {
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        public async Task<IReadOnlyList<DriverInfo>> SearchUpdatesAsync(CancellationToken cancellationToken = default)
        {
            // pnputil はインストール済みドライバーのみ列挙するため
            // 「更新」はドライバーストア内の全エントリとして返す
            return await GetInstalledDriversAsync(cancellationToken).ConfigureAwait(false);
        }

        public async Task<DriverInfo?> FindDriverAsync(string hardwareId, CancellationToken cancellationToken = default)
        {
            var all = await GetInstalledDriversAsync(cancellationToken).ConfigureAwait(false);
            foreach (var d in all)
            {
                if (string.Equals(d.HardwareID, hardwareId, StringComparison.OrdinalIgnoreCase))
                    return d;
            }
            return null;
        }

        /// <summary>
        /// pnputil /enum-drivers でドライバーストア全体を列挙します。
        /// Microsoft がスクリプト処理に指定する XML 構造化出力だけを読みます。
        /// 既定/テキスト出力はローカライズされ変更され得るため、一切機械処理しません。
        /// </summary>
        public async Task<IReadOnlyList<DriverInfo>> GetInstalledDriversAsync(
            CancellationToken cancellationToken = default)
        {
            var xmlOutput = await RunPnpUtilAsync(
                ["/enum-drivers", "/format", "xml"], cancellationToken).ConfigureAwait(false);
            var xmlDrivers = TryParseXmlEnumOutput(xmlOutput);
            if (xmlDrivers != null)
            {
                _logger.LogInformation("pnputil から {Count} 件のドライバーを取得しました", xmlDrivers.Count);
                return xmlDrivers;
            }

            // /format xml を持たない Windows や、オプション拒否時に usage テキストを返す
            // pnputil を黙ってテキスト解析しない。不完全/非構造化な出力を「0件」に
            // 化けさせないよう、棚卸し不能として明示的に失敗させる
            throw new InvalidOperationException(
                "pnputil が XML 構造化出力を返しませんでした。テキスト出力はローカライズされるため解析しません");
        }

        private async Task<string> RunPnpUtilAsync(string[] args, CancellationToken ct)
        {
            var psi = new ProcessStartInfo("pnputil.exe")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            foreach (var arg in args)
                psi.ArgumentList.Add(arg);

            try
            {
                using var process = Process.Start(psi)
                    ?? throw new InvalidOperationException("pnputil.exe の起動に失敗しました");

                // stdout / stderr は終了を待つ前に両方とも並行して読み始める。
                // 片方だけを読んで待つと、未読側のパイプバッファが満杯になった時点で
                // 子プロセスが書き込みでブロックし、デッドロックする。
                var readTask = ReadProcessStreamsAsync(
                    process.StandardOutput, process.StandardError, ct);
                var exitTask = process.WaitForExitAsync(ct);

                // stdout が上限を超えると読み取りが先に失敗し、子プロセスはパイプ
                // 書き込みでブロックし続けるため、終了を待ち続けると進まなくなる。
                // その場合は子プロセスを止めてから読み取り側の例外を伝播させる。
                var completed = await Task.WhenAny(exitTask, readTask).ConfigureAwait(false);
                if (completed == readTask && readTask.IsFaulted)
                {
                    if (readTask.Exception?.InnerException is PnpUtilOutputTooLargeException)
                        TryKill(process);
                    await readTask.ConfigureAwait(false);
                }

                await exitTask.ConfigureAwait(false);
                var (output, error, errorOverflowed) = await readTask.ConfigureAwait(false);

                if (errorOverflowed)
                {
                    _logger.LogWarning(
                        "pnputil の標準エラー出力が上限 {MaxChars} 文字を超えたため、超過分を破棄しました",
                        MaxPnpUtilErrorChars);
                }

                if (process.ExitCode != 0)
                {
                    // 非ゼロ終了時に stdout が偶然 XML として読めても、それは完全な
                    // 棚卸しの証拠にならない。部分列挙を成功に化けさせず、呼び出し側に
                    // 「構造化出力を得られなかった」失敗として扱わせる
                    _logger.LogWarning("pnputil 終了コード {Code}: {Error}", process.ExitCode, error);
                    return string.Empty;
                }

                return output;
            }
            catch (OperationCanceledException)
            {
                // キャンセルは失敗ではない。ここで握りつぶして string.Empty を返すと
                // 呼び出し側(ParseEnumOutput)が「ドライバー0件」という**正常な結果**として
                // 解釈してしまい、キャンセルが成功に化ける。CLAUDE.md 規則3のとおり再スローする
                throw;
            }
            catch (PnpUtilOutputTooLargeException ex)
            {
                // 上限超過を string.Empty に化けさせると不完全な列挙が「ドライバー0件」
                // という正常な結果に見えてしまう。規則3と同旨で、エラーとして伝播させる
                _logger.LogError(ex, "pnputil の出力が上限を超えたため列挙を中止しました: {Args}",
                    string.Join(" ", args));
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "pnputil.exe の実行中にエラーが発生しました: {Args}",
                    string.Join(" ", args));
                return string.Empty;
            }
        }

        private static void TryKill(Process process)
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: false);
            }
            catch (Exception)
            {
                // 終了済み・権限不足など。呼び出し側へ元の例外を伝播させることが
                // 本筋であり、ここでの失敗は握りつぶす
            }
        }

        /// <summary>
        /// 子プロセスの stdout / stderr を並行に読み切ります。stdout は
        /// <see cref="MaxPnpUtilOutputChars"/>、stderr は <see cref="MaxPnpUtilErrorChars"/>
        /// を上限とし、stdout の上限超過は <see cref="PnpUtilOutputTooLargeException"/>、
        /// stderr の上限超過は ErrorOverflowed フラグで返します。
        /// </summary>
        internal static async Task<(string Output, string Error, bool ErrorOverflowed)>
            ReadProcessStreamsAsync(
                TextReader standardOutput, TextReader standardError, CancellationToken ct)
        {
            var outputTask = ReadToEndCappedAsync(standardOutput, MaxPnpUtilOutputChars, ct);
            var errorTask = ReadToEndCappedDrainingAsync(standardError, MaxPnpUtilErrorChars, ct);
            var output = await outputTask.ConfigureAwait(false);
            var (error, errorOverflowed) = await errorTask.ConfigureAwait(false);
            return (output, error, errorOverflowed);
        }

        /// <summary>
        /// reader を最大 maxChars 文字まで読み切ります。上限を超えた場合は
        /// 途中までの内容を正常な結果として返さず、例外にします。
        /// </summary>
        internal static async Task<string> ReadToEndCappedAsync(
            TextReader reader, int maxChars, CancellationToken ct)
        {
            var buffer = new char[StreamReadChunkChars];
            var builder = new StringBuilder(Math.Min(maxChars, StreamReadChunkChars * 4));
            while (true)
            {
                var read = await reader.ReadAsync(
                    buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
                if (read == 0) break;
                if (builder.Length + read > maxChars)
                {
                    throw new PnpUtilOutputTooLargeException(
                        $"出力が読み取り上限 {maxChars} 文字を超えました");
                }
                builder.Append(buffer, 0, read);
            }
            return builder.ToString();
        }

        /// <summary>
        /// reader を最後まで読みますが、保持するのは最大 maxChars 文字までで、
        /// 超過分は読み捨てます（読み捨てないとパイプが詰まって書き手が止まる）。
        /// 超過したかどうかを戻り値のフラグで返します。
        /// </summary>
        internal static async Task<(string Text, bool Overflowed)> ReadToEndCappedDrainingAsync(
            TextReader reader, int maxChars, CancellationToken ct)
        {
            var buffer = new char[StreamReadChunkChars];
            var builder = new StringBuilder(Math.Min(maxChars, StreamReadChunkChars * 4));
            var overflowed = false;
            while (true)
            {
                var read = await reader.ReadAsync(
                    buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
                if (read == 0) break;
                var room = maxChars - builder.Length;
                if (room <= 0)
                {
                    overflowed = true;
                    continue;
                }
                if (read > room)
                {
                    builder.Append(buffer, 0, room);
                    overflowed = true;
                }
                else
                {
                    builder.Append(buffer, 0, read);
                }
            }
            return (builder.ToString(), overflowed);
        }

        // テストから呼べるよう protected に（sealed でないため override 可能）
        protected virtual IReadOnlyList<DriverInfo> ParseEnumOutputPublic(string output)
            => ParseEnumOutput(output);

        private IReadOnlyList<DriverInfo> ParseEnumOutput(string output)
        {
            // パーサーの入口でもテキスト形式を受け付けない。XML として解釈できない
            // 入力は空を返し、実行経路側(GetInstalledDriversAsync)が失敗として扱う
            return TryParseXmlEnumOutput(output) ?? Array.Empty<DriverInfo>();
        }

        private static IReadOnlyList<DriverInfo>? TryParseXmlEnumOutput(string output)
        {
            if (string.IsNullOrWhiteSpace(output)) return null;
            if (!output.TrimStart().StartsWith("<", StringComparison.Ordinal)) return null;

            try
            {
                var settings = new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit,
                    IgnoreWhitespace = true,
                };
                using var stringReader = new StringReader(output);
                using var reader = XmlReader.Create(stringReader, settings);
                var root = XDocument.Load(reader).Root;
                if (root == null || !NameIs(root, "pnputil")) return null;

                var drivers = new List<DriverInfo>();
                foreach (var element in root.Elements().Where(e => NameIs(e, "driver")))
                {
                    var published = GetAttributeValue(element, "DriverName", "PublishedName")
                                    ?? GetElementValue(element, "DriverName", "PublishedName");
                    if (string.IsNullOrWhiteSpace(published)) return null;

                    var versionText = GetElementValue(element, "DriverVersion", "Version");
                    var dateText = GetElementValue(element, "DriverDate", "Date");
                    DateTime driverDate = default;
                    string? driverVersion = null;

                    if (!string.IsNullOrWhiteSpace(versionText))
                    {
                        if (TryParseDriverVersionAndDate(versionText, out var combinedDate, out var combinedVersion))
                        {
                            driverDate = combinedDate;
                            driverVersion = combinedVersion;
                        }
                        else
                        {
                            driverVersion = versionText;
                        }
                    }
                    if (!string.IsNullOrWhiteSpace(dateText) &&
                        TryParseDriverDate(dateText, out var separateDate))
                    {
                        driverDate = separateDate;
                    }

                    var signer = GetElementValue(element, "SignerName", "Signer");
                    drivers.Add(new DriverInfo
                    {
                        InfName = published,
                        DriverProviderName = GetElementValue(element, "ProviderName", "Provider"),
                        DeviceClass = GetElementValue(element, "ClassName", "Class"),
                        DriverDate = driverDate,
                        DriverVersion = driverVersion,
                        UpdateSource = "pnputil",
                        IsWHQLCertified = signer?.Contains(
                            "Microsoft Windows Hardware Compatibility",
                            StringComparison.OrdinalIgnoreCase) == true,
                    });
                }

                return drivers;
            }
            catch (System.Xml.XmlException)
            {
                return null;
            }
        }

        private static bool TryParseDriverVersionAndDate(
            string value, out DateTime driverDate, out string driverVersion)
        {
            driverDate = default;
            driverVersion = string.Empty;

            var parts = value.Split(
                new[] { ' ', '\t' },
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length < 2) return false;
            if (!TryParseDriverDate(parts[0], out driverDate)) return false;

            driverVersion = parts[^1];
            return driverVersion.Any(char.IsDigit);
        }

        private static bool TryParseDriverDate(string value, out DateTime driverDate)
        {
            // pnputil は少なくとも英語/ドイツ語/日本語環境では MM/DD/YYYY を出す。
            // まず invariant で読み、表示ロケール固有の形式になっている古い/将来の出力にだけ
            // CurrentCulture をフォールバックとして使う。
            if (DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out driverDate))
                return true;
            return DateTime.TryParse(value, CultureInfo.CurrentCulture, DateTimeStyles.None, out driverDate);
        }

        private static bool LooksLikeInfFileName(string value)
            => value.EndsWith(".inf", StringComparison.OrdinalIgnoreCase);

        private static bool NameIs(XElement element, string name)
            => string.Equals(element.Name.LocalName, name, StringComparison.OrdinalIgnoreCase);

        private static string? GetElementValue(XElement parent, params string[] names)
        {
            foreach (var name in names)
            {
                var child = parent.Elements().FirstOrDefault(e => NameIs(e, name));
                if (child != null) return child.Value.Trim();
            }
            return null;
        }

        private static string? GetAttributeValue(XElement element, params string[] names)
        {
            foreach (var name in names)
            {
                var attribute = element.Attributes().FirstOrDefault(
                    a => string.Equals(a.Name.LocalName, name, StringComparison.OrdinalIgnoreCase));
                if (attribute != null) return attribute.Value.Trim();
            }
            return null;
        }
    }

    /// <summary>
    /// pnputil の出力が読み取り上限を超えたことを表します。不完全な出力を
    /// 正常な列挙結果として解析しないよう、通常の実行エラー（string.Empty で
    /// 握りつぶす経路）とは区別して呼び出し側へ伝播させます。
    /// </summary>
    internal sealed class PnpUtilOutputTooLargeException : InvalidOperationException
    {
        public PnpUtilOutputTooLargeException(string message) : base(message)
        {
        }
    }
}

