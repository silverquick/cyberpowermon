# UPS Monitor (PowerGuard)

Windows 11 x64 向けの読み取り専用 UPS 監視アプリです。.NET 10 / C# / WPF / MVVM で構成し、PowerPanel やサードパーティ USB ライブラリを介さず、Windows 標準 HID / SetupAPI を P/Invoke して USB HID Power Device を読み取ります。

Version 0.1 は監視・状態表示・イベント検出・ローカル履歴・分析・データエクスポート・タスクトレイ常駐・OS通知・ファイルログ・Webhook／外部コマンド連携までを対象とします。アプリ自身は UPS や Windows に対するシャットダウン操作を実行しません。HID Output report、`HidD_SetFeature`、電源制御 API も呼び出しません（HID 側で使うのは `HidD_GetFeature` などの読み取り系のみ）。

アプリのバージョン表示は `0.1.XXX`（3 桁ゼロ埋め）です。変更履歴は [CHANGELOG.md](CHANGELOG.md) を参照してください。

画面上の「シャットダウン自動化」パネルと Actions タブ（シャットダウンシーケンス）は、UPS の設定値表示と将来のパイプラインのプレビューであり、無効（Not armed）固定で何も実行しません。なお「外部コマンド連携」は、ユーザーが設定した任意のコマンドを `cmd.exe /c` で実行するため、ユーザー自身が設定したコマンドの内容によっては OS 側の操作も可能です（既定は無効・コマンドは空）。

## 現在の機能

- **USB HID ダイレクト監視**:
  - HID top-level collection の Usage Page `0x84` / Usage `0x04` を基準に UPS を検出
  - VID、PID、Manufacturer、Product、Serial Number、Device Path、Usage、report length を取得
  - `HidD_GetPreparsedData`、`HidP_GetCaps`、`HidP_GetValueCaps`、`HidP_GetButtonCaps` で descriptor を解析
  - Feature report と Interrupt IN report を Report ID / Usage 単位で解析（モデル固有のバイトオフセットなし）
  - AC、Charging、Discharging、Battery、Runtime、Low Battery、Shutdown Imminent、Overload を独立して取得
  - 入出力電圧、バッテリー電圧、負荷率、有効電力、皮相電力、定格値、切替電圧など、descriptor が公開する全82項目を保持・表示
  - 1秒周期のバックグラウンド監視、read error 後の再列挙、`WM_DEVICECHANGE` およびスリープ復帰（`WM_POWERBROADCAST`）による即時再スキャン
- **説明可能なバッテリー健全性 (SOH) 推定**:
  - 入力値の妥当性検証と、物理容量または同等負荷のランタイム基準によるSOH推定
  - 新品時の絶対基準、現在値からの相対推移、CyberPower BHI等の既知値アンカーを区別して保存
  - PowerPanel等で確認した公式の健全性を日時付きで記録し（バッテリー購入日も設定可能）、その推移から現在値を推定。3種の推定モデルを並走させ、バックテストの平均絶対誤差で採用モデルを自動選択
  - 健全性の算出方法・信頼度・根拠と、BHIから独立した交換判定を表示
- **電源状態・イベント判定**:
  - `Unknown / Online / OnBattery / LowBattery / Critical` の状態判定
  - `PowerLost`、`PowerRestored`、`BatteryLow`、`BatteryCritical`、`RuntimeLow`、`OverloadDetected`、`UpsDisconnected`、`UpsReconnected` イベント
  - 初めて AC 電源の状態を確認した時点で停電中なら、`PowerOutageObserved`（停電中・初回観測）を記録・通知します。バッテリー低下、シャットダウン間近、過負荷も初回から検出します。同じ UPS の切断や欠測をまたぐ停電・復電は、状態の変化を確認した時刻で記録します
  - UPS はベンダー ID・製品 ID とシリアル番号で識別し、どちらかの観測でシリアル番号を取得できなかった場合は HID パスを照合します。シリアル番号のない同型機を同じ USB ポートで差し替えると、同じ機器として扱われます
  - カスタムアラート: 高負荷（`HighLoadWarning`）と入力電圧異常（`VoltageAbnormal`）を、しきい値・ヒステリシス付きでイベントとして検出（設定画面で変更）。他のイベントと同じ経路で永続化・Logs・通知・Webhook・外部コマンドへ流れ、任意でシステム音も鳴らせます
- **Webhook & 外部コマンド連携**（設定画面、既定は無効）:
  - Discord / Slack / 汎用 JSON Webhook へイベントを非同期送信（停電・復電・バッテリー低下・高負荷を選択、テスト送信あり）
  - 停電の Webhook 設定が有効なら、初めて AC の状態を確認した時点ですでに停電中の場合も送信します。汎用 JSON の `eventType` は `PowerOutageObserved` になります。同じ観測で複数の警告が一つの Webhook 設定に該当するときは、1 回だけ送信します
  - 停電・復電・バッテリー低下・高負荷・電圧異常ごとに、指定したコマンド／バッチを実行（`{EVENT}` `{BATTERY}` 等のプレースホルダ対応、30秒でタイムアウト）
  - 停電時コマンドは AC の正常から喪失への変化で実行します。停電中の再起動で同じコマンドが繰り返し実行されるのを防ぐため、初回観測では実行しません。停電中にシャットダウンを自動化する場合は、残量低下時コマンドに設定します
  - 残量低下時コマンドは、バッテリー警告時に AC が来ていないか、AC の状態が不明な場合だけ実行します。AC 給電中もイベントの記録・通知は行います。`BatteryCritical` と `BatteryLow` が同じ観測で同時に該当するときは、`{EVENT}=BatteryCritical` として 1 回だけ実行します
  - 停電とバッテリー警告が続くなかでアプリを再起動すると、起動時に残量低下時コマンドがもう一度実行されることがあります
- **タスクトレイ常駐 & Windows 通知**:
  - Win32 `Shell_NotifyIcon` による軽量なタスクトレイ常駐
  - トレイアイコンのダブルクリックで表示切替、右クリックメニュー（開く / 最小化 / 終了）
  - マウスホバーで製品名・状態・バッテリー残量・残り時間のツールチップ表示
  - 最小化時および閉じるボタン（`[X]`）押下時のトレイ格納動作（設定可能）
  - 停電・復電・残量低下・過負荷などのイベント発生時の Windows ネイティブトースト通知
  - Windows 起動時の自動起動（スタートアップ登録およびトレイ直接起動 `--tray`）
- **Analytics（分析）**:
  - 週間パターンの 7×24 ヒートマップ（有効電力・入力電圧・負荷率・力率 Power Factor）
  - 電力量レポート（日次／月次の切替、推定電気料金、ピーク／平均W、停電回数）。観測時間に基づいて集計
  - History の電力量・電気代・CO₂ の要約と積算電力量グラフも、同じ「観測のあった 1 分」だけの積算（日次／月次レポートと同じ範囲を問い合わせた場合は同じ値）。電力量は 1 分単位で集計し、範囲 [開始, 終了) の端は分の区切りに揃える（開始を含む分は数え、終了を含む分は数えない）。接続が途切れた空白や観測のない期間は積算せず、選んだ範囲の全時間へ引き伸ばさない。積算電力量グラフは空白の間は水平のまま
  - 負荷別の推定ランタイムを試算するロードシミュレーター
  - ミニモニターウィンドウ
- **ローカル履歴 & データエクスポート**:
  - ローカル SQLite (`telemetry.db`) へ1秒テレメトリ、HID数値、状態遷移、イベント、健全性履歴を保存
  - 1時間／6時間／24時間／7日／30日のグラフ、Dashboardの小型トレンド、状態タイムライン
  - Logs は保存済みイベントを再起動後・UPS 未接続時も表示（全デバイス対象）。期間の初期値は全期間。24 時間／7 日／30 日／全期間とイベント種別・重大度で絞り込み、タブ表示時・条件変更時に再読込
  - 最新 500 件を表示し、上限到達時は案内を表示。フリーテキスト検索は読み込んだ行の日時・種別・メッセージ・状態遷移が対象。live と保存済みログの重複は除去
  - テレメトリ（CSV / JSON）は History の「現在の履歴範囲」または「全期間」、イベント（CSV）は Logs の「現在のフィルタ条件」または「全期間」を明示選択してエクスポート。Logs の現在条件は期間・種別・重大度を共有し、全期間ではすべて解除する。テキスト検索（翻訳済み表示行のクライアント側検索）と 500 件の表示上限は出力に適用しない。
  - 開始前に保存キューを Flush し、CSV / JSON とも逐次書き出す。実行状態を各画面に表示し、同時実行を防止、キャンセルに対応。一時ファイルへ出力して成功時だけ置き換えるため、失敗・キャンセル時は既存ファイルを保持する。「全期間」は保持期限内の保存済みデータが対象（削除済み raw データの復元や rollup の出力は行わない）。
- **Fluent UI & 多言語対応**:
  - Windows 11 Fluent風の Dashboard、History、UPS、Devices、Actions、Logs、Settings UI
  - ライト／ダークテーマ、角丸カード、細いFluent風スクロールバー
  - 日本語／英語を設定画面から即時切り替え、選択言語を `config.json` に保存
  - `%ProgramData%\UpsMonitor\config.json`、`telemetry.db` と日別イベントログ

未公開の Usage は `N/A` のまま表示し、他の Usage の監視は継続します。HID詳細画面では標準項目だけでなくベンダー定義Usageも生値・Report ID・Collection Path・論理/物理範囲・Unit・ビット配置とともに確認できます。

## プロジェクト構成

```text
UpsMonitor.Core            Snapshot / State / Event / Rule contracts / Monitor engine
UpsMonitor.Hid             HID / SetupAPI P/Invoke、descriptor/report parser、UPS mapper
UpsMonitor.Infrastructure  JSON configuration、file event log、local SQLite telemetry store、Startup/Export
UpsMonitor.App             WPF MVVM UI、TrayIcon、Notifications、WM_DEVICECHANGE bridge
UpsMonitor.Probe           実機の descriptor と現在値を確認する console tool
UpsMonitor.Core.Tests      NuGet test framework を使わない core self-tests
```

依存方向は次のとおりです。

```text
Windows USB HID
      ↓
UpsMonitor.Hid → IUpsProvider
      ↓
UpsSnapshot → UpsPowerState / UpsEvent
      ↓
UpsMonitorEngine
      ↓
WPF ViewModel
```

UI は Win32/HID API を直接参照せず、`UpsSnapshot` とイベントだけを受け取ります。将来の Windows Service は `IUpsProvider` と `UpsMonitorEngine` をホストし、同じ snapshot/event を Named Pipe DTO として GUI に渡せます。

## ビルドと起動

前提は Windows 11 x64 と .NET 10 SDK です。SQLiteアクセスにはMicrosoft公式の `Microsoft.Data.Sqlite` を使用します。

### ビルド
```powershell
dotnet build UpsMonitor.sln
```

### アプリの起動（通常起動）
```powershell
dotnet run --project .\UpsMonitor.App\UpsMonitor.App.csproj
```

### タスクトレイ常駐モードでの起動（バックグラウンド監視）
```powershell
dotnet run --project .\UpsMonitor.App\UpsMonitor.App.csproj -- --tray
```

### 実機の列挙と現在値の確認（CLI Probe）
```powershell
dotnet run --project .\UpsMonitor.Probe\UpsMonitor.Probe.csproj
```

descriptor の全 Power Device / Battery System item も表示する場合:
```powershell
dotnet run --project .\UpsMonitor.Probe\UpsMonitor.Probe.csproj -- --descriptor
```

### 単体テストの実行
```powershell
dotnet run --project .\UpsMonitor.Core.Tests\UpsMonitor.Core.Tests.csproj
```

## 設定とログ

初回起動時に次のファイルを作成します。

```text
C:\ProgramData\UpsMonitor\
  config.json
  telemetry.db
  logs\ups-YYYY-MM-DD.log
```

`telemetry.db` はこのPC内だけで使うローカルSQLiteデータベースです。クラウドや外部DBへの送信は行いません。実行中はSQLiteのWAL用に `telemetry.db-wal` と `telemetry.db-shm` が同じ場所へ作成されることがあります。

1秒ごとの主要値と変化時／5分ごとの全数値HID Usageを14日間保存し、同時に1分単位の最小・平均・最大値を長期集計として保持します。状態遷移、UPSイベント、バッテリー健全性の観測履歴も同じDBへ保存します。割合グラフ（充電率、負荷率、健全性）は常に0～100%固定で、電圧、ランタイム、W/VAは値に応じた軸を使います。

UPSイベントは日別ログとローカル履歴DBに個別に保存します。日別ログへの書き込みに失敗しても、DBが利用できればログタブで保存済みイベントを確認できます。日別ログの書き込みや履歴ストアのイベント受付に失敗した場合は、ダッシュボードに保存先名を表示します。

メイン画面の上部に履歴ストアの状態と、今回の起動中に欠落したテレメトリ・健全性・イベントの件数を表示します。履歴ストアが利用可能で、欠落も分集計の未反映もないときは表示を閉じます。履歴ストアが再試行中や停止中でも、UPS の監視と日別イベントログの記録は続きます。準備済みの DB にアクセスできる間は、保存済み履歴を参照できます。再試行中に待ち行列がいっぱいになると、古いテレメトリ、次いで古い健全性観測から欠落します。イベントだけでいっぱいになった場合は新着イベントの履歴保存を受け付けません。

破損または SQLite 形式でないため停止した場合は、次の手順で手動復旧できます。

1. トレイからアプリを終了し、DB を開いているツールも閉じます。
2. `%ProgramData%\UpsMonitor` の `telemetry.db` と、同じ場所にある `telemetry.db-wal`、`telemetry.db-shm` を一組として別のフォルダにコピーします。診断や修復はコピー上で行います。
3. 復旧済みの DB を使う場合は、元のファイル群を一組で退避してから検証済みの DB を元の場所に戻します。空の履歴から始める場合は、元のファイル群を一組で退避します。その後にアプリを起動します。

設定例は [`config.example.json`](config.example.json) にあります。

| 設定キー | 型 | デフォルト値 | 説明 |
| :--- | :--- | :--- | :--- |
| `monitoring.pollIntervalMs` | int | `1000` | ポーリング間隔 (ms) [250〜60000] |
| `monitoring.runtimeLowSeconds` | int | `180` | 残り時間低下警告のしきい値 (秒) |
| `ui.language` | string | `"system"` | UI言語 (`"ja-JP"`, `"en-US"`, `"system"`) |
| `ui.minimizeToTray` | bool | `true` | ウィンドウ最小化時にタスクトレイに格納 |
| `ui.closeToTray` | bool | `true` | ウィンドウの閉じるボタンでトレイに常駐 |
| `ui.startMinimized` | bool | `false` | 起動時にウィンドウを表示せずトレイに最小化 |
| `ui.enableNotifications` | bool | `true` | 電源イベント発生時の Windows 通知を有効化 |
| `ui.runOnStartup` | bool | `false` | Windows 起動時に自動起動（レジストリ登録） |
| `history.rawRetentionDays` | int | `14` | 生テレメトリデータの保持日数 [1〜365] |
| `history.rawUsageCheckpointSeconds` | int | `300` | 全HID数値の定期記録間隔 (秒) [30〜86400] |

通常ユーザーで ProgramData の作成権限がない配布環境では、インストーラー側で `C:\ProgramData\UpsMonitor` と適切な ACL を作成してください。

## CP1200PFCLCD JP 実機確認

2026-08-22 に接続中の CP1200PFCLCD JP で、Windows 標準 HID ドライバのまま次を確認しています。

```text
Product      : CP1200PFCLCD JP
VID / PID    : 0764 / 0601
Usage        : 0x84 / 0x04
Report bytes : input=64, feature=64
Battery      : 100%
Runtime      : HID Unit(seconds) として取得
AC present   : True
```

実際の report descriptor が公開する項目だけを使うため、この個体で descriptor に存在しない `ShutdownImminent` などは `N/A` になります。

### バッテリー健全性について

PowerPanel Personal の Battery Health Indicator（例: 59%）は、このUPSがUSB HIDで直接公開する値ではありません。PowerPanel同梱ヘルプでは放電状況と利用期間に基づくPowerPanel Cloudの推定値と説明されており、実機の標準Usage 82項目にも対応値はありません。そのため、このアプリは未根拠の数値を作らず、次の優先順位でSOHを算出します。

1. 制御ランタイム／放電エネルギー測定
2. 物理単位を持つ `FullChargeCapacity / DesignCapacity`
3. 記録済みの公式値（BHI等）の推移からの推定（下記）
4. 満充電時かつ同等負荷における、保存済みランタイム基準との比較
5. 比較可能な測定値がなければ `N/A / データ不足`

（順序は `UpsMonitor.Core/BatteryHealth.cs` の `Calculate` の分岐順に対応）

CP1200PFCLCD JP が返す `DesignCapacity=100` と `FullChargeCapacity=100` は、物理容量ではなく0～100%の尺度なのでSOH計算から除外します。設定画面では、満充電時の現在ランタイムを次の3方式で記録できます。

- `新品／交換直後`: 現在値を絶対的なSOH 100%の基準にします。新品または交換直後だけに使用します。
- `現在値（相対推移のみ）`: 使用中のバッテリーでも設定できます。現在値を相対100%として以後の低下を表示しますが、絶対的なSOHは `N/A` のままです。
- `既知の健全性`: PowerPanelで確認したBHIなどを手入力します。例えば59%を記録した後は、`59 × 現在ランタイム / 基準ランタイム` を同等負荷で評価します。PowerPanelに表示された公式区分（Good / Average / Below Average / Poor）が分かる場合は併記できます。

絶対的な健全性と、記録時点からの相対推移はDashboardで別々に表示します。CyberPower BHIを標準HIDから取得したとは表示せず、保存した値の取得元（初期値は `CyberPower BHI`）も併記します。CyberPowerがBHIの数値に対応する交換しきい値を公表していないため、59%などのBHI値だけを「早めに交換」へ変換しません。

推定・予測・モデル比較・バックテスト・信頼度では、時刻順にグループ先頭から24時間以内（境界を含む）の記録を最新の1件にまとめます（連鎖なし、同時刻は入力順の最後）。保存記録と記録時の予測はそのまま残し、画面で保存件数と推定用件数を表示します。記録時の予測誤差は保存値、モデル比較のMAEは代表点からの再計算です。最新の訂正で代表の値と時刻が変わり、24時間の境界を超えると別群になります。

公式値の記録日時は、日付と時刻が空なら現在日時、日付だけなら今日は現在時刻・過去の日付は 00:00、時刻だけなら今日のその時刻です。時刻は `H:mm` / `HH:mm` 形式で入力します。カレンダーでは今日まで選択でき、現在から5分を超える未来の日時は記録できません（5分は時計のずれの許容）。

公式値の記録時に履歴取得が一時的に失敗した場合は、次回起動時に「記録時の状況」の不足項目を履歴から補完します。記録時の現在値は保存し、後から取得した履歴で上書きしません。履歴取得が正常に完了した記録は、該当データがない場合も再問い合わせしません。修正前に取得済みとして保存された記録は対象外です。

交換判定はBHIとは別に表示します。`NeedReplacement` は交換要求、セルフテスト失敗は要確認、物理容量・制御放電測定・新品時ランタイムが基準の80%未満なら交換検討、記録時点からの相対ランタイムが80%未満なら要確認とします。この80%は実測／基準性能の確認目安にだけ使い、CyberPower BHIには適用しません。

SOC、負荷、ランタイム等は範囲検証し、例えば120%の残量は100%へ丸めずInvalidとして除外します。`NeedReplacement` またはセルフテスト失敗が報告された場合は、計算上の割合より重大状態を優先します。

## v0.1 の境界

以下は意図的に未実装です。

- Windows Service / Named Pipe
- SSH、ローカル shutdown（シャットダウン自動化パネルは表示のみ）
- 組み込みのシャットダウン実行（外部コマンド連携でユーザーが任意コマンドを指定することは可能）
- Rule Engine の評価・Action 実行
- Windows Event Log 出力
- 複数 UPS の選択 UI（現在は最初に開けた UPS を監視）
- Installer、code signing

Webhook と外部コマンド連携は実装済みで、設定画面から有効化できます（イベント発生時にアプリ内で直接実行します）。

`RuleDefinition`、`RuleTriggerType`、`RuleConditionType`、`RuleActionType` は Core に契約だけ用意してあります。Service 化するときも WPF に特権を与えず、Action executor は Service 側だけに追加します。

## 仕様資料

- [USB-IF Usage Tables for HID Power Devices](https://www.usb.org/sites/default/files/pdcv10.pdf)
- [Microsoft: Introduction to HID Concepts](https://learn.microsoft.com/windows-hardware/drivers/hid/hid-concepts)
- [Microsoft: HIDClass Support Routines](https://learn.microsoft.com/windows-hardware/drivers/hid/hidclass-support-routines)
