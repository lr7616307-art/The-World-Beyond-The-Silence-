# Multi-source library: what exists and what to check on a phone

Branch `claude/telegram-audiobook-bay` (Parts A–J). **The latest recorded CI build passed, but nothing has been verified on a physical device yet.** `main` does not contain this branch's multi-source work.

## Latest automated build (2026-12-09)

- Commit: `7305af63550e57cdc76286a779e4cb1c003e6bb6`.
- [GitHub Actions run #201](https://github.com/lr7616307-art/The-World-Beyond-The-Silence-/actions/runs/48231598465): success.
- .NET tests: **749 passed, 0 failed, 0 skipped**.
- Rust unit tests: passed.
- Native and Android APK jobs: ARMv7 and ARM64 both passed.
- ARMv7 lab APK: 30,072,878 bytes; [download artifact](https://github.com/lr7616307-art/The-World-Beyond-The-Silence-/actions/runs/48231598465/artifacts/16249534502).
- ARM64 lab APK: 31,289,040 bytes; [download artifact](https://github.com/lr7616307-art/The-World-Beyond-The-Silence-/actions/runs/48231598465/artifacts/16249824255).

The APKs use application ID `org.libationmobile.lab` and a lab signing identity. The workflow checks that each APK contains only its intended native ABI. CI does not install the APK on a physical phone or prove real-account, storage, notification, download or playback behavior. Keep every phone-checklist item below unchecked until it is actually performed.

## What was added

| Area | Behaviour |
| --- | --- |
| Library views | Audible, Telegram and the current Audiobook Bay-labelled third view. One Sync icon syncs the configured sources; search icon searches the active view. Generic torrent/magnet import is a separate manual Add Torrent action. |
| Telegram | Phone → code → optional 2FA login. Pick chats, scan all history (paged, resumable, flood-wait aware). Metadata only until you tap download. Protected (no-save) media is never downloaded. |
| Torrent | Add a magnet link or `.torrent` file. Audio files picked automatically (samples/junk skipped). Stops sharing when finished. |
| Downloads | Shared pipeline: free-space check, file-level resume, archives (zip/rar/7z) extracted then deleted (setting), result becomes one multi-track book in a `Telegram/` or `Torrent/` folder. |
| Playback | Multi-track books play as one timeline (seek, chapters from tracks, position survives restart). |
| Matching | Exact id → identical file set → normalised title/author/length. Ambiguous = "Needs review", never merged. Audio already on the device is reused instead of downloaded again. |
| Failure isolation | One source failing (offline, signed out, flood wait) never removes another source's books. |

## One-time setup for Telegram

Telegram login only works if the build contains the app's keys.

1. Sign in at https://my.telegram.org → **API development tools** → create an app → note `api_id` and `api_hash`.
2. Repository **Settings → Secrets and variables → Actions** → add `TELEGRAM_API_ID` and `TELEGRAM_API_HASH`.
3. Run the Android workflow again and install the new APK.

Without them the Accounts card says "Telegram is not configured in this build" and the rest of the app still works.

## Phone checklist (Android 10 and newer; ARMv7 first)

Install: [ ] APK installs over the previous version and starts. [ ] Existing Audible library, imports and playback position are unchanged.

Library: [ ] Three tabs switch without lag. [ ] Search icon works on each tab. [ ] Sync icon shows a per-source summary.

Torrent (works without any keys): [ ] Add a public-domain magnet link (e.g. a LibriVox torrent). [ ] Card appears; tap ⇩. [ ] Progress shows in Settings → Downloads. [ ] Force-close mid-download, reopen, tap ⇩ again: it continues. [ ] Finished book plays; ▶ seeks across tracks. [ ] Add a `.torrent` file the same way. [ ] Remove deletes card and audio.

Telegram (needs the keys): [ ] Connect: phone, code, password if asked. [ ] Choose chats, scan, watch the progress text. [ ] Switch app away and back during a scan. [ ] Tap ⇩ on a single MP3, a multi-file book and a ZIP. [ ] Download folder shows a `Telegram/` subfolder. [ ] Remove keeps the card, frees the audio.

Matching: [ ] Import a book by hand, scan a chat with the same title, Sync: the card shows ▶ without downloading.

Resources: [ ] Start-up time is not noticeably slower than before. [ ] No crash when low on storage (download fails with a message).

Report anything that fails with the Diagnostics log (Settings → Copy log).

## Current UI/roadmap note

The multi-source plan's original Part E describes a Torrent tab, but the current XAML labels the third Library view Audiobook Bay and exposes generic torrent import through the separate Add Torrent flow. This difference is recorded here so the UI is not misrepresented during acceptance. The release-hardening work did not extend the Audiobook Bay site connector; use the generic torrent transport only for material you are authorized to obtain.

## Known limits

- A "Needs review" card has no resolve button yet; it can still be downloaded normally.
- Telegram archives hide their contents until downloaded, so they match by title only.
- Magnet links need peers; with none, the download stops with "Could not get the torrent details".
- Password-protected archives fail with a clear message; there is no password prompt.
- APK size: ARMv7 28.1 → 29.2 MB, ARM64 29.4 → 30.5 MB compared with `main`.
