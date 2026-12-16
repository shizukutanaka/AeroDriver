# AeroDriver 機能地図（FEATURE-MAP）

2026-12-13 作成。対象は Windows 用ドライバー管理ツール AeroDriver（CLI `AeroDriver.CLI`、WPF GUI `AeroDriver.UI`、共有コア `AeroDriver.Core`）。

この地図の識別子は、作成時に現行ソースへ `git grep -F` で実在確認したものだけを載せている。操作数はコードと XAML から数えた**設計上の値**であり、Windows 実機での実測ではない。実 WMI・実 pnputil・WUA COM・XAML コンパイル結果を伴う動作は、作成環境（Linux）では未検証である。

## 1. 機能一覧

### CLI

| 機能 | 到達方法 | 識別子 | 備考 |
|---|---|---|---|
| インストール済みドライバーのスキャン | `AeroDriver.CLI.exe scan` | `scan` / `RunScanAsync` / `IDriverService.GetAllDriversAsync` | 非管理者で実行可。`CimSession` で `Win32_PnPSignedDriver` を列挙し、WHQL と GPU タグを表示 |
| 更新候補の確認 | `AeroDriver.CLI.exe update` | `update` / `RunCheckUpdatesAsync` / `CheckForUpdatesAsync` | `PnpUtilDriverSource` と `WindowsUpdateAgentSource` に問い合わせ、インストール推奨順で表示 |
| 更新の一括インストール | `AeroDriver.CLI.exe update --install-all` | `--install-all` / `RunInstallAllAsync` / `InstallDriverUpdateWithResultAsync` | 管理者権限が必要。`DriverInstallOrder.Sort` の順に逐次実行。`AdminRequired` では残りを中断 |
| 指定デバイスの更新インストール | `AeroDriver.CLI.exe install --device-id <id>` | `install` / `--device-id` / `RunInstallAsync` | 管理者権限が必要。更新候補内から `DeviceID` を大文字小文字非依存で検索 |
| バックアップ世代の一覧 | `AeroDriver.CLI.exe backups --device-id <id>` | `backups` / `RunListBackupsAsync` / `GetAvailableBackupsAsync` | 世代名を新しい順に表示。世代指定ロールバックの `backupVersion` に使う |
| ロールバック | `AeroDriver.CLI.exe rollback --device-id <id> [--version <世代>]` | `rollback` / `--version` / `RunRollbackAsync` / `RollbackDriverAsync` | 管理者権限が必要。`--version` 省略時は最新世代 |
| ドライバー詳細の表示 | `AeroDriver.CLI.exe details --device-id <id>` | `details` / `RunDetailsAsync` / `GetDriverDetailsAsync` | 非管理者で実行可。基本情報、Authenticode 情報、生の WMI プロパティを表示 |
| インストール履歴の表示 | `AeroDriver.CLI.exe history [--limit N]` | `history` / `--limit` / `RunHistoryAsync` / `InstallHistoryService.GetHistoryAsync` | 既定は 20 件。`--limit 0` で読み込み範囲の全件。ローカル JSONL の監査証跡で、外部送信しない。ファイルが読み込み上限を超える場合は末尾(新しい側)だけを対象にする |
| 設定の一覧・変更 | `AeroDriver.CLI.exe config` / `config --set key=value` | `config` / `--set` / `RunConfig` / `SettingsKeys` | 1件でも不正なら何も保存しない。変更可能キーは後述の5個 |
| 非 Windows での起動防止 | CLI 起動直後に自動 | `PlatformGuard.IsSupportedPlatform` | 実行時判定は `OperatingSystem.IsWindows()` のみ。Linux/macOS では誤った「0件検出」を出さず終了コード1 |

CLI 終了コードは `ExitSuccess=0`（成功）、`ExitFailure=1`（実行失敗）、`ExitUsageError=2`（引数・使用方法エラー）。

### GUI

| 機能 | 到達方法 | 識別子 | 備考 |
|---|---|---|---|
| インストール済みドライバーのスキャン | ツールバー「スキャン」ボタン | `ScanCommand` / `ScanAsync` / `InstalledDrivers` | 結果は左側タブの DataGrid。実行中は `IsBusy` で他操作を抑止 |
| 更新候補の確認 | ツールバー「更新確認」ボタン | `CheckUpdatesCommand` / `CheckUpdatesAsync` / `AvailableUpdates` | 起動時自動確認もある（後述）。結果は更新タブ |
| 選択した更新のインストール | 更新タブで行を選択 → 「更新」ボタン | `InstallSelectedCommand` / `InstallSelectedAsync` / `SelectedUpdate` | 管理者権限が必要。成功した項目は更新一覧から消える |
| 全更新の一括インストール | 更新タブの候補がある状態で「すべて更新」ボタン | `InstallAllUpdatesCommand` / `InstallAllUpdatesAsync` | `DriverInstallOrder.Sort` 済みの順で逐次実行。`AdminRequired` では即中断 |
| カスタムドライバーのインストール | 「カスタムインストール」ボタン → ファイル選択 | `InstallCustomDriverCommand` / `InstallCustomDriverAsync` / `FileDialogService.PickDriverFile` | 対応形式は `*.inf;*.exe;*.msi;*.cab`。管理者権限が必要 |
| 選択ドライバーのバックアップ | インストール済みタブで行を選択 → 「バックアップ」ボタン | `BackupSelectedCommand` / `BackupSelectedAsync` / `SelectedInstalledDriver` | 管理者権限が必要。`pnputil /export-driver` で実ファイルを退避 |
| 選択ドライバーのロールバック | インストール済みタブで行を選択 → 「復元」ボタン | `RollbackSelectedCommand` / `RollbackSelectedAsync` | 管理者権限が必要。GUI からは世代指定なし（最新世代）。世代指定は CLI |
| ドライバー詳細の表示 | インストール済みタブの行をダブルクリック | `ShowDetailsCommand` / `ShowDetailsAsync` / `SelectedDetail` | 右ペインに製造元・クラス・状態・パス・サイズ・署名情報を表示 |
| 実行中操作のキャンセル | 実行中に「キャンセル」ボタン | `CancelCommand` / `Cancel` / `CancellationTokenSource` | `OperationCanceledException` は失敗ではなくキャンセル表示にする |
| 起動時の自動更新確認 | GUI 起動時に自動 | `App.OnStartup` / `CheckUpdatesCommand.ExecuteAsync` | `ISettingsService.AutoUpdateEnabled` が true のときだけ。インストールは自動実行しない |
| 言語切替 | ツールバーの言語コンボボックス | `Cultures` / `SelectedCulture` / `LanguageService.SetCulture` | 10言語。選択は `CultureName` に保存され、次回起動時に復元 |
| テーマ切替 | ツールバーのテーマコンボボックス | `Themes` / `SelectedTheme` / `ThemeService.Apply` | Light/Dark の2種類。選択は `ThemeName` に保存され、次回起動時に復元 |
| 設定トグル | ツールバーの4個のチェックボックス | `CreateRestorePointEnabled` / `BackupBeforeInstall` / `IncludeBetaDrivers` / `AutoCheckOnStartup` | 変更は即時保存。保存失敗でも現在セッションの値は残る |

### Core / 横断機能

| 機能 | 到達方法 | 識別子 | 備考 |
|---|---|---|---|
| 更新ソースの統合 | `CheckForUpdatesAsync` | `PnpUtilDriverSource` / `WindowsUpdateAgentSource` / `IDriverUpdateSource` | 2ソースを並列問い合わせ。片方の失敗は警告ログ＋空結果で他方を止めない |
| 更新候補の絞り込み | `CheckForUpdatesAsync` | `BuildInstalledIndex` / `VersionHelper.IsNewer` / `DriverInfo.IsBeta` | HardwareID が一致し、インストール済みより新しい候補だけを返す。同一 HardwareID は最新版1件に畳む。ベータは `IncludeBetaDrivers` が false の既定では除外 |
| WHQL/WDAC の事前警告 | `InstallDriverUpdateWithResultAsync` | `WdacHelper.GetStatus` / `WdacStatus` / `IsKernelEnforced` / `IsWHQLCertified` | 非WHQLでは警告を出す。WDAC カーネル強制時はブロック可能性を警告し、監査モードはログに記す。アプリ側は警告どまりでインストール可否を変えない |
| インストール順序の決定 | `CheckForUpdatesAsync` | `DriverInstallOrder.Sort` / `GetPriority` | ヒューリスティック。システム基盤・ストレージ・バスを先に、GPU (`DISPLAY`) を最後にする |
| 実ファイルバックアップ | `BackupDriverAsync` / インストール前の自動バックアップ | `BackupService.BackupDriverAsync` / `ExportDriverFilesAsync` | `pnputil /export-driver` で INF/SYS/付属ファイルを退避。失敗時はメタデータのみ |
| 実ファイル復元 | `RollbackDriverAsync` | `BackupService.RestoreDriverAsync` / `ReinstallDriverFileAsync` | `pnputil /add-driver /install` で復元。復元前にバックアップ内全ファイルを BYOVD 照合 |
| バックアップ世代管理 | バックアップ作成後に自動 | `CleanupOldBackupsAsync` / `CreateUniqueBackupDirectory` | `MaxBackupGenerations` を超えた古い世代を削除。同一秒の衝突は3桁連番で回避 |
| HTTPS 強制 | 更新ドライバーのダウンロード時 | `InstallDriverUpdateWithResultAsync` | `DownloadUrl` が絶対 HTTPS URI でなければ `InsecureDownloadUrl` |
| Authenticode 検証 | `.exe` / `.msi` のインストール前 | `AuthenticodeHelper.VerifyTrustStatus` | 検証できない署名はフェイルクローズで拒否。`.inf` / `.cab` はカタログ署名方式のためこの単体検査の対象外 |
| BYOVD 脆弱ドライバー照合 | ダウンロード後・カスタムファイル・CAB 展開後・復元時 | `VulnerableDriverBlocklist.IsKnownVulnerableAsync` | LOLDrivers の SHA256 リストと照合。リスト取得失敗時はフェイルオープンでスキップし警告ログ |
| TOCTOU 防止 | 検証からインストール実行まで | `FileShare.Read` のロック（`InstallDriverUpdateWithResultAsync` / `InstallCustomDriverAsync`） | 書き込み共有なしでファイルを保持し、検証後の差し替えを防ぐ。排他読み取りできなければ中止 |
| WQL インジェクション対策 | `GetDriverDetailsAsync` | `WqlSanitizer.SanitizeDeviceId` | DeviceID をアローリスト検証し、WQL 文字列もエスケープ |
| 昇格チェック | インストール・バックアップ・復元の入口 | `ElevationGuard.ThrowIfNotElevated` / `IsElevated` | インストール更新では `AdminRequired`、バックアップ/復元では例外で権限不足を示す |
| システム復元ポイント | インストール直前 | `SystemRestoreHelper.BeginRestorePoint` / `EndRestorePoint` | 既定オン。作成失敗・非対応環境では警告ログを出してインストールは継続（フェイルオープン） |
| インストール履歴 | インストール結果ごとに自動記録、CLI `history` で閲覧 | `InstallHistoryService.RecordAsync` / `GetHistoryAsync` | 成功・失敗の両方を JSONL で `%LOCALAPPDATA%\AeroDriver\install-history.jsonl` に追記 |
| 設定永続化 | CLI `config` / GUI トグル / 言語・テーマ選択 | `SettingsService` / `SettingsKeys` | `%LOCALAPPDATA%\AeroDriver\settings.json`。一時ファイル経由で置換保存 |
| ローカライズ | GUI/CLI の全ユーザー向け散文 | `LanguageService.GetString` / `SupportedCultures` | 10言語。非対応カルチャは en-US へフォールバック |
| 終了コードの解釈 | インストーラー・pnputil 実行後 | `InstallerExitCode.Interpret` | `0` は成功、`3010`/`1641` は再起動を伴う成功、`259` は対象デバイスなし |

## 2. 核の流れ（最初の成功まで）

操作数の数え方: CLI ではコマンド投入1回を1操作、GUI ではアプリ起動・ボタンクリック・行選択・ダブルクリック・ファイル選択をそれぞれ1操作とする。待ち時間、UAC 昇格、管理者権限の事前確保は環境依存のため操作数に含めない。以下はすべて**設計上の値**であり、Windows 実機での実測ではない。

| 流れ | 手順（識別子） | 操作数 | 成功の見え方 | 測定状態 |
|---|---|---:|---|---|
| CLI で最初の成功: インストール済みドライバー一覧 | 1. `AeroDriver.CLI.exe scan` を実行（`scan` → `RunScanAsync`） | 1 | ドライバー行と `Status_Complete` 相当の完了行が出る | 設計上の値。Windows 実機では未検証 |
| GUI で最初の成功: インストール済みドライバー一覧 | 1. `AeroDriver.UI.exe` を起動 2. スキャンボタンを押す（`ScanCommand`） | 2 | インストール済みタブに行が入り、ステータスが完了になる | 設計上の値。XAML/実 WMI は未検証 |
| GUI で更新候補を見る | 1. `AeroDriver.UI.exe` を起動 2. 更新確認ボタンを押す（`CheckUpdatesCommand`） | 2 | 更新タブに候補が入るか、最新状態の完了表示になる | 設計上の値。既定では起動時自動確認があるため、環境によっては起動だけで確認が始まる |
| GUI で詳細を見る | 1. 起動 2. スキャンボタン 3. 行をダブルクリック（`ShowDetailsCommand`） | 3 | 右ペインに詳細と署名情報が出る | 設計上の値。ダブルクリックで行選択も済む前提 |
| GUI で更新を1件インストール | 1. 起動 2. 更新確認 3. 更新行を選択 4. 更新ボタン（`InstallSelectedCommand`） | 4 | 成功時に対象行が更新一覧から消え、完了メッセージが出る | 設計上の値。管理者権限と実ダウンロードが必要 |
| CLI でバックアップ世代を確認して復元 | 1. `backups --device-id <id>` 2. `rollback --device-id <id> --version <世代>` | 2 | 指定世代で復元完了メッセージが出る | 設計上の値。事前に復元可能なバックアップと管理者権限が必要。最新世代でよければ `rollback` だけの1操作 |
| CLI で監査証跡を見る | 1. `history` | 1 | インストール履歴が新しい順に出る | 設計上の値。履歴が無ければ「履歴なし」が成功出力 |

## 3. 上限と定数

| 項目 | 値 | 識別子 | 備考 |
|---|---:|---|---|
| WMI スキャンのタイムアウト | 60 秒 | `WmiScanTimeout` | ユーザーキャンセルとリンクした linked token で制御 |
| WMI スキャン結果キャッシュ TTL | 30 秒 | `CacheTtl` | progress 指定時はキャッシュを使わない |
| ドライバー列挙チャネル容量 | 256 件 | `BoundedChannelOptions(256)` | `FullMode.Wait` でバックプレッシャー |
| ドライバーパッケージのダウンロード上限 | 4 GiB | `MaxDownloadBytes` | Content-Length 申告と実バイト数の両方を検査 |
| ダウンロード/INF 読み取りチャンク | 81,920 バイト | `DownloadChunkBytes` / `InfReadChunkBytes` | ブロックリスト取得も同サイズのチャンク |
| 詳細取得時の INF 本文上限 | 5 MiB | `MaxInfContentBytes` | 超過時は先頭部分に切り捨て注記を付ける |
| pnputil 列挙の stdout 上限 | 16 Mi 文字 | `PnpUtilDriverSource.MaxPnpUtilOutputChars` | 超過は例外。部分出力を正常結果にしない |
| pnputil 列挙の stderr 保持上限 | 64 Ki 文字 | `PnpUtilDriverSource.MaxPnpUtilErrorChars` | 超過分は読み捨て、警告ログに残す |
| バックアップ/復元時の pnputil stdout 上限 | 1 Mi 文字 | `BackupService.MaxPnpUtilOutputChars` | 単一パッケージ操作向けの上限 |
| バックアップ/復元時の pnputil stderr 保持上限 | 64 Ki 文字 | `BackupService.MaxPnpUtilErrorChars` | 同上 |
| LOLDrivers ブロックリスト応答上限 | 64 MiB | `MaxBlocklistBytes` | 申告サイズと実バイト数の両方を検査 |
| ブロックリストのキャッシュ TTL | 7 日 | `_cacheLifetime` | キャッシュは `%LOCALAPPDATA%\AeroDriver\loldrivers.json` |
| ブロックリスト空集合の再試行間隔 | 15 分 | `FailOpenRetryInterval` | 取得失敗・キャッシュなしのフェイルオープン時 |
| インストール履歴ファイルの書き込み上限 | 5 MiB | `MaxFileSizeBytes` | 超過時は末尾 2.5 MiB に収まる新しい行だけを残す |
| インストール履歴ファイルの読み込み上限 | 8 MiB | `MaxHistoryReadBytes` | 超過時は末尾 8 MiB の完全な行だけを読む。通常の自己書き込みファイルをカバーしつつメモリを制限 |
| CLI 履歴表示の既定件数 | 20 件 | `--limit` の既定値 | `0` で読み込み範囲の全件 |
| 設定ファイルの読み込み上限 | 64 KiB | `MaxSettingsFileBytes` | 超過時は既定値へフォールバック。現在アプリが書く JSON は約190〜208バイト |
| バックアップ保持世代数の既定 | 3 世代 | `SettingsData.Default.MaxBackupGenerations` | 最小1。CLI キーは `backup-generations` |
| 同一秒バックアップ衝突の連番 | `_002` から `_999` | `CreateUniqueBackupDirectory` | すべて埋まっていたら IOException |
| カスタムインストール対応形式 | `.inf` `.exe` `.msi` `.cab` | `DriverPatterns` / `InstallFromFileAsync` | `.exe`/`.msi` は Authenticode 必須。`.cab` は展開後に中身を照合 |
| 設定キー | 5 個 | `SettingsKeys.All` | `restore-point` / `backup` / `backup-generations` / `auto-check` / `include-beta` |
| 設定既定値 | 自動更新確認 true / ベータ false / バックアップ true / 復元ポイント true / 世代数3 | `SettingsData.Default` | テーマとカルチャは未設定 null（OS/既定に従う） |
| 真偽値の入力表記 | `true/on/yes/y/1` と `false/off/no/n/0` | `SettingsKeys.TryParseBool` | 大文字小文字は区別しない |
| 対応言語 | 10 言語 | `LanguageService.SupportedCultures` | en-US, ja-JP, zh-CN, ko-KR, fr-FR, es-ES, de-DE, it-IT, pt-BR, ru-RU |
| リソースキー数 | 71 個（2026-12-13 実測） | `Strings.resx` の `<data>` 要素 | 10 個の `Strings*.resx` でパリティ検査される |
| テーマ数 | 2 | `ThemeService.AvailableThemes` | Light / Dark |
| CLI コマンド数 | 8 | `scan` `update` `install` `rollback` `backups` `details` `history` `config` | `Program.cs` の `new Command` を機械計数 |
| GUI コマンド数 | 9 | `ScanCommand` ほか XAML の `Command` バインド | ダブルクリック詳細とキャンセルを含む |
| 復元ポイント説明文バッファ | 256 UTF-16 コード単位 | `MaxDescriptionW` | 終端分を残すため `string.Length` 基準で実効255に切り詰め |
| システム復元ポイントの OS 側レート制限 | 24 時間 | `SystemRestoreHelper` のコメントに記載 | Windows 8以降の仕様。API 成功でも新規作成されないことがある |
| インストーラー成功終了コード | `0` / `3010` / `1641` | `InstallerExitCode` | `3010`/`1641` は再起動を伴う成功 |
| 対象デバイスなしの終了コード | `259` | `InstallerExitCode.NoMoreItems` | 失敗だが「壊れた」以外の理由として区別 |
| 実行時 OS 判定 | Windows かどうか | `PlatformGuard.IsSupportedPlatform` | README の要件は Windows 10/11 64-bit だが、バージョンや 64-bit 性の実行時検査は無い |

## 4. 確かめ方

この地図の数値と識別子を再測定する手順。

1. CLI コマンドとオプションを数え直す:
   ```bash
   rg -n 'new Command\(|new Option<' src/AeroDriver.CLI/Program.cs
   ```
2. GUI の到達方法を数え直す:
   ```bash
   rg -n 'Command="\{Binding|ComboBox|CheckBox|MouseBinding' src/AeroDriver.UI/MainWindow.xaml
   rg -n '\[RelayCommand\]|\[ObservableProperty\]|CanExecute' src/AeroDriver.UI/ViewModels/MainViewModel.cs
   ```
3. Core の公開入口を確認する:
   ```bash
   rg -n 'Task|event ' src/AeroDriver.Core/Interfaces/IDriverService.cs
   ```
4. 上限と既定値を確認する:
   ```bash
   rg -n 'CacheTtl|WmiScanTimeout|MaxDownloadBytes|MaxInfContentBytes|MaxPnpUtilOutputChars|MaxPnpUtilErrorChars|MaxBlocklistBytes|MaxFileSizeBytes|MaxDescriptionW|DefaultPriority' src/AeroDriver.Core
   rg -n 'SettingsData.Default|backup-generations|TryParseBool' src/AeroDriver.Core
   ```
5. 言語数・リソースキー数を数え直す:
   ```bash
   python3 - <<'PY'
   import pathlib, xml.etree.ElementTree as ET
   root = pathlib.Path('src/AeroDriver.Languages/Resources')
   print('resource files:', len(list(root.glob('Strings*.resx'))))
   print('neutral keys:', len(ET.parse(root/'Strings.resx').getroot().findall('data')))
   PY
   ```
6. Linux/非 Windows 環境で可能な検証をすべて実行する:
   ```bash
   tools/verify-all.sh
   ```
   これには `tools/tests-run` による xunit テストスイートの実行、`ui-run`、`cli-run`、DI/ローカライズ実行検証、型検査、XAML 束縛チェック、セキュリティ不変条件チェックが含まれる。
7. Windows 実機での受け入れ試験:
   ```powershell
   pwsh -File tools/verify-windows.ps1
   ```
   これが restore/build/`dotnet test`/CLI スモーク/publish/GUI 起動までを確認する。操作数を実測する場合は、この環境で `AeroDriver.UI.exe` と `AeroDriver.CLI.exe` を起動し、本ファイルの「操作数の数え方」に従って数え直す。

### 未確認のまま残す項目

- GUI/CLI の操作数は実機未検証（XAML と ViewModel から数えた設計上の値）。
- 実 WMI、実 pnputil、WUA COM、実 Windows Update サーバー、実ダウンロード、実署名検証の正常系。
- `.exe` / `.msi` インストーラー内部に同梱されたドライバーは静的に展開できず、BYOVD 照合は届かない。インストーラー自体の Authenticode 検証と Windows の署名強制が防御層になる。
- Windows 10/11 64-bit という README 上の要件と、実行時には `OperatingSystem.IsWindows()` しか見ていない実効判定の差異。
