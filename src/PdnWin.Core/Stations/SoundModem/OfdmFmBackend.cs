using System.Threading.Channels;
using Packet.Ax25.ModemHost;
using Packet.SoundModem.Modems.OfdmFmStation;
using OfdmFmLinkTuning = Packet.Ax25.OfdmFm.OfdmFmLinkTuning;

namespace PdnWin.Core.Stations.SoundModem;

/// <summary>
/// The pieces one OFDM-FM pipeline owns: the station host, its adaptive link tuning, the shared
/// modem frame port, the AX.25 transport with link advice, and the session tuning that follows
/// links through that tuning.
/// </summary>
internal sealed class OfdmFmBackend : IDisposable
{
    private readonly Channel<(byte[] Frame, DateTimeOffset At)> _monitor = Channel.CreateUnbounded<(byte[], DateTimeOffset)>();
    private readonly Action<HeardFrame> _frameHeard;
    private readonly Action<Exception>? _monitorFaulted;
    private readonly TimeProvider _time;
    private readonly Task _monitorPump;
    private readonly Lock _reportGate = new();
    private DateTimeOffset _lastReported;
    private int _monitorFaultedOnce;
    private bool _disposed;

    public OfdmFmBackend(
        OfdmFmStationHost host,
        OfdmFmLinkTuning tuning,
        ModemFramePort port,
        ModemAx25Transport frames,
        TimeProvider time,
        Action<HeardFrame> frameHeard,
        Action<Exception>? monitorFaulted = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(tuning);
        ArgumentNullException.ThrowIfNull(port);
        ArgumentNullException.ThrowIfNull(frames);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(frameHeard);
        Host = host;
        Tuning = tuning;
        Port = port;
        Frames = frames;
        Sessions = new OfdmFmSessionTuning(tuning);
        _time = time;
        _frameHeard = frameHeard;
        _monitorFaulted = monitorFaulted;
        Port.FrameReceived += OnFrameReceived;
        _monitorPump = Task.Run(MonitorLoop);
    }

    public OfdmFmStationHost Host { get; }

    public OfdmFmLinkTuning Tuning { get; }

    public ModemFramePort Port { get; }

    public ModemAx25Transport Frames { get; }

    public OfdmFmSessionTuning Sessions { get; }

    /// <summary>True once for each actual transmission completion. Coalesced waiters of the same
    /// frame all see the same Completed instant, so only the first reports a monitor entry.</summary>
    public bool ShouldReportTransmission(DateTimeOffset completed)
    {
        lock (_reportGate)
        {
            if (completed == _lastReported)
            {
                return false;
            }

            _lastReported = completed;
            return true;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            Port.FrameReceived -= OnFrameReceived;
            _monitor.Writer.TryComplete();
            try
            {
                Sessions.Dispose();
            }
            finally
            {
                try
                {
                    await Frames.DisposeAsync().ConfigureAwait(false);
                }
                finally
                {
                    try
                    {
                        Port.Dispose();
                    }
                    finally
                    {
                        try
                        {
                            Tuning.Dispose();
                        }
                        finally
                        {
                            // The host joins its decode workers; doing that on the thread pool
                            // keeps a decode in progress from freezing the UI thread that stopped
                            // the station or changed mode.
                            await Task.Run(Host.Dispose).ConfigureAwait(false);
                        }
                    }
                }
            }
        }
        finally
        {
            try
            {
                await _monitorPump.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
            }
        }
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    // Runs inside the host's lock: copy the frame out and return, so nothing slower (the monitor
    // formatter, the UI) runs there.
    private void OnFrameReceived(byte[] frame) =>
        _monitor.Writer.TryWrite((frame, _time.GetUtcNow()));

    private async Task MonitorLoop()
    {
        try
        {
            await foreach ((byte[] frame, DateTimeOffset at) in _monitor.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                try
                {
                    _frameHeard(new HeardFrame(at, FrameDirection.Received, frame, new HeardFrameQuality(Mode: FmModes.OfdmFm)));
                }
                catch (Exception ex) when (!_disposed)
                {
                    // One subscriber's fault must not end the monitor pump for every later frame.
                    if (Interlocked.Exchange(ref _monitorFaultedOnce, 1) == 0)
                    {
                        _monitorFaulted?.Invoke(ex);
                    }
                }
                catch (Exception)
                {
                    // Disposal raced the handler.
                }
            }
        }
        catch (Exception)
        {
            // The channel was completed or the pipeline is being torn down.
        }
    }
}
