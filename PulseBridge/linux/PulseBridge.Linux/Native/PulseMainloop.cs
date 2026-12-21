using PulseBridge.Linux.Audio;

namespace PulseBridge.Linux.Native;

/// <summary>
/// Shared pulse mainloop pumping and readiness polling helpers. The context
/// and stream states are polled via their getter functions rather than
/// trusted from callback scalar arguments (the pa_context state callback's
/// integer argument was observed to always arrive as 0 against
/// pipewire-pulse, while pa_context_get_state/pa_stream_get_state are
/// reliable).
/// </summary>
internal static class PulseMainloop
{
    private const int DefaultTimeoutMs = 3000;

    /// <summary>
    /// Pumps the mainloop once without blocking, then yields briefly. Used by
    /// polling wait loops so cancellation and deadlines stay responsive.
    /// </summary>
    public static void PumpOnce(IntPtr mainloop)
    {
        LibPulse.pa_mainloop_iterate(mainloop, 0, out _);
        Thread.Sleep(2);
    }

    public static void WaitForContextReady(IntPtr mainloop, IntPtr context, CancellationToken token = default)
    {
        long deadline = Environment.TickCount64 + DefaultTimeoutMs;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int state = LibPulse.pa_context_get_state(context);
            if (state == (int)PaContextState.Ready)
            {
                return;
            }
            if (state == (int)PaContextState.Failed || state == (int)PaContextState.Terminated)
            {
                throw new PulseException("PulseAudio/PipeWire connection failed: " + LibPulse.ErrorString(LibPulse.pa_context_errno(context)));
            }
            if (Environment.TickCount64 > deadline)
            {
                throw new PulseException("Timed out connecting to PulseAudio/PipeWire (is pipewire-pulse or pulseaudio running?)");
            }
            PumpOnce(mainloop);
        }
    }

    public static void WaitForStreamReady(IntPtr mainloop, IntPtr stream, CancellationToken token = default)
    {
        long deadline = Environment.TickCount64 + DefaultTimeoutMs;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int state = LibPulse.pa_stream_get_state(stream);
            if (state == LibPulse.PaStreamReady)
            {
                return;
            }
            if (state == LibPulse.PaStreamFailed || state == LibPulse.PaStreamTerminated)
            {
                throw new PulseException($"Capture stream failed to become ready (stream state {state})");
            }
            if (Environment.TickCount64 > deadline)
            {
                throw new PulseException("Timed out waiting for the capture stream to become ready");
            }
            PumpOnce(mainloop);
        }
    }
}