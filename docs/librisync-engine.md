# LibriSync engine

How an Audible audiobook gets onto the device.

1. **Sign in** – `RustAccountAuthenticator` runs Audible's OAuth flow in the Rust core. The account
   JSON is kept in Keystore-encrypted storage (`RustAccountStore`); tokens are refreshed in C#.
2. **Sync** – `RustLibraryCatalogProvider` pages the library through Rust into `provider:<ASIN>` entries.
3. **Download** – tapping **Download** queues the title. `ProviderDownloadRunner` takes queued items one
   at a time and calls `ProviderAudiobookDownloader` → `RustAudiobookDownloader`:
   licence (`GetDownloadLicense`) → Rust download manager (poll `GetDownloadTask`) → ffmpeg-kit unlocks
   the AAXC/AAX file (audio copied, not re-encoded; cover and tags added) → a full decode check →
   the M4B is moved into app storage and the existing library entry gets its audio path and chapters.
4. **Background** – `AndroidDownloadService` (foreground service, notification) keeps the process alive.

Failures store only fixed, user-safe text; Rust errors and URLs are never persisted. Partial files and
Rust task rows are removed on failure or cancel.

## Differences from the original app
- Audible tab: a Download button per title and a progress line with Cancel while a download runs.
- The earlier "Audible download unavailable" label and handoff message are gone; older docs that say so
  (`architecture.md`, `security-model.md`, `android-apk-smoke-check.md`) describe the original app.
- APKs are about 34 MiB (arm64) and 39 MiB (armv7), up from about 5 MiB, because they include the Rust core and ffmpeg-kit.

## On-device checklist (not yet done)
- [ ] Sign in, sync, download a short title; confirm it plays and shows chapters and cover.
- [ ] Leave the app during a download; confirm the notification and that it finishes.
- [ ] Cancel mid-download; confirm the title leaves the queue and no files remain in `downloads/`.
- [ ] Turn off the network mid-download; confirm a readable failure and a working retry.
- [ ] Cold-start timing: `adb logcat -s VorathStartup` (see `startup-performance.md`).
