# aerodriver-backup-bound 報告

## ブランチ名とフルハッシュ

- ブランチ: `lane/aerodriver-backup-bound`
- 実装・検証を確定したコミット: `2cfaab893648c3aebdc51b2546710d2dfbf9247d`
- `REPORT.md` 自身を同じブランチへコミットすると先端ハッシュは変わる。最終的なブランチ先端フルハッシュはセッション最終報告に記載する。

## 変更ファイル一覧

実装・検証コミット(`d261ce5..2cfaab8`)で変更したファイル:

- `src/AeroDriver.Core/Services/BackupService.cs`
- `tests/AeroDriver.Core.Tests/Services/BackupServiceTests.cs`
- `docs/FEATURE_AUDIT.md`

レポート用に追加したファイル:

- `REPORT.md`
- `LANE-CHECKPOINT.md`

## やったこと

- `BackupService.RestoreDriverAsync` が診断ログ専用に読む `backup_info.json` について、`File.ReadAllTextAsync` の無上限読みを `BoundedFileReader.ReadUtf8BoundedAsync` へ置き換えた。
- 上限は `BackupService.MaxBackupInfoFileBytes = 16 * 1024 * 1024`(16 MiB)。`DriverInventoryService.MaxBaselineFileBytes` と同値だが、概念が別物なので既存作法どおり利用側サービスの内部定数として置いた。
- 上限超過時は警告ログを出し、`backup_info.json` の内容表示だけを省略する。復元処理の判定には使っていないため、復元自体は継続する。
- ファイル不存在・親ディレクトリ不存在の競合は従来どおり情報なしとして扱い、その他の読み取り失敗は警告ログへ記録して復元を継続する。`OperationCanceledException` は握りつぶさない。
- `docs/FEATURE_AUDIT.md` に実装済み事実を追記した。

追加した回帰テスト:

- `RestoreDriverAsync_BackupInfoWithinLimit_LogsBackupInfoAsBefore`
  - 上限内の `backup_info.json` について、従来どおり Information ログへ内容が出ることを確認する。
- `RestoreDriverAsync_BackupInfoOverLimit_WarnsAndContinuesRestoreWithoutInfo`
  - 16 MiB + 1 バイトの `backup_info.json` でも Warning が出ること、復元中情報ログが出ないこと、処理が後段の復元経路(pnputil 実行またはその起動失敗の記録)まで進むことを確認する。

テスト用 `RecordingLogger` はメッセージだけでなくログレベルも記録するようにした。既存表明の削除・スキップ・弱体化はしていない。

## 16 MiB 上限の前提確認

`backup_info.json` の書き手は `BackupService.BackupDriverAsync` のみで、内容は単一の小さなメタデータオブジェクト(`DeviceID`、`DeviceName`、`DriverVersion`、`InfName`、`HasFiles`、`BackupTimeUtc`)である。ファイル一覧、ドライバーバイナリ、履歴、その他の反復データは入らない。正常なバックアップで 16 MiB に達する構造はなく、反証は見つからなかった。`DeviceName` 等は外部由来文字列だが、16 MiB を超えるには通常のデバイスメタデータとして異常な長さが必要であり、その場合は破損・差し替えとして情報表示を省略するのが意図どおりである。

## 検証結果

実際に実行したコマンド:

```sh
export PATH=/home/hatch/.dotnet:$PATH
cd tools/tests-run
dotnet build -v q --nologo --no-incremental
dotnet run --no-build -v q --nologo
```

結果: **263 passed / 0 failed / 0 skipped(25 クラス)**。指示された基準 261 件から 2 件増えており、件数は減っていない。

リポジトリ既定の検証一式:

```sh
export PATH=/home/hatch/.dotnet:$PATH
cd tools
bash verify-all.sh
```

結果: **すべて成功(終了コード0)**。

内訳:

- `offline-verify`: 188 passed / 0 failed
- `ui-run`: 127 passed / 0 failed
- `lang-run`: 24 passed / 0 failed
- `di-run`: 16 passed / 0 failed
- `tests-run`: 263 passed / 0 failed / 0 skipped
- `cli-run`: 36 passed / 0 failed
- `core-typecheck` / `ui-typecheck` / `cli-typecheck` / `tests-typecheck`: いずれも Build succeeded
- XAML 束縛、CLI/UI/XAML のハードコード文字列、ジェネレーター再現同期、sln/package 健全性、XML 妥当性、リソースキーパリティ、ConfigureAwait、プロセス引数、WQL/パス、ダウンロード上限、atomic write、BYOVD/HTTPS、TOCTOU、キャンセル伝播、リソース値、課金/テレメトリ禁止、未使用リソースキー: すべて合格
- `verify-windows.ps1` は自前の静的検査に合格。`pwsh` がこの環境に無いため PowerShell パーサーによる構文検証はスキップされた

## 未検証のもの

- Windows 実機での `dotnet build AeroDriver.sln && dotnet test` は実行していない。WPF(net8.0-windows)、XAML コンパイル、CommunityToolkit ソースジェネレーターの実出力、System.CommandLine の実パース挙動、実 WMI、実 pnputil の入出力はこの Linux レーンの検証対象外である。
- 上限超過テストは復元が後段へ進むことをログで確認する。Linux では pnputil が無いため最終的な復元成功自体は検証できない。これは今回変更していない既存の Windows 依存部分である。

## 選ばなかった案と理由

- **ファイル長を事前に `FileInfo.Length` だけで検査する案**: 検査後に別プロセスがファイルを伸長すると上限を超えて読める。`BoundedFileReader` は読み込み中の累計バイト数でも止めるため採用した。
- **超過分を切り詰めて一部だけログへ出す案**: 診断用途とはいえ、破損・差し替えが疑われる入力の一部分を正常なメタデータのように見せないため。共通部品の契約どおり上限超過は表示しない。
- **上限超過・読み取り失敗を復元失敗にする案**: このファイルは復元判定に使わない診断情報だけなので、可用性層としてフェイルオープンにする指示と規則7に反する。
- **`DriverInventoryService.MaxBaselineFileBytes` を直接参照する案、または共通定数へ移す案**: 値は同じ 16 MiB でも、棚卸し基準スナップショットとバックアップメタデータは別概念。既存のサービスローカル定数の作法に合わせ、利用側に置いた。
- **`RestoreDriverAsync` のインターフェースへキャンセルトークンを足す案**: 復元ロジック本体の変更禁止という範囲制限に触れるため行わなかった。現行 API はキャンセルトークンを受けない。

## 暗黙の不変条件

- `backup_info.json` は診断ログ専用であり、内容が復元可否・復元対象・インストール引数を決めない。
- ファイル不存在時は従来どおり情報ログなしで復元処理へ進む。
- 上限内の正常な `backup_info.json` は従来どおり Information ログへ出る。
- 復元本体のファイル列挙、INF 検索、昇格ガード、BYOVD 照合、pnputil 実行、成否判定は変更していない。
- `DriverInventoryService` は変更していない。
- 永続ファイルの atomic write、BYOVD 全経路照合、TOCTOU ロック、キャンセル伝播の既存 invariant を弱めていない。
- テスト件数・表明は弱めていない。追加したのは正常系1件と上限超過系1件である。

## ループへの還元

この欠陥型は「自分のアプリが書くはずの小さなメタデータだから信頼できる」と見なして、ローカル永続ファイルを無上限にメモリへ読む型である。AeroDriver 内でも基準スナップショット、設定、履歴に続く再三の発見なので、他製品にもかなりありそうである。特に backup metadata、snapshot manifest、cache index、checkpoint、resume state、診断 bundle といった「小さいはず」の JSON/JSONL を、`File.ReadAllText*` / `File.ReadAllLines*` / 無制限ストリーム読みで扱う箇所を横断検索する価値がある。判定時は、内容を安全判断に使うか(フェイルクローズ寄り)、診断・可用性だけに使うか(フェイルオープン寄り)を分けないと、今回のような継続要件を壊しやすい。
