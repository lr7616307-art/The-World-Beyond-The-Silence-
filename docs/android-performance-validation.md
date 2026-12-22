# VØRATH Android performance validation (Phase 8)

This protocol validates the scrolling and lifecycle work on a physical Android device. CI compilation is necessary, but it cannot measure frame pacing, Android memory pressure, touch latency, or background/foreground behavior.

## Test device and build record

Record before testing:

- Device model, Android version, RAM, and ABI.
- APK workflow run URL, commit SHA, artifact name (ARMv7 or ARM64), APK byte size, and app version.
- Display refresh rate and battery-saver state.
- Whether the app has a cold or warm start; whether the catalogue is empty, small, or large.
- Approximate catalogue size and whether cover images are cached.

Use the ARMv7 APK on 32-bit ARM devices. Do not infer 64-bit app support from an ARMv8 CPU name; Android's installed OS ABI list determines which APK can run.

## Repeatable test scenarios

Run each scenario three times after one initial warm-up. Keep the device unplugged from power where practical, disable battery saver, and avoid changing display refresh rate between runs.

### A. Startup

1. Force-stop VØRATH.
2. Launch it from the launcher.
3. Record time to first visible shell and time until the Home catalogue accepts input.
4. Repeat with a warm process launch and after a device reboot.
5. Copy the in-app diagnostic log after each run; startup step timings are logged as `startup step ... completed in ...ms` and the view emits a construction milestone.

Report median and slowest values. Do not treat the shell's first frame as the fully interactive startup time.

### B. Scrolling and cover loading

1. Use a catalogue with at least 300 entries if available; record the actual count.
2. Scroll from top to bottom and back at a consistent pace for two minutes.
3. Repeat with cached covers, then after clearing only the app's cover cache if that control is available.
4. Repeat while a download is active and while playback is active.
5. Note visible blank/reloading covers, missed touch responses, scroll jumps, and any UI-stall watchdog entries.

Where Android platform tools are available, capture frame timing with:

```sh
adb shell dumpsys gfxinfo <package.name> reset
# Perform the fixed scrolling scenario.
adb shell dumpsys gfxinfo <package.name> framestats
```

Use the same package name and scenario for every build. Compare frame-time distributions and janky-frame counts; do not report a single average FPS as the only result.

### C. Memory and lifecycle

1. Record process memory after opening Home and after five minutes of scrolling.
2. Open and close the full player, book details, and Free Library views repeatedly.
3. Background the app for at least two minutes, then return.
4. Repeat background/foreground five times.
5. Confirm covers reload, playback state remains correct, and there are no duplicated event responses.
6. Record memory again after returning to Home and after another five minutes.

Optional Android process snapshots:

```sh
adb shell dumpsys meminfo <package.name>
```

Record total PSS and Java/managed heap values when available. Compare equivalent points in the scenario; do not compare a post-scroll peak to another build's idle value.

### D. Functional regression guard

- [ ] Home, Library, Account, and Settings navigation still works.
- [ ] Scrolling and audiobook selection remain responsive.
- [ ] Search, sorting, and filters return correct results.
- [ ] Cover images load, release on detach, and reload on reattach.
- [ ] Full player opens without bottom navigation and closes correctly.
- [ ] Playback, seek, speed, sleep timer, chapters, and playback position continue to work.
- [ ] Downloads can start, pause/resume, and complete; queue state remains correct.
- [ ] Telegram, torrent, Archive.org, and other source flows remain accessible.
- [ ] Background playback and notification controls continue to work.
- [ ] No crash, unbounded memory growth, or repeated handler behavior occurs.

A performance test is a failure if it improves scrolling by breaking any of these behaviors.

## Diagnostic log interpretation

The app's diagnostic log includes:

- Startup factory timings and a MainView construction milestone.
- UI-thread blocked and recovery messages from `UiStallWatchdog`.
- Working-set memory, managed heap, and GC collection counts.
- Download phase and heartbeat timing where applicable.

Use the in-app diagnostic-log copy action and share only the relevant excerpt. Review it before sharing: remove account details, private paths, titles you consider sensitive, and any personal information. Never share passwords, tokens, cookies, identity files, or private keys.

## Results sheet

For each build, record:

| Metric | Run 1 | Run 2 | Run 3 | Median |
|---|---:|---:|---:|---:|
| Cold launch to first shell (ms) | | | | |
| Cold launch to interactive Home (ms) | | | | |
| Warm launch to interactive Home (ms) | | | | |
| Scroll janky frames (%) | | | | |
| Scroll 95th-percentile frame time (ms) | | | | |
| PSS after opening Home (MB) | | | | |
| PSS after five-minute scroll (MB) | | | | |
| PSS after background/foreground (MB) | | | | |
| UI stalls over 700 ms (count) | | | | |

Attach the exact workflow run and commit SHA to every result. Use identical devices, catalogue sizes, and scenarios when comparing commits.

## Acceptance criteria

- No functional regression in section D.
- No crash or steadily increasing retained memory across repeated navigation/background cycles.
- No new UI-thread stalls over 700 ms during the fixed scroll scenario.
- Frame-time distribution and janky-frame count improve or remain stable versus the recorded baseline.
- Startup timings are reported separately for first shell and interactive Home.
- Both ARMv7 and ARM64 CI builds remain green.

Do not claim a specific FPS, startup target, or memory reduction until measurements from the target physical device support it. CI success alone is not a performance result.
