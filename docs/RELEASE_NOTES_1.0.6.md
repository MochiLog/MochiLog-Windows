# MochiLog Windows 1.0.6

## 日本語

・修正版のMochiLog（iOS/iPadOS）と接続した際、保管庫に残っている過去の解析ログを端末ごとに1回だけ自動で再送キューへ投入する仕組みを追加しました。両方をアップデートしておくだけで、欠落していた初使用日（DOFU）の復元や、過去分キャッシュが誤った日付で保存されていた記録の自動修復が手間なく完了します。
・手動での再送や繰り返し再送を行っても安全に処理されるよう、転送ハンドシェイクと自動休止の判定を強化しました。

既存のペアリングと保存済みログを引き継ぎます。対応環境はWindows 11です。
Pythonは同梱しています。インストーラーにはAuthenticode署名がありません。

## English

• Added automatic one-time requeueing of archived analytics logs per device when connecting with an updated MochiLog mobile app, so missing first-use dates (DOFU) and earlier stale-cache date mismatches are repaired automatically without manual steps.
• Hardened transfer capability handshakes and daily pause gating so both automatic and repeated manual resends remain idempotent and safe.

Existing pairings and stored logs are preserved. Requires Windows 11.
Python is bundled. The installer is not Authenticode-signed.
