# VØRATH multi-source plan (Telegram + torrent/magnet) — branch `claude/telegram-audiobook-bay`

Base: commit `af085a925c76c314bdb00109bdea4a775fef0c89` ("Keep genre and description in search", Actions run #90, all green).
Rule: every Part ends with green CI (tests + ARMv7 + ARM64) and a short note of what is NOT device-verified.
Rule: Audible behaviour must stay identical until Part J. Existing data (library.json, queue, settings, playback positions) must load unchanged.
CI is the only compiler; run `gh workflow run android.yml --ref claude/telegram-audiobook-bay` if a push does not trigger it.

## 0. Scope decision (confirmed by the user)
- IN: Telegram connector, shared multi-track audiobooks, shared archive extraction, generic torrent/magnet transport, library tabs, universal settings, sync coordinator.
- OUT (assistant's decision, independent of whether a login is needed): an Audiobook Bay site scraper/login connector. Its catalogue is overwhelmingly unlicensed copies; the assistant will not build it. A neutral "Add magnet link / .torrent file" import (user supplies the link) covers legitimate torrents (public-domain, LibriVox, own files).
- Telegram: only the user's own account and chats they selected; protected (no-forward/no-save) media is never downloaded.

## 0.1 Decisions confirmed by the user (2026-12-06)
1. Scope: Telegram + shared infrastructure + generic magnet/.torrent import. No Audiobook Bay site connector.
2. Telegram login is simple for the end user: phone number -> code -> (2FA password only if the account has one). The app's own api_id/api_hash (one-time, from my.telegram.org, created by the owner) are injected at build time from GitHub Actions secrets `TELEGRAM_API_ID` and `TELEGRAM_API_HASH` and compiled into the build; never committed, never typed in the app. If the secrets are missing, the Connect button shows 'Telegram is not configured in this build'.  (Supersedes the earlier 'paste keys in settings' answer.)
3. First scan of a selected chat: ALL available history. Must therefore be paged (e.g. 100 messages per request), resumable via a per-chat checkpoint, cancellable, with visible progress ("chat X: 4,200 messages checked"), flood-wait aware, and must never block the UI thread.
4. Defaults accepted: download only on Download tap; "Needs review" for uncertain groups; separate cards per source with shared local audio; search icon searches active tab; stop seeding after download; delete archives after successful import.

## 1. Conflicts with existing logic found in the code (must be solved, not ignored)
| # | Existing behaviour | Conflict | Resolution |
|---|---|---|---|
| 1 | `IsProviderCatalogueEntry` + `provider:` ids (30 uses) mean "Audible catalogue item" | New sources would be treated as Audible by sync, link, dedupe, remove | Add `Source` (Audible/Telegram/Torrent/Local) to `Audiobook`; old records default to Audible if provider-flagged else Local. Keep `provider:` ids for Audible; new ids `telegram:<chat>:<msg>`, `torrent:<infohash>`. Every Audible-only code path gets an explicit `Source == Audible` guard. |
| 2 | `LibrarySyncService` rewrites provider entries from one remote catalogue and drops missing ones | Would delete Telegram cards | Sync is per source; each source only touches its own ids. |
| 3 | `LinkImportedBooksToAudibleAsync`, `MergeDuplicateLocalBooksAsync` (size + title/name) | Merges unrelated books; breaks with multi-track | Link only to `Source==Audible`; duplicate key becomes content hash/size-set of the whole media set, never a single track size. |
| 4 | `Audiobook.AudioFilePath` (one file), `FileSizeBytes`, `PlaybackPositionMilliseconds` | A book may have N tracks | Add `Tracks` (ordered list: path, duration, size) + `CurrentTrackIndex`; single-file books keep using `AudioFilePath` (tracks empty). Position stays book-level ms for old data. |
| 5 | Player: `SetMediaItem(MediaItem.FromUri(...))`, `PlaybackRecoveryStore` stores one path | Multi-file playback | ExoPlayer playlist (`SetMediaItems`) + store track index; single-file path unchanged. Chapters = embedded markers or track boundaries. |
| 6 | `DownloadQueueWorker` = HTTP/Rust/AAXClean pipeline keyed by `AudiobookId` | Telegram/torrent are other transports | `IDownloadTransport` per source behind the same queue/status model; one global slot count (existing 1–5). Audible transport = current code moved behind the interface, no logic change. |
| 7 | Files are published to a user SAF folder (`content://`), played by reference | Archive extraction and torrent engines need real file paths | Work in app private storage, then publish the whole book folder to the SAF folder (extend `StorageFolderAudioDownloadPublisher` from one file to a file set). |
| 8 | Remove on Audible title = "forget on device" | Same rule must hold per source | Telegram/torrent remove = delete private copy / forget reference; never delete user files. Telegram card returns to "Download". |
| 9 | Home "Your audiobooks" shows every playable book; Audible tab shows catalogue | New tabs must not duplicate cards | Home stays the single playable list (all sources). Library tabs show source catalogues only; a card shows Play when a local media set exists. |
| 10 | Notifications/foreground service handle HTTP downloads | Telegram/torrent long jobs | Reuse the same notification service; add recovery tests per transport. |
| 11 | ARMv7 (Redmi 9i), min SDK 29, .NET 10 Android AOT | New libs may break trimming/AOT/size | Each library is added in its own Part with an APK-size and ARMv7 smoke check before continuing. |
| 12 | Generated x:Name fields may be null | New XAML | Always `ResolveControl(...)`. |

## 2. Parts (each can be done in a separate session)

### Part A — Source-aware model + migration (no UI change)
Files: `Core/Audiobook.cs`, `JsonLibraryRepository.cs`, `LibrarySyncService.cs`, `MainViewModel.cs` (guards), tests.
Do: add `AudiobookSource` enum, `Source`, `SourceId`; migration on load; Audible guards from table rows 1–3; tests proving old JSON loads identically.
Done when: all existing tests pass unchanged + new migration tests; app behaves exactly as before.

### Part B — Multi-track books and playlist playback
Files: `Core/Audiobook.cs`(Tracks), `AudiobookFileImportService.cs` (import a folder of tracks as one book), `Android/AndroidLocalAudioPlaybackService.cs`, `AndroidLocalAudioPlayer.cs`, `PlaybackRecoveryStore.cs`, chapter service, UI player seek/chapters.
Do: ordered tracks, playlist playback, resume (track index + position), chapter list from tracks/markers; single-file path untouched.
Done when: 1 M4B, 1 MP3, 30 MP3 tracks all play, seek across tracks, resume after restart (unit tests + device checklist).

### Part C — Shared archive extraction
New project `Libation.Mobile.Archives` (SharpCompress, version pinned, checked for ARMv7 AOT + APK size delta).
Do: safe extract (zip-slip guard, size limit vs free space, nested depth 2, password-required error, ignore nfo/samples), keep archive until import succeeds; then universal "delete archive after import" setting.
Done when: tests for normal/damaged/encrypted/unsafe-path/nested archives.

### Part D — Transport abstraction + universal settings
Files: `DownloadQueueWorker.cs`, `DownloadQueueItem.cs` (add Source, Transport, Stage), `DownloadSettings.cs`, Settings UI.
Do: `IDownloadTransport`; Audible transport = existing code; stages Queued/Resolving/Downloading/Verifying/Extracting/Importing/Ready; global slots 1–5 across all sources; settings split Universal / Audible / Telegram; source subfolders (`Audible/`, `Telegram/`, `Torrent/`) with existing books untouched.
Done when: all existing queue tests pass; Audible parallel/pause/resume unchanged.

### Part E — Library UI: tabs, icons, account cards
Do: Library header "LIBRARY"; equal tabs Audible | Telegram (| Torrent); Sync and Search as icon-only buttons; per-tab local search; three independent account cards (Audible existing, Telegram, none for torrent); same card + details components.
Done when: Audible tab identical in behaviour; empty Telegram tab shows "Connect Telegram".

### Part F — Telegram account
New project `Libation.Mobile.Telegram` (WTelegramClient, pinned). api_id/api_hash entered by the user in Telegram Settings (see 0.1). Phone → code → optional 2FA. Session stored encrypted with `AndroidSecretStore`. Connect/disconnect independent of Audible.
Done when: login/logout/restart works on device (cannot be proven by CI).

### Part G — Telegram chat selection + catalogue
Do: Telegram Settings → choose channels/groups; initial scan range (user choice); per-chat message checkpoint; parse audio/archives/captions/covers; metadata priority: embedded tags (ATL) → caption → filename → manual edit; group tracks only with strong evidence (same media group / clear numbering), else "Needs review"; metadata-only cards.
Done when: parser unit tests on sample captions/filenames; inaccessible chat shows error, others continue.

### Part H — Telegram download transport
Download media with resume, respect content protection, size/space check, extract archives via Part C, import via Part B, publish via row 7.
Done when: single MP3, multi-MP3, ZIP downloads become one playable card.

### Part I — Torrent/magnet transport (generic)
MonoTorrent pinned (stable 3.0.2 unless ARMv7 test says otherwise). Add via magnet link or .torrent file only. File selection (skip samples), verify pieces, resume data persisted, stop seeding after finish (setting), then Part C/B import.
Done when: public-domain test torrent downloads, pauses, survives app kill.

### Part J — Sync coordinator + matching
One Sync icon: per-source jobs with partial success + summary; local media reconciliation; matching order: exact source id → content hash/file set → normalized title/author/duration → otherwise "needs review" (never auto-merge ambiguous). Same local media may back cards in several sources.
Done when: failure of one source never removes another source's data (tests).

### Part K — Regression and release
Full tests, ARMv7/ARM64 builds, device checklist (Android 10 + newer), docs update, memory/notes update. Merge to `main` only on user approval.

## 2.1 Status (2026-12-09)

Parts A–J are implemented on `claude/telegram-audiobook-bay`. The latest recorded CI run at commit
`7305af63550e57cdc76286a779e4cb1c003e6bb6` (Android lab build run #201) passed:

- .NET core tests: **749 passed, 0 failed, 0 skipped**.
- Rust unit tests: passed.
- Android native builds: ARMv7 (`armeabi-v7a`) and ARM64 (`arm64-v8a`) passed.
- Signed lab APK packaging: both ABI variants passed.

Run: https://github.com/lr7616307-art/The-World-Beyond-The-Silence-/actions/runs/48231598465

Part K (regression and release) is **in progress**, not fully complete. The current Library UI labels its third view Audiobook Bay while the original Part E describes a Torrent tab; the generic torrent import is available via a separate manual Add Torrent action. This UI divergence is documented in the device checklist. The Audiobook Bay site connector remains outside the agreed multi-source scope and was not extended in this phase. The build artifacts are lab-signed test packages, not production releases. Physical-device checks listed in
`docs/multi-source-device-checklist.md` remain outstanding. CI cannot verify real account login, Telegram API-secret configuration, on-device install/upgrade, Android notifications, long-running downloads or playback recovery. `main` remains untouched and must not be updated without the user's approval.

## 2.2 Phase 5 — Unified Telegram search (user scope, 2026-12-09)

One search field in the Telegram channel/group browser searches the current account's accessible chats, independently of which chats are selected for audiobook import.

| Search target | Search behaviour |
|---|---|
| Channels | Search channel names |
| Groups | Search group names |
| Audio | Search audio filenames, embedded titles and other searchable message metadata |
| Pictures | Search photo captions and image-document metadata |
| Audiobook covers | Find photo messages carrying audiobook-post metadata, including VØRATH's photo-caption format beginning with the book symbol |

Every message result retains the originating channel/group and exact Telegram message ID. Opening a result navigates to that chat with the result message identified in the focused-message panel; audio results also position the file browser at that message. Protected/no-save messages remain excluded. Searching is metadata-only and does not download media. Chat selection continues to control catalogue scans/imports only.

Acceptance checks:
- A chat-name search can find accessible channels/groups that have no audiobook files and are not selected.
- Audio, photo, and audiobook-cover results are returned from chats outside the selected-chat set.
- Result rows display chat name/type, message number and date.
- Opening a result preserves its exact chat/message identity.
- Protected/no-save messages never appear.
- Search remains separate from the resumable all-history catalogue scan.

## 3. Order and dependencies
A → B → C → D → (E, F in parallel) → G → H → I → J → K → Phase 5 unified search. A–D are source-agnostic and safe to ship alone.
