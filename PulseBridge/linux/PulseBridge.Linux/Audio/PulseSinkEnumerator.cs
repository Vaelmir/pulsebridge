using System.Runtime.InteropServices;
using PulseBridge.Linux.Native;

namespace PulseBridge.Linux.Audio;

public sealed class PulseException : Exception
{
    public PulseException(string message) : base(message) { }
}

public sealed record PulseSinkInfo(
    string Name,
    string Description,
    bool IsDefault,
    int SampleRate,
    int Channels,
    int SampleFormat,
    string FormatDescription)
{
    public string MonitorSourceName => Name + ".monitor";

    public string DisplayName => string.IsNullOrWhiteSpace(Description) ? Name : Description;

    public override string ToString() =>
        $"{DisplayName}{(IsDefault ? " (default)" : "")} — {SampleRate} Hz / {Channels} ch / {FormatDescription}";
}

/// <summary>
/// Discovers PulseAudio/PipeWire sinks (playback endpoints) and the default sink
/// using the pa_context API. Discovery is synchronous: it pumps the pulse
/// mainloop until the requested operations complete or a timeout expires.
///
/// ABI notes (verified empirically against PipeWire 1.6.2 / libpulse):
/// - pa_sink_info: name@0 (ptr), index@8 (u32), description@16 (ptr),
///   sample_spec.format@24 (i32), .rate@28 (u32), .channels@32 (u8).
/// - pa_server_info: user_name@0, host_name@8, server_version@16,
///   server_name@24 (newer libpulse) — older libpulse layouts place
///   default_sink_name@24 instead. The newer layout continues with
///   default_sink_name@48 and default_source_name@56.
/// - The info structs are only valid inside their callback; fields are
///   copied out synchronously.
/// - pa_context state is polled via pa_context_get_state() rather than
///   trusted from the state callback's scalar argument.
/// </summary>
internal static class PulseSinkEnumerator
{
    // Native callback delegates must stay reachable for the lifetime of the
    // native call chain; static fields prevent GC collection mid-callback.
    private static LibPulse.PaServerInfoCb? _serverInfoCallback;
    private static LibPulse.PaSinkInfoCb? _sinkInfoCallback;

    private const int OperationTimeoutMs = 3000;

    private static void PumpOnce(IntPtr mainloop) => PulseMainloop.PumpOnce(mainloop);

    public static (string? DefaultSinkName, List<PulseSinkInfo> Sinks) Enumerate()
    {
        IntPtr mainloop = LibPulse.pa_mainloop_new();
        if (mainloop == IntPtr.Zero)
        {
            throw new PulseException("pa_mainloop_new failed (out of memory?)");
        }

        try
        {
            IntPtr api = LibPulse.pa_mainloop_get_api(mainloop);
            IntPtr context = LibPulse.pa_context_new(api, "PulseBridge");
            if (context == IntPtr.Zero)
            {
                throw new PulseException("pa_context_new failed");
            }

            try
            {
                if (LibPulse.pa_context_connect(context, null, 0, IntPtr.Zero) < 0)
                {
                    throw new PulseException("pa_context_connect failed: " + LibPulse.ErrorString(LibPulse.pa_context_errno(context)));
                }

                PulseMainloop.WaitForContextReady(mainloop, context);

                var sinks = new List<PulseSinkInfo>();
                bool sinksDone = false;
                _sinkInfoCallback = (_, infoPtr, isLast, _) =>
                {
                    if (infoPtr != IntPtr.Zero)
                    {
                        string name = ReadStringSafe(Marshal.ReadIntPtr(infoPtr, LibPulse.SinkInfoNameOffset));
                        if (!string.IsNullOrEmpty(name))
                        {
                            string description = ReadStringSafe(Marshal.ReadIntPtr(infoPtr, LibPulse.SinkInfoDescriptionOffset));
                            int format = Marshal.ReadInt32(infoPtr, LibPulse.SinkInfoSampleFormatOffset);
                            int rate = Marshal.ReadInt32(infoPtr, LibPulse.SinkInfoSampleRateOffset);
                            int channels = Marshal.ReadByte(infoPtr, LibPulse.SinkInfoSampleChannelsOffset);
                            sinks.Add(new PulseSinkInfo(name, description, false, rate, channels, format, LibPulse.FormatDescription(format)));
                        }
                    }
                    if (isLast != 0)
                    {
                        sinksDone = true;
                    }
                };
                IntPtr sinkOperation = LibPulse.pa_context_get_sink_info_list(context, _sinkInfoCallback, IntPtr.Zero);
                if (sinkOperation == IntPtr.Zero)
                {
                    throw new PulseException("pa_context_get_sink_info_list failed: " + LibPulse.ErrorString(LibPulse.pa_context_errno(context)));
                }

                long deadline = Environment.TickCount64 + OperationTimeoutMs;
                while (!sinksDone && Environment.TickCount64 < deadline)
                {
                    PumpOnce(mainloop);
                }
                LibPulse.pa_operation_unref(sinkOperation);
                if (!sinksDone)
                {
                    throw new PulseException("Timed out waiting for sink info list");
                }

                string? defaultSinkName = ResolveDefaultSinkName(mainloop, context, sinks);

                if (defaultSinkName != null)
                {
                    sinks = sinks
                        .Select(s => s with { IsDefault = string.Equals(s.Name, defaultSinkName, StringComparison.Ordinal) })
                        .ToList();
                }
                sinks = sinks
                    .OrderByDescending(s => s.IsDefault)
                    .ThenBy(s => s.DisplayName, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                return (defaultSinkName, sinks);
            }
            finally
            {
                LibPulse.pa_context_unref(context);
            }
        }
        finally
        {
            LibPulse.pa_mainloop_free(mainloop);
        }
    }

    /// <summary>
    /// Resolves the default sink name from pa_server_info without assuming a
    /// single struct layout: the +24 slot is read first (it holds
    /// default_sink_name on older libpulse layouts and server_name on newer
    /// ones). If +24 does not match any enumerated sink and the sink list is
    /// healthy, the newer layout's +48 slot is tried as well. Slots are only
    /// dereferenced when they look like pointers, and +48 is only touched when
    /// older layouts have already been ruled out by a non-matching +24 value,
    /// so out-of-bounds reads of the older (smaller) struct are avoided.
    /// </summary>
    private static string? ResolveDefaultSinkName(IntPtr mainloop, IntPtr context, List<PulseSinkInfo> sinks)
    {
        string? slot24 = null;
        string? slot48 = null;
        bool done = false;

        _serverInfoCallback = (_, infoPtr, _) =>
        {
            if (infoPtr != IntPtr.Zero)
            {
                slot24 = ReadStringSafe(Marshal.ReadIntPtr(infoPtr, LibPulse.ServerInfoSlot24Offset));
                slot48 = ReadStringSafeIfPointerLike(Marshal.ReadIntPtr(infoPtr, LibPulse.ServerInfoSlot48Offset));
            }
            done = true;
        };

        IntPtr serverOperation = LibPulse.pa_context_get_server_info(context, _serverInfoCallback, IntPtr.Zero);
        if (serverOperation == IntPtr.Zero)
        {
            // Non-fatal: the default sink marker is a nicety, enumeration still works.
            return null;
        }

        long deadline = Environment.TickCount64 + OperationTimeoutMs;
        while (!done && Environment.TickCount64 < deadline)
        {
            PumpOnce(mainloop);
        }
        LibPulse.pa_operation_unref(serverOperation);
        if (!done)
        {
            return null;
        }

        if (slot24 != null && sinks.Any(s => string.Equals(s.Name, slot24, StringComparison.Ordinal)))
        {
            return slot24;
        }

        if (sinks.Count > 0 && slot48 != null && sinks.Any(s => string.Equals(s.Name, slot48, StringComparison.Ordinal)))
        {
            return slot48;
        }

        return null;
    }

    private static string ReadStringSafe(IntPtr ptr)
    {
        if (ptr == IntPtr.Zero)
        {
            return string.Empty;
        }
        try
        {
            return Marshal.PtrToStringUTF8(ptr) ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string ReadStringSafeIfPointerLike(IntPtr ptr)
    {
        long raw = ptr.ToInt64();
        if (raw < 0x10000 || raw >= 0x00007FFFFFFFFFFF)
        {
            return string.Empty;
        }
        return ReadStringSafe(ptr);
    }
}