# KotorinToys 向け検証版の配布

KotorinToys は検証版を含む最大の版を選択します。GitHub の公開画面で ZIP だけを先に公開すると、旧版に管理用セットアップがあっても導入できなくなります。管理対象の間は、下記の公開スクリプトを使用します。単体 MSI が必要な場合のローカル生成用 `Publish-Release.ps1` は GitHub に送信しません。

1. 公開専用の作業ツリーで版を合わせ、全体ビルドとテストを実施します。KotorinToys の検証済みソースを別に用意します。v0.1.16 の作成時には KotorinToys v0.1.29 を使用しました。
2. `pwsh -File tools/Build-ManagedInstaller.ps1 -KotorinToysRoot <本体のソース>` を実行します。最終行に表示される assets ディレクトリを以下の引数に指定します。生成時に自動検査します。管理用 EXE、製品別の JSON、SHA256SUMS の3ファイルだけが対象です。
3. `pwsh -File tools/Test-ManagedReleaseChecks.ps1 -Assets <assets>` で正常系と欠落・改変時の拒否を確認します。公開差分、署名区分、配布ファイルとリリース本文を点検します。
4. 公開承認後、公開用コミットを main と同じ版の軽量タグに反映し、手元の HEAD と一致することを確認します。公開本文は作業ツリー外に用意します。
5. `pwsh -File tools/Publish-ManagedRelease.ps1 -Assets <assets> -NotesFile <本文> -Publish` を実行します。-Publish を付けない場合は手元の検査のみです。GitHub CLI を使い、下書きで名前・件数・状態・サイズ・SHA-256 を再照合してから検証版として公開します。失敗時は下書きや公開状態を確認し、既存の版を上書きしないでください。
6. 公開ファイルを空の別フォルダーに再取得して照合します。KotorinToys の公開情報一覧に版が反映された後に、アプリを正常終了し、KotorinToys の一覧から導入と版を確認します。新旧の同時起動は避けます。

手動公開や他のツールによる直接公開には、このスクリプトの事前検査は適用されません。
