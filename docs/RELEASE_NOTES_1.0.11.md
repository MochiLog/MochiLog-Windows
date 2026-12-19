# MochiLog Windows 1.0.11

## 日本語

- 保管庫の解析ログを1文字も端折らず完全可逆のまま超高圧縮（Brotli＋端末・月別 Solid パック）で保存できるようになりました。既存の非圧縮ログも自動で安全に圧縮移行されます。
- 保存期間と容量上限に「無制限」を追加しました（新規利用時は保管オン・圧縮オン・期間無制限・容量無制限が初期設定になり、既存のユーザー設定は維持されます）。
- 保管庫から特定の日だけ選んで削除する際のパック再圧縮や、選択したログの標準 ZIP エクスポートに対応しました。
- 再送・自動修復・他端末への暗号化共有時は展開済みの原本ログをそのまま使用します。

Windows 11用です。通常は MochiLog-Windows-Setup.exe をお使いください。旧版の自動更新用に同じ内容のファイルを旧名称でも提供しています。Pythonの別途インストールは不要です。インストーラーにAuthenticode署名はありません。

## English

- Added 100% lossless ultra-compact archiving (Brotli + per-device monthly solid packs) for stored analytics logs without stripping any data. Existing uncompressed archives are safely migrated in the background.
- Added "Unlimited" options for retention period and storage limit (enabled with compression on and unlimited defaults for new setups, while preserving existing user settings).
- Added re-packing on per-day selective deletion and standard ZIP export of original logs alongside folder export.
- Resend, automatic repair, and encrypted cloud log sharing transparently use the full original log bytes.

Requires Windows 11. Download MochiLog-Windows-Setup.exe. The identical installer is also available under its legacy name for older updaters. No separate Python installation is needed. The installer is not Authenticode-signed.
