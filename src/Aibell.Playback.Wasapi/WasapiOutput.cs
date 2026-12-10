using System.Runtime.InteropServices;
using Aibell.Playback.Core;

namespace Aibell.Playback.Wasapi;

/// <summary>
/// The default Windows playback device through WASAPI in shared, event-driven mode. The stream is always interleaved stereo float at the
/// rate the device mixes at, and Windows converts it to whatever the device really takes. The COM objects are driven through their vtables
/// and are only ever touched from the output's own audio thread, which joins the multithreaded apartment.
/// When the device goes away (headphones unplugged, the default device changed) the stream is reopened on the new default device at the
/// same rate, so playback carries on without the engine noticing.
/// </summary>
internal sealed unsafe partial class WasapiOutput : IAudioOutput
{
    private const uint ClsctxAll = 0x17;
    private const uint CoinitMultithreaded = 0x0;
    private const int RenderFlow = 0;
    private const int MultimediaRole = 1;
    private const uint StreamFlagsEventCallback = 0x00040000;
    private const uint StreamFlagsSrcDefaultQuality = 0x08000000;
    private const uint StreamFlagsAutoConvertPcm = 0x80000000;
    private const ushort WaveFormatExtensible = 0xFFFE;
    private const long BufferDuration = 500_000; // 50 ms in 100 ns units: room for a garbage collection without a dropout.
    private static readonly TimeSpan OpenTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ReopenDelay = TimeSpan.FromMilliseconds(500);

    private static readonly Guid MmDeviceEnumeratorClass = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid MmDeviceEnumeratorInterface = new("A95664D2-9614-4F35-A746-DE8DB63617E6");
    private static readonly Guid AudioClientInterface = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
    private static readonly Guid AudioRenderClientInterface = new("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");
    private static readonly Guid IeeeFloatSubFormat = new("00000003-0000-0010-8000-00AA00389B71");

    private readonly AudioRenderCallback render;
    private readonly object gate = new();
    private readonly AutoResetEvent wake = new(false);
    private readonly AutoResetEvent bufferReady = new(false);
    private readonly Thread thread;
    private readonly ManualResetEventSlim opened = new(false);
    private Exception? openFailure;
    private bool requestedRunning;
    private long requestVersion;
    private long appliedVersion;
    private bool disposing;
    private bool finished;

    // Owned by the audio thread.
    private nint enumerator;
    private nint client;
    private nint renderClient;
    private uint bufferFrames;
    private bool clientRunning;

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WaveFormatEx
    {
        public ushort FormatTag;
        public ushort Channels;
        public uint SamplesPerSecond;
        public uint AverageBytesPerSecond;
        public ushort BlockAlign;
        public ushort BitsPerSample;
        public ushort ExtraSize;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WaveFormatExtensibleFormat
    {
        public WaveFormatEx Format;
        public ushort ValidBitsPerSample;
        public uint ChannelMask;
        public Guid SubFormat;
    }

    [LibraryImport("ole32.dll")] private static partial int CoInitializeEx(nint reserved, uint flags);
    [LibraryImport("ole32.dll")] private static partial void CoUninitialize();
    [LibraryImport("ole32.dll")] private static partial void CoTaskMemFree(nint memory);
    [LibraryImport("ole32.dll")] private static partial int CoCreateInstance(Guid* classId, nint outer, uint context, Guid* interfaceId, nint* instance);
    [LibraryImport("avrt.dll", StringMarshalling = StringMarshalling.Utf16)] private static partial nint AvSetMmThreadCharacteristicsW(string task, uint* index);
    [LibraryImport("avrt.dll")][return: MarshalAs(UnmanagedType.Bool)] private static partial bool AvRevertMmThreadCharacteristics(nint handle);

    public WasapiOutput(AudioRenderCallback render)
    {
        ArgumentNullException.ThrowIfNull(render);
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("WASAPI is only used on Windows.");
        this.render = render;
        thread = new Thread(Run) { IsBackground = true, Name = "Aibell WASAPI output", Priority = ThreadPriority.Highest };
        thread.Start();
        if (!opened.Wait(OpenTimeout))
        {
            Dispose();
            throw new InvalidOperationException("The Windows sound device did not answer.");
        }
        if (openFailure is not null)
        {
            Dispose();
            throw new InvalidOperationException(openFailure.Message, openFailure);
        }
    }

    public uint SampleRate { get; private set; }

    public void Start() => Request(running: true);

    public void Stop() => Request(running: false);

    public void Dispose()
    {
        lock (gate)
        {
            if (disposing) return;
            disposing = true;
        }
        wake.Set();
        if (Thread.CurrentThread != thread) thread.Join();
        wake.Dispose();
        bufferReady.Dispose();
        opened.Dispose();
    }

    // The audio thread applies the request; Start and Stop wait for it, so after Stop returns the callback is no longer running.
    private void Request(bool running)
    {
        long version;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposing, this);
            if (requestedRunning == running && appliedVersion == requestVersion) return;
            requestedRunning = running;
            version = ++requestVersion;
        }
        wake.Set();
        if (Thread.CurrentThread == thread) return;
        lock (gate)
        {
            while (appliedVersion < version && !finished) Monitor.Wait(gate);
        }
    }

    private void Run()
    {
        bool comReady = CoInitializeEx(0, CoinitMultithreaded) >= 0;
        nint mmcss = 0;
        try
        {
            uint taskIndex = 0;
            mmcss = AvSetMmThreadCharacteristicsW("Pro Audio", &taskIndex);
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            // Without the multimedia scheduler the thread keeps its high priority, which is enough.
        }
        try
        {
            try
            {
                Open();
            }
            catch (Exception exception)
            {
                openFailure = exception;
                return;
            }
            finally
            {
                opened.Set();
            }
            Loop();
        }
        finally
        {
            CloseClient();
            if (enumerator != 0) Release(enumerator);
            enumerator = 0;
            if (mmcss != 0) AvRevertMmThreadCharacteristics(mmcss);
            if (comReady) CoUninitialize();
            lock (gate)
            {
                finished = true;
                Monitor.PulseAll(gate);
            }
        }
    }

    private void Loop()
    {
        WaitHandle[] whileRunning = [wake, bufferReady];
        while (true)
        {
            if (clientRunning) WaitHandle.WaitAny(whileRunning, TimeSpan.FromSeconds(2));
            else if (client == 0 && requestedRunning) wake.WaitOne(ReopenDelay);
            else wake.WaitOne();

            bool wanted;
            long version;
            lock (gate)
            {
                if (disposing) return;
                wanted = requestedRunning;
                version = requestVersion;
            }
            try
            {
                if (client == 0 && wanted) Open();
                if (wanted && !clientRunning && client != 0)
                {
                    Fill();
                    Check(((delegate* unmanaged[Stdcall]<nint, int>)Slot(client, 10))(client), "start the sound device");
                    clientRunning = true;
                }
                else if (!wanted && clientRunning)
                {
                    clientRunning = false;
                    Drain();
                    _ = ((delegate* unmanaged[Stdcall]<nint, int>)Slot(client, 11))(client);
                    _ = ((delegate* unmanaged[Stdcall]<nint, int>)Slot(client, 12))(client);
                }
                if (clientRunning) Fill();
            }
            catch (InvalidOperationException)
            {
                // The device went away or refused to go on: drop it and reopen the default device while playback is wanted.
                CloseClient();
            }
            lock (gate)
            {
                if (version > appliedVersion) appliedVersion = version;
                Monitor.PulseAll(gate);
            }
        }
    }

    // The audio already queued counts as played, so it has to reach the speakers before the stream stops: otherwise the end of every
    // track, and the moment before every pause, would be cut. The wait is bounded by the buffer length, so a stuck device cannot hang Stop.
    private void Drain()
    {
        long deadline = Environment.TickCount64 + (bufferFrames * 1000L / Math.Max(1u, SampleRate)) + 50;
        while (Environment.TickCount64 < deadline)
        {
            uint padding;
            if (((delegate* unmanaged[Stdcall]<nint, uint*, int>)Slot(client, 6))(client, &padding) < 0 || padding == 0) return;
            bufferReady.WaitOne(10);
        }
    }

    private void Fill()
    {
        uint padding;
        Check(((delegate* unmanaged[Stdcall]<nint, uint*, int>)Slot(client, 6))(client, &padding), "read the sound device buffer");
        uint available = bufferFrames - padding;
        if (available == 0) return;
        byte* data;
        Check(((delegate* unmanaged[Stdcall]<nint, uint, byte**, int>)Slot(renderClient, 3))(renderClient, available, &data), "get the sound device buffer");
        Span<float> buffer = new(data, (int)available * AudioChannels.Channels);
        try
        {
            render(buffer);
        }
        catch (Exception)
        {
            buffer.Clear();
        }
        Check(((delegate* unmanaged[Stdcall]<nint, uint, uint, int>)Slot(renderClient, 4))(renderClient, available, 0), "hand audio to the sound device");
    }

    private void Open()
    {
        if (enumerator == 0)
        {
            Guid classId = MmDeviceEnumeratorClass, interfaceId = MmDeviceEnumeratorInterface;
            nint created;
            Check(CoCreateInstance(&classId, 0, ClsctxAll, &interfaceId, &created), "list the sound devices");
            enumerator = created;
        }
        nint device;
        Check(((delegate* unmanaged[Stdcall]<nint, int, int, nint*, int>)Slot(enumerator, 4))(enumerator, RenderFlow, MultimediaRole, &device),
            "find the default sound device");
        try
        {
            Guid audioClient = AudioClientInterface;
            nint activated;
            Check(((delegate* unmanaged[Stdcall]<nint, Guid*, uint, nint, nint*, int>)Slot(device, 3))(device, &audioClient, ClsctxAll, 0, &activated),
                "open the sound device");
            client = activated;
        }
        finally
        {
            Release(device);
        }
        try
        {
            if (SampleRate == 0)
            {
                WaveFormatEx* mix;
                Check(((delegate* unmanaged[Stdcall]<nint, WaveFormatEx**, int>)Slot(client, 8))(client, &mix), "read the sound device format");
                SampleRate = mix->SamplesPerSecond;
                CoTaskMemFree((nint)mix);
            }
            WaveFormatExtensibleFormat format = new()
            {
                Format = new WaveFormatEx
                {
                    FormatTag = WaveFormatExtensible,
                    Channels = AudioChannels.Channels,
                    SamplesPerSecond = SampleRate,
                    AverageBytesPerSecond = SampleRate * AudioChannels.Channels * sizeof(float),
                    BlockAlign = AudioChannels.Channels * sizeof(float),
                    BitsPerSample = 32,
                    ExtraSize = 22,
                },
                ValidBitsPerSample = 32,
                ChannelMask = 0x3,
                SubFormat = IeeeFloatSubFormat,
            };
            Check(((delegate* unmanaged[Stdcall]<nint, int, uint, long, long, WaveFormatExtensibleFormat*, Guid*, int>)Slot(client, 3))(
                client, 0, StreamFlagsEventCallback | StreamFlagsAutoConvertPcm | StreamFlagsSrcDefaultQuality, BufferDuration, 0, &format, null),
                "set up the sound device");
            uint frames;
            Check(((delegate* unmanaged[Stdcall]<nint, uint*, int>)Slot(client, 4))(client, &frames), "read the sound device buffer size");
            bufferFrames = frames;
            Check(((delegate* unmanaged[Stdcall]<nint, nint, int>)Slot(client, 13))(client, bufferReady.SafeWaitHandle.DangerousGetHandle()),
                "connect the sound device event");
            Guid renderInterface = AudioRenderClientInterface;
            nint service;
            Check(((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Slot(client, 14))(client, &renderInterface, &service), "open the sound device stream");
            renderClient = service;
        }
        catch
        {
            CloseClient();
            throw;
        }
    }

    private void CloseClient()
    {
        if (client != 0 && clientRunning) _ = ((delegate* unmanaged[Stdcall]<nint, int>)Slot(client, 11))(client);
        clientRunning = false;
        if (renderClient != 0) Release(renderClient);
        renderClient = 0;
        if (client != 0) Release(client);
        client = 0;
    }

    private static nint Slot(nint instance, int index) => (*(nint**)instance)[index];

    private static void Release(nint instance) => _ = ((delegate* unmanaged[Stdcall]<nint, uint>)Slot(instance, 2))(instance);

    private static void Check(int result, string what)
    {
        if (result < 0) throw new InvalidOperationException($"Windows could not {what} (0x{result:X8}).");
    }
}
