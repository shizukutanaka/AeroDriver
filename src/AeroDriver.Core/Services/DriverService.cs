using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Management.Infrastructure;
using AeroDriver.Core.Events;
using AeroDriver.Core.Helpers;
using AeroDriver.Core.Interfaces;
using AeroDriver.Core.Models;

namespace AeroDriver.Core.Services
{
    public partial class DriverService : IDriverService, IDisposable
    {
        private readonly ILogger<DriverService> _logger;
        private readonly ISettingsService _settingsService;
        private readonly IBackupService _backupService;
        private readonly IReadOnlyList<IDriverUpdateSource> _updateSources;
        private readonly HttpClient _httpClient;
        // null 許容: 未登録(テスト等)なら照合はスキップされる
        private readonly VulnerableDriverBlocklist? _vulnerableDriverBlocklist;
        // null 許容: 未登録(テスト等)なら履歴記録はスキップされる(記録は本処理の前提ではない)
        private readonly IInstallHistoryService? _installHistory;
        private bool _disposed;

        // WMIキャッシュ — SemaphoreSlim(1,1) で async-safe な排他制御
        // lock() は await をまたげないため使用不可
        private List<DriverInfo>? _cachedDrivers;
        private DateTime _cacheExpiry = DateTime.MinValue;
        private readonly SemaphoreSlim _cacheLock = new(1, 1);
        private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(30);
        // WMIスキャン単体のタイムアウト（ユーザーキャンセルとリンク）
        private static readonly TimeSpan WmiScanTimeout = TimeSpan.FromSeconds(60);

        // ドライバーパッケージのダウンロード上限。フルGPUドライバー（~1-2GB）は通すが、
        // リダイレクト先の差し替えやバグによる青天井のディスク書き込みを防ぐ防御的な上限。
        private const long MaxDownloadBytes = 4L * 1024 * 1024 * 1024; // 4 GiB
        // ストリーミング読み取りのチャンクサイズ（FileStream のバッファと揃える）
        private const int DownloadChunkBytes = 81920;
        // INF本文の読み込み上限。InstallHistoryService.MaxFileSizeBytes と同じ 5 MiB。
        // 通常のINFは数十〜数百KiBで先頭部分だけでも診断には十分だが、異常に肥大した
        // ファイルを無制限にメモリへ展開すると詳細取得だけでプロセスをOOMにしうるための防御的上限。
        internal const int MaxInfContentBytes = 5 * 1024 * 1024;
        // INFの行末途中で切れた場合でも独立したコメント行として認識できるよう、改行とセミコロンで始める
        internal const string InfContentTruncatedMarker =
            "\n; AeroDriver: INF ファイルはサイズ上限のためここで切り捨てられました";
        private const int InfReadChunkBytes = 81920;

        public event EventHandler<UpdatesAvailableEventArgs>? UpdatesAvailable;
        public event EventHandler<UpdatesInstalledEventArgs>? UpdatesInstalled;

        public DriverService(
            ILogger<DriverService> logger,
            ISettingsService settingsService,
            IBackupService backupService,
            IEnumerable<IDriverUpdateSource> updateSources,
            IHttpClientFactory httpClientFactory,
            VulnerableDriverBlocklist? vulnerableDriverBlocklist = null,
            IInstallHistoryService? installHistory = null)
        {
            _vulnerableDriverBlocklist = vulnerableDriverBlocklist;
            _installHistory = installHistory;
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
            _backupService = backupService ?? throw new ArgumentNullException(nameof(backupService));
            _updateSources = (updateSources ?? throw new ArgumentNullException(nameof(updateSources)))
                             .ToList().AsReadOnly();
            _httpClient = (httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory)))
                          .CreateClient(nameof(DriverService));
        }

        public async Task<List<DriverInfo>> GetAllDriversAsync(
            IProgress<DriverScanProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            // キャッシュヒット確認（ロック前の軽量チェック）
            if (progress == null && _cachedDrivers != null && DateTime.UtcNow < _cacheExpiry)
            {
                LogCacheHit(_logger, _cachedDrivers.Count);
                return new List<DriverInfo>(_cachedDrivers);
            }

            // SemaphoreSlim(1,1) で async-safe 排他 — lock() は await をまたげない
            await _cacheLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                // ダブルチェック: 待機中に別スレッドがキャッシュを更新した可能性
                if (progress == null && _cachedDrivers != null && DateTime.UtcNow < _cacheExpiry)
                    return new List<DriverInfo>(_cachedDrivers);

                return await ScanDriversAsync(progress, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _cacheLock.Release();
            }
        }

        private async Task<List<DriverInfo>> ScanDriversAsync(
            IProgress<DriverScanProgress>? progress,
            CancellationToken cancellationToken)
        {
            var drivers = new List<DriverInfo>();

            int count = 0;
            await foreach (var driver in StreamAllDriversAsync(cancellationToken).ConfigureAwait(false))
            {
                drivers.Add(driver);
                count++;
                progress?.Report(new DriverScanProgress
                {
                    Phase = "スキャン中",
                    Current = count,
                    Total = 0,
                    CurrentDevice = driver.DeviceName,
                });
            }

            _cachedDrivers = drivers;
            _cacheExpiry = DateTime.UtcNow.Add(CacheTtl);
            LogDriversFound(_logger, drivers.Count);
            return drivers;
        }

        /// <summary>
        /// WMI をストリーミングで列挙する IAsyncEnumerable 実装。
        /// BoundedChannel(256) + Wait モードでバックプレッシャーを適用し
        /// メモリ使用量を上限に抑えます。
        /// </summary>
        // ストリーミング列挙。GetAllDriversAsync がこれを消費してバッファリングする。
        // かつては IDriverService 上に公開されていたが「消費者がペースを制御する」
        // 消費者は一度も現れなかったため、内部実装に戻した(投機的な API を残さない)
        private async IAsyncEnumerable<DriverInfo> StreamAllDriversAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation]
            CancellationToken cancellationToken = default)
        {
            // BoundedChannel: producer が consumer より速い場合に WriteAsync をブロック
            // FullMode.Wait = 消費されるまで生産者スレッドを非同期待機させる（スレッドは解放される）
            // capacity=256: メモリ上限の目安（DriverInfo ~200B × 256 ≒ 50KB）
            var channel = Channel.CreateBounded<DriverInfo>(new BoundedChannelOptions(256)
            {
                FullMode    = BoundedChannelFullMode.Wait,
                SingleWriter = true,
                SingleReader = true,
            });

            using var timeoutCts = new CancellationTokenSource(WmiScanTimeout);
            using var linkedCts  = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, timeoutCts.Token);

            // 生産者: WMI 列挙 → BoundedChannel に書き込み（満杯なら await で待機）
            var producer = Task.Run(async () =>
            {
                try
                {
                    using var session = CimSession.Create(null);
                    var instances = session.QueryInstances(
                        @"root\cimv2", "WQL",
                        "SELECT * FROM Win32_PnPSignedDriver WHERE DriverVersion IS NOT NULL");

                    foreach (var inst in instances)
                    {
                        using (inst) // CimInstance はネイティブMIハンドルを保持するIDisposable
                        {
                            linkedCts.Token.ThrowIfCancellationRequested();
                            var driver = MapCimInstance(inst);
                            // WriteAsync: channel が満杯なら非同期で待機 → バックプレッシャー
                            await channel.Writer.WriteAsync(driver, linkedCts.Token).ConfigureAwait(false);
                        }
                    }
                }
                finally
                {
                    channel.Writer.Complete();
                }
            }, linkedCts.Token);

            // 消費者: IAsyncEnumerable として yield return でストリーミング
            await foreach (var driver in channel.Reader.ReadAllAsync(linkedCts.Token).ConfigureAwait(false))
            {
                yield return driver;
            }

            // 生産者の例外（タイムアウト含む）を再スロー
            try
            {
                await producer.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeoutCts.Token.IsCancellationRequested
                                                      && !cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException(
                    $"WMIドライバースキャンが {WmiScanTimeout.TotalSeconds} 秒でタイムアウトしました");
            }
        }

        private static DriverInfo MapCimInstance(CimInstance inst)
        {
            var deviceClass = inst.CimInstanceProperties["DeviceClass"]?.Value?.ToString();
            var driver = new DriverInfo
            {
                DeviceID           = inst.CimInstanceProperties["DeviceID"]?.Value?.ToString(),
                DeviceName         = inst.CimInstanceProperties["DeviceName"]?.Value?.ToString(),
                DriverVersion      = inst.CimInstanceProperties["DriverVersion"]?.Value?.ToString(),
                DriverProviderName = inst.CimInstanceProperties["DriverProviderName"]?.Value?.ToString(),
                InfName            = inst.CimInstanceProperties["InfName"]?.Value?.ToString(),
                HardwareID         = inst.CimInstanceProperties["HardwareID"]?.Value?.ToString(),
                IsWHQLCertified    = inst.CimInstanceProperties["IsSigned"]?.Value is bool signed && signed,
                DeviceClass        = deviceClass,
                // Win32_PnPSignedDriver.DeviceClass は "DISPLAY" を返す（大文字・小文字の揺れあり）
                IsGraphicsDriver   = string.Equals(deviceClass, "DISPLAY", StringComparison.OrdinalIgnoreCase),
            };
            if (DateTime.TryParse(
                inst.CimInstanceProperties["DriverDate"]?.Value?.ToString(), out var date))
                driver.DriverDate = date;
            return driver;
        }

        /// <summary>
        /// インストール済みドライバーを HardwareID 引き用に索引化する。
        /// 同一 HardwareID が複数ある実機構成(同一機種の複数デバイス等)でも例外にせず、
        /// 最も新しい DriverVersion のエントリを1件だけ残す。バージョンが同点なら
        /// 先に現れたエントリを保持して決定的にする。
        /// </summary>
        internal static IReadOnlyDictionary<string, DriverInfo> BuildInstalledIndex(
            IEnumerable<DriverInfo> installedDrivers)
        {
            ArgumentNullException.ThrowIfNull(installedDrivers);

            var index = new Dictionary<string, DriverInfo>(StringComparer.OrdinalIgnoreCase);
            foreach (var driver in installedDrivers)
            {
                if (string.IsNullOrEmpty(driver.HardwareID)) continue;

                if (!index.TryGetValue(driver.HardwareID, out var current)
                    || VersionHelper.Compare(driver.DriverVersion, current.DriverVersion) > 0)
                {
                    index[driver.HardwareID] = driver;
                }
            }

            return index;
        }

        public async Task<List<DriverInfo>> CheckForUpdatesAsync(
            IProgress<DriverScanProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            var updates = new List<DriverInfo>();

            try
            {
                // フェーズ 1: インストール済みドライバーをスキャン
                var scanProgress = progress == null ? null : new Progress<DriverScanProgress>(p =>
                    progress.Report(p with { Phase = $"ドライバー検出: {p.Phase}" }));

                var installed = await GetAllDriversAsync(scanProgress, cancellationToken).ConfigureAwait(false);

                // HardwareID でインデックス化（照合用）。同一 HardwareID が複数ある
                // 実機構成でも例外にせず、決定的に1件へ畳む
                var installedByHwId = BuildInstalledIndex(installed);

                // フェーズ 2: 全データソースに並列クエリ
                LogQueryingSources(_logger, _updateSources.Count);

                progress?.Report(new DriverScanProgress
                {
                    Phase = "更新確認中",
                    Current = 0,
                    Total = _updateSources.Count,
                });

                int sourcesDone = 0;
                var sourceTasks = _updateSources.Select(async s =>
                {
                    var result = await QuerySourceAsync(s, cancellationToken).ConfigureAwait(false);
                    var done = Interlocked.Increment(ref sourcesDone);
                    progress?.Report(new DriverScanProgress
                    {
                        Phase = "更新確認中",
                        Current = done,
                        Total = _updateSources.Count,
                        CurrentDevice = s.SourceName,
                    });
                    return result;
                });

                var allCandidates = (await Task.WhenAll(sourceTasks).ConfigureAwait(false))
                    .SelectMany(x => x)
                    .ToList();

                LogCandidatesFound(_logger, allCandidates.Count);

                // フェーズ 3: インストール済みと照合して「新しいバージョン」のみ返す
                foreach (var candidate in allCandidates)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (string.IsNullOrEmpty(candidate.HardwareID)) continue;

                    // ベータ版は既定で除外する（ISettingsService.IncludeBetaDrivers で明示的に許可可能）。
                    // 判定は WUA の IUpdate::IsBeta に由来する DriverInfo.IsBeta のみを使う。
                    // WHQL非認定＝ベータではないため IsWHQLCertified を代用してはいけない
                    if (candidate.IsBeta && !_settingsService.IncludeBetaDrivers)
                    {
                        _logger.LogDebug(
                            "ベータ版のため候補から除外しました: {DeviceName} {Version}",
                            candidate.DeviceName, candidate.DriverVersion);
                        continue;
                    }

                    if (!installedByHwId.TryGetValue(candidate.HardwareID, out var current)) continue;
                    if (!VersionHelper.IsNewer(candidate.DriverVersion, current.DriverVersion)) continue;

                    candidate.DeviceID = current.DeviceID;
                    candidate.DeviceName ??= current.DeviceName;
                    updates.Add(candidate);
                }

                // 重複除去（同じ HardwareID で最新バージョンのみ残す）
                // 文字列の辞書順ではなく VersionHelper.Compare（数値としてのバージョン比較）で判定する。
                // 辞書順だと "9.5.1" が "10.2.0" より大きいと判定されてしまう
                updates = updates
                    .GroupBy(u => u.HardwareID, StringComparer.OrdinalIgnoreCase)
                    // DriverVersion は string? なのでキーも string?。VersionHelper.Compare は
                    // null/空文字を明示的に扱えるため、Comparer<string?> で宣言を実装に合わせる
                    // (Comparer<string> だと CS8620 が出ていた)
                    .Select(g => g.OrderByDescending(u => u.DriverVersion,
                                     Comparer<string?>.Create(VersionHelper.Compare)).First())
                    .ToList();

                // インストール推奨順に並べ替える（チップセット/ストレージ → … → GPU の順）。
                // 一括インストール時に依存関係の土台が先に入るようにするため
                updates = DriverInstallOrder.Sort(updates).ToList();

                if (updates.Count > 0)
                    UpdatesAvailable?.Invoke(this, new UpdatesAvailableEventArgs(updates));

                LogUpdatesFound(_logger, updates.Count);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "ドライバー更新確認中にエラーが発生しました");
            }

            return updates;
        }

        private async Task<IReadOnlyList<DriverInfo>> QuerySourceAsync(
            IDriverUpdateSource source, CancellationToken ct)
        {
            try
            {
                var results = await source.SearchUpdatesAsync(ct).ConfigureAwait(false);
                _logger.LogInformation("  [{Source}] {Count} 件", source.SourceName, results.Count);
                return results;
            }
            catch (OperationCanceledException)
            {
                // ユーザーによる明示的キャンセルは個別ソースの技術的失敗とは異なり、
                // 「このソースは0件」に矮小化せず呼び出し元（CheckForUpdatesAsync）へ伝播させる
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[{Source}] クエリ中にエラーが発生しました", source.SourceName);
                return Array.Empty<DriverInfo>();
            }
        }

        /// <summary>
        /// ドライバーをインストールし、失敗理由を区別できる詳細結果を返します。
        /// UI 側はこれを見て「再試行」「管理者として再起動」「手動確認」など適切な導線を選べます。
        /// </summary>
        public async Task<DriverInstallResult> InstallDriverUpdateWithResultAsync(
            DriverInfo driverUpdate, CancellationToken cancellationToken = default)
        {
            if (driverUpdate == null) throw new ArgumentNullException(nameof(driverUpdate));

            if (!ElevationGuard.IsElevated)
            {
                _logger.LogWarning("管理者権限がないためインストールを開始できません: {DeviceID}", driverUpdate.DeviceID);
                return DriverInstallResult.AdminRequired;
            }

            try
            {
                _logger.LogInformation("ドライバーをインストールします: {DeviceName} {Version}",
                    driverUpdate.DeviceName, driverUpdate.DriverVersion);

                // WDAC 事前チェック: カーネル強制モードでは非WHQL署名ドライバーがブロックされる
                // 2026年4月以降 Windows 11 24H2+ でクロス署名プログラム廃止に伴い必須
                var wdac = WdacHelper.GetStatus(_logger);
                if (wdac.IsKernelEnforced && !driverUpdate.IsWHQLCertified)
                {
                    _logger.LogWarning(
                        "WDAC カーネル強制モードが有効です。WHQL非認定ドライバーはブロックされる可能性があります: {DeviceName}",
                        driverUpdate.DeviceName);
                }
                else if (wdac.IsAuditMode)
                {
                    _logger.LogInformation("WDAC 監査モード中: ドライバーインストールはログに記録されます");
                }

                if (!driverUpdate.IsWHQLCertified)
                {
                    _logger.LogWarning(
                        "WHQL非認定ドライバーです: {DeviceName}。2026年4月以降、Windows 11 24H2+ では" +
                        "クロス署名プログラム廃止により、WHCP署名のないカーネルドライバーはロードがブロックされます",
                        driverUpdate.DeviceName);
                }

                bool backupCreated = false;
                if (_settingsService.BackupEnabled)
                    backupCreated = await _backupService.BackupDriverAsync(driverUpdate).ConfigureAwait(false);

                if (string.IsNullOrEmpty(driverUpdate.DownloadUrl))
                {
                    _logger.LogWarning("ダウンロードURLが指定されていません: {DeviceID}", driverUpdate.DeviceID);
                    UpdatesInstalled?.Invoke(this, new UpdatesInstalledEventArgs(driverUpdate, false, "ダウンロードURLが指定されていません"));
                    return DriverInstallResult.NoDownloadUrl;
                }

                // HTTPS以外は拒否: HTTP経由だと中間者攻撃でダウンロード内容を差し替えられる
                // （インストーラーが任意コード実行に直結するため特に重要）
                if (!Uri.TryCreate(driverUpdate.DownloadUrl, UriKind.Absolute, out var downloadUri) ||
                    downloadUri.Scheme != Uri.UriSchemeHttps)
                {
                    _logger.LogWarning(
                        "ダウンロードURLがHTTPSではないため拒否しました: {Url}", driverUpdate.DownloadUrl);
                    UpdatesInstalled?.Invoke(this, new UpdatesInstalledEventArgs(driverUpdate, false, "ダウンロードURLがHTTPSではありません"));
                    return DriverInstallResult.InsecureDownloadUrl;
                }

                var tempPath = Path.Combine(Path.GetTempPath(), $"aerodriver_{Guid.NewGuid():N}.tmp");
                try
                {
                    // 取得経路の実務上の型:
                    //  - 途中まで取れた部分ファイルには Range を付けて続きから再開する
                    //    (サーバーが 200 で Range を無視した場合は壊れないよう最初から取り直す)
                    //  - ネットワーク断・408/429/5xx は間隔を置いて上限3回まで再試行する
                    //  - Content-Length の申告と実バイト数の両方で 4 GiB 上限を強制する
                    var download = await ResumableFileDownloader.DownloadAsync(
                        _httpClient, driverUpdate.DownloadUrl, tempPath, MaxDownloadBytes, cancellationToken)
                        .ConfigureAwait(false);
                    if (!download.Success)
                    {
                        _logger.LogWarning(
                            "ドライバーダウンロードに失敗しました(試行 {Attempts}/{MaxAttempts}): {Error} — {Url}",
                            download.Attempts, ResumableFileDownloader.MaxDownloadAttempts,
                            download.Error, driverUpdate.DownloadUrl);
                        UpdatesInstalled?.Invoke(this, new UpdatesInstalledEventArgs(
                            driverUpdate, false, download.Error ?? "ダウンロードに失敗しました"));
                        return DriverInstallResult.DownloadFailed;
                    }

                    // TOCTOU対策: ダウンロード完了直後から署名検証・インストール実行完了まで
                    // FileShare.Read（書き込み共有なし）のハンドルを保持し続けることで、
                    // 同一ユーザーで動作する別プロセスによる「検証後・実行前」のファイル差し替えを防ぐ。
                    // 読み取り共有は許可しているため、自プロセス内の再オープンや Process.Start による
                    // イメージ読み込みは引き続き可能。
                    using var lockStream = new FileStream(tempPath, FileMode.Open, FileAccess.Read, FileShare.Read);

                    // 配布メタデータに期待ハッシュがある場合は、不一致・不正形式のどちらでも
                    // 配布/適用へ進まない。警告だけで通すと P-13(ガードが失敗時に開く)になるため、
                    // このゲートはフェイルクローズ。期待値そのものが無いソースでは適用できないためスキップする
                    if (!await DownloadHashHelper.VerifyExpectedHashesAsync(
                            tempPath, driverUpdate.ExpectedSha256, driverUpdate.ExpectedSha1, cancellationToken)
                            .ConfigureAwait(false))
                    {
                        _logger.LogWarning(
                            "ダウンロードファイルが期待ハッシュと一致しないためインストールを拒否しました: {Url}",
                            driverUpdate.DownloadUrl);
                        UpdatesInstalled?.Invoke(this, new UpdatesInstalledEventArgs(
                            driverUpdate, false, "ダウンロードファイルのハッシュが一致しません"));
                        return DriverInstallResult.HashMismatch;
                    }

                    // 既知の脆弱ドライバー(BYOVD悪用実績あり)との照合。
                    // Authenticode 署名が有効でも脆弱なドライバーは存在するため、署名検証とは独立した層
                    if (await IsBlockedAsVulnerableAsync(tempPath, cancellationToken).ConfigureAwait(false))
                    {
                        UpdatesInstalled?.Invoke(this, new UpdatesInstalledEventArgs(driverUpdate, false, "既知の脆弱ドライバーです"));
                        return DriverInstallResult.KnownVulnerableDriver;
                    }

                    // 適用直前の最低版ガード。候補一覧の作成時にも同じ比較をしているが、
                    // 一覧取得後・ダウンロード中に現在の版が変わり得るため、システムを変更する直前に
                    // 必ず再確認する。比較材料(HardwareID/両方の版)が揃わない候補では判定できないので
                    // 従来どおり進める(判定不能だけで更新経路全体を殺さない)
                    if (!await PassesMinimumVersionGuardAsync(driverUpdate, cancellationToken).ConfigureAwait(false))
                    {
                        _logger.LogWarning(
                            "現在インストール済みの版以上しか認めないガードによりインストールを拒否しました: {DeviceName} {Version}",
                            driverUpdate.DeviceName, driverUpdate.DriverVersion);
                        UpdatesInstalled?.Invoke(this, new UpdatesInstalledEventArgs(
                            driverUpdate, false, "候補が現在インストール済みの版より新しくありません"));
                        return DriverInstallResult.NotNewerThanInstalled;
                    }

                    // 全てのセキュリティゲート(HTTPS・署名・BYOVD照合)を通過した後、
                    // 実際にシステムを変更する直前に復元ポイントを作成する。
                    // 作成できない環境(Server SKU・保護無効・24時間レート制限)でも
                    // インストールは継続する(フェイルオープン。SystemRestoreHelper 参照)
                    long? restoreSequence = null;
                    if (_settingsService.CreateRestorePoint && OperatingSystem.IsWindows())
                    {
                        restoreSequence = SystemRestoreHelper.BeginRestorePoint(
                            _logger, $"AeroDriver: {driverUpdate.DeviceName} {driverUpdate.DriverVersion}");
                    }

                    DriverInstallResult installResult;
                    try
                    {
                        installResult = await InstallFromFileAsync(tempPath, driverUpdate.InstallerType, cancellationToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        // BEGIN と対で必ず呼ぶ(未完了の復元ポイントを残さない)
                        if (restoreSequence.HasValue && OperatingSystem.IsWindows())
                            SystemRestoreHelper.EndRestorePoint(_logger, restoreSequence.Value);
                    }

                    bool success = installResult.IsSuccess();

                    // 監査証跡を残す(成功・失敗の両方)。記録失敗はインストール結果に影響させない
                    await RecordHistoryAsync(
                        driverUpdate, installResult, success, restoreSequence, backupCreated, cancellationToken)
                        .ConfigureAwait(false);

                    UpdatesInstalled?.Invoke(this, new UpdatesInstalledEventArgs(driverUpdate, success));
                    return installResult;
                }
                finally
                {
                    if (File.Exists(tempPath)) File.Delete(tempPath);
                }
            }
            catch (OperationCanceledException)
            {
                // 既存の規約に合わせ、キャンセルは呼び出し元に伝播させる（CheckForUpdatesAsync 等と統一）
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "ドライバーインストール中にエラーが発生しました: {DeviceID}", driverUpdate.DeviceID);
                UpdatesInstalled?.Invoke(this, new UpdatesInstalledEventArgs(driverUpdate, false, ex.Message));
                return DriverInstallResult.UnknownError;
            }
        }

        private async Task<bool> PassesMinimumVersionGuardAsync(
            DriverInfo driverUpdate, CancellationToken cancellationToken)
        {
            if (!CanEvaluateMinimumVersionGuard(driverUpdate)) return true;

            // キャッシュではなく実スキャンを使う。直前の再確認が意味を持つのは
            // 「今インストールされている版」を見たときだけで、TTL 内の古い写しでは
            // ガードの目的を果たせないため
            var installedNow = await ScanDriversAsync(null, cancellationToken).ConfigureAwait(false);
            return !IsBlockedByMinimumVersionGuard(driverUpdate, installedNow);
        }

        internal static bool CanEvaluateMinimumVersionGuard(DriverInfo candidate)
            => !string.IsNullOrWhiteSpace(candidate.HardwareID)
               && !string.IsNullOrWhiteSpace(candidate.DriverVersion);

        /// <summary>
        /// 候補が現在インストール済みの版より新しくないなら true。
        /// 対応する現在の版が見つからない場合は downgrade とは言えないため false。
        /// </summary>
        internal static bool IsBlockedByMinimumVersionGuard(
            DriverInfo candidate, IEnumerable<DriverInfo> installedDrivers)
        {
            ArgumentNullException.ThrowIfNull(candidate);
            ArgumentNullException.ThrowIfNull(installedDrivers);
            if (!CanEvaluateMinimumVersionGuard(candidate)) return false;

            var installedByHardwareId = BuildInstalledIndex(installedDrivers);
            if (!installedByHardwareId.TryGetValue(candidate.HardwareID!, out var current)) return false;
            return VersionHelper.Compare(candidate.DriverVersion, current.DriverVersion) <= 0;
        }

        /// <summary>
        /// インストール結果を監査証跡に記録します。履歴サービス未登録なら何もしません。
        /// 記録の失敗は握り潰します(監査のためにインストール結果を変えない)。
        /// </summary>
        private async Task RecordHistoryAsync(
            DriverInfo driverUpdate,
            DriverInstallResult result,
            bool success,
            long? restoreSequence,
            bool backupCreated,
            CancellationToken cancellationToken)
        {
            if (_installHistory == null) return;

            try
            {
                // 置き換えられた側のバージョンは、キャッシュ済みのインストール済み一覧から引く
                // (ここでWMIを再スキャンすると、インストール直後で状態が変わっており不正確になる)
                string? fromVersion = null;
                if (!string.IsNullOrEmpty(driverUpdate.HardwareID) && _cachedDrivers != null)
                {
                    fromVersion = _cachedDrivers
                        .FirstOrDefault(d => string.Equals(d.HardwareID, driverUpdate.HardwareID,
                                                           StringComparison.OrdinalIgnoreCase))
                        ?.DriverVersion;
                }

                await _installHistory.RecordAsync(new InstallHistoryEntry
                {
                    TimestampUtc = DateTime.UtcNow,
                    DeviceId = driverUpdate.DeviceID,
                    DeviceName = driverUpdate.DeviceName,
                    HardwareId = driverUpdate.HardwareID,
                    FromVersion = fromVersion,
                    ToVersion = driverUpdate.DriverVersion,
                    UpdateSource = driverUpdate.UpdateSource,
                    Result = result.ToString(),
                    Success = success,
                    RestorePointSequence = restoreSequence,
                    BackupCreated = backupCreated,
                }, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "インストール履歴の記録に失敗しました: {DeviceID}", driverUpdate.DeviceID);
            }
        }

        public async Task<bool> BackupDriverAsync(string deviceId, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(deviceId)) throw new ArgumentException("デバイスIDが必要です", nameof(deviceId));
            ElevationGuard.ThrowIfNotElevated("ドライバーのバックアップ");

            cancellationToken.ThrowIfCancellationRequested();

            // 実ファイル退避には InfName 等が必要なため、可能なら実物のドライバー情報を使う
            var driver = (await GetAllDriversAsync(null, cancellationToken).ConfigureAwait(false))
                             .FirstOrDefault(d => string.Equals(d.DeviceID, deviceId, StringComparison.OrdinalIgnoreCase))
                         ?? new DriverInfo { DeviceID = deviceId };

            _logger.LogInformation("ドライバーをバックアップします: {DeviceID}", deviceId);
            return await _backupService.BackupDriverAsync(driver).ConfigureAwait(false);
        }

        public Task<IReadOnlyList<string>> GetAvailableBackupsAsync(
            string deviceId, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(deviceId)) throw new ArgumentException("デバイスIDが必要です", nameof(deviceId));
            cancellationToken.ThrowIfCancellationRequested();

            // GetAvailableBackups はファイルシステム列挙のみで同期完結する
            var backups = _backupService.GetAvailableBackups(new DriverInfo { DeviceID = deviceId });
            return Task.FromResult<IReadOnlyList<string>>(backups);
        }

        public Task<bool> RollbackDriverAsync(string deviceId, CancellationToken cancellationToken = default)
            => RollbackDriverAsync(deviceId, backupVersion: null, cancellationToken);

        public async Task<bool> RollbackDriverAsync(
            string deviceId, string? backupVersion, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(deviceId)) throw new ArgumentException("デバイスIDが必要です", nameof(deviceId));
            ElevationGuard.ThrowIfNotElevated("ドライバーのロールバック");

            try
            {
                _logger.LogInformation(
                    "ドライバーをロールバックします: {DeviceID} (世代: {Version})",
                    deviceId, backupVersion ?? "最新");

                var driver = new DriverInfo { DeviceID = deviceId };

                if (!_backupService.HasBackup(driver))
                {
                    _logger.LogWarning("デバイス {DeviceID} のバックアップが見つかりません", deviceId);
                    return false;
                }

                bool result = await _backupService.RestoreDriverAsync(driver, backupVersion).ConfigureAwait(false);

                if (result)
                    _logger.LogInformation("ロールバック完了: {DeviceID}", deviceId);
                else
                    _logger.LogError("ロールバック失敗: {DeviceID}", deviceId);

                return result;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "ロールバック中にエラーが発生しました: {DeviceID}", deviceId);
                return false;
            }
        }

        // ブートクリティカルな PnP デバイスクラス GUID（無効化すると起動不能になりうる）
        // Microsoft の Device Class GUID 一覧（公開・無料）より抜粋
        private static int GetStatusInfo(CimSession session, string safeId)
        {
            try
            {
                var instances = session.QueryInstances(
                    @"root\cimv2", "WQL",
                    $"SELECT ConfigManagerErrorCode FROM Win32_PnPEntity WHERE DeviceID = '{safeId}'");

                foreach (var inst in instances)
                {
                    using (inst) // CimInstance はネイティブMIハンドルを保持するIDisposable
                    {
                        if (!int.TryParse(
                            inst.CimInstanceProperties["ConfigManagerErrorCode"]?.Value?.ToString(),
                            out int errCode))
                            continue;

                        return errCode switch
                        {
                            0 => 1,  // 正常
                            22 => 4, // ユーザーにより無効化されたデバイス
                            _ => 3,  // その他のエラーコード
                        };
                    }
                }
            }
            catch (Exception)
            {
                // 状態判定に失敗しても詳細取得自体は継続する（不明のまま返す）
            }

            return 0; // 不明
        }

        public async Task<DriverDetailInfo?> GetDriverDetailsAsync(string deviceId, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(deviceId)) throw new ArgumentException("デバイスIDが必要です", nameof(deviceId));

            try
            {
                // アローリスト検証 + WQL エスケープ（WqlSanitizer で多層防御）
                var safeId = WqlSanitizer.SanitizeDeviceId(deviceId);

                return await Task.Run(() =>
                {
                    using var session = CimSession.Create(null);
                    var instances = session.QueryInstances(
                        @"root\cimv2", "WQL",
                        $"SELECT * FROM Win32_PnPSignedDriver WHERE DeviceID = '{safeId}'");

                    foreach (var inst in instances)
                    {
                        using (inst) // CimInstance はネイティブMIハンドルを保持するIDisposable
                        {
                            cancellationToken.ThrowIfCancellationRequested();

                            CimProperty? Prop(string name) => inst.CimInstanceProperties[name];

                            var detail = new DriverDetailInfo
                            {
                                DeviceID           = Prop("DeviceID")?.Value?.ToString(),
                                DeviceName         = Prop("DeviceName")?.Value?.ToString(),
                                DriverVersion      = Prop("DriverVersion")?.Value?.ToString(),
                                DriverProviderName = Prop("DriverProviderName")?.Value?.ToString(),
                                InfName            = Prop("InfName")?.Value?.ToString(),
                                HardwareID         = Prop("HardwareID")?.Value?.ToString(),
                                IsWHQLCertified    = Prop("IsSigned")?.Value is bool signed && signed,
                                Manufacturer       = Prop("Manufacturer")?.Value?.ToString(),
                                DeviceClass        = Prop("DeviceClass")?.Value?.ToString(),
                                ClassGuid          = Prop("ClassGuid")?.Value?.ToString(),
                                Description        = Prop("Description")?.Value?.ToString(),
                                Status             = Prop("Status")?.Value?.ToString(),
                            };
                            detail.IsGraphicsDriver = string.Equals(
                                detail.DeviceClass, "DISPLAY", StringComparison.OrdinalIgnoreCase);

                            // Win32_PnPSignedDriver が公開する全プロパティを生データとして保持する。
                            // 上記で個別マッピングした項目以外にも DriverInstalled/DeviceID 等
                            // 診断に有用な情報が含まれるため、無加工でそのまま渡す
                            foreach (var property in inst.CimInstanceProperties)
                            {
                                if (property.Value is not null)
                                    detail.Properties[property.Name] = property.Value.ToString() ?? string.Empty;
                            }

                            if (DateTime.TryParse(Prop("DriverDate")?.Value?.ToString(), out var date))
                                detail.DriverDate = date;

                            // ConfigManagerErrorCode は Win32_PnPSignedDriver には存在しない
                            // （Win32_PnPEntity 固有のプロパティ）ため、別途取得する。
                            detail.StatusInfo = GetStatusInfo(session, safeId);

                            // DriverName は Win32_PnPSignedDriver 上では実体ファイル（.sys 等）への
                            // フルパスを指す。実在すればサイズ取得・署名検証・INF本文の読み取りに使う。
                            detail.DriverPath = Prop("DriverName")?.Value?.ToString();
                            PopulateFileDerivedInfo(detail);

                            return detail;
                        }
                    }

                    return null;
                }, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "ドライバー詳細取得中にエラーが発生しました: {DeviceID}", deviceId);
                return null;
            }
        }

        /// <summary>
        /// INFファイルを <see cref="MaxInfContentBytes"/> バイトまで読み込む。
        /// 上限を超える場合は先頭部分に <see cref="InfContentTruncatedMarker"/> を付け、
        /// ファイルが存在しない場合は null を返す。
        /// </summary>
        internal static string? ReadInfContentCapped(string path)
        {
            if (!File.Exists(path)) return null;

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var initialCapacity = (int)Math.Min(stream.Length, MaxInfContentBytes);
            using var captured = new MemoryStream(initialCapacity);
            var copyBuffer = new byte[InfReadChunkBytes];
            var total = 0;

            while (total < MaxInfContentBytes)
            {
                var bytesRead = stream.Read(
                    copyBuffer, 0, Math.Min(copyBuffer.Length, MaxInfContentBytes - total));
                if (bytesRead == 0) break;

                captured.Write(copyBuffer, 0, bytesRead);
                total += bytesRead;
            }

            var truncated = stream.ReadByte() != -1;

            captured.Position = 0;
            string content;
            using (var reader = new StreamReader(
                captured, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
            {
                content = reader.ReadToEnd();
            }

            return truncated ? content + InfContentTruncatedMarker : content;
        }

        /// <summary>
        /// <see cref="DriverDetailInfo.DriverPath"/> が実在するファイルを指している場合に限り、
        /// そこから導出できる情報（サイズ・Authenticode署名・同ディレクトリのINF本文）を埋める。
        /// ファイルアクセス系の例外はすべて握りつぶし、該当フィールドを未設定のまま返す
        /// （詳細情報の欠落であって致命的エラーではないため、ここで全体を失敗させない）。
        /// </summary>
        private static void PopulateFileDerivedInfo(DriverDetailInfo detail)
        {
            if (string.IsNullOrEmpty(detail.DriverPath) || !File.Exists(detail.DriverPath))
                return;

            try
            {
                detail.DriverSize = new FileInfo(detail.DriverPath).Length;
                detail.CertificateInfo = AuthenticodeHelper.GetCertificateInfo(detail.DriverPath);

                if (!string.IsNullOrEmpty(detail.InfName))
                {
                    // InfName は WMI 由来の未検証文字列。".." 等のディレクトリトラバーサルを含んでいても
                    // ドライバーディレクトリ外へ出られないよう、ファイル名部分のみを使用する
                    var infFileName = Path.GetFileName(detail.InfName);
                    var infPath = Path.Combine(Path.GetDirectoryName(detail.DriverPath) ?? string.Empty, infFileName);
                    detail.InfContent = ReadInfContentCapped(infPath);
                }
            }
            catch (Exception ex) when (
                ex is IOException or
                      UnauthorizedAccessException or
                      System.Security.SecurityException or
                      ArgumentException) // InfName(WMI由来の未検証文字列)がPath.Combineに渡せない文字を含む場合
            {
                // ファイルアクセス失敗はベストエフォート項目の欠落として扱う
            }
        }

        public async Task<bool> InstallCustomDriverAsync(string driverPath, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(driverPath)) throw new ArgumentException("ドライバーパスが必要です", nameof(driverPath));
            ElevationGuard.ThrowIfNotElevated("カスタムドライバーのインストール");
            if (!File.Exists(driverPath)) throw new FileNotFoundException("ドライバーファイルが見つかりません", driverPath);

            try
            {
                _logger.LogInformation("カスタムドライバーをインストールします: {Path}", driverPath);

                // TOCTOU対策: BYOVD照合・署名検証からインストール実行完了まで
                // FileShare.Read（書き込み共有なし）のハンドルを保持し続ける。
                // ダウンロード経路と同じ防御をここにも適用する（この経路が扱うのは
                // ユーザーが選んだ任意のパスで、Downloads 等の書き込み可能な場所に
                // あり得る。ロックが無いと、ハッシュ照合を通過した直後に非昇格の
                // 攻撃者プロセスが既知の脆弱ドライバーへ差し替えられ、
                // 昇格済みの本プロセスがそれをインストールしてしまう）。
                FileStream lockStream;
                try
                {
                    lockStream = new FileStream(driverPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                }
                catch (IOException ex)
                {
                    // 他プロセスが書き込みハンドルを保持している＝検証と実行の同一性を
                    // 保証できない。セキュリティ判定はフェイルクローズ（規則7）
                    _logger.LogWarning(ex,
                        "ファイルを排他的に読み取れないためインストールを中止しました" +
                        "（検証したファイルと実行するファイルの同一性を保証できません）: {Path}", driverPath);
                    return false;
                }

                using (lockStream)
                {
                    if (await IsBlockedAsVulnerableAsync(driverPath, cancellationToken).ConfigureAwait(false))
                        return false;

                    string ext = Path.GetExtension(driverPath).ToLowerInvariant();
                    var installResult = await InstallFromFileAsync(driverPath, ext.TrimStart('.'), cancellationToken).ConfigureAwait(false);
                    return installResult.IsSuccess();
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "カスタムドライバーインストール中にエラーが発生しました: {Path}", driverPath);
                return false;
            }
        }

        /// <summary>
        /// ファイルが既知の脆弱ドライバー(LOLDriversリスト)ならtrueを返しログに記録する。
        /// ブロックリスト未登録(null)や照合自体の失敗はfalse(フェイルオープン)—
        /// 照合はAuthenticode検証に対する追加層であり、単独でインストール可否を決めない。
        /// </summary>
        private async Task<bool> IsBlockedAsVulnerableAsync(string filePath, CancellationToken ct)
        {
            if (_vulnerableDriverBlocklist == null) return false;

            try
            {
                if (await _vulnerableDriverBlocklist.IsKnownVulnerableAsync(filePath, ct).ConfigureAwait(false))
                {
                    _logger.LogWarning(
                        "既知の脆弱ドライバー(BYOVD悪用実績あり)のためインストールを拒否しました: {Path}。" +
                        "詳細は https://www.loldrivers.io/ を参照してください", filePath);
                    return true;
                }
                return false;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "脆弱ドライバー照合中にエラーが発生しました(照合をスキップします): {Path}", filePath);
                return false;
            }
        }

        /// <summary>
        /// 展開ディレクトリ配下の全ファイルを既知の脆弱ドライバーと照合する。
        /// 1つでも一致すればtrue。ブロックリスト未登録や照合失敗はfalse(フェイルオープン)—
        /// <see cref="IsBlockedAsVulnerableAsync"/> と同じ方針。
        /// </summary>
        private async Task<bool> IsAnyExtractedFileBlockedAsync(string extractDir, CancellationToken ct)
        {
            if (_vulnerableDriverBlocklist == null) return false;

            try
            {
                foreach (var file in Directory.EnumerateFiles(extractDir, "*", SearchOption.AllDirectories))
                {
                    ct.ThrowIfCancellationRequested();
                    if (await IsBlockedAsVulnerableAsync(file, ct).ConfigureAwait(false))
                        return true;
                }
                return false;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "展開ファイルの脆弱ドライバー照合中にエラーが発生しました(照合をスキップします): {Dir}", extractDir);
                return false;
            }
        }

        private async Task<DriverInstallResult> InstallFromFileAsync(string filePath, string? installerType, CancellationToken ct)
        {
            var ext = (installerType ?? Path.GetExtension(filePath)).ToLowerInvariant().TrimStart('.');

            // EXE/MSI は任意コード実行そのものなので Authenticode 署名を必須にする。
            // HTTPS で配信元の完全性は守られても、ファイル自体の発行元検証は別問題。
            if (ext is "exe" or "msi")
            {
                // 失敗理由を区別してログに残す。特に「失効を確認できなかった」(オフライン等)と
                // 「実際に失効している」は意味がまったく違うため、同じ文言で片付けない。
                // ただし判定はフェイルクローズのまま: 検証できない署名は通さない
                int status = AuthenticodeHelper.VerifyTrustStatus(filePath);
                if (status != 0)
                {
                    _logger.LogWarning(
                        "Authenticode 署名の検証に失敗したためインストールを拒否しました: {Path} — {Reason}",
                        filePath, AuthenticodeHelper.DescribeVerificationFailure(status));
                    return DriverInstallResult.SignatureInvalid;
                }
            }

            // .inf / .cab に AuthenticodeHelper.VerifyTrustStatus を適用しないのは意図的。
            // ドライバーパッケージの署名は .inf 本体ではなく同梱の .cat(カタログ)に載っており、
            // ファイル単体に対する WinVerifyTrust では検証できない(カタログ検証には
            // WINTRUST_CATALOG_INFO とドライバー用のアクション GUID が必要)。
            // ここで EXE/MSI と同じ検査を「統一」のために足すと、正当な INF パッケージを
            // 全て SignatureInvalid で弾くことになる。
            // この経路の署名強制は Windows 自身が担う: 64bit の Windows 10/11 では
            // カーネルモードコード署名の強制により、pnputil は未署名ドライバーの
            // ドライバーストア追加を拒否する。加えて WHQL 状態を UI に提示し、
            // BYOVD 照合は CAB 展開後の中身に対して行っている。
            //
            // cab はドライバーパッケージ（.inf 等）を格納したキャビネットで pnputil に直接渡せないため、
            // expand.exe で展開してから中の .inf をインストールする
            if (ext == "cab")
                return await InstallFromCabAsync(filePath, ct).ConfigureAwait(false);

            // ArgumentList を使用して cmd.exe 経由のシェルを排除 → コマンドインジェクション不可
            System.Diagnostics.ProcessStartInfo psi;
            switch (ext)
            {
                case "inf":
                    psi = new System.Diagnostics.ProcessStartInfo("pnputil.exe")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                    };
                    psi.ArgumentList.Add("/add-driver");
                    psi.ArgumentList.Add(filePath);
                    psi.ArgumentList.Add("/install");
                    break;

                case "exe":
                    psi = new System.Diagnostics.ProcessStartInfo(filePath)
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                    };
                    psi.ArgumentList.Add("/quiet");
                    psi.ArgumentList.Add("/norestart");
                    break;

                case "msi":
                    psi = new System.Diagnostics.ProcessStartInfo("msiexec.exe")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                    };
                    psi.ArgumentList.Add("/i");
                    psi.ArgumentList.Add(filePath);
                    psi.ArgumentList.Add("/quiet");
                    psi.ArgumentList.Add("/norestart");
                    break;

                default:
                    _logger.LogWarning("未対応のインストーラー形式: {Type}", ext);
                    return DriverInstallResult.InstallerFailed;
            }

            using var process = System.Diagnostics.Process.Start(psi);
            if (process == null) return DriverInstallResult.InstallerFailed;

            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            return MapExitCode(process.ExitCode, filePath);
        }

        /// <summary>
        /// インストーラー/pnputil の終了コードを <see cref="DriverInstallResult"/> に変換します。
        /// 3010(再起動が必要)・1641(再起動開始済み)は<b>成功</b>であり、0 以外を一律に
        /// 失敗として扱ってはいけません（ドライバーは 3010 で終わることが非常に多い）。
        /// </summary>
        private DriverInstallResult MapExitCode(int exitCode, string target)
        {
            switch (InstallerExitCode.Interpret(exitCode))
            {
                case InstallerOutcome.Success:
                    return DriverInstallResult.Success;

                case InstallerOutcome.SuccessRebootRequired:
                    _logger.LogInformation(
                        "インストールは成功しました。変更を有効にするには再起動が必要です (終了コード {ExitCode}): {Target}",
                        exitCode, target);
                    return DriverInstallResult.SuccessRebootRequired;

                case InstallerOutcome.NoMatchingDevices:
                    _logger.LogWarning(
                        "該当するデバイスが無いか、既により新しいドライバーが入っています (終了コード {ExitCode}): {Target}",
                        exitCode, target);
                    return DriverInstallResult.InstallerFailed;

                default:
                    _logger.LogWarning(
                        "インストールに失敗しました (終了コード {ExitCode}): {Target}", exitCode, target);
                    return DriverInstallResult.InstallerFailed;
            }
        }

        /// <summary>
        /// .cab 形式のドライバーパッケージ（WindowsUpdateAgentSource が InstallerType="cab" として
        /// 供給する）を一時ディレクトリへ展開し、含まれる .inf を pnputil でインストールします。
        /// </summary>
        private async Task<DriverInstallResult> InstallFromCabAsync(string cabPath, CancellationToken ct)
        {
            var extractDir = Path.Combine(Path.GetTempPath(), $"aerodriver_cab_{Guid.NewGuid():N}");
            Directory.CreateDirectory(extractDir);
            try
            {
                var expandPsi = new System.Diagnostics.ProcessStartInfo("expand.exe")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                expandPsi.ArgumentList.Add("-F:*");
                expandPsi.ArgumentList.Add(cabPath);
                expandPsi.ArgumentList.Add(extractDir);

                using (var expandProcess = System.Diagnostics.Process.Start(expandPsi))
                {
                    if (expandProcess == null) return DriverInstallResult.InstallerFailed;
                    await expandProcess.WaitForExitAsync(ct).ConfigureAwait(false);
                    if (expandProcess.ExitCode != 0)
                    {
                        _logger.LogWarning("CABの展開に失敗しました (ExitCode={ExitCode}): {Path}", expandProcess.ExitCode, cabPath);
                        return DriverInstallResult.InstallerFailed;
                    }
                }

                var infPath = Directory.EnumerateFiles(extractDir, "*.inf", SearchOption.AllDirectories).FirstOrDefault();
                if (infPath == null)
                {
                    _logger.LogWarning("展開したCAB内に.infが見つかりませんでした: {Path}", cabPath);
                    return DriverInstallResult.InstallerFailed;
                }

                // BYOVD照合は展開後の中身に対して行う。呼び出し元は .cab ファイル自体を
                // 照合しているが、LOLDrivers が公開しているのはドライバーバイナリ(.sys)の
                // SHA256 であってコンテナのハッシュではない。CAB で包むだけで照合を
                // すり抜けられてしまうため、実際にドライバーストアへ入る中身を必ず見る。
                if (await IsAnyExtractedFileBlockedAsync(extractDir, ct).ConfigureAwait(false))
                    return DriverInstallResult.KnownVulnerableDriver;

                var psi = new System.Diagnostics.ProcessStartInfo("pnputil.exe")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                psi.ArgumentList.Add("/add-driver");
                psi.ArgumentList.Add(infPath);
                psi.ArgumentList.Add("/install");

                using var process = System.Diagnostics.Process.Start(psi);
                if (process == null) return DriverInstallResult.InstallerFailed;

                await process.WaitForExitAsync(ct).ConfigureAwait(false);
                return MapExitCode(process.ExitCode, infPath);
            }
            finally
            {
                // 展開先の一時ディレクトリはベストエフォートで削除する（失敗しても致命的ではない）
                try { Directory.Delete(extractDir, recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        // [LoggerMessage] source generation: ホットパスでのボクシング・文字列アロケーションをゼロにする
        // コンパイル時にIL生成 → LogLevel有効チェックがインライン化され無効時は完全ノーコスト
        [LoggerMessage(Level = LogLevel.Debug,
            Message = "WMIキャッシュを返します ({Count} 件)")]
        private static partial void LogCacheHit(ILogger logger, int count);

        [LoggerMessage(Level = LogLevel.Information,
            Message = "{Count} 件のドライバーを検出しました")]
        private static partial void LogDriversFound(ILogger logger, int count);

        [LoggerMessage(Level = LogLevel.Information,
            Message = "{Count} 件のデータソースに更新を問い合わせます")]
        private static partial void LogQueryingSources(ILogger logger, int count);

        [LoggerMessage(Level = LogLevel.Information,
            Message = "データソース合計 {Count} 件の候補を取得")]
        private static partial void LogCandidatesFound(ILogger logger, int count);

        [LoggerMessage(Level = LogLevel.Information,
            Message = "{Count} 件の更新が見つかりました")]
        private static partial void LogUpdatesFound(ILogger logger, int count);

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        protected virtual void Dispose(bool disposing)
        {
            if (_disposed) return;
            if (disposing)
                _cacheLock.Dispose();
            // HttpClient は IHttpClientFactory が管理するため Dispose しない
            _disposed = true;
        }
    }
}
