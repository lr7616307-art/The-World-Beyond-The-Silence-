# Architecture

## Product structure

The Android app is organized around four primary destinations:

1. **Home** — the user's playable/downloaded audiobooks across sources.
2. **Library** — Audible and Telegram views plus the current Audiobook Bay-labelled third view, with source-aware search and synchronization. Generic torrent/magnet import is provided separately through the manual Add Torrent flow.
3. **Accounts** — independent Audible and Telegram account state and connection flows.
4. **Settings** — storage, download behavior, source configuration, backup and diagnostics.

Audiobook details and the chapter-aware player are shared flows reached from Home and Library. The generic torrent transport is a user-supplied magnet/`.torrent` import path. The Audiobook Bay-labelled view and its service code are separate existing code; the multi-source plan excludes extending that third-party catalogue connector because of licensing risk.

## Layers

- **Core**: domain models, source-aware repositories, sync coordinator, queue, transports and platform-neutral interfaces.
- **UI**: Avalonia views and view models shared across supported targets.
- **Android**: application host, Media3 playback and foreground services, secure storage, Android notifications and storage integration.
- **Audible adapter**: account identity, token refresh, catalogue retrieval and provider-authorized download/licensing contracts.
- **Telegram adapter**: account/session handling, selected-chat catalogue scanning and media download transport.
- **Torrent adapter**: user-supplied magnet and `.torrent` handling with persisted transfer state.
- **Archives**: shared archive inspection and extraction for supported download sources.

## Integration and security principles

1. Audit upstream project references before adding dependencies; avoid importing the complete desktop application or its database stack into Android.
2. Keep Android storage, foreground work, media playback and secure key handling behind narrow platform interfaces.
3. Treat Audible identity snapshots, tokens, cookies, private keys, Telegram sessions and device metadata as secrets. Never log them or include them in catalogue backups.
4. Use provider-authorized media access and the official Widevine licensing flow for protected Audible media. Do not implement AAX decryption or DRM circumvention.
5. Verify the requested and returned DRM type; do not silently treat protected downloads as ordinary playable audio.
6. Telegram access is limited to the signed-in user's account and selected chats; protected no-save/no-forward media is not downloaded.
7. Torrent import is user-directed. The app must not imply that a magnet or torrent is lawful merely because the transfer protocol accepts it.
8. Preserve applicable GPL-3.0 and dependency licensing notices and publish corresponding source when distributing derived binaries.

## Implemented in the development branch

- A JSON-backed local audiobook catalogue with search, sorting/filtering, editing, backup export/import and local audio import.
- Source-aware Audible, Telegram and Torrent catalogue/download models with per-source synchronization; the current UI places generic Torrent import under the manual Add Torrent flow rather than a dedicated Torrent tab.
- Telegram phone/code/optional-2FA connection flow, encrypted session persistence, selected-chat scanning and metadata-only catalogue entries until the user requests a download.
- User-supplied magnet/`.torrent` imports, a shared source-aware download queue, resumable transfer state and foreground progress integration.
- Shared archive extraction and multi-track book import; multi-track playback uses one timeline with track/chapter navigation and saved playback position.
- Matching that favors exact source identity and identical media sets; uncertain matches remain marked for review rather than being silently merged.
- Audible account/library adapters and provider-authorized download/licensing components.
- Android local-file playback through Media3 ExoPlayer hosted by an Android foreground service.
- CI builds for ARMv7 and ARM64. The latest recorded run passed 749 .NET tests, Rust unit tests and both Android ABI builds.

## Remaining verification and release work

- Physical-device acceptance on Android 10/ARMv7 and a newer Android/ARM64 device. CI compilation and unit tests are not substitutes for login, download, notification, storage and playback tests on a phone.
- End-to-end verification of real Audible and Telegram accounts, credential/session recovery and provider-side failures.
- Long-running Telegram/torrent downloads, process-death recovery, archive handling, storage exhaustion and multi-track playback after restart.
- A resolution UI for uncertain **Needs review** matches and a password-entry flow for encrypted archives.
- Production signing and distribution configuration. The current workflow artifacts are lab-signed and use the separate `org.libationmobile.lab` application ID.

## Release discipline

A successful CI build is necessary but does not replace final-device verification. Do not label a feature complete until its real Android behavior and failure paths have been verified. The lab APK is for engineering and acceptance testing, not a production/store release. Merge to `main` only after the user explicitly approves it.
