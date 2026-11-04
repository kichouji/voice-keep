# アプリケーションアイコン

2026年11月4日に利用者が比較案の2つめ「V＋波形」を採用した。青〜青緑の角丸タイルと白い波形で、VoiceKeepのVと音声を表す。

- `VoiceKeep.png`：内蔵画像生成ツールで作成し、利用者が選択した透過PNG原画。外部の素材は使用していない。
- `VoiceKeep.ico`：原画を縮小・形式変換したWindows用アイコン。16・20・24・32・40・48・64・128・256ピクセル、32ビット透過、各サイズはPNGフレーム。
- EXEのアイコンとWPFリソースに同じICOを埋め込み、メイン画面・履歴・ライセンス画面・トレイで使用する。原画PNGの外部ファイル配置は実行時に必要ない。

リポジトリのルートからWindowsのPowerShellで再生成できる。追加パッケージや画像生成APIは不要。

```powershell
./scripts/build-icon.ps1
```

原画の生成プロンプト（内蔵ツール、透過背景指定）：

> Use case: logo-brand. Create ONE polished Windows desktop application icon concept for VoiceKeep, an offline system-output audio recorder, concept B: V + waveform. A bold clean white continuous audio waveform whose central dip forms a distinctive letter V, seamlessly one unified angular yet gently rounded mark, on a blue-to-teal rounded square tile. Minimal geometric graphic design, crisp vector-like edges, generous negative space, clearly recognizable silhouette at 24 pixels, restrained gradient. Front-on flat icon, centered, square canvas, icon occupies 80 percent, fully transparent outside the rounded tile. No microphone, no extra letters, no text, no watermark, no presentation board, no extra objects. The V should read clearly as a monogram and an audio signal, simple enough for a tray icon. This is an exploration candidate for comparison with other concepts.
