# AeroDriver ドライバ棚卸し・取得経路ハードニング報告（2026-12-15）

対象: 夜間知見巡回 2026-12-15 の C11、知見1（PnPUtil 構造化出力＋基準差分）と知見2（再開＋間隔つき再試行＋ハッシュ照合＋最低版ガード）。作業ツリーは `~/workspace/tmp-work/aerodriver-inventory-work`、基準は `origin/main` bd74993。ブランチは `patrol/aerodriver-inventory-acquire-hardening`。未使用ドライバーの削除は指示どおり対象外。

## 物差し各点の判定

### 1-a. 棚卸しは PnPUtil の構造化出力だけを機械処理し、既定/テキスト出力を解析しない

**判定: 満たす（今回修正）**

修正前は `/format xml` を優先しつつ、XML が使えない場合に `/enum-drivers` のテキスト出力を行順ヒューリスティックで解析していた。これは Microsoft が「変わり得て、システム言語でローカライズされる」と明記する出力を機械処理する形だった。

証拠:

- 現在の実行経路は `pnputil /enum-drivers /format xml` だけを使う: `src/AeroDriver.Core/Services/PnpUtilDriverSource.cs:83-93`。
- XML が返らない場合はテキストへフォールバックせず、棚卸し不能として明示的に失敗する: `src/AeroDriver.Core/Services/PnpUtilDriverSource.cs:95-99`。pnputil の終了コードが非ゼロのときは stdout を部分列挙として採用せず空に倒し、同じ明示失敗へ進む: `src/AeroDriver.Core/Services/PnpUtilDriverSource.cs:147-157`。
- パーサー入口でも XML として解釈できない入力を受け付けない: `src/AeroDriver.Core/Services/PnpUtilDriverSource.cs:274-278`。
- XML は DTD 禁止の `XmlReader` 経由で `<pnputil>/<driver>` だけを読む: `src/AeroDriver.Core/Services/PnpUtilDriverSource.cs:281-349`。
- 英語テキスト・日本語テキスト・旧テキストレイアウト・空白を含むテキストを採用しない回帰テストがある: `tests/AeroDriver.Core.Tests/Services/PnpUtilParserTests.cs`。
- `tools/offline-verify` でも、英語/日本語/空白ありテキストの拒否、XML 2件の抽出、分離された version/date、DTD 拒否を実行検証した。

制限: `/format xml` は Windows 11 側の新しい pnputil で利用できる形であり、Windows 10 の pnputil が拒否する環境では棚卸しは「0件」ではなく明示失敗になる。実機での pnputil 出力は未検証（後述）。

### 1-b. 基準スナップショットとの差分で見る形になり、差分に無いものを「無い証拠」にしない

**判定: 満たす（今回実装）**

証拠:

- `DriverInventorySnapshot` / `DriverInventoryEntry` / `DriverInventoryDiff` を追加し、公開 INF 名を大文字小文字非依存のキーとして正規化する: `src/AeroDriver.Core/Models/DriverInventory.cs:1-88`。
- 差分モデル自身の XML コメントに「差分に無いことはパッケージが存在しない証拠ではなく、基準取得時から変化が観測されなかったことだけを意味する」と明記した: `src/AeroDriver.Core/Models/DriverInventory.cs:76-86`。
- 差分計算は追加・削除・変更の3種類だけを決定的に返す: `src/AeroDriver.Core/Helpers/DriverInventoryComparer.cs:12-70`。
- 取得・保存・読込は `DriverInventoryService` にある。基準 JSON は一意な一時ファイルへ書き終えてから置換し、中断時に空/前半だけの基準を残さない: `src/AeroDriver.Core/Services/DriverInventoryService.cs:26-34`、`src/AeroDriver.Core/Services/DriverInventoryService.cs:45-67`。
- CLI `inventory [--baseline <path>] [--update-baseline]` を追加し、初回は基準作成、既存基準があれば差分表示、指定時だけ基準更新を行う: `src/AeroDriver.CLI/Program.cs:259-327`。
- CLI は初回・差分あり・差分なしのいずれでも「差分に無いものは無い証拠ではない」旨の注意文を表示する: `src/AeroDriver.CLI/Program.cs:276-311`。
- 13個の `Cli_Inventory*` リソースキーと2個の新しい `Install_*` キーを10言語すべてに追加した。`tools/verify-all.sh` のパリティ検査は 86キー×10言語で合格。

### 2-1. 取得経路に途中再開がある

**判定: 満たす（今回実装。範囲は同一取得処理内の再試行）**

証拠:

- `ResumableFileDownloader` は既存部分ファイル長を `offset` として読み、次回要求に `Range: bytes=<offset>-` を付ける: `src/AeroDriver.Core/Services/ResumableFileDownloader.cs:37-49`。
- `206 PartialContent` では応答開始位置が期待 offset と一致する場合だけ append する: `src/AeroDriver.Core/Services/ResumableFileDownloader.cs:62-73`。
- サーバーが Range を無視して `200 OK` を返した場合は部分ファイルへ継ぎ足さず、最初から取り直す: `src/AeroDriver.Core/Services/ResumableFileDownloader.cs:74-80`。
- 応答が Content-Length より短く終わった場合は実際に残ったファイル長を次の再開位置にする: `src/AeroDriver.Core/Services/ResumableFileDownloader.cs:121-128`。
- インストール経路はこの downloader を使う: `src/AeroDriver.Core/Services/DriverService.cs:449-466`。
- スタブ HTTP テストで、切断後に `bytes=10-` で再開すること、Range を無視した 200 で破壊せず取り直すことを検証した: `tests/AeroDriver.Core.Tests/Helpers/ResumableFileDownloaderTests.cs`。

範囲: 部分ファイルは呼び出しごとのランダムな一時パスを使い、同一取得処理内の上限つき再試行で再開する。最終失敗後は従来のクリーンアップで消えるため、プロセス/日をまたぐ再開はない。これは「途中再開」を満たす最小実装であり、永続キャッシュ再開ではない。

### 2-2. 間隔つき再試行（回数上限つき）がある

**判定: 満たす（今回実装）**

証拠:

- 上限は3回: `src/AeroDriver.Core/Services/ResumableFileDownloader.cs:20`、`src/AeroDriver.Core/Services/ResumableFileDownloader.cs:42`。
- 一時的な HTTP 状態（408/429/5xx）、`HttpRequestException`、`IOException`、呼び出し側キャンセルではないタイムアウト系 `OperationCanceledException` を再試行対象にする: `src/AeroDriver.Core/Services/ResumableFileDownloader.cs:54-58`、`src/AeroDriver.Core/Services/ResumableFileDownloader.cs:141-155`。
- 再試行間隔は初回2秒を基準に試行数で線形に伸ばし、`Task.Delay` で待つ: `src/AeroDriver.Core/Services/ResumableFileDownloader.cs:157-161`。
- `DriverService` 用 HttpClient から標準リトライを外し、アプリケーション再試行と乗算しないようにした。ブロックリスト取得側の標準リトライは残している: `src/AeroDriver.Core/Helpers/ServiceCollectionExtensions.cs:16-33`。
- 404 は再試行しないこと、ネットワーク例外は3回で止まること、HttpClient タイムアウト相当の `TaskCanceledException` は呼び出し側キャンセルと区別して再試行することをテストした: `tests/AeroDriver.Core.Tests/Helpers/ResumableFileDownloaderTests.cs`。

### 2-3. ハッシュ照合に失敗したら配布・適用へ進まない

**判定: 満たす（期待ハッシュを持つ更新について。今回実装）**

証拠:

- `DriverInfo` に `ExpectedSha256` / `ExpectedSha1` を追加した: `src/AeroDriver.Core/Models/DriverInfo.cs`。
- WUA は専用ハッシュプロパティを公開しないため、Windows Update 配布 URL のファイル名末尾にある `_<40/64桁hex>` を認識して期待ハッシュに写す: `src/AeroDriver.Core/Services/WindowsUpdateAgentSource.cs:237-260`、`src/AeroDriver.Core/Helpers/DownloadHashHelper.cs:19-52`。
- 期待値の形式が不正でも true にせず false に倒す。実ファイルを SHA-256/SHA-1 で読み、不一致なら false: `src/AeroDriver.Core/Helpers/DownloadHashHelper.cs:65-100`。
- 照合は TOCTOU 用の `FileShare.Read` ロック取得後、BYOVD 照合やインストール実行より前に行う。失敗時はイベントを出して `DriverInstallResult.HashMismatch` で終了する: `src/AeroDriver.Core/Services/DriverService.cs:473-487`。
- `HashMismatch` を enum・CLI/GUI のリソースキーへ接続した: `src/AeroDriver.Core/Models/DriverInstallResult.cs:29-33`、`src/AeroDriver.CLI/Program.cs:562-575`、`src/AeroDriver.UI/ViewModels/MainViewModel.cs:480-493`。
- 実際の `DriverService` 経路で、不一致ならインストールへ進まず `HashMismatch` が返ることをテストした: `tests/AeroDriver.Core.Tests/Services/DriverServiceTests.cs`。
- 期待ハッシュが無い場合だけゲート非適用とするテスト、不正形式を失敗にするテスト、SHA-1/SHA-256 URL 抽出テストがある: `tests/AeroDriver.Core.Tests/Helpers/DownloadHashHelperTests.cs`。

制限: URL から期待値を取れない更新では照合できず、このゲートは適用されない。「照合した結果の不一致を警告だけで通す」形ではないが、全更新に強制ハッシュがあるわけではない。

### 2-4. 適用前に「現在の版より古くないか」の最低版ガードがある

**判定: 満たす（比較可能な更新について。今回実装）**

証拠:

- 候補一覧作成時点では既に `VersionHelper.IsNewer` で filtering されていたが、今回はダウンロード後・インストール実行前に再確認を入れた: `src/AeroDriver.Core/Services/DriverService.cs:498-509`。
- 直前確認は TTL キャッシュを信用せず、WMI を再スキャンした現在値で判定する: `src/AeroDriver.Core/Services/DriverService.cs:563-572`。
- 同一 HardwareID の現在版と候補版を `VersionHelper.Compare` で数値比較し、候補が古い/同じなら true として拒否する: `src/AeroDriver.Core/Services/DriverService.cs:575-593`。
- 拒否結果は `DriverInstallResult.NotNewerThanInstalled` となり、CLI/GUI 両方で翻訳済みの理由が出る: `src/AeroDriver.Core/Models/DriverInstallResult.cs:32-33`、`src/AeroDriver.CLI/Program.cs:568-569`、`src/AeroDriver.UI/ViewModels/MainViewModel.cs:486-487`。
- 古い・同じ・新しい・重複 HardwareID・不一致 HardwareID・候補版欠落の6系統をテストした: `tests/AeroDriver.Core.Tests/Services/DriverServiceMinimumVersionGuardTests.cs`。

制限: HardwareID または候補版が欠けている場合、および現在値が見つからない場合は判定不能として従来どおり進める。通常の更新候補は一覧作成時点で HardwareID 一致を要求するが、WMI/WUA 実機差による未一致は未検証。

### 3. ハッシュ不一致を警告だけで通過させる形は P-13 として扱う

**判定: 満たす（P-13 なし。今回実装）**

証拠は 2-3 と同じ。不一致・不正形式のどちらも `HashMismatch` で return し、インストール実行・復元ポイント作成・配布後処理へ進まない: `src/AeroDriver.Core/Services/DriverService.cs:475-487`。GUI/CLI でも unknown error に潰れず、専用理由が表示される。

## 変更内容

- PnPUtil 列挙を XML 構造化出力専用にし、英語/日本語/旧形式テキスト解析フォールバックを廃止。
- ドライバーパッケージ棚卸しのモデル・差分計算・永続化サービス・CLI `inventory` を追加。基準 JSON は atomic replace で保存。
- ドライバー本体ダウンロードを `ResumableFileDownloader` に置き換え、Range 再開・上限3回の間隔つき再試行・4 GiB 上限を実装。
- `DriverService` 用 HttpClient の標準リトライを外し、再試行乗算を防止。`VulnerableDriverBlocklist` 側は変更していない。
- URL 抽出 SHA-1/SHA-256 の期待ハッシュ保持と、ダウンロード後のフェイルクローズ照合を追加。
- 適用直前最低版ガードを追加し、同じ/古い候補を `NotNewerThanInstalled` で拒否。
- `HashMismatch` / `NotNewerThanInstalled` を enum・CLI・GUI・10言語リソースへ接続。
- `tools/offline-verify` / `tools/cli-typecheck` / `tools/ui-run` を新しい純粋ロジックと結果キーに追従。
- `docs/FEATURE_AUDIT.md` を実装済みの事実に更新。`docs/IMPROVEMENT_BACKLOG.md` の完了済み項目化は行っていない（今回の4点は既存 backlog の個別項目としては列っていなかったため）。

## テスト結果

`./tools/verify-all.sh` を実行し、最終結果は **すべて成功（終了コード0）**。

内訳（同スクリプト出力）:

- `tools/offline-verify`: **179 passed, 0 failed**
- `tools/ui-run`: **127 passed, 0 failed**
- `tools/lang-run`: **24 passed, 0 failed**
- `tools/di-run`: **16 passed, 0 failed**
- `tools/tests-run`: **254 passed, 0 failed, 0 skipped（25クラス）**
- `tools/cli-run`: **36 passed, 0 failed**
- `tools/core-typecheck`: Build succeeded
- `tools/ui-typecheck`: Build succeeded
- `tools/cli-typecheck`: Build succeeded
- `tools/tests-typecheck`: Build succeeded
- XAML 束縛、ジェネレーター再現同期、sln/package 健全性、XML 妥当性、リソースキー パリティ（使用中キー10/10）、ConfigureAwait、プロセス引数、WQL/パス、ダウンロード上限、atomic write、BYOVD/HTTPS、TOCTOU、キャンセル伝播、リソース値、課金/テレメトリ禁止、未使用リソースキー: すべて合格
- `verify-windows.ps1` 静的検査: 16検査合格。`pwsh` が無いため PowerShell 構文検査はスキップ

## 未検証

- この環境は Linux のため、実 WMI（`Win32_PnPSignedDriver`）、WUA COM、実 pnputil、実 Windows Update CDN、Authenticode/WinVerifyTrust、実インストーラー実行は検証できていない。
- `pnputil /enum-drivers /format xml` の実機出力 schema、対応 Windows build、管理者権限の有無による差は未検証。XML を返さない Windows では棚卸し不能として失敗する設計だが、その実挙動は未検証。
- CLI `inventory` の System.CommandLine 実パース挙動と、pnputil を含む end-to-end 実行は未検証。`cli-typecheck` と DI/typecheck は通っているが、`cli-run` は既存ハンドラー中心で inventory の成功経路は実行していない。
- Windows Update 配布 URL のファイル名ダイジェストが全更新に存在すること、および常に実ファイル内容の SHA-1/SHA-256 と一致することは未検証。WUA が専用ハッシュプロパティを持たないため、URL から取れる場合だけのゲートである。
- Range 再開と再試行はスタブ HTTP で検証した。実 CDN が 206/Content-Range をどう返すか、長時間切断やプロキシ経由の挙動は未検証。
- 最低版ガードの WMI/WUA 実機一致（HardwareID 文字列の正規形差、複合 USB、同一デバイス複数台）は未検証。
- `AeroDriver.UI` の net8.0-windows 実ビルド、XAML コンパイル、CommunityToolkit ソースジェネレーター実出力は未検証。`ui-typecheck` / `ui-run` の範囲。
- Windows 実機での `dotnet build AeroDriver.sln && dotnet test` は引き続き未検証。

## 選ばなかった案と理由

1. **ローカライズ済みテキストの順序ヒューリスティックを残す案**: Microsoft が既定/text 出力をスクリプト処理しないよう明示しているため。行順は公式契約ではなく、空白や空欄で誤列化し得る。
2. **CSV `/output-file` 経路に切り替える案**: 構造化ではあるが、出力ファイルのライフサイクルとパス扱いを増やす。Microsoft の PowerShell 例も stdout の XML を `[xml]` に入れており、XML stdout で要件を満たせるため、既存プロセス読み取り基盤を再利用した。
3. **期待ハッシュが無い更新も全部拒否する案**: 最も強いフェイルクローズだが、WUA はハッシュを専用プロパティで提供せず、URL にダイジェストが無い/認識できない更新まで一律に止める。今回の物差しは「照合に失敗したら進まない」なので、取れる場合に確実に失敗させる形を選び、非適用範囲を未検証/制限として明示した。
4. **標準 resilience handler に任せる案**: HTTP レベルの再試行はあっても Range 再開位置を管理できず、今回追加したアプリケーション再試行と重ねると実試行回数が掛け算になる。DriverService 側は外し、blocklist 側だけ残した。
5. **部分ダウンロードを URL ハッシュ名で永続キャッシュし、プロセスをまたいで再開する案**: 予測可能な部分ファイルパスを同じユーザー権限の別プロセスが先に作れる、寿命/掃除の規則が要る、検証前の汚染入力を長期化させる、という理由で今回は選ばなかった。再開は同一取得処理内の再試行に限定した。
6. **最低版ガードの判定不能をすべて拒否する案**: HardwareID や版が欠けた更新を一律に止める強さはあるが、通常経路の候補作成ですでに HardwareID 一致と版比較を通っていること、判定不能だけで更新経路全体を殺さない既存の可用性方針に合わせ、従来どおり進める形にした。制限として明記している。
7. **未使用ドライバーの検出・削除を実装する案**: 今回の指示で未使用ドライバー削除は明示的に禁止/別確認対象。実装していない。

## ループへの還元

- 「構造化出力だけを使う」だけでは運用物差しとして不足で、**対応 OS/build で構造化出力が使えない場合を 0 件と区別する**ことを判定に入れるべき。今回は明示失敗にした。
- 「途中再開」の意味は、同一実行内の再試行再開なのか、プロセス/日をまたぐ永続再開なのかで実装とリスクが変わる。次回の物差しは scope を明記するとよい。
- 「ハッシュ照合」はハッシュの出所まで指定しないと、配布メタデータの真正性が曖昧になる。WUA のように専用プロパティが無い経路では、URL 埋め込みダイジェストを opportunistic な補強とみなし、期待値不在時の既定（許可/拒否）を物差しに書くべき。
- ガード系は「不一致時に開かない」だけでなく、**判定不能時に開くか閉じるか**を別項目にすると P-13 の再点検がしやすい。今回、最低版ガードは判定不能時フェイルオープン、ハッシュ不一致/不正形式はフェイルクローズと非対称にした。
- `REPORT.md` 自身をコミットに含める限り、先端コミットハッシュを同じファイル内に確定値として書くことは自己参照で不可能。これはレーン報告形式側で扱うべき既知の制約として残す価値がある。

## コミットハッシュについて

`REPORT.md` 自身を含むコミットのハッシュは自己参照になるため、このファイルには確定前の値を書けない。ブランチ先端コミットのフルハッシュはセッション最終報告に記載する。
