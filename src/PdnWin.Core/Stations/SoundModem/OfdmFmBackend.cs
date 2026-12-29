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
    // Detail trace can produce a handful of lines per burst; on a busy channel that would soon
    // fill the console, so Detail lines are token-bucketed and the omission is said once.
    private const double TraceLinesPerSecond = 12;
    private const double TraceBurst = 60;

    private readonly Channel<(byte[] Frame, DateTimeOffset At)> _monitor = Channel.CreateUnbounded<(byte[], DateTimeOffset)>();
    private readonly Action<HeardFrame> _frameHeard;
    private readonly Action<Exception>? _monitorFaulted;
    private readonly Action<StationNotice>? _diagnosticSink;
    private readonly TimeProvider _time;
    private readonly Task _monitorPump;
    private readonly Lock _reportGate = new();
    private readonly Lock _traceGate = new();
    private DateTimeOffset _lastCompleted;
    private HashSet<string> _reportedFrames = [];
    private Exception? _lastFailure;
    private int _monitorFaultedOnce;
    private volatile bool _channelBusy;
    private double _traceTokens = TraceBurst;
    private DateTimeOffset _traceRefilled;
    private int _traceSuppressed;
    private volatile bool _disposed;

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
        _traceRefilled = time.GetUtcNow();
        Port.FrameReceived += OnFrameReceived;
        Host.Trace += OnTrace;
        Host.LinkState += OnLinkState;
        Host.ChannelBusy += OnChannelBusy;
        // The README promises the measured signal, speed and format choices, lead learning and
        // hiss-floor hints; those are Detail lines, and the host filters to Flow until told.
        Host.TraceLevel = TraceLevel.Detail;
        _monitorPump = Task.Run(MonitorLoop);
    }

    public OfdmFmStationHost Host { get; }

    public OfdmFmLinkTuning Tuning { get; }

    public ModemFramePort Port { get; }

    public ModemAx25Transport Frames { get; }

    public OfdmFmSessionTuning Sessions { get; }

    /// <summary>The OFDM-FM station's own channel-busy state, including its receiver-audio
    /// quieting and the radio indication its host was given.</summary>
    public bool ChannelBusy => _channelBusy;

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
            Host.ChannelBusy -= OnChannelBusy;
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

    private void OnChannelBusy(ChannelBusyEvent e)
    {
        if (!_disposed)
        {
            _channelBusy = e.Busy;
        }
    }

    // Runs inside the host's lock: copy the frame out and return, so nothing slower (the monitor
    // formatter, the UI) runs there.
    private void OnFrameReceived(byte[] frame) =>
        _monitor.Writer.TryWrite((frame, _time.GetUtcNow()));

    private void OnTrace(TraceEvent line)
    {
        if (_disposed)
        {
            return;
        }

        if (line.Level == TraceLevel.Flow)
        {
            FlushSuppressed();
            Enqueue(line.Text);
            return;
        }

        string? summary = null;
        lock (_traceGate)
        {
            DateTimeOffset now = _time.GetUtcNow();
            double elapsed = (now - _traceRefilled).TotalSeconds;
            if (elapsed > 0)
            {
                _traceRefilled = now;
                _traceTokens = Math.Min(TraceBurst, _traceTokens + (elapsed * TraceLinesPerSecond));
            }

            if (_traceTokens < 1.0)
            {
                _traceSuppressed++;
                return;
            }

            _traceTokens -= 1.0;
            if (_traceSuppressed > 0)
            {
                summary = SuppressedSummary(_traceSuppressed);
                _traceSuppressed = 0;
            }
        }

        if (summary is not null)
        {
            Enqueue("(" + summary + ")");
        }

        Enqueue(line.Text);
    }

    private void FlushSuppressed()
    {
        string? summary = null;
        lock (_traceGate)
        {
            if (_traceSuppressed > 0)
            {
                summary = SuppressedSummary(_traceSuppressed);
                _traceSuppressed = 0;
            }
        }

        if (summary is not null)
        {
            Enqueue("(" + summary + ")");
        }
    }

    private static string SuppressedSummary(int count) =>
        string.Create(CultureInfo.InvariantCulture, $"{count} modem trace lines not shown");

    private void OnLinkState(LinkStateEvent e)
    {
        if (_disposed || e.Address.IsEveryone || e.Address.IsKeyOnly || e.Address.Bytes.IsEmpty)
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

    private void Enqueue(string text)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            _diagnosticSink?.Invoke(new StationNotice(NoticeLevel.Info, "ofdm-fm: " + text));
        }
        catch (Exception)
        {
            // A console subscriber's fault must not end the modem's diagnostics.
        }
    }

    private static string Kbit(double bitsPerSecond) =>
        (bitsPerSecond / 1000.0).ToString(bitsPerSecond < 1000 ? "0.00" : "0.0", CultureInfo.InvariantCulture);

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
