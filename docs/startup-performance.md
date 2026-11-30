# Startup performance

Notes on why cold start was slow and what changed. None of this has been measured on a
physical device yet; use the checkpoints below to compare before and after.

## What was found

1. **Duplicate catalogue read.** `MainViewModel.InitializeAsync` parsed `library.json` twice on every
   launch, even when no seeded demo rows needed removing. It now re-reads only if rows were removed.
2. **JSON parsing on the UI thread.** `JsonLibraryRepository.GetBooksAsync` resumed on the UI
   context after each await, so deserialising the catalogue blocked the first frame. It now uses
   `ConfigureAwait(false)` on that path.
3. **JIT-heavy cold start.** Avalonia, AudibleApi and the XAML loader are JIT-compiled on every
   process start. The Release build now sets `AndroidEnableProfiledAot`.

## Measuring

Install a Release build and run:

    adb logcat -s VorathStartup

Checkpoints, in milliseconds since the process was created:

- `Application.OnCreate begin` / `end`
- `MainActivity.OnCreate begin` / `end`
- `MainActivity.OnResume`

Android also logs total launch time as `Displayed org.libationmobile.app/...: +NNNms`.
Force a cold start first with `adb shell am force-stop org.libationmobile.app`.

## Not changed yet (candidates if still slow)

- `AvaloniaUseCompiledBindingsByDefault` is `false`, so XAML bindings use reflection. Turning it on
  needs `x:DataType` on the views.
- Full AOT (`RunAOTCompilation`) would help most but grows the APK; CI enforces a 25 MB ceiling.
- Splitting `MainView` (about 1,000 lines of code-behind, 398 lines of XAML) so secondary tabs
  load lazily.
