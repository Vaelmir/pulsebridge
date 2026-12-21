using System.Runtime.InteropServices;

namespace PulseBridge.Linux.Native;

internal enum PaContextState
{
    Invalid = -1,
    Unresolved = 0,
    Connecting = 1,
    Authorizing = 2,
    SettingName = 3,
    Ready = 4,
    Failed = 5,
    Terminated = 6,
    Dead = 7,
    Prefbuf = 8,
    FreeSpec = 9,
    DrainTarget = 10
}

/// <summary>
/// P/Invoke bindings for the PulseAudio client libraries (libpulse.so.0 and
/// libpulse-simple.so.0). The same ABI is served natively by PulseAudio and by
/// PipeWire's pipewire-pulse compatibility server.
/// </summary>
internal static class LibPulse
{
    private const string PulseLibrary = "libpulse.so.0";

    // pa_stream_direction_t
    public const int PaStreamRecord = 1;

    // pa_sample_format_t
    public const int PaSampleU8 = 0;
    public const int PaSampleALaw = 1;
    public const int PaSampleULaw = 2;
    public const int PaSampleS16Ne = 3;
    public const int PaSampleS16Be = 4;
    public const int PaSampleFloat32Ne = 5;
    public const int PaSampleFloat32Be = 6;
    public const int PaSampleS32Ne = 7;
    public const int PaSampleS32Be = 8;
    public const int PaSampleS24Ne = 9;
    public const int PaSampleS24Be = 10;
    public const int PaSampleS24_32Ne = 11;
    public const int PaSampleS24_32Be = 12;

    [StructLayout(LayoutKind.Sequential)]
    public struct PaSampleSpec
    {
        public int Format;
        public uint Rate;
        public byte Channels;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PaBufferAttr
    {
        public uint Maxlength;
        public uint Tlength;
        public uint Prebuf;
        public uint Minreq;
        public uint Fragsize;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate void PaServerInfoCb(IntPtr context, IntPtr info, IntPtr userdata);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate void PaSinkInfoCb(IntPtr context, IntPtr info, int isLast, IntPtr userdata);

    // ---- libpulse.so.0: mainloop + context ----

    [DllImport(PulseLibrary, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr pa_mainloop_new();

    [DllImport(PulseLibrary, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr pa_mainloop_get_api(IntPtr mainloop);

    [DllImport(PulseLibrary, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pa_mainloop_iterate(IntPtr mainloop, int block, out int retval);

    [DllImport(PulseLibrary, CallingConvention = CallingConvention.Cdecl)]
    public static extern void pa_mainloop_quit(IntPtr mainloop, int retval);

    [DllImport(PulseLibrary, CallingConvention = CallingConvention.Cdecl)]
    public static extern void pa_mainloop_free(IntPtr mainloop);

    [DllImport(PulseLibrary, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr pa_context_new(IntPtr mainloopApi, [MarshalAs(UnmanagedType.LPStr)] string name);

    [DllImport(PulseLibrary, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pa_context_connect(IntPtr context, [MarshalAs(UnmanagedType.LPStr)] string? server, uint flags, IntPtr spawnApi);

    [DllImport(PulseLibrary, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pa_context_get_state(IntPtr context);

    [DllImport(PulseLibrary, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pa_context_errno(IntPtr context);

    [DllImport(PulseLibrary, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr pa_strerror(int error);

    [DllImport(PulseLibrary, CallingConvention = CallingConvention.Cdecl)]
    public static extern void pa_context_unref(IntPtr context);

    // pa_context_get_server_info / pa_context_get_sink_info_list return a
    // pa_operation* (NULL on failure), not an int.
    [DllImport(PulseLibrary, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr pa_context_get_server_info(IntPtr context, PaServerInfoCb callback, IntPtr userdata);

    [DllImport(PulseLibrary, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr pa_context_get_sink_info_list(IntPtr context, PaSinkInfoCb callback, IntPtr userdata);

    [DllImport(PulseLibrary, CallingConvention = CallingConvention.Cdecl)]
    public static extern void pa_operation_unref(IntPtr operation);

    // ---- libpulse.so.0: streams ----
    //
    // NOTE: the pa_simple API (libpulse-simple.so.0) is deliberately NOT used:
    // against PipeWire's pipewire-pulse server it fails systematically
    // (record reads return "Bad state", playback creation returns "Invalid
    // argument") even from plain C, while the pa_stream API works correctly
    // (verified with parec and the PulseBridge smoke test). The stream API is
    // also what the standard PulseAudio tooling uses.

    // pa_stream_state_t (pulse/def.h)
    public const int PaStreamUnconnected = 0;
    public const int PaStreamCreating = 1;
    public const int PaStreamReady = 2;
    public const int PaStreamFailed = 3;
    public const int PaStreamTerminated = 4;

    [DllImport(PulseLibrary, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr pa_stream_new(IntPtr context, [MarshalAs(UnmanagedType.LPStr)] string name, ref PaSampleSpec sampleSpec, IntPtr channelMap);

    [DllImport(PulseLibrary, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pa_stream_connect_record(IntPtr stream, [MarshalAs(UnmanagedType.LPStr)] string? device, ref PaBufferAttr bufferAttr, uint flags);

    [DllImport(PulseLibrary, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pa_stream_get_state(IntPtr stream);

    [DllImport(PulseLibrary, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pa_stream_peek(IntPtr stream, out IntPtr data, out nuint nbytes);

    [DllImport(PulseLibrary, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pa_stream_drop(IntPtr stream);

    [DllImport(PulseLibrary, CallingConvention = CallingConvention.Cdecl)]
    public static extern nuint pa_stream_readable_size(IntPtr stream);

    [DllImport(PulseLibrary, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pa_stream_disconnect(IntPtr stream);

    [DllImport(PulseLibrary, CallingConvention = CallingConvention.Cdecl)]
    public static extern void pa_stream_unref(IntPtr stream);

    // Field offsets inside pa_server_info / pa_sink_info, verified empirically
    // against PipeWire 1.6.2 (libpulse) and stable across the layouts seen in
    // the wild. The info structs are only valid inside their callback; fields
    // are read directly from the callback pointer instead of declaring the
    // full (large, version-varying) struct layouts.
    //
    // pa_server_info: user_name@0, host_name@8, server_version@16,
    //   slot24@24 = server_name on newer libpulse layouts (older layouts put
    //   default_sink_name there), default_sink_name@48, default_source_name@56
    //   on newer layouts. The enumerator matches candidate slots against
    //   enumerated sink names instead of assuming one layout.
    public const int ServerInfoSlot24Offset = 24;
    public const int ServerInfoSlot48Offset = 48;

    // pa_sink_info: name@0 (ptr), index@8 (u32), description@16 (ptr),
    //   sample_spec.format@24 (i32), sample_spec.rate@28 (u32),
    //   sample_spec.channels@32 (u8)
    public const int SinkInfoNameOffset = 0;
    public const int SinkInfoDescriptionOffset = 16;
    public const int SinkInfoSampleFormatOffset = 24;
    public const int SinkInfoSampleRateOffset = 28;
    public const int SinkInfoSampleChannelsOffset = 32;

    public static string ErrorString(int error)
    {
        IntPtr ptr = pa_strerror(error);
        return ptr == IntPtr.Zero ? $"pulse error {error}" : Marshal.PtrToStringUTF8(ptr) ?? $"pulse error {error}";
    }

    public static string FormatDescription(int format) => format switch
    {
        PaSampleU8 => "U8",
        PaSampleALaw => "A-Law",
        PaSampleULaw => "Mu-Law",
        PaSampleS16Ne => "PCM 16-bit LE",
        PaSampleS16Be => "PCM 16-bit BE",
        PaSampleFloat32Ne => "Float 32-bit LE",
        PaSampleFloat32Be => "Float 32-bit BE",
        PaSampleS32Ne => "PCM 32-bit LE",
        PaSampleS32Be => "PCM 32-bit BE",
        PaSampleS24Ne => "PCM 24-bit LE",
        PaSampleS24Be => "PCM 24-bit BE",
        PaSampleS24_32Ne => "PCM 24-in-32 LE",
        PaSampleS24_32Be => "PCM 24-in-32 BE",
        _ => $"Format {format}"
    };
}