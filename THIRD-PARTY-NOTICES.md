# Third-party notices

## Libation
- Project: https://github.com/rmcrackan/Libation
- Website/documentation: https://getlibation.com/
- License: GPL-3.0
- Retain copyright and license notices present in every reused upstream file.

No upstream Libation source files have been copied into this initial UI scaffold. When upstream files are incorporated, record the exact upstream commit, file paths, modifications, and applicable notices here.

## Avalonia
- Project: https://github.com/AvaloniaUI/Avalonia
- License: MIT
- Packages are referenced through NuGet; see package metadata and licenses.

## LibriSync Rust core (native/rust-core)

`native/rust-core` is copied from LibriSync (https://github.com/Promises/LibriSync, commit
5772515, GPL-3.0, Copyright (C) 2025 Henning Berge), itself a Rust port of Libation
(https://github.com/rmcrackan/Libation, GPL-3.0, Copyright Libation contributors). Its own
attribution is kept in `native/rust-core/NOTICE`. The only local change is a
`[profile.release]` section in `Cargo.toml` to reduce library size.
