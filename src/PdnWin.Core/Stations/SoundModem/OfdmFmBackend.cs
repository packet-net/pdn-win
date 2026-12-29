using System.Globalization;
using System.Text;
using System.Threading.Channels;
using M0LTE.OfdmFm;
using Packet.Ax25.ModemHost;
using Packet.ModemHost;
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
    private readonly Channel<StationNotice> _diagnostics = Channel.CreateBounded<StationNotice>(
        new BoundedChannelOptions(2048) { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });
    private readonly Action<HeardFrame> _frameHeard;
    private readonly Action<Exception>? _monitorFaulted;
    private readonly Action<StationNotice>? _diagnosticSink;
    private readonly TimeProvider _time;
    private readonly Task _monitorPump;
    private readonly Task _diagnosticPump;
    private readonly Lock _reportGate = new();
    private DateTimeOffset _lastCompleted;
    private HashSet<string> _reportedFrames = [];
    private Exception? _lastFailure;
    private int _monitorFaultedOnce;
    private bool _disposed;

    public OfdmFmBackend(
        OfdmFmStationHost host,
        OfdmFmLinkTuning tuning,
        ModemFramePort port,
        ModemAx25Transport frames,
        TimeProvider time,
        Action<HeardFrame> frameHeard,
        Action<Exception>? monitorFaulted = null,
        Action<StationNotice>? diagnosticSink = null)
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
        _diagnosticSink = diagnosticSink;
        Port.FrameReceived += OnFrameReceived;
        Host.Trace += OnTrace;
        Host.LinkState += OnLinkState;
        Host.BurstNotDecoded += OnBurstNotDecoded;
        Host.ModemSent += OnModemSent;
        _monitorPump = Task.Run(MonitorLoop);
        _diagnosticPump = Task.Run(DiagnosticLoop);
    }

    public OfdmFmStationHost Host { get; }

    public OfdmFmLinkTuning Tuning { get; }

    public ModemFramePort Port { get; }

    public ModemAx25Transport Frames { get; }

    public OfdmFmSessionTuning Sessions { get; }

    /// <summary>True once for each actual transmission completion. Coalesced waiters of the same
    /// frame all see the same Completed instant and bytes, so only the first reports a monitor
    /// entry; a distinct frame completing on the same tick still reports.</summary>
    public bool ShouldReportTransmission(DateTimeOffset completed, ReadOnlySpan<byte> frame)
    {
        string key = Convert.ToBase64String(frame);
        lock (_reportGate)
        {
            if (completed != _lastCompleted)
            {
                _lastCompleted = completed;
                _reportedFrames = new HashSet<string>(StringComparer.Ordinal);
            }

            return _reportedFrames.Add(key);
        }
    }

    /// <summary>True once for each failed send. Coalesced waiters of the same frame receive the
    /// same exception instance, so the warning is said once.</summary>
    public bool ShouldReportFailure(Exception failure)
    {
        lock (_reportGate)
        {
            if (ReferenceEquals(_lastFailure, failure))
            {
                return false;
            }

            _lastFailure = failure;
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
            Host.Trace -= OnTrace;
            Host.LinkState -= OnLinkState;
            Host.BurstNotDecoded -= OnBurstNotDecoded;
            Host.ModemSent -= OnModemSent;
            _monitor.Writer.TryComplete();
            _diagnostics.Writer.TryComplete();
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

            try
            {
                await _diagnosticPump.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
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

    private void OnTrace(TraceEvent line) => Enqueue(line.Text);

    private void OnLinkState(LinkStateEvent e)
    {
        if (e.Address.IsEveryone || e.Address.IsKeyOnly || e.Address.Bytes.IsEmpty)
        {
            return;
        }

        string peer = Encoding.ASCII.GetString(e.Address.Bytes);
        if (e.Gone)
        {
            Enqueue(peer + " gone");
            return;
        }

        if (!e.Located)
        {
            Enqueue(string.Create(CultureInfo.InvariantCulture, $"{peer} first contact, {e.DatagramRoom} bytes a burst"));
            return;
        }

        string rate = e.RateBitsPerSecond is double outBits ? Kbit(outBits) + " kbit/s out" : "rate unknown";
        string back = e.RecommendedRateBitsPerSecond is double backBits ? Kbit(backBits) + " back" : "no back rate";
        string knowledge = e.Knowledge switch
        {
            LinkKnowledge.Report => "report",
            LinkKnowledge.OwnEstimate => "estimate",
            LinkKnowledge.FirstContact => "first contact",
            _ => "configured",
        };
        string path = e.PathState switch
        {
            LinkPathState.Up => "path up",
            LinkPathState.BeingQueried => "path queried",
            LinkPathState.Gone => "path gone",
            _ => "path unknown",
        };
        Enqueue(string.Create(
            CultureInfo.InvariantCulture,
            $"{peer} {rate}, {back}, {e.DatagramRoom} bytes a burst, {knowledge}, {e.AgeSeconds:0} s old, {path}"));
    }

    private void OnBurstNotDecoded(BurstNotDecodedEvent e)
    {
        string peer = Encoding.ASCII.GetString(e.Address.Bytes);
        Enqueue(peer + " heard a burst from us and could not decode it");
    }

    private void OnModemSent(ModemSentEvent e)
    {
        if (e.Kind == ModemSentKind.Clash)
        {
            Enqueue("station number clash, moving to another number");
        }
    }

    private void Enqueue(string text) =>
        _diagnostics.Writer.TryWrite(new StationNotice(NoticeLevel.Info, "ofdm-fm: " + text));

    private static string Kbit(double bitsPerSecond) =>
        (bitsPerSecond / 1000.0).ToString(bitsPerSecond < 1000 ? "0.00" : "0.0", CultureInfo.InvariantCulture);

    private async Task DiagnosticLoop()
    {
        try
        {
            await foreach (StationNotice notice in _diagnostics.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                try
                {
                    _diagnosticSink?.Invoke(notice);
                }
                catch (Exception)
                {
                    // A UI subscriber's fault must not end the modem's diagnostic pump.
                }
            }
        }
        catch (Exception)
        {
            // The channel was completed or the pipeline is being torn down.
        }
    }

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
                        try
                        {
                            _monitorFaulted?.Invoke(ex);
                        }
                        catch (Exception)
                        {
                            // The fault reporter itself failed; keep draining frames regardless.
                        }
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
