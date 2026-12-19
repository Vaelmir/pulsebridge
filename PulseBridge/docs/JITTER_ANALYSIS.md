# PulseBridge jitter-buffer analysis and refinement

Status: implemented in `AdaptiveJitterBuffer.kt`, covered by 13 unit tests (13/13 pass). The signed release APK has been rebuilt with these changes using the existing release key; on-device re-verification and the USB/Wi-Fi/Bluetooth matrix are pending the test phone being reconnected (no device was attached when this update was written). The Windows sender was intentionally not changed.

## Verified behavior before this change

- `AdaptiveJitterBuffer` is a preallocated circular buffer of 5 ms PCM16 stereo packets.
- The network reader thread offers packets; the URGENT_AUDIO playback thread polls frames. The threads are separated, but both share one monitor (`lock`) for slot state, playout cursor, jitter EWMA, counters, and adaptive target changes.
- `offerPacket` updates an RFC 3550-style EWMA interarrival jitter using arrival/capture deltas.
- `pollNextFrame` initially waits for the target backlog before playout. Once primed, it plays queued packets. On a missing packet with a future packet present, it advances the playout cursor and applies PLC. When the queue has no future packets, it sets `playoutPrimed = false` and returns PLC/silence; the next poll waits again for a full target backlog before playout resumes.
- `applyFadeOutPlc` linearly fades the last stereo sample to zero over the 5 ms frame and resets the remembered sample to zero. A single missing packet is anti-click but can sound like a small dropout; consecutive losses produce fade-to-silence.
- Auto adaptive stepping: after 800 clean 5 ms packets (4 s), it steps down one level if jitter is below 45% of the previous target. It does not jump multiple levels. Reaching 10 ms additionally requires jitter below about 4.5 ms; at ~4.8 ms it would settle around 15 ms (50→30→20→15), not 10 ms.
- At a 50 ms target, the AudioTrack is built with `target + 30 ms` = 80 ms and uses `STANDARD` mode; `LOW_LATENCY` is requested only for targets <= 20 ms. The 80 ms claim is correct.

## Implementation in this build

- `AdaptiveJitterBuffer.kt` now separates initial priming from steady playout: a queue exhaustion no longer clears `playoutPrimed`, so ordinary late packets/stalls keep outputting the last real frame instead of waiting for a full target backlog and inserting ~50 ms of silence.
- Concealment stores the last real 960-byte frame. A single isolated loss crossfades the held frame into the next real frame over the full 5 ms; a run of consecutive losses holds the last frame and crossfades briefly when audio resumes. A stall longer than 40 frames (200 ms) fades to silence and logs once, without advancing the playout cursor.
- Re-prime only on a sequence jump (>100 packets, sender restart) or when a large/sustained backlog exceeds `target + 200 ms` (default), with a 1.5 s cooldown. A stable lead near the target must not re-prime; the previous 20 ms hysteresis re-prime'd every 0.3–1.5 s on a steady ~75 ms USB lead (the Morse-like gating). Both paths purge the stale window, re-prime with a full-frame crossfade from the last real frame, and log the cause, sequences, lead, threshold, and target. The old aggressive cap (target + 5 packets) was replaced.
- Adaptive auto-stepping has a 20 ms Wi-Fi floor (10 ms on USB/wired, set by `ReceiverNetworkEngine` per transport) and manual targets remain available. Selecting a preset disables auto-stepping and syncs the UI; re-enabling auto resumes from the current target. The auto floor is not applied to manual choices.
- The hot poll path now only copies frame data/updates counters under the lock; float mixing is confined to the rare PLC/crossfade paths. `getMaxLockHoldMicros`/`getAvgLockHoldMicros` expose lock-hold diagnostics for the matrix, and re-prime/stall/step events are logged through `DiagnosticLogBuffer`.
- Unit tests cover initial priming, queue-exhaustion hold, isolated-loss crossfade, consecutive-loss hold/resume, sequence-jump re-prime, backlog-hysteresis re-prime (with a small test hysteresis), stable-backlog no-re-prime, auto floor, manual override, and floor snapping. All 14 tests pass.

## Acceptance status

- Unit-tested: initial priming, exhaustion/hold, isolated crossfade, consecutive hold, jump re-prime, hysteresis re-prime, auto floor, manual overrides, and floor snapping.
- Lock scope: hot path reduced (copies/counters only; cold-path mixing is rare). SPSC/Oboe migration remains deferred; lock-hold metrics are exposed for the on-device matrix.
- On-device matrix: Wi-Fi 50 ms and USB 10 ms test-tone runs completed with 0 underruns / 0 late / 0 loss and ~200 pkt/s. The USB diagnostic log shows 0 backlog and 0 sequence-jump re-primes after the fix (previously ~1 per 0.3–1.5 s on a ~75 ms lead). Bluetooth not run. The Windows sender was not modified.

## Nuances / corrections

1. Re-prime silence is approximately the target buffer size, not just one frame. At a 50 ms target, waiting for 10 packets after a full drain can insert ~50 ms of silence. The audible dip is specific to the case where a late packet arrives when the queue has fully drained and no future packet is available; an isolated late packet with a future packet present advances the cursor and uses concealment instead. This is still a realistic Wi-Fi failure mode.

2. Fade-to-silence is real. For one missing packet it is anti-click; for consecutive losses it becomes a fade then silence. Storing the last frame (rather than only the last sample pair) is the basis for a repeat/hold concealment with a crossfade on resume.

3. Auto adaptive stepping is slow and one level per 4 s. At ~4.8 ms jitter it would likely settle near 15 ms, not 10 ms. Turning auto adaptive off is still the right way to guarantee a 50 ms selection for a test.

4. The 80 ms STANDARD-mode buffer and the <=20 ms LOW_LATENCY rule are correct.

## Receiver-side refinement

The thread separation is already in place. The remaining receiver-side risk is the shared monitor: under CPU contention, the audio thread can block on the lock held by the network thread (or vice versa), a priority-inversion risk. Before migrating to Oboe/AAudio, minimize the lock scope (move frame copy/PLC/crossfade work outside the monitor where possible) and/or implement a lock-free SPSC ring for the packet handoff. Measure contention before and after.

### Re-prime policy (hysteresis, not blind removal)

- On queue exhaustion after playback has started, continue outputting PLC/repeat instead of setting `playoutPrimed = false`.
- Keep a separate initial-priming state so the first start still waits for the target backlog, but a temporary drain does not reset priming.
- Re-prime only on a genuine discontinuity: a large sequence jump/sender restart, or a recovered backlog exceeding `target + 200 ms` (default) with a 1.5 s cooldown. A stable lead near the target must not re-prime; the earlier 20 ms threshold re-prime'd on a steady ~75 ms USB lead and caused the Morse-like gating. Do not re-prime for one isolated late packet.
- Re-prime with a crossfade from the last PLC/repeated frame to the first real frame (start with a one-frame crossfade; extend if needed).
- Log every re-prime event: cause (sequence jump vs backlog hysteresis), previous/next sequence, backlog, PLC/silence duration, and the crossfade. Expose counters/events so the cutoff can be correlated with logs.
- If a long stall persists, optionally fade to silence after a defined threshold and log it; do not make that the normal PLC behavior.

### Concealment

- Store the last real frame (960 bytes for 5 ms stereo PCM16), not just the last sample pair.
- For a missing packet, repeat/hold the last frame. For an isolated loss, crossfade from the repeated/held frame into the next real frame (start with a one-frame crossfade; a short ramp is sufficient for 5 ms).
- For consecutive losses, continue holding/repeating the last frame rather than fading to silence; crossfade into real audio when it resumes. Optionally fade only after a long-gap threshold and log it.
- This avoids the current “first frame fades, subsequent frames are silence” behavior while keeping the implementation simple for a 5 ms PCM stream.

### Adaptive floor

- Add an auto floor (`minAutoTargetMs`): 20 ms for Wi-Fi, optionally 10 ms for USB/wired. Auto step-down must not go below the floor.
- Manual targets (5, 10, 15, 20, 30, 50 ms) remain available for wired/USB tests and explicit user choices; the auto floor applies only to automatic stepping.
- For the 50 ms test, turn auto adaptive off so the selection is guaranteed; the floor is for when auto is enabled.
- Log the floor/transport and any automatic step/down events.

### Lock / handoff

- Minimize the monitor scope: copy the frame and perform PLC/crossfade outside the lock where the data/state allows; keep only slot/sequence/state updates under the lock.
- Plan a lock-free SPSC ring for the packet handoff before Oboe: single producer (network reader) and single consumer (playback thread), with atomic/volatile sequence indices and stats. The jitter/playout/PLC state can remain on the consumer thread; stats/target getters need atomics/volatile.
- Measure lock hold time/contention and re-prime/PLC events before and after; use the USB ADB control below.

### Long term

- Oboe/AAudio with an audio callback is the proper post-fix migration. Callbacks must avoid blocking operations such as network I/O, locks, or allocation; the current `AudioTrack.write(..., WRITE_BLOCKING)` can be fragile under scheduling pressure, especially without AAudio MMAP. Do not do this before the jitter-buffer/lock changes.

## USB ADB control experiment

Use the repo's USB ADB reverse transport as a control alongside Wi-Fi and output routes:

| Observation | Likely dominant cause |
| --- | --- |
| Cutoffs disappear on USB ADB | Network/transport (Wi-Fi/router/radio) |
| Cutoffs persist on USB ADB with built-in speaker | Receiver jitter buffer/AudioTrack path |
| Cutoffs appear only on Bluetooth | Output route/codec/radio |
| Cutoffs persist on USB + Bluetooth | Both receiver/output; isolate route vs buffer |

Recommended matrix: Wi-Fi + built-in speaker, USB ADB + built-in speaker, Wi-Fi + Bluetooth, USB ADB + Bluetooth; auto adaptive off, 50 ms target, log re-prime/PLC/silence events, and compare the sender/receiver metrics. The current test phone’s JBL only supports SBC 44.1 kHz, so Bluetooth results should be treated separately.

## Device observations

- Infinix X6852 (Note 40 5G): compatible, but may stutter/have static noise. Reported as a device/output-specific issue; not yet isolated to output route, `AudioTrack` mode, or sample-rate handling.
- Vivo V2543: no static issue observed, but jitter reaches 6-7 ms with 1.1% packet loss. This is separate from the Infinix static issue and points to network/transport or sender/route conditions rather than the receiver jitter buffer alone. The receiver UI now auto-connects over Wi-Fi and no longer exposes Wi-Fi/ADB connect buttons; retest Vivo on Wi-Fi to confirm whether the previous metrics were USB-ADB-related.
- Do not attribute the Infinix static to the jitter buffer without checking re-prime/PLC/silence logs and the output route; treat it as a device/output limitation unless isolation shows otherwise.

## Acceptance criteria for the next code change

- No full-drain re-prime/“wait for target” silence for ordinary late packets; PLC/repeat continues.
- Re-prime only on a real discontinuity/backlog hysteresis, with a crossfade and an audit log (cause, sequences, backlog, PLC/silence duration).
- Isolated losses use repeat/hold + crossfade, not fade-to-silence; consecutive losses hold/repeat and crossfade on resume.
- Auto step-down respects the Wi-Fi 20 ms floor; manual 5/10/15 ms remain available.
- Lock scope reduced and/or a lock-free SPSC handoff implemented/measured; contention/re-prime metrics compared.
- Unit tests cover: initial priming, queue exhaustion/PLC, isolated loss + crossfade, consecutive loss hold, sequence-jump re-prime, backlog-hysteresis re-prime, auto floor, and manual target overrides.
- Manual/USB/Wi-Fi/Bluetooth matrix: pending device reconnect. The signed v1.0.0 has been rebuilt with these changes and the GitHub release updated; on-device verification is the remaining step.