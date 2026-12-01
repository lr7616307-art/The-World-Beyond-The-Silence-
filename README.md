# The World Beyond The Silence

Experiment fork of **Libation Mobile** (VØRATH) with LibriSync's Audible engine adopted:
sign-in, library sync, licence request, download and decrypt. The app's screens are unchanged
apart from a Download button and a progress line on the Audible tab (see `docs/librisync-engine.md`).
The original app description is kept in `docs/libation-mobile-original-README.md`.

Sources: [LibriSync](https://github.com/Promises/LibriSync) and [Libation](https://github.com/rmcrackan/Libation),
used under their licences (`THIRD-PARTY-NOTICES.md`). Use it only for audiobooks you own.
CI (`.github/workflows/android.yml`) is the only build; it tests, builds the Rust core and ffmpeg-kit
into signed per-ABI APKs and checks their size.
