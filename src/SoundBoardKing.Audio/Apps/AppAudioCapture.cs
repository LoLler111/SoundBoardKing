using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wasapi.CoreAudioApi.Interfaces;

namespace SoundBoardKing.Audio.Apps;

/// <summary>
/// Copies what one app (a process and those it started) is playing, whatever device it plays on, through
/// Windows' process loopback. The app goes on playing as before: this only listens. Everything happens on
/// its own thread, which writes into the <see cref="AppAudioBuffer"/> until disposed.
/// </summary>
public sealed class AppAudioCapture : IDisposable
{
    // The name of the virtual device that does process loopback (VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK).
    private const string ProcessLoopbackDevice = @"VAD\Process_Loopback";
    private const int ActivationTimeoutMs = 5000;
    private const long BufferDuration = 200 * 10_000; // 200 ms, in 100 ns units

    private readonly int _processId;
    private readonly AppAudioBuffer _buffer;
    private readonly Action<Exception> _failed;
    private readonly ManualResetEvent _stop = new(false);

    /// <param name="failed">Called on the capture thread when Windows refuses or breaks the capture.</param>
    internal AppAudioCapture(int processId, AppAudioBuffer buffer, Action<Exception> failed)
    {
        _processId = processId;
        _buffer = buffer;
        _failed = failed;
        // A plain thread is in the multithreaded apartment, where the activation answers.
        new Thread(Run)
        {
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal,
            Name = "SoundBoardKing app audio",
        }.Start();
    }

    /// <summary>Documented from Windows 11 (build 20348), it is also in Windows 10 since version 2004.</summary>
    public static bool IsSupported => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041);

    /// <summary>Asks the thread to finish, without waiting for it.</summary>
    public void Dispose() => _stop.Set();

    private void Run()
    {
        try
        {
            using var client = Activate(_processId);
            using var ready = new AutoResetEvent(false);
            // The device has no format of its own: ask for the mixer's, Windows converts to it.
            client.Initialize(AudioClientShareMode.Shared,
                AudioClientStreamFlags.Loopback | AudioClientStreamFlags.EventCallback |
                AudioClientStreamFlags.AutoConvertPcm | AudioClientStreamFlags.SrcDefaultQuality,
                BufferDuration, 0, _buffer.WaveFormat, Guid.Empty);
            client.SetEventHandle(ready.SafeWaitHandle.DangerousGetHandle());
            var capture = client.AudioCaptureClient;
            client.Start();
            try
            {
                WaitHandle[] signals = [_stop, ready];
                while (WaitHandle.WaitAny(signals, 200) != 0)
                    ReadPackets(capture);
            }
            finally
            {
                client.Stop();
            }
        }
        catch (Exception ex)
        {
            if (!_stop.WaitOne(0))
                _failed(ex);
        }
    }

    private unsafe void ReadPackets(AudioCaptureClient capture)
    {
        int channels = _buffer.WaveFormat.Channels;
        while (capture.GetNextPacketSize() > 0)
        {
            var data = capture.GetBuffer(out int frames, out var flags);
            int samples = frames * channels;
            if ((flags & AudioClientBufferFlags.Silent) != 0)
                _buffer.Write(new float[samples]);
            else
                _buffer.Write(new ReadOnlySpan<float>((void*)data, samples));
            capture.ReleaseBuffer(frames);
        }
    }

    private static AudioClient Activate(int processId)
    {
        var parameters = new ActivationParams
        {
            ActivationType = 1, // AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK
            TargetProcessId = (uint)processId,
            LoopbackMode = 0, // PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE
        };
        int size = Marshal.SizeOf<ActivationParams>();
        var blob = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(parameters, blob, false);
            var variant = new BlobVariant { Type = 65 /* VT_BLOB */, Size = (uint)size, Data = blob };
            var completed = new Completion();
            var audioClient = typeof(IAudioClient).GUID;
            Marshal.ThrowExceptionForHR(
                ActivateAudioInterfaceAsync(ProcessLoopbackDevice, ref audioClient, ref variant, completed, out _));
            if (!completed.Done.Wait(ActivationTimeoutMs))
                throw new TimeoutException("Windows non ha risposto alla richiesta di ascoltare l'app.");
            Marshal.ThrowExceptionForHR(completed.Result);
            return new AudioClient((IAudioClient)completed.Interface!);
        }
        finally
        {
            Marshal.FreeHGlobal(blob);
        }
    }

    [DllImport("Mmdevapi.dll", ExactSpelling = true)]
    private static extern int ActivateAudioInterfaceAsync(
        [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
        ref Guid interfaceId,
        ref BlobVariant activationParams,
        IActivateAudioInterfaceCompletionHandler completionHandler,
        out IActivateAudioInterfaceAsyncOperation operation);

    /// <summary>AUDIOCLIENT_ACTIVATION_PARAMS with its process loopback part.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ActivationParams
    {
        public int ActivationType;
        public uint TargetProcessId;
        public int LoopbackMode;
    }

    /// <summary>A PROPVARIANT holding a blob.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct BlobVariant
    {
        public ushort Type;
        public ushort Reserved1;
        public ushort Reserved2;
        public ushort Reserved3;
        public uint Size;
        public IntPtr Data;
    }

    /// <summary>Marks the handler as callable from any thread: the activation refuses one that is not.</summary>
    [ComImport, Guid("94ea2b94-e9cc-49e0-c0ff-ee64ca8f5b90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAgile;

    [ComVisible(true)]
    private sealed class Completion : IActivateAudioInterfaceCompletionHandler, IAgile
    {
        public ManualResetEventSlim Done { get; } = new();
        public int Result { get; private set; }
        public object? Interface { get; private set; }

        public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation)
        {
            try
            {
                activateOperation.GetActivateResult(out int result, out object activated);
                Result = result;
                Interface = activated;
            }
            catch (Exception ex)
            {
                Result = ex.HResult;
            }
            Done.Set();
        }
    }
}
