# Libation Mobile

An independent, unofficial Android community client project exploring a mobile interface for compatible Libation functionality. It is not affiliated with Audible or the upstream Libation maintainers.

## Current project status

**Experimental multi-source Android lab build; physical-device acceptance is still pending.** The current development branch contains:

- A local audiobook catalogue with search, sorting, metadata editing, backup/restore and local audio import.
- Audible and Telegram library views plus the current Audiobook Bay-labelled third Library view, with source-aware synchronization and active-view search. Generic torrent/magnet import remains a separate manual Add Torrent action.
- Audible account/library integration and Telegram phone-number, verification-code and optional 2FA sign-in flows. Telegram credentials are injected at build time; they are not stored in the repository.
- User-supplied magnet links and `.torrent` imports, using a shared download queue.
- Multi-track audiobook playback, chapter/track navigation, saved playback position, archive extraction and shared download progress/recovery.
- Source-aware matching and failure isolation so one unavailable source does not erase another source's catalogue.

The current third Library view is labelled Audiobook Bay; that is distinct from the generic, user-supplied torrent/magnet import path. The earlier multi-source plan excludes extending the Audiobook Bay site connector because of the licensing risks around its catalogue. This release-hardening phase does not extend that connector. These features have automated test coverage, but CI does not prove that authentication, long-running downloads, playback recovery or installation work on a physical Android device. Follow the [multi-source device checklist](docs/multi-source-device-checklist.md) before treating the branch as ready for normal use.

## Latest automated build

The latest verified source build at the time of this update is commit `7305af63550e57cdc76286a779e4cb1c003e6bb6` on `claude/telegram-audiobook-bay`:

- 749 .NET tests passed; Rust unit tests passed.
- Native libraries and Android APKs built for ARMv7 (`armeabi-v7a`) and ARM64 (`arm64-v8a`).
- The APK outputs are lab-signed and use application ID `org.libationmobile.lab`; they are not production/store-release packages.

See [Actions run #201](https://github.com/lr7616307-art/The-World-Beyond-The-Silence-/actions/runs/48231598465) for the exact build and its artifacts.

## Device targets

- Android 10 (API 29) minimum target; physical-device validation is still required.
- ARMv7 (`android-arm`) is a first-class build target for older 32-bit Android phones.
- ARM64 (`android-arm64`) is also configured.

## Cloud builds

GitHub Actions builds separate ARMv7 and ARM64 lab APKs when commits are pushed to `pass46-base`, `main` or `claude/telegram-audiobook-bay`, and on manual workflow dispatch.

Open the [Android Actions workflow](https://github.com/lr7616307-art/The-World-Beyond-The-Silence-/actions/workflows/android.yml) to inspect a run and download its APK artifacts.

## Architecture

- `Libation.Mobile.Core`: mobile domain models, repositories, source-aware library synchronization, download queue and interfaces.
- `Libation.Mobile.UI`: shared Avalonia views and view models.
- `Libation.Mobile.Android`: Android host, foreground playback/download integration and secure storage.
- `Libation.Mobile.Audible`, `Libation.Mobile.Telegram`, `Libation.Mobile.Torrent` and `Libation.Mobile.Archives`: source and archive adapters.
- `docs/`: architecture, compatibility, device acceptance and upstream integration notes.

See [architecture](docs/architecture.md), [compatibility](docs/compatibility.md), [the multi-source device checklist](docs/multi-source-device-checklist.md) and [upstream audit](docs/upstream-audit.md).

## Legal and project boundaries

Libation is licensed under GPL-3.0. See [LICENSE](LICENSE) and [third-party notices](THIRD-PARTY-NOTICES.md). Any distribution of a derived app must meet the applicable GPL source and notice requirements.

The project is intended for lawful access to content the user is authorized to access. It does not add DRM circumvention or audiobook redistribution features. Torrent import is user-directed; users are responsible for having rights to the content they add.

## Contributions

Issues and pull requests are welcome. Treat this as experimental software until the device checklist has been completed and production signing/release requirements have been addressed.
