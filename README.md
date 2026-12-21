# PulseBridge

Ultra-low-latency local-network desktop-to-Android system audio streaming. Senders capture desktop playback audio — a .NET 10 WPF sender on Windows via WASAPI loopback, or a .NET 10 Avalonia sender on Linux via PulseAudio/PipeWire sink monitors — and stream uncompressed 48 kHz stereo PCM16 in 5 ms PBA1 UDP packets to a Kotlin/Jetpack Compose Android receiver that plays through `AudioTrack` in low-latency mode. No cloud, accounts, virtual audio drivers, or microphone access.

- Protocol spec: [`PulseBridge/protocol/PULSEBRIDGE_PROTOCOL.md`](PulseBridge/protocol/PULSEBRIDGE_PROTOCOL.md)
- Native build/deploy/troubleshooting docs: [`PulseBridge/README.md`](PulseBridge/README.md)

## Web console (this repository)

React 19 + Vite + Tailwind app with an overview, build/install guide, interactive PBA1 packet inspector, and a source browser for the native projects.

```powershell
npm install
npm run dev
```

Useful scripts:

```powershell
npm run lint    # tsc --noEmit
npm run build   # production build to dist/
npm test        # PBA1 unit + UDP protocol/integration tests (Node test runner)
```

## Native deliverables

| Target | Path | Build |
| --- | --- | --- |
| Windows sender | `PulseBridge/dist/windows/PulseBridge.exe` | `PulseBridge/windows/publish-windows.ps1` (requires .NET 10 SDK) |
| Linux sender | `PulseBridge/dist/linux/PulseBridge` | `PulseBridge/linux/publish-linux.sh` (requires .NET 10 SDK + PulseAudio/PipeWire) |
| Android receiver | `PulseBridge/dist/android/PulseBridge-debug.apk` | `PulseBridge/android/build-android.ps1` (requires JDK 17 + Android SDK 35) |

The Android project includes a committed Gradle wrapper (8.9), so `build-android.ps1` works without a global Gradle install. The Windows build includes the WPF sender, NAudio WASAPI loopback capture, PCM16 conversion/resampling, SPSC ring buffer, UDP/ADB transports, tray integration, and diagnostic logging. The Linux build includes the Avalonia sender, PulseAudio/PipeWire sink-monitor capture (pa_stream API), the same PCM16 conversion/resampling and SPSC ring buffer from the shared `PulseBridge.Core`, UDP transport, and diagnostic logging.

See [`PulseBridge/README.md`](PulseBridge/README.md) for prerequisites, build steps, release signing, firewall rules, connection instructions, and troubleshooting.

## Verification (2026-12-18)

- TypeScript protocol + UDP loopback integration: **11/11 pass** (44-byte framing, sequence wrap-around, test tone, discovery, handshake/busy rejection, jitter reorder, clock sync/RTT, reconnect).
- C# xUnit: **6/6 pass**.
- Android JVM unit tests: **pass** via `build-android.ps1`.
- Native binaries built: `PulseBridge.exe` (self-contained single-file) and `PulseBridge-debug.apk` (`com.pulsebridge.android` 1.0.0, minSdk 26 / targetSdk 35).
- Live device test: sender connected to an Infinix X6852 over Wi-Fi UDP (8.9 ms RTT, 4.8 ms jitter, 0.0% loss, 201 pkt/s); Android `AudioTrack` opened at 48 kHz/stereo/PCM16 in `LOW_LATENCY` mode with a 2052-frame buffer. One underrun occurred during a track restart, with 0 late packets. The test used the built-in 1 kHz tone, not real desktop system audio.

Real WASAPI capture of desktop system audio, Bluetooth headphone latency, and physical-speaker acoustic latency still require an endpoint/headphone setup and manual listening checks.

## Linux sender verification (2026-12-21)

- Built and verified on Linux x64 (Ubuntu, PipeWire 1.6.2 via pipewire-pulse, .NET SDK 10.0.405). C# xUnit: **6/6 pass** via `PulseBridge/linux/build-linux.sh`.
- End-to-end protocol smoke test against a live PipeWire server (simulated Android receiver): **all checks pass** — sink enumeration with default-sink detection, UDP discovery, connect/session negotiation, 1 kHz test-tone streaming (401 packets in 2 s, contiguous sequence, monotonic capture timestamps, correct 960-byte payloads, clean spectral purity), heartbeat/clock sync, **real system audio capture** (a 1 kHz WAV played via `paplay` was captured through the sink monitor and streamed with E(1 kHz)/E(2 kHz) spectral ratio ≈ 10²⁴), and disconnect/reconnect with fresh session IDs.
- Self-contained single-file binary published to `PulseBridge/dist/linux/PulseBridge`; Avalonia GUI launches on X11.
- Known platform quirk: the `pa_simple` API (libpulse-simple) fails systematically against pipewire-pulse (record reads return "Bad state", playback creation "Invalid argument") even from plain C; the sender therefore uses the `pa_stream` API, which works correctly (same API `parec` uses).
- Live end-to-end test against the Android app over Wi-Fi (real desktop audio, latency measurements) is still pending a phone + speaker/headphone setup.

## Layout

```text
pulsebridge/
├── index.html, src/            # Web console (React/Vite)
├── package.json                # Web app scripts and dependencies
├── PulseBridge/
│   ├── README.md
│   ├── protocol/
│   ├── windows/                # .NET 10 WPF sender + Core + build/publish scripts
│   ├── linux/                  # .NET 10 Avalonia sender (PulseAudio/PipeWire) + build/publish scripts
│   ├── android/                # Kotlin/Compose receiver + Gradle wrapper + build script
│   ├── tests/                  # TypeScript and C# test suites
│   └── dist/                   # Built exe/apk/binary outputs (gitignored)
└── package-lock.json
```

## Notes

- Build outputs under `PulseBridge/dist/` are gitignored; rebuild with the scripts above.
- Never commit keystores or signing passwords. Use `android/keystore.properties` (gitignored) or environment variables for release signing.
- The web app bundles native source files read-only for the source browser; it does not execute them.

## License

MIT License. See [LICENSE](LICENSE).

## Public release

- Source: https://github.com/Vaelmir/pulsebridge
- Releases: https://github.com/Vaelmir/pulsebridge/releases

The release binaries are built with the PulseBridge logo: the Windows executable icon and the Android adaptive/legacy launcher icons. The Android APK is signed with a private release key (not included in the repo); the source build script produces a debug APK by default and a signed release APK when `android/keystore.properties` is present. The Windows executable is self-contained and unsigned; code signing requires a trusted certificate. Back up the Android keystore and credentials — losing them prevents updating the app.