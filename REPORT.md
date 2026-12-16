# aerodriver-readcache-inventory 報告

## ブランチ名と先端コミット

- ブランチ: `lane/aerodriver-readcache-inventory`
- 実装・検証を確定したコミット: `677ab52b637d85f331f01dc2f4981554f2c52b12`
- `REPORT.md` 自身を同じブランチへコミットすると、先端ハッシュを同じファイル内に書くことは自己参照になり確定できない。最終的なブランチ先端コミットのフルハッシュはセッション最終報告に記載する。

## 棚卸し結果: 誰が書くか / 現実の最大サイズ / 上限の要否

### `settings.json`

- 置き場所: `%LOCALAPPDATA%\AeroDriver\settings.json`。
- 通常の書き手: `SettingsService` だけ。固定スキーマの小さな JSON で、ユーザー設定変更時に一時ファイル経由で置換する。
- 到達可能性: ファイルは利用者プロファイル配下にある。AeroDriver は昇格して動く一方、同じ利用者の非昇格プロセスもこの場所へ内容を差し込める構造なので、「自アプリだけが書く」前提だけに依存できない。
- 実測サイズ: シリアライザー実出力で既定 190 バイト。現在の UI/CLI から到達できる値の最大組み合わせ（bool は長い `false` 側、`MaxBackupGenerations=int.MaxValue`、`ThemeName="Light"`、`CultureName="pt-BR"`）で 208 バイト。`WriteIndented` の改行は `Environment.NewLine` に従うため、Windows の CRLF では同じ組み合わせで 216 バイト。
- 上限の要否: **必要**。アプリ生成ファイルは小さいが、外部から差し込まれたファイルを昇格プロセスが無制限にメモリへ読む経路だったため。64 KiB を上限にした。現行出力の約300倍あり、将来の項目追加には十分な余裕がある。

### `install-history.jsonl`

- 置き場所: `%LOCALAPPDATA%\AeroDriver\install-history.jsonl`。
- 通常の書き手: `InstallHistoryService` が1行1JSONで追記し、5 MiB を超えた場合に切り詰める。
- 到達可能性: settings と同じく利用者プロファイル配下で、同じ利用者の別プロセスが内容を差し込める構造。さらに履歴項目の `DeviceName` / `DeviceId` / `HardwareId` / バージョン / 更新元は WMI または更新元メタデータ由来で、サービス層に項目長の検証はない。
- 実測サイズ: 代表的な1件は 446 バイト。5 MiB は約11,755件分。ただし切り詰め判定は追記前に行われるため、1件が異常に大きい場合はファイルを書き込み上限以上にできた。件数ベースの「半分を残す」切り詰めも、まず全行をメモリへ読む必要があった。
- 上限の要否: **必要**。読み込みは末尾 8 MiB に制限し、切り詰めは末尾 2.5 MiB に収まる完全な行だけを残すバイト基準にした。監査上いちばん重要な最新側を優先する。

## やったこと

- `src/AeroDriver.Core/Helpers/BoundedFileReader.cs` を追加。
  - `ReadUtf8Bounded`: 読み込み中の累計バイト数で上限を適用し、上限超過なら `null` を返す。UTF-8 BOM を除去する。
  - `ReadUtf8TailLinesBoundedAsync`: ファイル末尾だけを読み、先頭が行の途中なら断片を捨て、完全な行だけを返す。
- `SettingsService` の `File.ReadAllText` を bounded read に置き換え、64 KiB 超過時は警告付きで既定値へフォールバックするようにした。
- `InstallHistoryService` の `File.ReadAllLinesAsync` を末尾 8 MiB の bounded read に置き換えた。`IInstallHistoryService.GetHistoryAsync` の XML コメントも、この縮退挙動に合わせた。
- 履歴切り詰めを「全行読みして古い半分を捨てる」から「末尾 2.5 MiB に収まる完全な行だけを残す」へ変更した。
- 回帰テストを追加した。
  - 巨大履歴ファイルで末尾の新しい範囲だけを読むこと
  - 1行だけで上限を超える異常行があっても後続の新しい正常行を復元できること
  - 既存の巨大履歴を追記前に切り詰めても最新行を失わないこと
  - アプリ生成 settings が読み込み上限を大きく下回ること
  - 上限内の未知プロパティを持つ settings を従来どおり読めること
  - 上限超過 settings が既定値へフォールバックすること
- `tools/offline-verify` に同じ観点の実行検証を追加した。
- 実 `dotnet test` を通す過程で見つかった既存テストの問題を修正した。
  - `IBackupService.BackupDriverAsync` は `Task<bool>` を返すのに `Task.CompletedTask` を返す設定になっていたため、実 NSubstitute で型不一致だった。`Task.FromResult(true)` に修正した。
  - ソース由来キャンセルのテストは、Linux で WMI スキャンが失敗するとソース照会まで到達しないため環境依存だった。キャッシュ済みスキャンを差し込み、意図したソース照会経路だけを検証するようにした。
- 実 `dotnet test` が作る `src/AeroDriver.Core/obj` / `bin` を `tools/core-typecheck` が二重コンパイルしないように、既存の他ハーネスと同じ除外を追加した。
- `docs/FEATURE_AUDIT.md`、`FEATURE-MAP.md`、`docs/IMPROVEMENT_BACKLOG.md` を実測値と新しい上限に合わせた。

## 検証結果

実際に実行したコマンドと結果:

1. 実 xunit テスト

   ```sh
   DOTNET_SYSTEM_NET_DISABLEIPV6=1 ~/tools/dotnet/dotnet test tests/AeroDriver.Core.Tests/AeroDriver.Core.Tests.csproj --no-restore --nologo
   ```

   結果: **Passed: 260 / Failed: 0 / Skipped: 0 / Total: 260**。

   変更前の `tools/tests-run` 件数は 254、今回は 260 で、件数は減っていない。

2. リポジトリ検証一式

   ```sh
   PATH="$HOME/tools/dotnet:$PATH" DOTNET_SYSTEM_NET_DISABLEIPV6=1 tools/verify-all.sh
   ```

   結果: **すべて成功（終了コード0）**。

   内訳:

   - `offline-verify`: 188 passed / 0 failed
   - `ui-run`: 127 passed / 0 failed
   - `lang-run`: 24 passed / 0 failed
   - `di-run`: 16 passed / 0 failed
   - `tests-run`: 260 passed / 0 failed / 0 skipped（25クラス）
   - `cli-run`: 36 passed / 0 failed
   - `core-typecheck` / `ui-typecheck` / `cli-typecheck` / `tests-typecheck`: Build succeeded
   - XAML 束縛、ハードコード文字列、ジェネレーター再現同期、sln/package 健全性、XML 妥当性、リソースキーパリティ、ConfigureAwait、プロセス引数、WQL/パス、ダウンロード上限、atomic write、BYOVD/HTTPS、TOCTOU、キャンセル伝播、リソース値、課金/テレメトリ禁止、未使用リソースキー: すべて合格

3. `git diff --check`: 合格（出力なし）。

## 未検証

- この環境は Linux のため、Windows 実機での `%LOCALAPPDATA%` ACL、昇格/非昇格プロセス間の実際の書き込み挙動は直接検証していない。判断はファイル配置と Windows ユーザープロファイルの構造に基づく。
- 実 WMI / WUA / 更新元メタデータがどこまで長い文字列を返しうるかは未検証。長さ未検証であること自体を前提に防御した。
- `AeroDriver.UI` は net8.0-windows であり、この Linux 環境ではソリューション全体の実ビルドはしていない。実 `dotnet test` は Core テストプロジェクトに対して実行した。
- Windows 実機での WMI、WUA COM、pnputil、Authenticode、実インストーラー実行、XAML コンパイル、CommunityToolkit ソースジェネレーター実出力は引き続き未検証。
- 複数プロセスが履歴へ同時に追記/切り詰めする場合の Windows 固有のファイル共有挙動は未検証。今回の変更は読み込み量の上限化であり、ファイル形式やロック設計は変えていない。

## ループへの還元

- この実行環境では、.NET の dual-mode socket が IPv4-mapped IPv6 loopback へ接続すると egress proxy へ回り、vstest が testhost と通信できなかった。`DOTNET_SYSTEM_NET_DISABLEIPV6=1` で IPv4 socket に固定すると実 `dotnet test` が通る。レーン環境で `dotnet test` を要求するなら、この環境変数を手順へ入れる価値がある。
- `tools/verify-all.sh` は `dotnet` を PATH から探す。この環境では `PATH="$HOME/tools/dotnet:$PATH"` が必要だった。
- リポジトリ独自の tests-run ハーネスは便利だが、実 NSubstitute の型検査や非同期例外の振る舞いまでは再現していない。今回、実 `dotnet test` だけが検出する既存テストの問題が2件あった。検証は harness と実テストの両方を残すべき。
- 実 `dotnet test` を一度実行すると `src/AeroDriver.Core/obj` ができ、`tools/core-typecheck` の glob がそれを拾って二重コンパイルした。他ハーネスには既に除外があった。検証ハーネスの glob は「実ビルド成果物が存在する状態」でも再実行可能にしておくべき。
- ファイルサイズだけを事前検査する方式は、検査後に別プロセスがファイルを伸長する race がある。ローカルファイルでも「読みながら累計バイト数を止める」または「末尾 window だけを読む」形にするのが安全だった。

## 選ばなかった案と理由

1. **Settings は「自前データで小さい」前提をテスト/コメントで固定するだけにする案**: 書き込み側だけを見れば正しいが、ファイルの置き場所は利用者プロファイル配下で外部から差し込める。昇格プロセスが無制限に読む点を考えると、前提固定だけでは到達可能な入力を処理できないため選ばなかった。
2. **履歴を無制限に全件読み続ける案**: 追記型で件数が増えるうえ、項目に WMI/更新元由来の長さ未検証文字列が入る。外部差し込みもあるため選ばなかった。
3. **履歴切り詰めを従来どおり件数ベースで行う案**: 件数ベースでは巨大な少数行を見抜けず、切り詰め自体が全行読みでメモリを使う。バイト基準の末尾 window にした。
4. **ファイルサイズを事前確認してから従来どおり全文読む案**: 確認後に別プロセスが伸長すると上限を超える。累計バイト数で読み打ち切る実装にした。
5. **ファイル形式や ACL/権限設計を変える案**: 今回の対象外であり、既存ファイルとの互換性を壊す。読み取り側の上限化でリスクを局所的に減らせるため選ばなかった。
6. **実 `dotnet test` の既存失敗をレーン外として放置する案**: 完了条件が全件合格だったため、製品コードではなくテスト設定側の誤りを最小修正した。 assertion を削除・緩和はしていない。
