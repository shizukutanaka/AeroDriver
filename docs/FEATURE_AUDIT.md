# AeroDriver 機能監査ドキュメント

## このドキュメントの目的と読み方

このファイルは、AI(Claude Opus/Sonnet等のモデル問わず)および人間のコントリビューターが
**コードを再調査せずに**「何が実装済みで、何が死んでいて、何が未着手か」を把握するための
引き継ぎ資料です。ソクラテス式監査(繰り返しの自己検証セッション)を通じて確認された事実のみを
記載しています。憶測や希望的観測は含みません。

各項目には該当ファイルパスを付記しています。記載内容とコードの実態が乖離していたら、
このドキュメントよりコードを信じてください(このドキュメント自体もいずれ古くなります)。

関連ドキュメント: 作業規則は [/CLAUDE.md](../CLAUDE.md)、長所/短所と優先度付き改善タスクは
[IMPROVEMENT_BACKLOG.md](IMPROVEMENT_BACKLOG.md) を参照。

---

## 1. 実装済み機能(動作確認された事実)

### CLI (`src/AeroDriver.CLI/Program.cs`)
- `scan`: `CimSession`経由でインストール済みドライバーを列挙し進捗表示
- `update`: 全`IDriverUpdateSource`に問い合わせ、更新候補を一覧表示。`--install-all`で
  インストール推奨順(チップセット→…→GPU)の一括インストール。1件でも失敗すると非0終了コード
- `install --device-id <id>`: `DriverInstallResult` enumで失敗理由を区別して表示
- `backups --device-id <id>`: 復元可能なバックアップ世代を新しい順に一覧
- `rollback --device-id <id> [--version <世代>]`: バックアップから実ファイル復元(世代指定可)
- `history [--limit N]`: インストール履歴(監査証跡)を新しい順に表示
- `inventory [--baseline <path>] [--update-baseline]`: pnputil XML 出力から
  ドライバーパッケージ棚卸しを取得し、基準スナップショットと差分比較する。
  初回は基準を作成し、差分に無い項目を「存在しない証拠」とは扱わない旨を表示する。
  基準スナップショット読込時は `Packages` の存在・配列形状・各要素のオブジェクト形状と
  使用可能な `InfName` を検査し、壊れた要素は index 付きの `InvalidDataException` で
  表面化する。明示的な空配列は有効で、null 要素だけは識別情報を持たないため従来どおり除去する
- `details --device-id <id>`: 個別マッピング済みフィールド+生のWMIプロパティ全件を表示

### ドライバー検出・更新 (`src/AeroDriver.Core/Services/DriverService.cs`)
- `CimSession`(現行WMI API)によるドライバー列挙。`ManagementObjectSearcher`は完全廃止済み
- `IAsyncEnumerable<DriverInfo> StreamAllDriversAsync`: `BoundedChannel(256)+Wait`でバックプレッシャー制御
- `SemaphoreSlim(1,1)`による非同期セーフなキャッシュ(TTL 30秒)
- 更新ソース: `PnpUtilDriverSource`(pnputil.exe)、`WindowsUpdateAgentSource`(WUA COM)
  (Windows Update Catalog の HTML スクレイピングを行っていた `WhqlDatabaseService` は
   本番から呼ばれておらず、WUA COM と機能重複だったため削除済み)
- `PnpUtilDriverSource` の列挙は `/enum-drivers /format xml` の構造化出力だけを
  機械処理する。既定/テキスト出力は Microsoft がローカライズされると明記しているため、
  英語・日本語・旧レイアウトのいずれも解析せず、XML が返らない環境では棚卸し不能として
  明示的に失敗する。pnputil が非ゼロ終了したときも stdout を部分列挙として採用しない。
  XML・DTD拒否・テキスト拒否のサンプルは `PnpUtilParserTests.cs` と
  `tools/offline-verify` で検証済み。実 pnputil の入出力自体は引き続き Windows 実機検証が必要
- インストール順序計画: `Helpers/DriverInstallOrder.cs`(純粋関数)が`DeviceClass`に基づき
  チップセット/システム基盤 → ストレージ → バス(USB) → ネットワーク → その他 → GPU(表示) の順に並べ替える。
  `CheckForUpdatesAsync`が返す更新一覧に適用済みのため、CLIの`update`とGUIの更新タブの両方が
  依存関係の土台を先にインストールする順序で表示される(例: 「チップセット before GPU」)。
  `DriverInstallOrderTests.cs`で全順序・安定ソート・大文字小文字非依存・未知クラスのフォールバックを検証
- 更新候補の適用直前には最低版ガードがある。候補一覧作成時の比較に加え、ダウンロード後・
  インストール実行前に WMI を再スキャンし、同一 HardwareID の現在版と候補版を
  `VersionHelper.Compare`で比較して、古い/同じ候補を `NotNewerThanInstalled` で拒否する。
  比較材料が欠けている候補や現在版が見つからない候補は判定不能として従来どおり進める
  (このフォールバックは未検証の Windows 実機依存部分でもある)

### バックアップ/復元 (`src/AeroDriver.Core/Services/BackupService.cs`)
- `pnputil /export-driver`で実際のドライバーファイル一式(INF+SYS+関連ファイル)をコピー
- `pnputil /add-driver /install`で実際に再インストールして復元
- `ISettingsService.MaxBackupGenerations`(既定3)に基づく自動ローテーション
- 復元時の `backup_info.json` 読み込みは診断ログ専用で、`BoundedFileReader` により
  16 MiB 上限。上限超過・読み取り不能でも復元処理は止めず、警告して情報表示だけを省略する
  (上限内では従来どおり内容をログへ出す。両系統を `BackupServiceTests` で検証)

### セキュリティ多層防御
- `src/AeroDriver.Core/Helpers/ElevationGuard.cs`: 管理者権限チェック(非Windowsではバイパス)
- `src/AeroDriver.Core/Helpers/WqlSanitizer.cs`: WQLインジェクション対策(アローリスト+エスケープ)
- `src/AeroDriver.Core/Helpers/AuthenticodeHelper.cs`: EXE/MSIのAuthenticode署名検証必須化。
  ネイティブ`WinVerifyTrust`(wintrust.dll)をP/Invokeで呼び出して検証する(旧実装は
  `X509Certificate2.CreateFromSignedFile`+`X509Chain.Build`のみで、埋め込み証明書の
  チェーン検証はできてもPKCS#7署名が実際にファイルの現バイト列を対象にしているかや
  コード署名EKUの有無は確認できていなかった)。X509系APIは表示用メタデータ
  (Issuer/Subject/有効期間)抽出にのみ残している
- `src/AeroDriver.Core/Services/VulnerableDriverBlocklist.cs`: LOLDriversの無料SHA256
  リストで既知の脆弱ドライバー(BYOVD)をブロック。`InstallDriverUpdateWithResultAsync`
  /`InstallCustomDriverAsync`/`BackupService.RestoreDriverAsync` の全インストール/
  再インストール経路に適用済み。`PnpUtilDriverSource` は列挙専用でインストール経路を持たない
- `DriverService.InstallDriverUpdateAsync`: ダウンロードURLのHTTPS強制
- `src/AeroDriver.Core/Services/ResumableFileDownloader.cs`: ドライバー本体の取得は
  部分ファイルへの Range 再開、408/429/5xx・ネットワーク断・途中切断に対する間隔つき再試行
  (上限3回)、4 GiB サイズ上限を行う。Range を無視した 200 応答では部分ファイルへ継ぎ足さず
  最初から取り直す。`DriverService` 用 HttpClient には標準リトライを重ねていない
  (二重リトライで試行回数が掛け算になるのを避けるため)
- `src/AeroDriver.Core/Helpers/DownloadHashHelper.cs`: Windows Update 配布URLのファイル名に
  40/64桁の 16進ダイジェストが認められる場合、それを期待 SHA-1/SHA-256 として保持し、
  ダウンロード後・BYOVD照合前に実ファイルと照合する。不正形式/不一致は `HashMismatch` で
  フェイルクローズ。URLから期待値を取れない更新ではこのゲートは適用されない
- 全`Process.Start`呼び出しは`ArgumentList`使用(シェル経由のコマンドインジェクション不可)
- `src/AeroDriver.Core/Helpers/WdacHelper.cs`: WDAC/DeviceGuard強制モード検出

### エラー診断
- `src/AeroDriver.Core/Models/DriverInstallResult.cs`: インストール失敗理由を区別するenum
  (AdminRequired/NoDownloadUrl/InsecureDownloadUrl/DownloadFailed/HashMismatch/
   NotNewerThanInstalled/SignatureInvalid/KnownVulnerableDriver/InstallerFailed/Cancelled/
   SuccessRebootRequired/UnknownError)。
  各理由は `Install_*` リソースキーで全10言語に翻訳済み
- `DriverService.InstallDriverUpdateWithResultAsync`が本体、既存の`bool`版は薄いラッパー

### 多言語基盤
- `src/AeroDriver.Languages/Services/LanguageService.cs`: リソースベースの文字列取得+カルチャフォールバック
- CLIに接続済み(`AeroDriver.CLI.csproj`が`AeroDriver.Languages`を参照)
- 全10言語×86キーを翻訳済み(インストール失敗理由の `Install_*` 12キーと棚卸しの
  `Cli_Inventory*` 13キーを含む)。GUI から即時切替可能で、選択は永続化される

### パフォーマンス最適化
- `DriverService`: `ArrayPool<byte>`によるダウンロードバッファ再利用(LOHフラグメント防止)
- `[LoggerMessage]`ソースジェネレーターによるホットパスのログ最適化
- `SettingsService`: `JsonSerializerContext`ソースジェネレーション(リフレクション不要)

### ローカル永続ファイルの上限つき読み込み(2026-12-16)

`%LOCALAPPDATA%\AeroDriver` 配下の履歴・設定は「自アプリが書く小さなファイル」ではあるが、
ファイルの置き場所自体は利用者プロファイル配下であり、同じ利用者の別プロセスが内容を
差し込める。昇格して動かすドライバー管理ツールがこのファイルを無制限に読むと、
非昇格プロセスが用意した大きなファイルだけでメモリを圧迫できた。また履歴の
`DeviceName`/`DeviceId`/`HardwareId`/バージョン/入手元は WMI または更新元メタデータ由来で、
`InstallHistoryService` には項目長の検証がない。

実測した書き込み側の通常サイズは次のとおり(測定はシリアライザー実出力):
設定は既定190バイト、現在のUI/CLIから到達できる最大値の組み合わせで208バイト
(Linuxでの実測。`WriteIndented` の改行は `Environment.NewLine` に従うため、Windows の CRLF では
同じ組み合わせで216バイト)。履歴は代表的な1件446バイトで、5 MiB では約11,755件分。ただし履歴は切り詰め判定が
追記前であり、1件が異常に大きいと判定をすり抜けてファイルを上限以上にできた。

このため `Helpers/BoundedFileReader.cs` を追加し、読み込み中の累計バイト数でも上限を
適用する。設定は 64 KiB を超えるファイルを既定値へフォールバックし、上限内の
未知プロパティを持つ JSON は従来どおり読む。履歴は 8 MiB の読み込み上限で
**末尾(新しい側)**だけを復元し、先頭が行の途中ならその断片を捨てる。履歴の切り詰めも
全行読みをやめ、末尾 2.5 MiB に収まる完全な行だけを残す。回帰テストと
`tools/offline-verify` で、巨大ファイル/巨大な1行/上限内JSON/上限超過JSONを検証済み。

---

## 2. 存在しない機能(過去にREADME等で虚偽記載されていたもの)

以下はすべて修正済みだが、「かつてこう謳われていたが実装がなかった」記録として残す。
将来同じ機能を「復活」させる際に、ゼロから設計する必要があることの参考情報。

| 機能 | 旧README記載 | 実態 |
|------|--------------|------|
| GUI | スクリーンショット3枚を掲載 | `src/AeroDriver.UI`は`.csproj`のみでコード0行 |
| 多言語対応 | 「300以上の言語」 | ja-JP/en-USの2言語のみ翻訳済み |
| テーマ | 「30+テーマ」 | コードベースに一切存在しない |
| FontService | アーキテクチャ図に記載 | 存在しない |
| NotificationService | アーキテクチャ図に記載 | 存在しない |
| QRCoder依存 | 必須パッケージとして記載 | どの.csprojにも存在しない |
| CI | ビルドステータスバッジ | `.github/workflows/`が存在しなかった |
| MITライセンス | バッジ+本文で明言 | `LICENSE`ファイルが存在しなかった(今回追加) |
| BTC寄付セクション | 実在するBTCアドレスを掲載 | 「絶対お金をかけない」方針と矛盾していたため、ユーザー承認を得て削除済み |

---

## 3. 死んでいるAPI(宣言のみで未使用、読み書きゼロ)

`src/AeroDriver.Core/Models/DriverInfo.cs` の `DriverDetailInfo` クラス(および基底の`DriverInfo`)に
以下のプロパティが存在するが、**セッション中盤時点では代入も参照も一度も行われていなかった**:

- ~~`IsGraphicsDriver`~~ → **解消済み**。`DriverService.MapCimInstance`/`GetDriverDetailsAsync`で
  `DeviceClass == "DISPLAY"`から算出するよう実装し、CLIの`scan`出力で`[GPU]`タグとして表示するようにした
- ~~`Properties`~~ → **解消済み**。`GetDriverDetailsAsync`が`Win32_PnPSignedDriver`から
  取得する全`CimInstanceProperties`をそのまま格納するようにし、新設したCLIの
  `details --device-id <id>`コマンドで実際に表示するようにした
- ~~`DriverPath`/`DriverSize`/`InfContent`/`CertificateInfo`~~ → **解消済み**。
  `Win32_PnPSignedDriver.DriverName`が実体ファイル(.sys等)へのフルパスを返すことを利用し、
  `GetDriverDetailsAsync`内の`PopulateFileDerivedInfo`で
  `DriverPath`(そのパス)・`DriverSize`(`FileInfo.Length`)・
  `CertificateInfo`(新設した`AuthenticodeHelper.GetCertificateInfo`でAuthenticode署名の
  発行者/サブジェクト/有効期間/信頼チェーン検証結果を取得)・
  `InfContent`(同ディレクトリの`InfName`ファイルが実在すれば本文を5 MiB上限で読み取り、超過時は切り捨て注記付きの先頭部分を格納)を埋めるようにした。
  ファイルアクセス系の例外はベストエフォート項目の欠落として握りつぶし、詳細取得全体は失敗させない。

~~`src/AeroDriver.Languages/Resources/` 配下の8言語の`.resx`が空~~ → **解消済み**。
de-DE/es-ES/fr-FR/it-IT/ko-KR/pt-BR/ru-RU/zh-CN の8言語すべてに en-US と同じキーの
翻訳を追加し、`LanguageService.SupportedCultures`を10言語に復元した(現在は86キー)。
(補足: 空だった8ファイルはresheaderのアセンブリ名まで`...`と壊れていたため全面書き直した)

### セキュリティ系ヘルパーのテストカバレッジ状況

| ヘルパー | テスト | 備考 |
|---------|--------|------|
| `WqlSanitizer` | ✅ `WqlSanitizerTests.cs` | 純粋・静的なので完全にテスト可能 |
| `ElevationGuard` | ✅ `ElevationGuardTests.cs` | 非Windows側のバイパス経路のみ検証(Windows側は環境依存のため未検証) |
| `WdacHelper` | ✅ `WdacHelperTests.cs` | 非Windows環境での`WdacStatus.Disabled`フォールバックのみ検証。実際のCIポリシー読み取りはWindows実機でしか検証不可 |
| `AuthenticodeHelper` | 🟡 `AuthenticodeHelperTests.cs`(部分) | フェイルクローズ経路(ファイル不在/不正形式)のみ検証。「実際に有効な署名を持つ」正常系は実署名バイナリが必要でテスト環境に用意できないため未検証。検証本体を`WinVerifyTrust`(wintrust.dll、非Windowsでは`OperatingSystem.IsWindows()`チェックで即false)に置き換えたが、フェイルクローズ経路のテストは経路が変わっただけで結果は変わらないため既存テストのまま通る |
| `DownloadHashHelper` | ✅ `DownloadHashHelperTests.cs` | URLダイジェスト抽出・一致/不一致・不正形式のフェイルクローズを検証。実際の Windows Update URL が常にファイル内容のダイジェストを含むかは実機/実URLでのみ確認可能 |
| `ResumableFileDownloader` | 🟡 `ResumableFileDownloaderTests.cs` | スタブHTTPで Range 再開・200への安全な取り直し・再試行上限・サイズ上限を検証。実サーバー/WU配布CDNの挙動は未検証 |

---

## 4. 修正済みバグ一覧(宣言と実装の不一致が原因だったもの)

> 注: `WhqlDatabaseService`/`PciIdDatabase` に関する行は当時の記録。両者はその後
> 本番から呼ばれていないデッドコードとして削除されたため、現在このコードは存在しない。

| バグ | 該当ファイル | 内容 |
|------|------------|------|
| `SetDriverState`成功判定 | `DriverService.cs` | `InvokeMethod != null`のみ確認、実際の`ReturnValue`(成功/失敗コード)未検証 |
| `StatusInfo`常時0 | `DriverService.cs` | 誤ったWMIクラス(`Win32_PnPSignedDriver`)から`ConfigManagerErrorCode`取得を試みており、常にnull→常に不明のまま。`Win32_PnPEntity`への別クエリで修正 |
| キャンセル伝播不統一 | `DriverService.cs` | Rollback/Enable/Disable/InstallCustomDriver/QuerySourceAsync(更新元への並列問い合わせ)が`OperationCanceledException`を握りつぶし`false`や空配列を返していた。全`catch (Exception)`を横断的に洗い出し、Install/GetDriverDetailsと同じ再スローパターンに統一 |
| null注釈の虚偽 | `WhqlDatabaseService.cs` | `Task<DriverInfo>`(非null)と宣言しつつ4箇所でnull返却。インターフェースの`Task<DriverInfo?>`と不一致 |
| キャッシュ破損時のNRE | `WhqlDatabaseService.cs` | `JsonConvert.DeserializeObject`のnull戻り値を未チェックで`.CacheTime`にアクセス |
| 幽霊プロジェクト参照 | `AeroDriver.sln` | `AeroDriver.UI.Tests`がディスク上に存在せず、`dotnet build`が確実に失敗する状態だった |
| WQLインジェクション | `DriverService.cs` | 手動`Replace('\\'/'\'')`のみだったものをアローリスト検証(`WqlSanitizer`)に強化 |
| HttpClientソケット枯渇 | `WhqlDatabaseService.cs` | `new HttpClient()`直接生成→`IHttpClientFactory`経由に変更 |
| 署名検証の例外漏れ | `AuthenticodeHelper.cs` | `CryptographicException`のみ捕捉していたが、ファイル不在/権限不足/非Windows環境では`FileNotFoundException`/`IOException`/`PlatformNotSupportedException`等も投げられうる。フェイルクローズ(いずれもfalse)するよう捕捉範囲を拡大 |
| シェルインジェクション | `PnpUtilDriverSource.cs`, `DriverService.cs` | 文字列結合の引数→`ProcessStartInfo.ArgumentList`に変更 |
| コンパイル不能コード | `AeroDriver.Core/Program.cs`(削除済み) | `DriverInfo`/`Task`のusing不足で存在自体がビルドを壊していた重複ファイル |
| **パストラバーサル(2件)** | `BackupService.cs` | ①`GetDeviceDirectory`が`Path.GetInvalidFileNameChars()`(`.`を含まない)でのみサニタイズしており、`DeviceID=".."`が素通りしてバックアップルート外を指せた。CLIの`rollback --device-id ..`から到達可能。②`RestoreDriverAsync`の`backupVersion`も同種: `"backup_"`プレフィックスは先頭セグメントの単独`".."`は防ぐが、内部に埋め込まれた`"../"`(例: `"../../../../Windows/System32"`)は防げず、`deviceDir`の外を指せた。両方とも`Path.GetFullPath`で正規化しルート配下かを検証する多層防御を追加 |
| コンソール文字化け | `AeroDriver.CLI/Program.cs` | 10言語対応を追加したのに`Console.OutputEncoding`未設定のままで、Windows既定コードページでは中国語/韓国語/ロシア語等が文字化けしていた。起動時にUTF-8へ明示的に切り替え |
| nullable注釈の虚偽(2件目) | `IBackupService.cs`, `DriverUpdateEvents.cs` | `RestoreDriverAsync(..., string backupVersion = null)`と`UpdatesInstalledEventArgs.ErrorMessage`が非null宣言のままnullを扱っていた。`string?`に修正し、`InstalledDriver`にも欠けていたnullガードを追加 |
| **設定が反映されない** | `BackupService.cs` | `ISettingsService.MaxBackupGenerations`をユーザーが変更しても、`BackupService`はハードコードされた`DefaultMaxGenerations = 3`を常に使っており一切反映されなかった。`BackupService`に`ISettingsService`を注入し実際の設定値を参照するよう修正 |
| 誤ったWMIプロパティ名 | `DriverService.cs` | `GetDriverDetailsAsync`が`ClassGuid`ではなく存在しない`DeviceClassGUID`を読んでおり`ClassGuid`が常にnullだった |
| `SignatureInvalid`が到達不能 | `DriverService.cs` | `InstallFromFileAsync`が`bool`を返しており、Authenticode検証失敗は汎用の`InstallerFailed`に潰されていた。CLIに専用メッセージがあるのに一度も表示されない状態。`DriverInstallResult`を返すよう変更 |
| バージョン比較が辞書順 | `DriverService.CheckForUpdatesAsync`, `WhqlDatabaseService.FindDriverByHardwareIdAsync` | 同一HardwareIDの重複排除/カタログ検索の「最新」選定が`StringComparer.OrdinalIgnoreCase`(文字列辞書順)で行われており、`"10.2.0"`が`"9.5.1"`に負けるなど数値として誤った順序になっていた。`VersionHelper.Compare`使用に統一 |
| CimInstance未破棄 | `DriverService.cs`(複数箇所) | `CimSession.QueryInstances`が返す`CimInstance`が`using`されておらずネイティブMIハンドルがリークしていた(`WdacHelper.GetStatus`で先に修正した同種バグの横展開) |
| プロセス出力パイプデッドロック | `BackupService.cs`(`ExportDriverFilesAsync`, `ReinstallDriverFileAsync`) | 標準出力・標準エラーの両方をリダイレクトしながら片方しか読まずに`WaitForExitAsync`を待っており、出力がOSパイプバッファを超えると子プロセスがブロックしデッドロックしうる状態だった。両ストリームを並行読み取りしてから待機するよう修正 |
| pnputil出力の無制限読み込み(横展開) | `BackupService.cs`(`ExportDriverFilesAsync`, `ReinstallDriverFileAsync`) | 並行読みはされていたが`ReadToEndAsync`で上限がなく、異常な出力を出す相手(別バイナリへの差し替え等)でメモリを際限なく消費しえた。列挙系`PnpUtilDriverSource`(16Mi文字)の上限化の横展開として、単一パッケージ操作向けに stdout 1Mi文字/stderr 保持64Ki文字の上限を導入。読み取り実体は`PnpUtilDriverSource`の上限付きヘルパーを再利用し、stdout超過は`PnpUtilOutputTooLargeException`で失敗として表面化(部分出力を正常扱いしない)、stderr超過分は読み捨てて警告ログに残す。上限超過で読み取りが先に失敗した場合は子プロセスを止めてから例外を伝播(パイプ書き込みでブロックした子を待ち続けない)。上限内/境界/超過/stderr読み捨て/並行読み/キャンセル伝播の6ケースを単体テストで検証。なお`DriverService`のインストーラー実行経路3箇所(`InstallFromFileAsync`のpnputil/exe/msi、`InstallFromCabAsync`のexpand.exe/pnputil)は**出力リダイレクト自体を行っていない**ため、パイプ詰まりも無制限メモリ読み込みも構造的に発生しないことを棚卸しで確認済み(成否は終了コードのみで判定) |
| INFファイル名のパストラバーサル | `DriverService.PopulateFileDerivedInfo` | WMI由来の`InfName`をそのまま`Path.Combine`していたため`".."`を含む値でドライバーディレクトリ外のファイルを`InfContent`に読み込めた(不正な文字によるクラッシュ防止とは別問題)。`Path.GetFileName`でファイル名部分のみ抽出するよう修正 |
| INF本文の無制限読み込み | `DriverService.PopulateFileDerivedInfo` | INFファイルを`File.ReadAllText`で無制限に読んでおり、異常に肥大したINFが`InfContent`へ全量展開されて詳細取得だけでメモリを圧迫しえた。`ReadInfContentCapped`を切り出して5 MiBまで読む実装にし、超過時は日本語の切り捨て注記行を末尾に付ける。上限以下は従来どおり全文、存在しないファイルはnull。上限内/境界/超過/不在の4ケースを単体テストで検証 |
| ローカル履歴/設定の無制限読み込み | `InstallHistoryService.cs`, `SettingsService.cs` | インストール履歴は `File.ReadAllLinesAsync`、設定は `File.ReadAllText` で、利用者プロファイル配下のファイルを上限なくメモリへ展開していた。履歴はWMI/更新元由来の長さ未検証文字列を含み、自己書き込み経路でも1件の異常な巨大化を防げなかった。設定は自アプリの通常出力が約208バイトと小さいが、ファイル自体は外部から差し込めた。`BoundedFileReader` で設定64 KiB・履歴末尾8 MiBに制限し、履歴切り詰めも末尾2.5 MiBのbounded readに変更。巨大ファイル・巨大な1行・上限内/超過の設定を回帰テスト化 |
| 簡易署名検証 | `AuthenticodeHelper.cs` | `X509Certificate2.CreateFromSignedFile`+`X509Chain.Build`だけでは、ファイルの証明書テーブルから証明書を抜き出してチェーン検証するだけで、PKCS#7署名が実際に現在のファイルバイト列を対象にしているかを確認できていなかった。ネイティブ`WinVerifyTrust`(wintrust.dll)による本来のAuthenticode検証に置き換え |
| ログの引数取り違え | `LanguageService.cs` | 非対応カルチャからのフォールバック時、`_currentCulture`をen-USに再代入した*後*に`_currentCulture.Name`をログに使っており、「非対応だったカルチャ」欄が常に`en-US`と表示され診断不能になっていた |

---

### Authenticode 検証を適用する経路(と、適用しない理由)

`AuthenticodeHelper.VerifyTrustStatus` によるフェイルクローズ検証は **`.exe` / `.msi` のみ**に
適用する。`.inf` / `.cab` には**意図的に適用していない**:

ドライバーパッケージの署名は `.inf` 本体ではなく同梱の `.cat`(カタログ)に載っており、
ファイル単体に対する `WinVerifyTrust` では検証できない(カタログ検証には
`WINTRUST_CATALOG_INFO` とドライバー用のアクション GUID が必要)。
「統一」のためにここへ同じ検査を足すと、**正当な INF パッケージを全て `SignatureInvalid` で
弾く**ことになる。CLAUDE.md 規則7が言う「一方に合わせて統一しない」の実例。

この経路の署名強制は Windows 自身が担う: 64bit の Windows 10/11 ではカーネルモードコード
署名の強制により、`pnputil` は未署名ドライバーのドライバーストア追加を拒否する。
加えて WHQL 状態を UI に提示し、BYOVD 照合は CAB 展開後の中身に対して行っている。

### `AeroDriver.Languages` がコンパイルできない状態だった(2026-08-25 修正)

`LanguageService.cs` の `using AeroDriver.Languages.Resources;` が、**コード上に存在しない
名前空間**を参照していた。SDK スタイルのプロジェクトでは `.resx` から強く型付けされた
リソースクラスは自動生成されないため、この名前空間はどこにも無い。結果 CS0234 で
コンパイル不能。しかも `ResourceManager` はベース名を**文字列**で受けるので、
この `using` は最初から未使用だった。

10言語対応の中核プロジェクトが**ビルドできない**状態で、`dotnet build AeroDriver.sln` は
Windows でもここで落ちていた(`.sln` の破損と WMI パッケージ参照の欠落に続く3件目の
「Windows と無関係にビルドを殺していた欠陥」)。

`tools/lang-run` を作って初めて発覚した。`AeroDriver.Languages` は Core を
`ProjectReference` しており Core の NuGet が restore できないため、プロジェクトとしては
この環境でビルドできない。resx と `LanguageService.cs` だけを同条件で切り出すことで
実際に動かせるようになった。

### 配布(publish)に関する制約

10言語対応は publish の設定ひとつで無言のうちに壊れる。以下は**変更してはいけない**:

- `InvariantGlobalization` は `false`(true にすると ICU が落ち `CultureInfo("ja-JP")` 等が解決不能)
- `SatelliteResourceLanguages` は**指定しない**(絞るとサテライトが落ちて全ラベルが `[キー名]` になる)
- `Strings.resx`(中立リソース、en-US の内容)を消さない。サテライトが落ちても
  英語で動くための保険。以前は全10言語が culture 付きで中立リソースが存在せず、
  `GetString()` の `"[キー名]"` フォールバックのせいで**例外も出さずに UI が全滅する**状態だった

`tools/check-packages.py` が上記3点を機械検証する。

### verify-windows.ps1 の検証状況

`tools/verify-windows.ps1` は長らく**構文検査すらされていなかった**(この環境に pwsh が
無いと判断していたため)。しかし **PowerShell の公式配布経路は GitHub Releases** であり、
GitHub は到達可能だった:

```
https://github.com/PowerShell/PowerShell/releases/download/v7.4.6/powershell-7.4.6-linux-x64.tar.gz
```

同リリースの `hashes.sha256` と SHA256 が一致することを確認したうえで導入し、公式パーサー
(`System.Management.Automation.Language.Parser::ParseFile`)で構文検査、さらに Linux 上で
実行して挙動を確認した。その結果**実際の欠陥が3件**見つかった:

1. Windows でないとき中断せず restore/build まで進み、本当の原因(Windows で動かしていない)が
   55行のノイズに埋もれていた → 即座に中断して終了
2. restore 失敗後も build/test を実行して同じ原因の失敗を積み上げていた
   → 前段が失敗したら SKIP する
3. `Check` の戻り値が出力ストリームに漏れて `True`/`False` が混ざっていた
   → `$null =` で受ける

`tools/verify-all.sh` に構文検査とガード動作の確認を組み込み済み(pwsh が無い環境では
スキップし、その旨を表示する)。構文エラーの注入・ガードの除去の両方で検出できることを
確認している。

**それでも Windows 側の経路(restore/build/test/スモーク)は未実行**である点は変わらない。

### DI コンテナの検証状況

`ServiceCollectionExtensions.ConfigureServices()` は**一度も実行されていなかった**
(`ServiceCollectionExtensionsTests.cs` は xunit のためこの環境では走らない)。
DI の解決失敗と captive dependency は型検査では絶対に見つからず、実行時に
`InvalidOperationException` で落ちる種類の欠陥。

`tools/di-run` で `ValidateOnBuild` + `ValidateScopes` 付きにコンテナを構築し、
主要サービスの解決とライフタイムを実行検証している(16アサーション(記録時点の値。現在の件数は tools/verify-all.sh の出力を参照))。結果は健全で、
captive dependency は存在しなかった。登録を1つ消す / `ISettingsService` を Scoped に変える
の両方で失敗を検出できることを確認済み。

対象外: 実 WMI、実 HTTP、レジリエンスポリシー(`AddStandardResilienceHandler` は
no-op スタブ)、`App.xaml.cs` の UI 層 DI。

### リソースの書式方針(2026-08-26 確立)

**リソースの値にプレースホルダーを持たせない。** `ResourceManager.GetString(key)` は
書式化しないため、値に `{0}` があって引数なしで呼ぶと**リテラルのまま画面に出る**。
実際に `Status_Error` と `Driver_Status_UpdateAvailable` の2キーがこの状態で、
13箇所の呼び出しにより全10言語で `エラーが発生しました: {0}: ...` のような表示になっていた
(GUI のタブ見出しは常時「更新があります: {0}」)。

原因は方針の混在: `Install_*` 系は「理由だけを述べる短い句」として設計されていたが、
この2キーだけ旧設計のまま残り、呼び出し側だけが新方針(自前連結)に移行していた。

現在は全16箇所が `$"{GetString(key)}: {value}"` の単一形式で、
`tools/check-resources.py` が値のプレースホルダーと引数付き呼び出しの両方を禁止する。

### キャンセル経路の検証状況(2026-08-26)

`MainViewModel.RunAsync` の `catch (OperationCanceledException)` 分岐 — つまり
「実行中の操作を Cancel ボタンで実際に中断する」経路は、これまで一度も実行されて
いなかった(ui-run は CanExecute の遷移とダイアログキャンセルのみ検証していた)。

`tools/ui-run` の `MockDriverService.ScanGate`(TaskCompletionSource)でスキャンを
実行中のまま止め、`CancelCommand` で実際に中断する8アサーションを追加。
中断後の `IsBusy` 復帰・結果の非反映・ステータスのリソースキー経由・再実行可能性まで
全て通った(ロジック自体は正しく、メッセージの日本語直書きのみが欠陥だった)。

### テストコードの検証状況

`tests/AeroDriver.Core.Tests`(2,186行)は xunit が restore できないため**一度も
コンパイルされていなかった**。`tools/tests-typecheck` で最小スタブに対して実コンパイルし、
**Core の現在の API と整合していることを確認済み**(このセッションで複数の API を
削除しているため、取り残しがあれば Windows 実機で初めて発覚する状態だった)。
`VersionHelper.Compare` を改名すると14件のエラーとして検出されることを確認している。

ただし**テストの実行は依然として未検証**。表明は中身を評価しないスタブなので、
「テストが通るか」は `dotnet test`(= `tools/verify-windows.ps1`)でしか分からない。

### BYOVD照合が届く範囲(既知の限界)

照合は以下で行う: ダウンロード直後の実体ファイル、カスタムインストールの指定ファイル、
**CAB を展開した後の全ファイル**、バックアップ復元時のバックアップディレクトリ配下全ファイル。

`.cab` は当初コンテナ自体のハッシュしか見ておらず、LOLDrivers が公開しているのは
ドライバーバイナリ(`.sys`)の SHA256 であってコンテナのハッシュではないため、
**CAB で包むだけで照合をすり抜けられる状態だった**(2026-08-25 修正)。

**依然として届かない範囲**: `.exe` / `.msi` インストーラーが内部に持つドライバー。
これらは実行しないと中身が分からず、静的に展開する汎用手段が無い。この経路では
インストーラー自体の Authenticode 検証と、Windows 自身の PnP 署名強制が防御層になる。
`.cab` と違い「展開すれば見える」わけではないので、ここは意図的な限界として残す。

---

## 5. 未解決事項(人間の判断待ち)

### CIワークフロー未反映
`.github/workflows/build.yml`を作成したが、GitHub Appトークンには
`workflows`権限がなくpushできない。**2026-08-24 に本セッションのトークンでも実地検証済み**:
使い捨てブランチへの Contents API 経由の書き込みが
`403 Resource not accessible by integration` で拒否された。
**2026-08-25 に3つ目の独立した経路(素の `git push`)でも検証済み** —
MCP 経由の API だけでなく git そのものでも拒否され、今度は 403 ではなく明示的な理由が返った:

```
! [remote rejected] refusing to allow a GitHub App to create or update
  workflow `.github/workflows/probe.yml` without `workflows` permission
```

`.github/` 配下でもワークフロー**以外**のファイル(`dependabot.yml` 等)は書き込める。
制限はワークフローファイルに限定されている(検証に使った
`claude/ci-permission-probe` ブランチは main と同一コミットを指すだけの空きがら。
ブランチ削除も git プロキシに遮断されるため残っているが無害)。
(複数セッションで再確認済み。過去に一度は
コミットされたがpush時にリジェクトされ、README のBuild Statusバッジだけが
ワークフロー不在のまま残り続けて「常にno status」で表示される状態になっていたため、
バッジ自体をREADMEから削除して整合を取った)。以下の内容を手動で追加する必要がある:

```yaml
name: Build

on:
  push:
    branches: [main]
  pull_request:
    branches: [main]

jobs:
  build:
    # AeroDriver.UI targets net8.0-windows (WPF) and AeroDriver.Core uses
    # Windows-only APIs (CimSession, pnputil, WDAC) — windows-latest is
    # required for the whole solution to build and test correctly.
    runs-on: windows-latest

    steps:
      - uses: actions/checkout@v4

      - name: Setup .NET 8
        uses: actions/setup-dotnet@v4
        with:
          dotnet-version: '8.0.x'

      - name: Restore
        run: dotnet restore AeroDriver.sln

      - name: Build
        run: dotnet build AeroDriver.sln --no-restore --configuration Release

      - name: Test
        run: dotnet test tests/AeroDriver.Core.Tests/AeroDriver.Core.Tests.csproj --no-build --configuration Release
```

### AeroDriver.UI の扱い → **実装済み**
空だったWPFプロジェクトに基本GUIを実装した:
- `App.xaml.cs`: CLIと同じ`ServiceCollectionExtensions.ConfigureServices()`でコアサービスを構成し、
  UI層で`ILanguageService`/`MainViewModel`/`MainWindow`を追加登録。未処理UI例外は
  `DispatcherUnhandledException`で捕捉してユーザー提示+ログ記録
- `ViewModels/MainViewModel.cs`: CommunityToolkit.Mvvmの`[ObservableProperty]`/`[RelayCommand]`使用。
  scan/更新確認/選択更新のインストール/ロールバック/キャンセルを実装。`IDriverService`はScoped登録の
  ため操作ごとに`IServiceScopeFactory`でスコープを生成。長時間処理は`CancellationToken`でキャンセル可能、
  実行中は`IsBusy`でコマンド無効化、進捗は`IProgress<DriverScanProgress>`でUIスレッドに反映
- `MainWindow.xaml`: インストール済み/更新候補の2タブ(DataGrid)+ツールバー+進捗付きステータスバー。
  ボタンラベルは`ILanguageService`のローカライズ済みキー(`Button_Scan`等、GUI用に元々用意されていた)から取得
- `.csproj`: `OutputType=WinExe`を追加し、`AeroDriver.Languages`への参照を追加

追加実装済み(GUI第2弾):
- カスタムドライバーインストール: ツールバーのボタン→`IFileDialogService`(WPF実装)で
  ファイル選択(.inf/.exe/.msi/.cab)→既存の`InstallCustomDriverAsync`を呼び出し
- ドライバー詳細ペイン: インストール済み一覧をダブルクリック→`GetDriverDetailsAsync`で
  右ペインに詳細(製造元/クラス/状態/パス/サイズ/Authenticode署名)を表示。
  null→Visibility変換の小コンバーター2つ(`Converters/NullToVisibilityConverters.cs`)を使用
- 言語切替: カルチャ選択ComboBox(`SupportedCultures`/NativeName)→`SetCulture`呼び出し+
  全ローカライズラベルの`PropertyChanged`再発火でUIを即時再ラベル

- テーマ切替(ライト/ダーク): `IThemeService`/`ThemeService`が`Application.Resources.MergedDictionaries`の
  テーマ辞書(`Themes/Light.xaml`・`Themes/Dark.xaml`、同一キーのブラシ群)を実行時に差し替え、
  `MainWindow`は`DynamicResource`でブラシを参照するため即座に再テーマされる。ツールバーの
  テーマ選択ComboBox→`SelectedTheme`→`ThemeService.Apply`
- 一括インストール: 「すべて更新」ボタン(`InstallAllUpdatesCommand`)が`AvailableUpdates`
  (`DriverInstallOrder`で並んだ推奨順)を逐次インストール。進捗を`n/total`で表示、成功項目は
  一覧から除去、キャンセル対応。新リソースキー`Button_UpdateAll`を全10言語に追加。
  CLI側は`update --install-all`で同等機能を提供

未対応(将来拡張): 特になし(ロードマップのGUI項目は全て実装)。

**検証状況(2026-08-24 更新)**: net8.0-windows かつ NuGet 遮断のため `AeroDriver.UI` 自体は
この環境でビルドできないが、手書きC#は2段階で検証済み:
- `tools/ui-typecheck`: `MainViewModel` / `App.xaml.cs` / `MainWindow.xaml.cs` を
  WPF・CommunityToolkit の最小スタブに対して**実コンパイル**(型検査)
- `tools/ui-run`: `MainViewModel` を**実際に実行**。ジェネレーター再現側のコマンドを
  実 private ハンドラーと実 CanExecute 述語へ配線し、手書きモックと本物の
  `Microsoft.Extensions.DependencyInjection` で走らせる。**73アサーション(記録時点の値。現在の件数は tools/verify-all.sh の出力を参照)全通過**。
  これにより「一括インストールが `AdminRequired` で1件目中断し2件目を呼ばない」など、
  従来一度も実行されていなかったロジックが実測で確認された
- `tools/verify-all.sh`: 上記に加え XAML の `{Binding ...}` 名と ViewModel/Models の
  メンバー名の一致を機械チェック

**2026-08-25 追加**: GUI に日本語が20箇所直書きされていた問題(列ヘッダー・キャンセル
ボタン・詳細ペインのラベル全部)を解消し、リソースキー15個を全10言語に追加。DataGrid の
列ヘッダーはビジュアルツリー外で DataContext を継承しないため、`Helpers/BindingProxy.cs`
(Freezable を `Window.Resources` に置く定番手法)を経由して束縛している。
あわせて設定トグル4つ(復元ポイント/バックアップ/ベータ/起動時確認)をツールバーに追加。
設定は Core が以前から尊重していたが GUI/CLI のどちらからも変更できなかった
(CLI 側は `config --set key=value` を新設)。

**依然として未検証**: XAML のコンパイル、ソースジェネレーターの実出力、実WMI/実pnputil。
Windows実機での `dotnet build AeroDriver.sln && dotnet test` は引き続き必要
(**`tools/verify-windows.ps1` を実行すれば一括で回せる**)。

### `dotnet build AeroDriver.sln` が Windows でも即死する状態だった(2026-08-25 修正)

P0 の「Windows実機でビルド」を実際に走らせて境界を測ったところ、**NuGet 以前の問題**が見つかった:

- `AeroDriver.sln` の `NestedProjects` で**全プロジェクトが自分自身を親**として登録されていた。
  親チェーンを辿る MSBuild の `GetUniqueProjectName()` が無限再帰し、
  **スタックオーバーフローでプロセスごと落ちる**。コンパイル以前の段階で死ぬため、
  Windows 実機に持って行っても同じ結果になっていた
- プロジェクト GUID 2件が16進として不正(`...-DEFG-...` / `...-EFGH-...`)

同じ探索で **`AeroDriver.Core` の WMI パッケージ参照の欠落**も見つかった:
`CimSession` を使っているのに `Microsoft.Management.Infrastructure` の `PackageReference` が
無く(BCL ではなく NuGet パッケージ)、`DriverService` / `WdacHelper` が CS0246 で
コンパイルできない状態だった。レガシー `System.Management` から移行した際に旧パッケージを
外して新パッケージを足し忘れており、csproj のコメントは「移行済み」と書いてあった。
未使用パッケージ2件(`Microsoft.Extensions.Localization` / `Microsoft.Xaml.Behaviors.Wpf`)も削除。
`tools/check-packages.py` が過不足を機械検証する。

修正後、`dotnet build AeroDriver.sln` は解析を通過し、**残る失敗は `NU1301`(NuGet への
接続がプロキシに 403 される)のみ**になった。つまりこの環境の限界は「NuGet 到達性」だけで、
ソリューション構造の問題はもう無い。`tools/check-sln.py` が再発を検出する。

---

## 6. 設計上の制約(変更してはいけないこと)

- **絶対に課金要素を追加しない**: 有料API、有料SaaS依存、テレメトリ送信は禁止。全データソース・
  ツールはWindows標準またはOSS/無料でなければならない
- **Windows標準API優先**: `CimSession`(WMI)、`pnputil.exe`、Windows Update Agent COM — 
  サードパーティ商用ライブラリより優先する
- **`OperationCanceledException`は再スローする**: `catch (Exception)`で握りつぶさず、
  呼び出し元に伝播させる(セクション4のバグ参照)
- **`ConfigureAwait(false)`をライブラリコード全体で使用**
- **`ArgumentList`を使う**: プロセス起動時に文字列結合で引数を組み立てない(シェルインジェクション対策)
- **宣言と実装を一致させる**: nullable注釈、XMLドキュメントコメント、README等の対外的な
  宣言は、実装が実際にその通り動くことを検証してから書く。これがこのセッションで最も
  繰り返し破られていたルールであり、最優先で守ること

---

## 7. 外部環境の事実(2026-07時点のWeb調査で確認)

依存関係の更新やAPI移行を検討する前に必ずここを読むこと。
「新しいAPIに移行すべき」という直感が誤りであるケースが複数ある。

- **System.CommandLine は 2.0.0-beta4 に固定**: beta5 は `SetHandler`→`SetAction` 等の
  破壊的変更を含み、GA(安定版)にも未達。GA後に別作業として移行する。
  (https://github.com/dotnet/command-line-api/releases)
- **`SYSLIB0057` の pragma 抑制は公式推奨パターン**: 後継の `X509CertificateLoader` は
  Authenticode 署名からの証明書抽出に**対応していない**ため、
  `X509Certificate2.CreateFromSignedFile` の継続利用が Microsoft の案内どおり。
  pragma を「負債」と見なして移行してはいけない。
  (https://learn.microsoft.com/dotnet/fundamentals/syslib-diagnostics/syslib0057)
- **`Win32_PnPSignedDriver` はレガシーだが非推奨化されていない**: 現行の `CimSession`
  経由での利用に問題なし。将来移行するなら CfgMgr32 API + DEVPKEY だが、現に動作して
  おり移行の理由がない。
- **WUA COM API は継続サポート**: Windows Update Catalog の無料公式 REST API は存在
  しないため、現行の WUA COM + Catalog スクレイピングの組み合わせが正しいアプローチ。
- **2026年4月: クロス署名ドライバーの信頼廃止**(Windows 11 24H2/25H2/26H1, Server 2025):
  WHCP署名または明示的許可リストのみがロード可能になる。`InstallDriverUpdateWithResultAsync`
  はWHQL非認定ドライバーに対しこの旨を警告ログで通知する。
  (https://techcommunity.microsoft.com/blog/windows-itpro-blog/)
- **CVE-2025-59033 / BYOVD対策**: Microsoft の脆弱ドライバーブロックリストは HVCI 有効時
  しか強制されず更新も遅い。このため `VulnerableDriverBlocklist`(LOLDrivers の無料JSON、
  https://www.loldrivers.io/api/drivers.json)によるインストーラー側の SHA256 照合層を追加済み。
  照合はフェイルオープン(リスト取得不可時は警告ログを出してスキップ)であり、
  Authenticode 検証(フェイルクローズ)の代替ではなく追加層である点に注意。
