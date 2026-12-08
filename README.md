# GameLibrary

Windows向けの個人用作品ライブラリです。SQLiteに作品・版・保管物・配置・各動画の固定IDとタグを保存します。旧GameLibrary.Net8の管理情報を読み込まず、空のDBから登録できます。

Workuploadの取得は背景で自動チェックから保存まで進み、配布先でのクリックは不要です。保存後は容量・SHA-256を検証して自動登録し、展開前でも一覧に表示します。展開を予約していれば続けて処理します。

現在は開発検証版です。実サービスの全取得工程、最新画面の全操作、SDKなしの別Windows環境、最終配布条件の確認が残っているため、完成版とはしていません。

自己完結型の Windows x64 版は .NET SDK 10.0.302 でビルドできます。

ダウンロード画面では、同じ一覧URLの重複・連続する期間を Ctrl または Shift で複数選択し、「選択した期間を統合」を実行できます。取得済みファイルと進捗を引き継いだ新しい取得工程を作成します。

- [初回利用・主要操作](docs/first-use-ja.md)
- [バックアップと復旧](docs/recovery-ja.md)
- [English first-use guide](docs/first-use-en.md)
- [配布候補の展開と動画ツール設定](docs/distribution-ja.md)
- [SDKなし別Windowsの補助検証手順](docs/sdk-free-check-ja.md)

実行ファイルをダブルクリックすると、管理領域を `%LOCALAPPDATA%\GameLibraryNext` に作ります。ゲーム・動画・アーカイブの入力元を選択して登録してください。新しい管理領域、展開先、ダウンロード保管先を旧アプリの管理領域と分離して使います。

任意の管理領域で起動する場合は、ショートカットのリンク先を次の形式にします。

```text
"C:\path\GameLibrary.Windows.exe" --data-root "D:\GameLibraryNext\management"
```

自動整理と旧版の自動削除は無効です。登録元のアーカイブは通常のバックアップでも別途保管してください。

## ソースからのビルド

```powershell
dotnet publish src/Library.Windows/Library.Windows.csproj -c Release -r win-x64 --self-contained true -p:RuntimeFrameworkVersion=10.0.10 --output artifacts/publish
```
