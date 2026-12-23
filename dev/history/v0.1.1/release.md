LAN 内の PC やスマホから届く映像を切り替えて合成できます。KotorinToys の一覧から LanCamera をインストールできるようになりました。

[アプリの概要・使い方（README）](https://github.com/KotorinChunChun/LanCamera/blob/main/README.md)

## ダウンロード

Windows 11 x64 用です。.NET 10 デスクトップ ランタイムと ASP.NET Core 10 ランタイムを同梱しています。

- `LanCamera-0.1.1-setup.exe` は KotorinToys 管理用です。直接実行して現在のユーザー用にインストールすることもできます。
- `LanCamera-packages.json` は KotorinToys が利用する配布台帳です。
- `SHA256SUMS` でダウンロードしたファイルの SHA-256 を確認できます。

セットアップは未署名です。[Microsoft Edgeでのダウンロード手順（未署名のインストーラーを含む）](https://github.com/KotorinChunChun/KotorinToys/blob/main/docs/github-release-download-edge.md)

## インストール・更新

KotorinToys v0.1.28 のアプリ一覧で LanCamera を選び、「インストール」を実行します。インストールだけでは撮影は始まりません。画面を初めて開くと、接続されたカメラで撮影を始めます。

全ユーザー用の MSI とは別の場所にインストールします。MSI 版や開発版を使用中の場合は、先にトレイから終了してください。同時起動は避けてください。

## 確認範囲・制限

- 管理用セットアップの新規導入、同じ版の再導入、画面表示、停止、削除を確認しました。
- 仮想カメラのシステム登録やファイアウォール設定の変更は行いません。会議アプリへの出力には登録済みの仮想カメラが必要です。端末間の受信にはネットワークの許可が必要になる場合があります。
- この配布版では実カメラでの端末間配信、旧 MSI 版からの設定移行は未確認です。

## 主な変更

- KotorinToys から起動、状態確認、画面表示、正常終了ができます。
- 無表示で起動した場合は画面を開くまで撮影と通信を待機します。
- 別の PC から届く映像の遅延表示と、フレームの到着順による損失判定を修正しました。

## 関連リンク

[使い方](https://github.com/KotorinChunChun/LanCamera/blob/main/README.md) ／ [不具合の報告](https://github.com/KotorinChunChun/LanCamera/issues)
