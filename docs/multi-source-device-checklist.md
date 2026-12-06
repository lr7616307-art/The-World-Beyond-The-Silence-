# Multi-source library: what exists and what to check on a phone

Branch `claude/telegram-audiobook-bay` (Parts A–J). Everything below is built and covered by automated tests
(712 passing in CI), but **nothing has been verified on a device yet**. `main` does not contain any of it.

## What was added

| Area | Behaviour |
| --- | --- |
| Library tabs | Audible, Telegram and Torrent tabs. One Sync icon syncs all sources; search icon searches the active tab. |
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

## Known limits

- A "Needs review" card has no resolve button yet; it can still be downloaded normally.
- Telegram archives hide their contents until downloaded, so they match by title only.
- Magnet links need peers; with none, the download stops with "Could not get the torrent details".
- Password-protected archives fail with a clear message; there is no password prompt.
- APK size: ARMv7 28.1 → 29.2 MB, ARM64 29.4 → 30.5 MB compared with `main`.
