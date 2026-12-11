# MochiLog Windows 1.0.8

## 日本語

・OSペアリング等の失敗時にコレクターの終了コードが正常終了（0）として返ってしまう不具合を修正し、エラーを正確に検知できるようにしました。
・Watchログや旧形式のキュー配置を含む正当なキュー階層を受領完了処理で拒否してしまう不具合と、既配信キー不一致による再ダウンロード反復を解消しました。
・他端末の強制再送マーカー（`.force-resend`）がクラウドログ共有（`Shared::`）転送に波及しないよう分離しました。
・USB修復（管理者昇格実行）がWindowsのJob Object権限仕様（`ERROR_ACCESS_DENIED`）で必ず失敗する不具合を修正し、再起動直後のリトライ処理も改善しました。
・日本語Windows環境（CP932）等で絵文字を含む端末名やUTF-8出力が文字化け・破損する不具合を修正しました。
・転送サーバー・収集処理・UI間の状態アクセス排他制御を強化し、並行操作時のクラッシュや未処理例外を防止しました。
・トレイ常駐・最小化状態からの復帰、自動アップデート通知の再表示、サインイン直後のトレイアイコン登録リトライ、デバッグログ削除時のiPhone側ログ・クラッシュ情報の一括削除、診断ログ出力からのハードウェアUDID除外などを改善しました。

既存のペアリングと保存済みログを引き継ぎます。対応環境はWindows 11です。
Pythonは同梱しています。インストーラーにはAuthenticode署名がありません。

## English

• Fixed an issue where collector CLI failures exited with status code 0 instead of propagating non-zero exit codes.
• Fixed a queue deadlock where `ArchiveAcknowledged` rejected valid Watch, proxied Host, and flat queue paths, and aligned delivered-log key matching to prevent repeated re-downloads.
• Scoped `.force-resend` markers strictly to each device's own queue so they never affect cloud-shared (`Shared::`) transfers.
• Fixed UAC-elevated USB repair failing with `ERROR_ACCESS_DENIED` due to Job Object attachment across integrity levels, and added retry handling immediately after USB device restart.
• Fixed UTF-8 / CP932 encoding mismatches between the bundled Python collector and C# host that could corrupt emoji device names and plist output on Japanese Windows.
• Hardened `CompanionState` locking across the transfer server, collector, and UI pages, and guarded settings handlers and file sharing flags against crashes and sharing violations.
• Improved tray-to-window restoration from minimized state, deferred update prompts after UI release, tray icon registration retries at sign-in, full cleanup of synced phone debug logs and crash logs on deletion, and replaced hardware UDIDs with `PhysicalDeviceId` in diagnostic traces.

Existing pairings and stored logs are preserved. Requires Windows 11.
Python is bundled. The installer is not Authenticode-signed.
