# SDKなしの別Windowsでの確認

この補助キットは製品ZIPの外に置きます。製品の起動にキット・SDK・Pythonは不要です。キットを準備しただけではSDKなし環境の合格にはなりません。

1. SDKを入れていない別のWindows x64 PC/VMへ、対象の製品ZIPと補助キットZIPをコピーします。SDKを削除して既存の開発環境を変える必要はありません。
2. 補助キットZIPを新しいフォルダーへ全体展開します。Windows標準の64bit Windows PowerShell 5.1でそのフォルダーへ移動します。管理者権限・SDK・Python・ネット接続・実行ポリシー変更は使いません。スクリプトを実行できない場合は制限を解除せず、その旨を知らせてください。
3. 実際にSDKを入れていない端末であることを確認して、次を実行します。`-ConfirmSdkFreeEnvironment`はその確認を記録する指定です。

```powershell
.\Test-SdkFreeWindows.ps1 -PackageZip 'C:\path\GameLibrary-win-x64-candidate.zip' -ConfirmSdkFreeEnvironment
```

標準SDKディレクトリ、DOTNET_ROOT指定、PATH上のdotnetに隣接するSDKを調べ、開発Windowsのインストール識別子SHAとも比較します。SDKを検出した場合・同じWindowsだった場合は、合格にせずアプリを起動しません。任意の隠れた独自SDK配置を網羅的に否定する検査ではないため、端末の確認と検査範囲を結果に分けて保存します。端末識別子の原値は出力しません。

ZIP/manifest/全配布ファイルをSHA照合し、既存管理領域に触れず、新しい `%LOCALAPPDATA%\GameLibraryNext-SdkFree-Evidence\run-*` 内へ展開します。同梱の生成MP4コピーを使い、実WPFを最小化・非前面で起動して16の制御試験、正常終了、実DBと各SHAを保存します。ネット取得や既存のゲーム実行は行いません。結果JSONの `passed` はこの試験範囲、`sdkFreeProof` は別端末・SDK確認を含む条件です。物理IME、前面フォーカス、ファイル選択、ゲーム音量、外部再生、性能、全受入試験の合格には含みません。

表示された `result.json` と同じrunフォルダーを保持してください。失敗もそのフォルダーに残し、同じ場所へ上書き再実行しません。容量が必要なため、空き1GiB以上を推奨します。後からアプリを通常起動するときは、製品ZIPを別の新しいフォルダーへ展開して `GameLibrary.Windows.exe` を使い、製品ZIPの `docs/first-use-ja.md` を参照してください。

開発者側でキットを再生成する場合は、ソースから次を実行します。

```powershell
.\scripts\Build-SdkFreeKit.ps1 -PackageDirectory 'D:\path\candidate'
```

`-PreflightOnly`は環境とZIP照合だけを保存し、アプリを起動しません。`-DevelopmentTest`は開発端末でキット自体を確認するための指定で、実WPFが成功しても `sdkFreeProof=false` に固定します。
