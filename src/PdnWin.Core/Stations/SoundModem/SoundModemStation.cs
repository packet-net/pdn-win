using System.Runtime.CompilerServices;
using System.Threading.Channels;
using M0LTE.Dsp;
using M0LTE.Radio.Audio;
using Packet.Ax25.ModemHost;
using Packet.Ax25.OfdmFm;
using Packet.Ax25.Sdl;
using Packet.Ax25.Session;
using Packet.Ax25.Transport;
using Packet.ModemHost;
using Packet.SoundModem.Audio;
using Packet.SoundModem.CarrierSense;
using Packet.SoundModem.Channel;
using Packet.SoundModem.Dsp;
using Packet.SoundModem.Modems;
using Packet.SoundModem.Modems.OfdmFmStation;
using PdnWin.Core.Sessions;
using PdnWin.Core.Settings;
using OfdmFmLinkTuning = Packet.Ax25.OfdmFm.OfdmFmLinkTuning;

namespace PdnWin.Core.Stations.SoundModem;

/// <summary>What a <see cref="SoundModemStation"/> runs.</summary>
public sealed record SoundModemStationOptions
{
    /// <summary>The modem mode, one of <see cref="FmModes.Names"/> or a catalogue mode.</summary>
    public required string Mode { get; init; }

    /// <summary>The modem's audio centre, for the modes that take one; null for the default.</summary>
    public double? CentreFrequencyHz { get; init; }

    /// <summary>The station's callsign, for modes that identify themselves on air (OFDM-FM).</summary>
    public string? Callsign { get; init; }

    /// <summary>OFDM-FM's occupied-bandwidth cap in kHz (11 for a 12.5 kHz channel, 16 for 25 kHz);
    /// null leaves it uncapped. Ignored by the other modes.</summary>
    public double? OccupiedBandwidthKhz { get; init; } = 11;

    /// <summary>Where the station keeps state that outlives a restart (the OFDM-FM identification
    /// time); null keeps none.</summary>
    public string? StateDirectory { get; init; }

    /// <summary>Where carrier sense comes from: the audio shape, or a Tait radio's control port.</summary>
    public CarrierSenseSettings CarrierSense { get; init; } = new();

    /// <summary>Channel access parameters.</summary>
    public ChannelAccess ChannelAccess { get; init; } = new();

    /// <summary>Waterfall lines per second. Must divide both DSP rates (12 and 48 kHz).</summary>
    public int WaterfallLinesPerSecond { get; init; } = 30;

    /// <summary>The modes to offer; null offers the whole FM list.</summary>
    public IReadOnlyList<string>? Modes { get; init; }

    /// <summary>The longest a transmit test may run.</summary>
    public double MaxTxTestSeconds { get; init; } = 30;
}

/// <summary>
/// pdn-soundmodem running in this process over a sound card: the station device for a radio on an
/// audio interface (an AIOC, a CM108 dongle, a Digirig).
/// </summary>
/// <remarks>
/// <para><b>One receive thread feeds everything.</b> It reads the card, meters it (clipping on
/// the card's own samples, peak and RMS after decimation, as the daemon does), decimates to the
/// mode's DSP rate, and hands the same block to the waterfall and to the modem channel. The
/// channel's transmitter runs as its own task and writes the card's output through the upsampler
/// when the mode's rate is below the card's.</para>
/// <para><b>Changing mode swaps the pipeline, not the card.</b> A new channel, decimator and
/// waterfall are built for the new mode's DSP rate and the receive thread picks them up at its
/// next block; the old transmitter is stopped (which unkeys, if it was keyed). The transport the
/// session layer holds is this station's, not the channel's, so sessions survive the swap.</para>
/// <para><b>Two receive paths, as the daemon has.</b> The channel's host path
/// (<see cref="SoundModemChannel.FrameReceived"/>) is what the session layer gets; the monitor
/// path (<see cref="SoundModemChannel.FrameReceivedWithQuality"/>) is a superset with
/// diagnostics, and is what the operator sees.</para>
/// </remarks>
public sealed class SoundModemStation :
    IStationDevice, ISpectrumFeature, IInputLevelFeature, IModeFeature, ITxTestFeature, IChannelAccessFeature,
    ICarrierSenseFeature, IReceiveAudioFeature
{
    private const int OfdmFmDspRate = 48000;

    /// <summary>What the operator is told when OFDM-FM is put on the air.</summary>
    public const string OfdmFmGuidance =
        "ofdm-fm: the modem owns channel access; TXDELAY, persistence and slot time do not apply (TXTAIL is kept). "
        + "Keep the squelch open and set the receiver hiss to about -24 dBFS rms with the Levels helper.";

    /// <summary>How long one of our frames must have waited for the channel to be shown as held.</summary>
    private static readonly TimeSpan HoldWorthShowing = TimeSpan.FromSeconds(1);

    private readonly ISoundCard _card;
    private readonly TimeProvider _time;
    private readonly Channel<Ax25InboundFrame> _inbound = Channel.CreateUnbounded<Ax25InboundFrame>();
    private readonly CancellationTokenSource _stopping = new();
    private readonly InputLevelMeter _meter;
    private readonly Thread _rxPump;
    private readonly Lock _gate = new();
    private readonly StationTransport _transport;
    private readonly int _waterfallLinesPerSecond;
    private readonly double _maxTxTestSeconds;
    private readonly IReadOnlyList<string> _modes;
    private readonly string? _callsign;
    private readonly string? _stateDirectory;
    private readonly CarrierSenseSettings _carrierSenseSettings;
    private readonly RadioCarrier? _radioCarrier;
    private readonly ReaderWriterLockSlim _pipelineUse = new(LockRecursionPolicy.NoRecursion);
    private readonly Lock _sessionGate = new();
    private readonly List<WeakReference<Ax25Session>> _observedSessions = [];
    private readonly ConditionalWeakTable<Ax25Session, object> _subscribedSessions = [];
    private readonly List<(WeakReference<Ax25Session> Session, SessionDefaults Defaults)> _pendingRestore = [];
    private readonly SemaphoreSlim _modeSwitch = new(1, 1);
    private OfdmFmSessionTuning? _sessionTuning;
    private int _ofdmLowLevelNoticed;
    private int _ofdmLowLevelRun;
    private const int MaxPendingNotices = 64;
    private const int MaxQueuedNotices = 4096;
    private readonly object _noticeGate = new();
    private readonly Queue<StationNotice> _notices = new();
    private readonly List<TaskCompletionSource> _noticeWaiters = [];
    private Action<StationNotice>? _notice;
    private Thread? _noticeThread;
    private bool _noticeStopped;
    private bool _noticeInFlight;
    private int _noticeDropped;

    // Carrier sense from the shape of the receiver's audio, fed at the card's rate. See Build.
    private readonly FmShapeBusyDetector? _carrierSense;
    private volatile Pipeline _pipeline;
    private ChannelAccess _access;
    private double? _centre;
    private double? _occupiedBandwidthKhz;
    private CancellationTokenSource? _txTest;
    private volatile bool _keyed;
    private bool _disposed;

    /// <inheritdoc />
    public int ReceiveAudioRate => _card.Input.SampleRate;

    /// <inheritdoc />
    public event Action<ReadOnlyMemory<float>>? ReceiveAudio;

    /// <summary>Starts a station over <paramref name="card"/>, which it then owns.</summary>
    public SoundModemStation(ISoundCard card, SoundModemStationOptions options, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(card);
        ArgumentNullException.ThrowIfNull(options);
        _card = card;
        _time = time ?? TimeProvider.System;
        _access = options.ChannelAccess;
        _centre = options.CentreFrequencyHz;
        _waterfallLinesPerSecond = options.WaterfallLinesPerSecond;
        _maxTxTestSeconds = options.MaxTxTestSeconds;
        _modes = options.Modes ?? FmModes.Names;
        _callsign = options.Callsign;
        _occupiedBandwidthKhz = options.OccupiedBandwidthKhz;
        _stateDirectory = options.StateDirectory;
        _carrierSenseSettings = options.CarrierSense;
        _transport = new StationTransport(this);
        int cardRate = card.Input.SampleRate;
        _carrierSense = cardRate >= FmShapeBusyDetector.MinimumSampleRate ? new FmShapeBusyDetector(cardRate) : null;
        if (_carrierSenseSettings.Kind == CarrierSenseKind.TaitCcdi
            && !string.IsNullOrWhiteSpace(_carrierSenseSettings.TaitPort))
        {
            _radioCarrier = RadioCarrier.Open(
                _carrierSenseSettings,
                line => RaiseNotice(new StationNotice(NoticeLevel.Warning, line)),
                _carrierSense,
                _time);
        }

        try
        {
            _pipeline = Build(options.Mode);
            _meter = new InputLevelMeter(_time);
            Activate(_pipeline);
        }
        catch
        {
            _radioCarrier?.DisposeAsync().AsTask().GetAwaiter().GetResult();
            throw;
        }

        _rxPump = new Thread(ReceivePump) { IsBackground = true, Name = "soundmodem-rx" };
        _rxPump.Start();
        _noticeThread = new Thread(NoticePump) { IsBackground = true, Name = "soundmodem-notice" };
        _noticeThread.Start();
    }

    /// <inheritdoc />
    public CarrierSenseStatus CarrierSense
    {
        get
        {
            BusyReading? audioReading = _carrierSense?.BusyReading;
            string audioDescription = _carrierSense is not null
                ? "FM squelch shape from the receiver audio"
                : "in-band energy (card below 48 kHz)";
            if (_radioCarrier is { Opened: true } radio)
            {
                if (radio.RadioBusy is not null)
                {
                    BusyReading? reading = radio.RadioReading;
                    return new CarrierSenseStatus(
                        CarrierSenseSource.Radio, radio.Description, radio.LastRssiDbm,
                        reading?.LevelDb, reading?.ThresholdDb, radio.LinkDown, radio.Problem);
                }

                return new CarrierSenseStatus(
                    CarrierSenseSource.Audio,
                    audioDescription,
                    radio.LastRssiDbm,
                    audioReading?.LevelDb,
                    audioReading?.ThresholdDb,
                    radio.LinkDown,
                    radio.Problem ?? $"{radio.Port}: waiting for the radio's carrier report; using audio");
            }

            string? problem = null;
            if (_carrierSenseSettings.Kind == CarrierSenseKind.TaitCcdi)
            {
                problem = _radioCarrier is { } failed
                    ? $"{failed.Description} unavailable ({failed.Error}); using audio"
                    : "Tait CCDI selected but no control port is set; using audio";
            }

            return new CarrierSenseStatus(
                CarrierSenseSource.Audio,
                audioDescription,
                DetectorLevelDb: audioReading?.LevelDb,
                DetectorThresholdDb: audioReading?.ThresholdDb,
                LinkDown: _radioCarrier is { } down && down.LinkDown,
                Problem: problem);
        }
    }

    /// <inheritdoc />
    public string DisplayName => _card.Name;

    /// <inheritdoc />
    public IAx25Transport Transport => _transport;

    /// <inheritdoc />
    public IReadOnlyList<string> Modes => _modes;

    /// <inheritdoc />
    public string Mode => _pipeline.Mode;

    /// <summary>The DSP rate of the current mode.</summary>
    public int DspRate => _pipeline.Channel.SampleRate;

    /// <summary>Whether the channel is occupied (we are transmitting, or carrier sense says so).</summary>
    public bool ChannelBusy
    {
        get
        {
            Pipeline pipeline = _pipeline;
            return pipeline.OfdmBackend is { } ofdm
                ? ofdm.ChannelBusy
                : pipeline.Channel.ChannelBusy;
        }
    }

    /// <inheritdoc />
    public ChannelAccess ChannelAccess => _access;

    /// <inheritdoc />
    public bool TxTestRunning
    {
        get
        {
            lock (_gate)
            {
                return _txTest is not null;
            }
        }
    }

    /// <inheritdoc />
    public event Action<HeardFrame>? FrameHeard;

    /// <inheritdoc />
    public event Action<bool>? TransmittingChanged;

    /// <inheritdoc />
    public event Action<StationNotice>? Notice
    {
        add
        {
            if (value is null)
            {
                return;
            }

            lock (_noticeGate)
            {
                if (_noticeStopped)
                {
                    return;
                }

                bool first = _notice is null;
                _notice += value;
                if (first && _noticeDropped > 0 && _notices.Count < MaxQueuedNotices)
                {
                    _notices.Enqueue(DroppedSummary(_noticeDropped));
                    _noticeDropped = 0;
                }

                Monitor.PulseAll(_noticeGate);
            }
        }
        remove
        {
            if (value is null)
            {
                return;
            }

            lock (_noticeGate)
            {
                _notice -= value;
                if (_notice is null && !_noticeInFlight)
                {
                    // Delivery is paused with no subscriber; let a waiter finish instead of
                    // waiting for a subscriber that may never come.
                    CompleteNoticeWaitersLocked();
                }
            }
        }
    }

    /// <inheritdoc />
    public event Action<SpectrumLine>? SpectrumLine;

    /// <inheritdoc />
    public event Action<LevelReading>? InputLevel;

    /// <inheritdoc />
    public async Task SetModeAsync(string mode, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(mode);
        if (!IsSupportedMode(mode))
        {
            throw new ArgumentException($"unknown mode '{mode}'", nameof(mode));
        }

        await _modeSwitch.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Pipeline old;
            Pipeline next;
            lock (_gate)
            {
                if (_disposed || string.Equals(_pipeline.Mode, mode, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                old = _pipeline;
                next = Build(mode);
                _pipeline = next;
            }

            _transport.SetOfdmBackend(next.OfdmBackend);

            // Quiesce the old pipeline before detaching or resetting any session's tuning, so an
            // old host link-state event cannot write over the reset, then stop its transmitter
            // and only then attach the sessions to the new tuning (which retunes each session on
            // its own stack thread at its next transition).
            old.ReceiveEnd.Cancel();
            _pipelineUse.EnterWriteLock();
            _pipelineUse.ExitWriteLock();
            await old.StopTransmitterAsync().ConfigureAwait(false);
            lock (_gate)
            {
                ActivateSessions(next);
            }

            await old.DisposeResourcesAsync().ConfigureAwait(false);
            RaiseNotice(new StationNotice(NoticeLevel.Info, $"mode {mode}, {DspRate} Hz DSP"));
            if (string.Equals(mode, FmModes.OfdmFm, StringComparison.Ordinal))
            {
                RaiseNotice(new StationNotice(NoticeLevel.Info, OfdmFmGuidance));
            }
        }
        finally
        {
            _modeSwitch.Release();
        }
    }

    /// <summary>Sets OFDM-FM's occupied-bandwidth cap, rebuilding the OFDM-FM pipeline if it is
    /// already running. The cap is ignored by the other modes but kept for a later switch.</summary>
    public async Task SetOccupiedBandwidthAsync(double? khz, CancellationToken cancellationToken = default)
    {
        ValidateOccupiedBandwidth(khz);
        await _modeSwitch.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Pipeline? old = null;
            Pipeline? next = null;
            lock (_gate)
            {
                if (_disposed || _occupiedBandwidthKhz == khz)
                {
                    return;
                }

                _occupiedBandwidthKhz = khz;
                if (string.Equals(_pipeline.Mode, FmModes.OfdmFm, StringComparison.Ordinal))
                {
                    old = _pipeline;
                    next = Build(_pipeline.Mode);
                    _pipeline = next;
                }
            }

            if (old is null || next is null)
            {
                return;
            }

            _transport.SetOfdmBackend(next.OfdmBackend);
            old.ReceiveEnd.Cancel();
            _pipelineUse.EnterWriteLock();
            _pipelineUse.ExitWriteLock();
            await old.StopTransmitterAsync().ConfigureAwait(false);
            lock (_gate)
            {
                ActivateSessions(next);
            }

            await old.DisposeResourcesAsync().ConfigureAwait(false);
        }
        finally
        {
            _modeSwitch.Release();
        }
    }

    /// <summary>Moves the modem's audio centre (modes that take one), rebuilding the pipeline.</summary>
    public async Task SetCentreFrequencyAsync(double? hz)
    {
        await _modeSwitch.WaitAsync().ConfigureAwait(false);
        try
        {
            Pipeline old;
            Pipeline next;
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                _centre = hz;
                old = _pipeline;
                next = Build(old.Mode);
                _pipeline = next;
            }

            _transport.SetOfdmBackend(next.OfdmBackend);

            old.ReceiveEnd.Cancel();
            _pipelineUse.EnterWriteLock();
            _pipelineUse.ExitWriteLock();
            await old.StopTransmitterAsync().ConfigureAwait(false);
            lock (_gate)
            {
                ActivateSessions(next);
            }

            await old.DisposeResourcesAsync().ConfigureAwait(false);
        }
        finally
        {
            _modeSwitch.Release();
        }
    }

    /// <inheritdoc />
    public void SetChannelAccess(ChannelAccess access)
    {
        ArgumentNullException.ThrowIfNull(access);
        lock (_gate)
        {
            _access = access;
            Apply(_pipeline.Channel.Csma, access);
        }
    }

    /// <inheritdoc />
    public async Task RunTxTestAsync(TxTestRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        CancellationTokenSource stop;
        lock (_gate)
        {
            if (_txTest is not null)
            {
                throw new InvalidOperationException("a transmit test is already running");
            }

            stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopping.Token);
            _txTest = stop;
        }

        try
        {
            Pipeline pipeline = _pipeline;
            int rate = pipeline.Channel.SampleRate;
            double seconds = Math.Clamp(request.Seconds, 0.5, _maxTxTestSeconds);
            IReadOnlyList<double> tones = request.TwoTone
                ? [TestTone.TwoToneLowHz, TestTone.TwoToneHighHz]
                : [Math.Clamp(request.ToneHz, 50, rate / 2.0 - 50)];

            // The level a modem's frames go out at, so what is measured is what data gets. OFDM-FM
            // bursts peak at 0.95, higher than the 0.8 of the catalogue modems, so its test tone
            // uses the same peak or the Bessel null would set its deviation low.
            double peak = pipeline.OfdmBackend is not null ? 0.95 : 0.8;
            var tone = new TestTone(tones, peakAmplitude: peak, rate, seconds);
            RaiseNotice(new StationNotice(NoticeLevel.Info,
                $"tx test: {(request.TwoTone ? "two-tone 700+1900 Hz" : $"one tone {tones[0]:0} Hz")}, {seconds:0.0} s"));
            await pipeline.Channel.EnqueueTransmit(
                    _ => tone.Render(),
                    rejected: ex => RaiseNotice(new StationNotice(NoticeLevel.Warning, "tx test refused: " + ex.Message)),
                    source: tone,
                    withdraw: stop.Token,
                    stopEarly: () => stop.IsCancellationRequested)
                .WaitAsync(TimeSpan.FromSeconds(seconds + 90), _time, CancellationToken.None)
                .ConfigureAwait(false);
            RaiseNotice(new StationNotice(NoticeLevel.Info, stop.IsCancellationRequested ? "tx test: stopped" : "tx test: done"));
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
        {
            RaiseNotice(new StationNotice(NoticeLevel.Info, "tx test: stopped before it went out"));
        }
        finally
        {
            lock (_gate)
            {
                _txTest = null;
            }

            stop.Dispose();
        }
    }

    /// <inheritdoc />
    public void StopTxTest()
    {
        lock (_gate)
        {
            _txTest?.Cancel();
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _modeSwitch.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            await _stopping.CancelAsync().ConfigureAwait(false);
            _inbound.Writer.TryComplete();

            // Stop the transmitter (which unkeys) while the channel and card are still alive, then
            // close the card and join the receive thread before disposing a pipeline the receive
            // thread could still be feeding. Every later step runs even if one throws.
            Pipeline pipeline = _pipeline;
            try
            {
                try
                {
                    pipeline.ReceiveEnd.Cancel();
                    await pipeline.StopTransmitterAsync().ConfigureAwait(false);
                }
                finally
                {
                    try
                    {
                        _card.Dispose();
                    }
                    finally
                    {
                        _rxPump.Join(TimeSpan.FromSeconds(2));
                    }
                }
            }
            finally
            {
                try
                {
                    _pipelineUse.EnterWriteLock();
                    _pipelineUse.ExitWriteLock();
                }
                catch (ObjectDisposedException)
                {
                }

                try
                {
                    lock (_gate)
                    {
                        SwitchSessionTuning(null);
                    }
                }
                finally
                {
                    try
                    {
                        _transport.SetOfdmBackend(null);
                        UnsubscribeSessions();
                    }
                    finally
                    {
                        try
                        {
                            await pipeline.DisposeResourcesAsync().ConfigureAwait(false);
                        }
                        finally
                        {
                            try
                            {
                                if (_radioCarrier is not null)
                                {
                                    await _radioCarrier.DisposeAsync().ConfigureAwait(false);
                                }
                            }
                            finally
                            {
                                _stopping.Dispose();
                            }
                        }
                    }
                }
            }

            // _pipelineUse is deliberately left undisposed: a late transport Send may be about to
            // enter its read lock, and a disposed lock would turn that racing call into an error.
        }
        finally
        {
            StopNoticePump();
            _modeSwitch.Release();
        }
    }

    private void RaiseNotice(StationNotice notice)
    {
        lock (_noticeGate)
        {
            if (_noticeStopped)
            {
                return;
            }

            int limit = _notice is null ? MaxPendingNotices : MaxQueuedNotices;
            if (_notices.Count >= limit)
            {
                _noticeDropped++;
                return;
            }

            if (_noticeDropped > 0 && _notices.Count < limit - 1)
            {
                _notices.Enqueue(DroppedSummary(_noticeDropped));
                _noticeDropped = 0;
            }

            _notices.Enqueue(notice);
            Monitor.PulseAll(_noticeGate);
        }
    }

    private void NoticePump()
    {
        while (true)
        {
            StationNotice notice;
            Action<StationNotice>? handler;
            lock (_noticeGate)
            {
                while (!_noticeStopped && (_notice is null || _notices.Count == 0))
                {
                    Monitor.Wait(_noticeGate);
                }

                if (_noticeStopped)
                {
                    return;
                }

                handler = _notice;
                notice = _notices.Dequeue();
                _noticeInFlight = true;
            }

            if (handler is not null)
            {
                Deliver(handler, notice);
            }

            lock (_noticeGate)
            {
                _noticeInFlight = false;
                if (_notice is null)
                {
                    // The last subscriber left during delivery; queued notices wait for another
                    // subscriber, and a waiter only needs the handler call to have returned.
                    CompleteNoticeWaitersLocked();
                }
                else
                {
                    if (_notices.Count == 0 && _noticeDropped > 0)
                    {
                        _notices.Enqueue(DroppedSummary(_noticeDropped));
                        _noticeDropped = 0;
                    }

                    if (_notices.Count == 0)
                    {
                        CompleteNoticeWaitersLocked();
                    }
                }
            }
        }
    }

    /// <summary>Completes once every notice raised so far has been handed to the current
    /// subscriber. Used by the front-end before logging its own startup lines so a warning from
    /// construction comes first.</summary>
    internal Task WhenNoticesDeliveredAsync()
    {
        lock (_noticeGate)
        {
            if (_noticeStopped || _notice is null || (_notices.Count == 0 && !_noticeInFlight))
            {
                return Task.CompletedTask;
            }

            var waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _noticeWaiters.Add(waiter);
            return waiter.Task;
        }
    }

    private void CompleteNoticeWaitersLocked()
    {
        if (_noticeWaiters.Count == 0)
        {
            return;
        }

        foreach (TaskCompletionSource waiter in _noticeWaiters)
        {
            waiter.TrySetResult();
        }

        _noticeWaiters.Clear();
    }

    private static StationNotice DroppedSummary(int count) =>
        new(
            NoticeLevel.Warning,
            string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"diagnostics: {count} further notices were not shown"));

    private static void Deliver(Action<StationNotice> handler, StationNotice notice)
    {
        foreach (Action<StationNotice> subscriber in handler.GetInvocationList())
        {
            try
            {
                subscriber(notice);
            }
            catch (Exception)
            {
                // A subscriber's fault must not stop other subscribers or the station.
            }
        }
    }

    private void StopNoticePump()
    {
        lock (_noticeGate)
        {
            if (_noticeStopped)
            {
                return;
            }

            _noticeStopped = true;
            CompleteNoticeWaitersLocked();
            Monitor.PulseAll(_noticeGate);
        }

        _noticeThread?.Join(TimeSpan.FromSeconds(1));
    }

    internal double? OccupiedBandwidthKhz => _occupiedBandwidthKhz;

    internal (int K, TimeSpan T1V)? AppliedOfdmTuningFor(string local, string remote)
    {
        var applied = _pipeline.OfdmBackend?.Tuning.TuningFor(local, remote);
        return applied is { } tuning ? (tuning.K, tuning.T1V) : null;
    }

    private string? OfdmIdentity() =>
        _callsign is { Length: > 0 } call && Packet.Core.Callsign.TryParse(call, out Packet.Core.Callsign parsed)
            ? parsed.Base
            : _callsign;

    private static void ValidateOccupiedBandwidth(double? khz)
    {
        if (khz is { } cap && (!double.IsFinite(cap) || cap < M0LTE.OfdmFm.Station.MinimumOccupiedBandwidthKhz))
        {
            throw new ArgumentOutOfRangeException(
                nameof(khz),
                $"OFDM-FM occupied bandwidth must be at least {M0LTE.OfdmFm.Station.MinimumOccupiedBandwidthKhz:0.0} kHz");
        }
    }

    private static bool IsSupportedMode(string mode) =>
        string.Equals(mode, FmModes.OfdmFm, StringComparison.Ordinal) || ModemCatalog.IsKnown(mode);

    /// <summary>The carrier source a channel is built with: the composite radio/audio source for
    /// CSMA, or, for OFDM-FM, the radio's own busy assertion only so its host never treats the
    /// audio-shape fallback as a radio indication.</summary>
    internal static IChannelBusySource? CarrierSourceFor(bool ofdmFm, RadioCarrier? radio, IChannelBusySource? audio) =>
        radio is { Opened: true } ? (ofdmFm ? radio.RadioOnly : radio) : audio;

    private void Activate(Pipeline pipeline)
    {
        ActivateSessions(pipeline);
        _transport.SetOfdmBackend(pipeline.OfdmBackend);
    }

    private void ActivateSessions(Pipeline pipeline)
    {
        Interlocked.Exchange(ref _ofdmLowLevelNoticed, 0);
        Interlocked.Exchange(ref _ofdmLowLevelRun, 0);
        SwitchSessionTuning(pipeline.OfdmBackend?.Sessions);
    }

    private Pipeline Build(string mode)
    {
        string name = mode.ToLowerInvariant();
        bool ofdmFm = string.Equals(name, FmModes.OfdmFm, StringComparison.Ordinal);
        if (!ofdmFm && !ModemCatalog.IsKnown(name))
        {
            throw new ArgumentException($"unknown mode '{mode}'", nameof(mode));
        }

        // OFDM-FM is a station of its own, not an IModem: the modem fixes 48 kHz for it.
        int dspRate = ofdmFm ? OfdmFmDspRate : ModemCatalog.DspRateFor(name);
        int cardRate = _card.Input.SampleRate;
        if (cardRate % dspRate != 0 || _card.Output.SampleRate != cardRate)
        {
            throw new InvalidOperationException(
                $"the card runs at {cardRate} Hz in and {_card.Output.SampleRate} Hz out; {name} needs a multiple of {dspRate} Hz both ways");
        }

        // Carrier sense is the station's receiver, not the mode: one shape detector for the life of
        // the station, fed the card's own audio before it is decimated. The modes run at 12 kHz,
        // and the channel's built-in audio fallback only engages at 48 kHz and above, so left to
        // itself it would fall back to the in-band energy detector, which on an open-squelch FM
        // radio reads clear through every transmission and busy for about ten seconds after it.
        // Measured on air with GB7RDG and M9YYY-9 exchanging frames: our replies held 5 to 18 s,
        // and with frames arriving every few seconds, never sent at all. Where the detector has no
        // opinion (warming up, a dead or an additive path) the energy detector still answers.
        // OFDM-FM's host must see only a radio's own carrier indication (never the audio-shape
        // fallback, which it treats as a radio and would give the station 100 ms slots on the
        // strength of an audio guess). Every other mode takes the composite source so CSMA falls
        // open to the audio detector when the radio has no opinion.
        IChannelBusySource? busySource = CarrierSourceFor(ofdmFm, _radioCarrier, _carrierSense);
        var channel = new SoundModemChannel(dspRate, _time, channelBusySource: busySource, audioFallback: busySource is null);
        Apply(channel.Csma, _access);

        OfdmFmStationHost? ofdmHost = null;
        OfdmFmLinkTuning? ofdmTuning = null;
        ModemFramePort? ofdmPort = null;
        ModemAx25Transport? ofdmFrames = null;
        OfdmFmBackend? ofdmBackend = null;
        var stop = new CancellationTokenSource();
        var receiveEnd = new CancellationTokenSource();
        try
        {
            if (ofdmFm)
            {
                ValidateOccupiedBandwidth(_occupiedBandwidthKhz);
                // The transmitter identifier is the licence callsign, not an AX.25 address: the
                // node strips the SSID for OFDM-FM too, and the identification note is keyed on
                // the base callsign so changing SSID does not force a fresh identification.
                string? identity = OfdmIdentity();
                IdentificationNote? note = null;
                if (identity is not null && !string.IsNullOrWhiteSpace(_stateDirectory))
                {
                    string path = Path.Combine(_stateDirectory!, "ofdm-fm", IdentificationNote.FileName(identity, _card.Name));
                    note = new IdentificationNote(
                        path, _time, line => RaiseNotice(new StationNotice(NoticeLevel.Warning, "ofdm-fm: " + line)));
                }

                ofdmHost = new OfdmFmStationHost(channel, new Random(), new OfdmFmStationHostOptions
                {
                    TimeProvider = _time,
                    // In-band identification only: the app never keys unsolicited audible Morse.
                    MorseIdentificationInterval = TimeSpan.Zero,
                    LastIdentification = note?.Read(),
                    OccupiedBandwidthKhz = _occupiedBandwidthKhz,
                });
                ofdmHost.Notice += line => RaiseNotice(new StationNotice(NoticeLevel.Warning, "ofdm-fm: " + line));
                if (note is not null)
                {
                    IdentificationNote identNote = note;
                    ofdmHost.IdentificationStarted += when => _ = Task.Run(() => identNote.Write(when));
                }

                if (identity is not null)
                {
                    IdentityResult result = ofdmHost.SetIdentity(identity);
                    if (result != IdentityResult.Accepted)
                    {
                        throw new InvalidOperationException($"the OFDM-FM station refused the callsign \"{identity}\"");
                    }
                }

                // The tuning goes before the frame port and the AX.25 transport, so the timer
                // for a burst is set before the port's report of that burst completes a send the
                // stack awaits.
                ofdmTuning = OfdmFmLinkTuning.TryCreate(ofdmHost)
                    ?? throw new InvalidOperationException("the OFDM-FM station does not state the capabilities the link tuning needs");
                ofdmPort = ModemFramePort.Attach(ofdmHost);
                ofdmFrames = new ModemAx25Transport(ofdmPort, ofdmHost, _time);
                ofdmBackend = new OfdmFmBackend(
                    ofdmHost, ofdmTuning, ofdmPort, ofdmFrames, _time, frame => FrameHeard?.Invoke(frame),
                    ex => RaiseNotice(new StationNotice(NoticeLevel.Error, "monitor: " + ex.Message)),
                    notice => RaiseNotice(notice));
                ofdmFrames.Warning += line => RaiseNotice(new StationNotice(NoticeLevel.Warning, "ofdm-fm: " + line));
            }
            else
            {
                double? centre = ModemCatalog.AcceptsCentreFrequency(name) ? _centre : null;
                channel.AddModem(0, sink => ModemCatalog.Create(name, dspRate, sink, new ModemOptions(CentreFrequencyHz: centre)));
            }

            channel.FrameReceived += (_, frame) =>
                _inbound.Writer.TryWrite(new Ax25InboundFrame(frame, 0, _time.GetUtcNow()));
            channel.FrameReceivedWithQuality += (_, frame, quality) =>
                FrameHeard?.Invoke(new HeardFrame(_time.GetUtcNow(), FrameDirection.Received, frame, Describe(quality)));
            channel.FrameTransmittedWithReport += (_, frame, report) =>
                FrameHeard?.Invoke(new HeardFrame(_time.GetUtcNow(), FrameDirection.Transmitted, frame, Hold: Held(report)));
            channel.TransmittingChanged += keyed =>
            {
                _keyed = keyed;
                TransmittingChanged?.Invoke(keyed);
            };
            channel.PttFailed += ex => RaiseNotice(new StationNotice(NoticeLevel.Error, "PTT failed: " + ex.Message));
            channel.TransmitRejected += (_, _, ex) =>
                RaiseNotice(new StationNotice(NoticeLevel.Warning, "frame not sent: " + ex.Message));

            long lineBase = _pipeline?.Waterfall.NextLineIndex ?? 0;
            WaterfallSource? waterfall = null;
            waterfall = new WaterfallSource(dspRate, (index, line) =>
                SpectrumLine?.Invoke(new SpectrumLine(lineBase + index, line, waterfall!.BinWidthHz, _waterfallLinesPerSecond)),
                _waterfallLinesPerSecond);

            // Cards commonly refuse 12 kHz, and WASAPI converts badly if asked to, so the card runs
            // at its own rate and the modem's audio is upsampled on the way out. The upsampler is
            // never disposed: it would dispose the card's output, which outlives any one mode.
            IAudioOutput output = cardRate == dspRate ? _card.Output : new UpsamplingAudioOutput(_card.Output, dspRate);
            Task transmitter = RunTransmitterAsync(channel, output, stop.Token);
            int factor = cardRate / dspRate;
            return new Pipeline(
                name, channel, waterfall, factor > 1 ? new Decimator(cardRate, factor) : null,
                stop, transmitter, ofdmBackend, receiveEnd);
        }
        catch
        {
            try
            {
                if (ofdmBackend is not null)
                {
                    ofdmBackend.Dispose();
                }
                else
                {
                    if (ofdmFrames is not null)
                    {
                        ofdmFrames.DisposeAsync().AsTask().GetAwaiter().GetResult();
                    }

                    ofdmPort?.Dispose();
                    ofdmTuning?.Dispose();
                    ofdmHost?.Dispose();
                }
            }
            catch (Exception)
            {
                // Cleanup must not hide why the pipeline could not be built.
            }

            receiveEnd.Dispose();
            stop.Dispose();
            throw;
        }
    }

    private async Task RunTransmitterAsync(SoundModemChannel channel, IAudioOutput output, CancellationToken stop)
    {
        try
        {
            await channel.RunTransmitterAsync(output, _card.Ptt, stop).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            RaiseNotice(new StationNotice(NoticeLevel.Error, "transmitter stopped: " + ex.Message));
        }
    }

    private static void Apply(CsmaParameters csma, ChannelAccess access)
    {
        csma.TxDelayMilliseconds = access.TxDelayMs;
        csma.Persistence = access.Persistence;
        csma.SlotTimeMilliseconds = access.SlotTimeMs;
        csma.TxTailMilliseconds = access.TxTailMs;
    }

    /// <summary>
    /// A wait worth telling the operator about: long enough that the far end may have given up on
    /// hearing it (a peer's T1 is a few seconds), and so the likeliest reason a link retried.
    /// </summary>
    private static TransmitHold? Held(TransmitReport report) =>
        report.HeldFor >= HoldWorthShowing ? new TransmitHold(report.HeldFor, report.Waits.Describe()) : null;

    private static HeardFrameQuality Describe(FrameQuality q) => new(
        Mode: q.Mode,
        SnrDb: q.SnrWorthShowing ? q.SnrDb : null,
        FrequencyOffsetHz: q.FrequencyOffsetHz,
        PeakDbFs: q.PeakWorthShowing != false ? q.PeakDbFs : null,
        LevelVerdict: q.Level switch
        {
            FrameLevel.Loud => "TOO LOUD",
            FrameLevel.Quiet => "TOO QUIET",
            _ => null,
        },
        CorrectedBytes: q.CorrectedBytes,
        MonitorOnly: q.MonitorOnly);

    private void ReceivePump()
    {
        int cardRate = _card.Input.SampleRate;
        var block = new float[cardRate / 50]; // 20 ms: a smooth waterfall, and small enough to keep DCD current
        float[] dsp = [];
        try
        {
            while (!_stopping.IsCancellationRequested)
            {
                int got = _card.Input.Read(block);
                if (got <= 0)
                {
                    if (_stopping.IsCancellationRequested)
                    {
                        return;
                    }

                    RaiseNotice(new StationNotice(NoticeLevel.Error, $"{_card.Name}: the audio input has stopped"));
                    return;
                }

                if (_stopping.IsCancellationRequested)
                {
                    return;
                }

                ReadOnlySpan<float> raw = block.AsSpan(0, got);
                if (!_keyed && ReceiveAudio is { } receiveAudio)
                {
                    try
                    {
                        receiveAudio(new ReadOnlyMemory<float>(block, 0, got));
                    }
                    catch (Exception)
                    {
                        // A monitoring subscriber's fault must not stop the station's receiver.
                    }
                }

                _meter.AddCardSamples(raw);
                _carrierSense?.Process(raw);

                _pipelineUse.EnterReadLock();
                try
                {
                    Pipeline pipeline = _pipeline;
                    ReadOnlySpan<float> audio = raw;
                    if (pipeline.Decimator is { } decimator)
                    {
                        int needed = decimator.MaxOutput(got);
                        if (dsp.Length < needed)
                        {
                            dsp = new float[needed];
                        }

                        int produced = decimator.Process(raw, dsp);
                        audio = dsp.AsSpan(0, produced);
                    }

                    _meter.Add(audio);
                    pipeline.Waterfall.Process(audio);
                    pipeline.Channel.ProcessReceive(audio);
                }
                finally
                {
                    _pipelineUse.ExitReadLock();
                }

                if (_meter.TryTake(out InputLevel level))
                {
                    InputLevel?.Invoke(new LevelReading(level.PeakDbFs, level.RmsDbFs, level.Clipped));
                    if (_pipeline.OfdmBackend is not null && level.RmsDbFs < ReceiveLevelSetter.MinimumUsableDbfs)
                    {
                        // Three readings, latched once. Raised through the notice queue, which
                        // holds it until a subscriber attaches, so construction-time and early
                        // warnings are not lost.
                        if (Interlocked.Increment(ref _ofdmLowLevelRun) >= 3
                            && Interlocked.CompareExchange(ref _ofdmLowLevelNoticed, 1, 0) == 0)
                        {
                            RaiseNotice(new StationNotice(NoticeLevel.Warning, string.Create(
                                System.Globalization.CultureInfo.InvariantCulture,
                                $"ofdm-fm: input is quiet ({level.RmsDbFs:0} dBFS rms): open the squelch and set the receiver hiss around -24 dBFS rms with the Levels helper, or carrier sense may not clear")));
                        }
                    }
                    else if (level.RmsDbFs >= ReceiveLevelSetter.MinimumUsableDbfs)
                    {
                        Interlocked.Exchange(ref _ofdmLowLevelRun, 0);
                    }
                }
            }
        }
        catch (Exception ex) when (!_stopping.IsCancellationRequested)
        {
            RaiseNotice(new StationNotice(NoticeLevel.Error, "receive stopped: " + ex.Message));
        }
        catch (Exception)
        {
            // A read racing the card's disposal is the disposal.
        }
    }

    internal void ConfigureSession(Ax25Session session)
    {
        ArgumentNullException.ThrowIfNull(session);
        lock (_sessionGate)
        {
            if (_disposed || _subscribedSessions.TryGetValue(session, out _))
            {
                return;
            }

            _subscribedSessions.Add(session, new object());
            _observedSessions.Add(new WeakReference<Ax25Session>(session));
            session.DataLinkSignalEmitted += OnSessionSignal;
            session.TransitionFired += OnSessionTransition;
            _sessionTuning?.ConfigureSession(session);
        }
    }

    private void OnSessionSignal(object? sender, DataLinkSignal signal)
    {
        if (sender is not Ax25Session session)
        {
            return;
        }

        lock (_sessionGate)
        {
            RestorePendingLocked(session);
            _sessionTuning?.OnSignal(session, signal);
        }
    }

    private void OnSessionTransition(object? sender, TransitionSpec transition)
    {
        if (sender is not Ax25Session session)
        {
            return;
        }

        lock (_sessionGate)
        {
            RestorePendingLocked(session);
            _sessionTuning?.OnTransition(session, transition);
        }
    }

    private void SwitchSessionTuning(OfdmFmSessionTuning? next)
    {
        OfdmFmSessionTuning? previous;
        lock (_sessionGate)
        {
            previous = _sessionTuning;
            if (ReferenceEquals(previous, next))
            {
                return;
            }

            IReadOnlyList<(Ax25Session Session, SessionDefaults? Defaults)> detached =
                previous?.DetachAllWithOriginals() ?? [];
            _sessionTuning = next;
            if (next is null)
            {
                // Leaving OFDM-FM: the pre-OFDM-FM window and timers are restored on each
                // session's own stack thread at its next signal or transition.
                foreach ((Ax25Session session, SessionDefaults? defaults) in detached)
                {
                    if (defaults is { } original)
                    {
                        QueueRestoreLocked(session, original);
                    }
                }
            }
            else
            {
                var restored = detached.ToDictionary(d => d.Session, d => d.Defaults);
                foreach (Ax25Session session in ObservedSessionsLocked())
                {
                    SessionDefaults? defaults = restored.TryGetValue(session, out SessionDefaults? previousDefaults)
                        ? previousDefaults
                        : TakeRestoreLocked(session);
                    next.AttachExisting(session, defaults);
                }
            }
        }

        previous?.Dispose();
    }

    private void RestorePendingLocked(Ax25Session session)
    {
        if (TakeRestoreLocked(session) is { } defaults)
        {
            session.Context.K = defaults.K;
            session.Context.Srt = defaults.Srt;
            session.Context.T1V = defaults.T1V;
        }
    }

    private void QueueRestoreLocked(Ax25Session session, SessionDefaults defaults)
    {
        for (int i = _pendingRestore.Count - 1; i >= 0; i--)
        {
            if (!_pendingRestore[i].Session.TryGetTarget(out Ax25Session? existing))
            {
                _pendingRestore.RemoveAt(i);
            }
            else if (ReferenceEquals(existing, session))
            {
                _pendingRestore.RemoveAt(i);
            }
        }

        _pendingRestore.Add((new WeakReference<Ax25Session>(session), defaults));
    }

    private SessionDefaults? TakeRestoreLocked(Ax25Session session)
    {
        for (int i = _pendingRestore.Count - 1; i >= 0; i--)
        {
            if (!_pendingRestore[i].Session.TryGetTarget(out Ax25Session? target))
            {
                _pendingRestore.RemoveAt(i);
            }
            else if (ReferenceEquals(target, session))
            {
                SessionDefaults defaults = _pendingRestore[i].Defaults;
                _pendingRestore.RemoveAt(i);
                return defaults;
            }
        }

        return null;
    }

    private void RestoreAllPendingLocked()
    {
        foreach ((WeakReference<Ax25Session> reference, SessionDefaults defaults) in _pendingRestore)
        {
            if (reference.TryGetTarget(out Ax25Session? session))
            {
                session.Context.K = defaults.K;
                session.Context.Srt = defaults.Srt;
                session.Context.T1V = defaults.T1V;
            }
        }

        _pendingRestore.Clear();
    }

    private void UnsubscribeSessions()
    {
        lock (_sessionGate)
        {
            foreach (Ax25Session session in ObservedSessionsLocked())
            {
                session.DataLinkSignalEmitted -= OnSessionSignal;
                session.TransitionFired -= OnSessionTransition;
            }

            RestoreAllPendingLocked();
            _observedSessions.Clear();
            _subscribedSessions.Clear();
        }
    }

    // Call under _sessionGate. Sessions the listener has evicted are only weakly held here and
    // are dropped as they are found, so a long-running station does not retain old peers.
    private List<Ax25Session> ObservedSessionsLocked()
    {
        var live = new List<Ax25Session>(_observedSessions.Count);
        for (int i = _observedSessions.Count - 1; i >= 0; i--)
        {
            if (_observedSessions[i].TryGetTarget(out Ax25Session? session))
            {
                live.Add(session);
            }
            else
            {
                _observedSessions.RemoveAt(i);
            }
        }

        return live;
    }

    private async Task<TxCompletion> TrackOfdmFmCompletionAsync(OfdmFmBackend backend, Task<TxCompletion> sent, byte[] frame)
    {
        TxCompletion completion;
        try
        {
            completion = await sent.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (backend.ShouldReportFailure(ex))
            {
                RaiseNotice(new StationNotice(NoticeLevel.Warning, "frame not sent: " + ex.Message));
            }

            throw;
        }

        // OFDM-FM's modem host is not a modem on the channel, so the channel's transmitted-frame
        // report never fires for it; give the monitor the frame here instead. A byte-equal retry
        // folded into one outstanding send completes its waiters together and reports once.
        if (backend.ShouldReportTransmission(completion.Completed, frame))
        {
            FrameHeard?.Invoke(new HeardFrame(_time.GetUtcNow(), FrameDirection.Transmitted, frame));
        }

        return completion;
    }

    private async Task<TxCompletion> NormalCompletionAsync(Task sent, DateTimeOffset queued)
    {
        await sent.ConfigureAwait(false);
        return new TxCompletion(queued, _time.GetUtcNow());
    }

    private sealed record Pipeline(
        string Mode,
        SoundModemChannel Channel,
        WaterfallSource Waterfall,
        Decimator? Decimator,
        CancellationTokenSource Stop,
        Task Transmitter,
        OfdmFmBackend? OfdmBackend,
        CancellationTokenSource ReceiveEnd)
    {
        public async Task StopTransmitterAsync()
        {
            await Stop.CancelAsync().ConfigureAwait(false);
            await Transmitter.ConfigureAwait(false);
        }

        public async Task DisposeResourcesAsync()
        {
            ReceiveEnd.Cancel();
            try
            {
                if (OfdmBackend is not null)
                {
                    await OfdmBackend.DisposeAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                // ReceiveEnd is not disposed: a receive iterator may be about to read its Token
                // for the last time, and a disposed source would fault the listener's pump.
                Stop.Dispose();
            }
        }
    }

    /// <summary>
    /// The transport the session layer holds. The station's rather than a channel's, so it
    /// outlives a mode change. For OFDM-FM it forwards the library transport's link advice and
    /// hands the listener's sessions to the current tuning.
    /// </summary>
    private sealed class StationTransport(SoundModemStation station) :
        IAx25Transport, ICarrierSense, ITxCompletionTransport, ILinkAdvisor, ISessionTuningHost, ISessionModePolicy
    {
        private readonly Lock _adviceGate = new();
        private OfdmFmBackend? _backend;
        private Action? _busyChanged;
        private Action<LinkBurstFinished>? _burstFinished;
        private Action<LinkBurstNotDecoded>? _burstNotDecoded;
        private Action<LinkAdvice>? _adviceChanged;

        public bool? ChannelBusy => station._disposed ? null : station.ChannelBusy;

        public bool Busy => Volatile.Read(ref _backend)?.Frames.Busy ?? false;

        public event Action? BusyChanged
        {
            add
            {
                lock (_adviceGate)
                {
                    _busyChanged += value;
                }
            }
            remove
            {
                lock (_adviceGate)
                {
                    _busyChanged -= value;
                }
            }
        }

        public event Action<LinkBurstFinished>? BurstFinished
        {
            add
            {
                lock (_adviceGate)
                {
                    _burstFinished += value;
                }
            }
            remove
            {
                lock (_adviceGate)
                {
                    _burstFinished -= value;
                }
            }
        }

        public event Action<LinkBurstNotDecoded>? BurstNotDecoded
        {
            add
            {
                lock (_adviceGate)
                {
                    _burstNotDecoded += value;
                }
            }
            remove
            {
                lock (_adviceGate)
                {
                    _burstNotDecoded -= value;
                }
            }
        }

        public event Action<LinkAdvice>? AdviceChanged
        {
            add
            {
                lock (_adviceGate)
                {
                    _adviceChanged += value;
                }
            }
            remove
            {
                lock (_adviceGate)
                {
                    _adviceChanged -= value;
                }
            }
        }

        public LinkAdvice? AdviceFor(string peer) => Volatile.Read(ref _backend)?.Frames.AdviceFor(peer);

        void ISessionTuningHost.ConfigureSession(Ax25Session session) => station.ConfigureSession(session);

        bool ISessionModePolicy.ExtendedConnect =>
            string.Equals(station._pipeline.Mode, FmModes.OfdmFm, StringComparison.Ordinal);

        bool ISessionModePolicy.PreConnectXidNegotiatesSrej =>
            !string.Equals(station._pipeline.Mode, FmModes.OfdmFm, StringComparison.Ordinal);

        public void SetOfdmBackend(OfdmFmBackend? backend)
        {
            Action? busyChanged = null;
            lock (_adviceGate)
            {
                OfdmFmBackend? previous = _backend;
                if (ReferenceEquals(previous, backend))
                {
                    return;
                }

                bool wasBusy = previous?.Frames.Busy ?? false;
                if (previous is not null)
                {
                    previous.Frames.BusyChanged -= OnBackendBusyChanged;
                    previous.Frames.BurstFinished -= OnBackendBurstFinished;
                    previous.Frames.BurstNotDecoded -= OnBackendBurstNotDecoded;
                    previous.Frames.AdviceChanged -= OnBackendAdviceChanged;
                }

                Volatile.Write(ref _backend, backend);
                if (backend is not null)
                {
                    backend.Frames.BusyChanged += OnBackendBusyChanged;
                    backend.Frames.BurstFinished += OnBackendBurstFinished;
                    backend.Frames.BurstNotDecoded += OnBackendBurstNotDecoded;
                    backend.Frames.AdviceChanged += OnBackendAdviceChanged;
                }

                if (wasBusy != (backend?.Frames.Busy ?? false))
                {
                    // The listener probes ILinkAdvisor once and re-applies its timer holds only
                    // when BusyChanged fires, so a mode swap that changes Busy must announce it.
                    busyChanged = _busyChanged;
                }
            }

            busyChanged?.Invoke();
        }

        public Task SendAsync(ReadOnlyMemory<byte> ax25, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(station._disposed, this);
            byte[] frame = ax25.ToArray();
            Task sent;
            station._pipelineUse.EnterReadLock();
            try
            {
                OfdmFmBackend? backend = station._pipeline.OfdmBackend;
                sent = backend is not null
                    ? station.TrackOfdmFmCompletionAsync(backend,
                        backend.Frames.SendAwaitingCompletionAsync(frame, cancellationToken: cancellationToken), frame)
                    : station._pipeline.Channel.EnqueueTransmit(0, frame);
            }
            finally
            {
                station._pipelineUse.ExitReadLock();
            }

            // Queue and return: the CSMA, PTT and OFDM-FM host machinery takes it from here;
            // failures are reported on the Notice event.
            _ = sent.ContinueWith(
                static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            return Task.CompletedTask;
        }

        public async Task<TxCompletion> SendAwaitingCompletionAsync(
            ReadOnlyMemory<byte> ax25, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(station._disposed, this);
            byte[] frame = ax25.ToArray();
            DateTimeOffset queued = station._time.GetUtcNow();
            Task<TxCompletion> sent;
            station._pipelineUse.EnterReadLock();
            try
            {
                OfdmFmBackend? backend = station._pipeline.OfdmBackend;
                sent = backend is not null
                    ? station.TrackOfdmFmCompletionAsync(backend,
                        backend.Frames.SendAwaitingCompletionAsync(frame, cancellationToken: cancellationToken), frame)
                    : station.NormalCompletionAsync(station._pipeline.Channel.EnqueueTransmit(0, frame), queued);
            }
            finally
            {
                station._pipelineUse.ExitReadLock();
            }

            _ = sent.ContinueWith(
                static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            return timeout is { } limit
                ? await sent.WaitAsync(limit, station._time, cancellationToken).ConfigureAwait(false)
                : await sent.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        public async IAsyncEnumerable<Ax25InboundFrame> ReceiveAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            while (!cancellationToken.IsCancellationRequested && !station._disposed)
            {
                while (station._inbound.Reader.TryRead(out Ax25InboundFrame pending))
                {
                    yield return pending;
                }

                Pipeline pipeline = station._pipeline;
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, pipeline.ReceiveEnd.Token);
                IAsyncEnumerable<Ax25InboundFrame> source = pipeline.OfdmBackend is { } backend
                    ? backend.Frames.ReceiveAsync(linked.Token)
                    : station._inbound.Reader.ReadAllAsync(linked.Token);
                bool ended = false;
                await using (IAsyncEnumerator<Ax25InboundFrame> frames = source.GetAsyncEnumerator(linked.Token))
                {
                    while (true)
                    {
                        bool moved;
                        try
                        {
                            moved = await frames.MoveNextAsync().ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (linked.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                        {
                            break;
                        }

                        if (!moved)
                        {
                            ended = true;
                            break;
                        }

                        yield return frames.Current;
                        if (linked.IsCancellationRequested || !ReferenceEquals(pipeline, station._pipeline))
                        {
                            ended = true;
                            break;
                        }
                    }
                }

                if (cancellationToken.IsCancellationRequested || station._disposed)
                {
                    yield break;
                }

                if (!ended && ReferenceEquals(pipeline, station._pipeline) && !pipeline.ReceiveEnd.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(50, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        yield break;
                    }
                }
            }
        }

        // The station owns the channel and the card; the listener disposing its transport must
        // not tear the radio down under the waterfall.
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private void OnBackendBusyChanged()
        {
            Action? handler;
            lock (_adviceGate)
            {
                handler = _busyChanged;
            }

            handler?.Invoke();
        }

        private void OnBackendBurstFinished(LinkBurstFinished burst)
        {
            Action<LinkBurstFinished>? handler;
            lock (_adviceGate)
            {
                handler = _burstFinished;
            }

            handler?.Invoke(burst);
        }

        private void OnBackendBurstNotDecoded(LinkBurstNotDecoded notice)
        {
            Action<LinkBurstNotDecoded>? handler;
            lock (_adviceGate)
            {
                handler = _burstNotDecoded;
            }

            handler?.Invoke(notice);
        }

        private void OnBackendAdviceChanged(LinkAdvice advice)
        {
            Action<LinkAdvice>? handler;
            lock (_adviceGate)
            {
                handler = _adviceChanged;
            }

            handler?.Invoke(advice);
        }
    }
}
