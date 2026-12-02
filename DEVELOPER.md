# 開発者向けガイド

Voice Keepの構築・検証・配布作業を説明します。利用方法は[README](README.md)、実装上の判断は[技術決定](docs/technical-decisions.md)を参照してください。

## 開発環境

- Windows 11 x64
- [global.json](global.json)に従う.NET 10 SDK（現在10.0.403、`latestPatch`）
- PowerShell 7系（付属スクリプトの実行に使用）
- 初回のNuGet復元に必要なネット接続
- 任意：Visual Studio 2026以降と「.NET デスクトップ開発」ワークロード

CLIでのビルドは.NET SDKで行えます。音声取得の実機確認には、Windowsの有効な出力デバイスが必要です。モデル・ネイティブDLLは`assets/`に含めており、通常のビルドでモデルを別途ダウンロードする必要はありません。

## 最初のビルドと起動

以下のコマンドはリポジトリのルートから実行します。

```powershell
dotnet --version
./scripts/dev.ps1 build
./scripts/dev.ps1 test
```

開発用の起動：

```powershell
dotnet run --project ./src/VoiceKeep.App/VoiceKeep.App.csproj -c Release
```

Visual Studioでは`VoiceKeep.slnx`を開き、`VoiceKeep.App`を起動プロジェクトにします。既にVoice Keepが動いている場合は「終了」してください。×だけではトレイに残ります。

`dev.ps1`はCLIホームとNuGetキャッシュを`.build/`、生成物を`artifacts/`へ配置します。依存関係は各プロジェクトの`packages.lock.json`に記録します。バージョン変更時は参照とロックファイルを一緒に更新してください。

## プロジェクト構成

| 配置 | 責務 |
|---|---|
| `src/VoiceKeep.Core` | 音声区間・サンプル時刻・発話保護・無発話カット・インターフェース |
| `src/VoiceKeep.Infrastructure` | WASAPI、PCM変換、ONNX、Opus/Ogg、監視、ローカル保存 |
| `src/VoiceKeep.App` | WPF画面、履歴、トレイ、通知、終了処理 |
| `src/VoiceKeep.Mcp` | 公式C# SDKによるstdio MCP窓口。録音本体には名前付きパイプで接続 |
| `tests/VoiceKeep.Core.Tests` | 境界値、サンプル連続性、発話保護 |
| `tests/VoiceKeep.Integration.Tests` | 推論・変換・保存・障害注入・疑似デバイス |
| `tools/VoiceKeep.Smoke` | 単体EXE検証、合成入力の加速負荷試験 |
| `assets` | 固定したVADモデルと再配布用ネイティブDLL |
| `scripts` | ビルド・同梱検証・配布物作成 |
| `docs` | 仕様判断、検証記録、操作手順、第三者ライセンス |

CoreはWPF・Windows API・外部音声ライブラリへ依存させません。テストでは`IAudioCapture`と`RecordingEnvironment`を通じ、音声源・時計・容量・スリープ要求・推論・保存を差し替えます。

## アプリケーションアイコン

アプリケーションアイコンの原画・生成手順は[アイコン資産](src/VoiceKeep.App/Assets/README.md)を参照してください。`./scripts/build-icon.ps1`で原画PNGから複数サイズのICOを再生成します。通常のビルドでは収録済みICOを使い、生成ツールは実行しません。

## UIスタイル

ボタン・入力欄・チェック欄・履歴一覧の外観は`src/VoiceKeep.App/Themes/Controls.xaml`へ集約しています。表示方針と確認範囲は[UIの共通スタイル](docs/ui-style.md)を参照してください。変更時は通常・ホバー・押下・無効・キーボードフォーカスの各状態と、日本語の文字切れを確認します。

## 音声処理の要点

```text
既定の出力 / WASAPI Loopback
    → 16 kHz Mono PCM
    → Silero VAD + 発話前後保護
    → 無発話カット
    → Opus / Ogg
    → 一時ファイルの確定 → 録音履歴
```

- 連続パケットはデバイスのサンプル位置で接続します。QPC時刻の揺れを毎回の挿入・削除へ変換しないでください。
- 無音補完とデバイスの取得不能期間は別扱いです。切り替え時は保留音声と無発話を区切り、変換器とVAD状態を再構成します。
- 最初の発話までの冒頭は末尾1秒のリングバッファで常時短縮します。発話開始以降は設定した短縮基準（5秒・10秒・30秒、既定5秒）未満を保持し、基準以上は先頭・末尾を各0.5秒保持します。224 msの発話前保護・320 msの発話後保護があるため、検出位置の直前には1秒に加えて保護フレームが残る場合があります。
- 冒頭のデバイス切り替えは次の実音声到着時に旧区間の保留を破棄し、境界をまたぐプリロールを保存しません。切り替え後に音声が一度も来なければ、最後に取得できた区間の末尾を最大1秒保存します。取得不能時間はPCMやカット時間へ加算しません。
- 発話未検出の表示は正常に取得・確定した録音の完了画面に出します。不確かな端数を保持した場合は発話ありとして扱い、エラーや取得サンプル0の場合には発話未検出と断定しません。設定・履歴のスキーマは変えず、未検出フラグは永続化しません。
- `RecordingSession`のキューは容量制限付きです。上限超過時には黙ってデータを捨てず停止します。
- 上限120分は保存音声長ではなく単調増加時計による実経過です。監視は音声の到着と独立しています。
- 終了予約は同じ監視で録音開始から1～120分を判定します。`RecordingSession.TrySetScheduledStop`は経過済みの指定を明示確認なしでは適用せず、以前の予約を維持します。予約はセッション限りで、設定・履歴JSONに予約分数は保存しません。
- `OggOpusFinalizer`は使用ライブラリの不正な空終端パケットを補正し、pre-skip・最終granule・CRCを設定します。単なる余分な処理として削除しないでください。

詳細と採用バージョンは[技術決定](docs/technical-decisions.md)を参照してください。

## 検証

ローカルMCPの構成・接続・EXE検証は[MCP連携](docs/mcp.md)、実装計画は[MCP計画](docs/mcp-plan.md)を参照してください。`RecordingController`がUIとMCP共通の録音・確定・履歴保存を管理します。

### 自動テスト

```powershell
./scripts/dev.ps1 test
```

通常の自動テストは実機録音を開始しません。変更箇所に応じて、境界値・時刻・停止・確定・データ保存の異常系を追加してください。

2026年11月3日の終了予約追加後の確認結果は77件成功（Core 21件・Integration 56件）です。予約停止・変更・解除・経過済み指定・範囲外拒否と、停止後の確定・スリープ解除を含みます。最新の件数・結果は実行出力と[検証記録](docs/verification.md)を優先してください。

### 単体EXEと依存DLL

```powershell
./scripts/dev.ps1 smoke
./scripts/verify-bundle.ps1
```

Smokeは埋め込みモデルの推論と合成音の保存・デコードを行います。`verify-bundle.ps1`はEXEだけを日本語・空白パスへコピーし、新規展開先からONNX・VC++をロードしたこと、.NETのコアが埋め込みであること、DLLのハッシュ一致を検証します。

Windows APIの初期化確認も可能です。出力デバイスを初期化しますが、音声取得は開始しません。スリープ抑止要求はこの確認中だけ取得・解除します。

```powershell
./artifacts/smoke/VoiceKeep.Smoke.exe --check-guards ./artifacts
```

### 加速負荷試験

```powershell
./artifacts/smoke/VoiceKeep.Smoke.exe --soak silence ./artifacts/soak-silence
./artifacts/smoke/VoiceKeep.Smoke.exe --soak speech ./artifacts/soak-speech
./artifacts/smoke/VoiceKeep.Smoke.exe --soak mixed ./artifacts/soak-mixed
```

各条件で120分相当の合成入力を実モデル・実エンコーダーへ流し、出力時間・メモリ・CPU・自動停止を`soak-report.json`へ記録します。発話ラベルとサンプル時計を制御する試験であり、実時間120分の録音や発話検出精度の評価を代替しません。

同一ライブラリによる往復デコードだけでは、Ogg形式の不正を見逃したことがあります。保存形式を変える場合は、CRC・ページ・パケット・終端のテストと、独立したデコーダーでの確認を組み合わせてください。FFmpegは開発時の診断用途で、アプリに同梱しません。

### 実機確認とデータの分離

- [音声テスト](docs/audio-test.md)
- [トレイ・設定・履歴](docs/operations-test.md)
- [デバイス切り替え](docs/device-test.md)
- [最終確認](docs/final-checklist.md)・[受け入れ対応表](docs/acceptance-status.md)
- [終了予約の操作確認](docs/operations-test.md#終了予約の操作確認)

GUIの設定・履歴は、次の引数でテスト用ディレクトリへ分離できます。

```powershell
./artifacts/app/VoiceKeep.App.exe --data-directory ./.build/ui-test-data
```

これは設定・履歴だけの分離です。実機録音の保存先も別途テスト用フォルダーへ変更してください。診断ログは通常の`%LOCALAPPDATA%/VoiceKeep/logs`へ出力されます。利用者の会議を自動で録音せず、用意したテスト音源で確認してください。

実時間120分と配布先での最終確認は、現時点では未完了です。配布先の最終確認は利用者が最後に実施する方針です。

## 発行と配布物の作成

```powershell
$version = '1.0.0'
./scripts/dev.ps1 publish -OutputDirectory "artifacts/app-$version"
./scripts/dev.ps1 smoke
./scripts/verify-bundle.ps1
./scripts/prepare-release.ps1 -Version $version
```

発行は`win-x64`、self-contained、single-file、ネイティブDLLの一時展開を指定しています。既定の`publish`出力は`artifacts/app`ですが、`prepare-release.ps1`は`artifacts/app-<version>`を読むため、上記のように出力先を合わせてください。

Appの製品版数にはGitのコミットIDを自動付加しません（`IncludeSourceRevisionInInformationalVersion=false`）。`prepare-release.ps1`でEXEのProductVersionと指定版数を厳密に照合します。

生成されるZIP：`artifacts/release/VoiceKeep-<version>-win-x64.zip`

内容は`VoiceKeep.exe`、利用ガイド、確認手順、`LICENSE`、`SHA256SUMS.txt`です。GitHub Releasesには、発行したEXEを`VoiceKeep-<version>-win-x64.exe`という名前で一つだけ添付します。ZIPはローカルでの確認用です。作業フォルダー全体をアップロードしないでください。版数変更時はAppの`.csproj`、画面の表示、[配布用ガイド](docs/release-guide.md)、関連するスクリプトの既定版数も揃えます。

## モデル・ネイティブ資産の更新

- VADモデルの取得元・固定コミット・SHA-256は[技術決定](docs/technical-decisions.md)に記録しています。
- VC++の取得元・版数・SHA-256は[マニフェスト](assets/native/vc-runtime-manifest.json)に記録しています。
- `verify-native-assets.ps1`で固定した4 DLLを検証し、`Directory.Build.targets`でEXEへ含めます。
- 更新時は入力条件・ABI・対応アーキテクチャ・再配布条件を確認し、資産、マニフェスト、ロックファイル、第三者ライセンスを必要に応じて更新します。システムフォルダーのDLLを配布用として流用しないでください。

本体コードはルートの[LICENSE](LICENSE)に定めるMITライセンスです。配布ZIPにも含めます。第三者資産にはそれぞれのライセンス・通知が適用されます。

## 公開前の個人情報確認

- `.build/`・`artifacts/`・`bin/`・`obj/`・PDBにはローカルパスや診断情報が含まれ得ます。Gitの公開対象から除外します。
- 録音、`.opus.partial`、設定、履歴、ログ、クラッシュダンプ、ローカル資格情報も公開しません。
- `Directory.Build.props`の`PathMap`でビルド元を`/_/`へ写像し、DLLやEXEのデバッグ参照に実ユーザーのパスを残さない構成にします。
- 文書と公開用バイナリは、現在のユーザー名・ホームディレクトリ・リポジトリの絶対パスを確認します。バイナリはUTF-8とUTF-16の両方を対象にします。
- `.gitignore`は既に追跡されたファイルや過去のコミットを消しません。Git初期化後は公開対象・コミット履歴も確認してください。
- 0.3.1以前のローカル配布物にはビルド元パスが残っていたため、公開用には匿名化を確認した0.3.2以降を使用してください。

## 文書の更新

動作を変更したらREADME、技術決定、該当テスト手順を更新してください。検証結果は`docs/verification.md`、受け入れ状況は`docs/acceptance-status.md`へ記録し、自動テスト・加速試験・実時間試験・利用者報告を区別します。
