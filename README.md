# PulseBridge

![PulseBridge](docs/logo/pulsebridge-wordmark.png)

Ultra-low-latency local-network Windows-to-Android system audio streaming. A .NET 10 WPF sender captures Windows playback audio with WASAPI loopback and streams uncompressed 48 kHz stereo PCM16 in 5 ms PBA1 UDP packets to a Kotlin/Jetpack Compose Android receiver that plays through `AudioTrack` in low-latency mode. No cloud, accounts, virtual audio drivers, or microphone access.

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
| Android receiver | `PulseBridge/dist/android/PulseBridge-debug.apk` | `PulseBridge/android/build-android.ps1` (requires JDK 17 + Android SDK 35) |

The Android project includes a committed Gradle wrapper (8.9), so `build-android.ps1` works without a global Gradle install. The Windows build includes the WPF sender, NAudio WASAPI loopback capture, PCM16 conversion/resampling, SPSC ring buffer, UDP/ADB transports, tray integration, and diagnostic logging.

See [`PulseBridge/README.md`](PulseBridge/README.md) for prerequisites, build steps, release signing, firewall rules, connection instructions, and troubleshooting.

## Verification (2026-12-18)

- TypeScript protocol + UDP loopback integration: **11/11 pass** (44-byte framing, sequence wrap-around, test tone, discovery, handshake/busy rejection, jitter reorder, clock sync/RTT, reconnect).
- C# xUnit: **6/6 pass**.
- Android JVM unit tests: **pass** via `build-android.ps1`.
- Native binaries built: `PulseBridge.exe` (self-contained single-file) and `PulseBridge-debug.apk` (`com.pulsebridge.android` 1.0.0, minSdk 26 / targetSdk 35).
- Live device test: sender connected to an Infinix X6852 over Wi-Fi UDP (8.9 ms RTT, 4.8 ms jitter, 0.0% loss, 201 pkt/s); Android `AudioTrack` opened at 48 kHz/stereo/PCM16 in `LOW_LATENCY` mode with a 2052-frame buffer. One underrun occurred during a track restart, with 0 late packets. The test used the built-in 1 kHz tone, not real desktop system audio.

Real WASAPI capture of desktop system audio, Bluetooth headphone latency, and physical-speaker acoustic latency still require an endpoint/headphone setup and manual listening checks.

## Layout

```text
pulsebridge/
├── index.html, src/            # Web console (React/Vite)
├── package.json                # Web app scripts and dependencies
├── PulseBridge/
│   ├── README.md
│   ├── protocol/
│   ├── windows/                # .NET 10 WPF sender + Core + build/publish scripts
│   ├── android/                # Kotlin/Compose receiver + Gradle wrapper + build script
│   ├── tests/                  # TypeScript and C# test suites
│   └── dist/                   # Built exe/apk outputs (gitignored)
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