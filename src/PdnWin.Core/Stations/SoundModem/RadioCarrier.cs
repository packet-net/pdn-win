using Packet.Radio;
using Packet.Radio.Tait;
using Packet.SoundModem.CarrierSense;
using PdnWin.Core.Settings;

namespace PdnWin.Core.Stations.SoundModem;

/// <summary>
/// A Tait TM8100/TM8200 radio's own carrier sense, opened on its CCDI control port: DCD events
/// and RSSI from the radio rather than an inference from the receiver's audio. Fails open: a
/// port that will not open leaves the caller to fall back to audio and says why.
/// </summary>
internal sealed class RadioCarrier : IChannelBusySource, IBusyReadingSource, IAsyncDisposable
{
    private const string ErrorPrefix = "carrier sense: ";

    private readonly TaitCcdiRadio? _radio;
    private readonly RadioBusySource? _source;
    private readonly CancellationTokenSource? _stopping;
    private readonly Task _progress = Task.CompletedTask;
    private readonly Task _rssi = Task.CompletedTask;
    private readonly Task _poll = Task.CompletedTask;
    private volatile bool _progressRefused;
    private volatile bool _disposed;
    private double? _rssiDbm;
    private int _rssiFailures;

    private RadioCarrier(CarrierSenseSettings settings, Action<string> notice)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(notice);
        Port = settings.TaitPort ?? string.Empty;
        Baud = settings.TaitBaud;
        BusyAboveDbm = settings.TaitBusyAboveDbm == 0 ? null : settings.TaitBusyAboveDbm;
        Description = $"Tait CCDI on {Port} at {Baud} baud, "
            + (BusyAboveDbm is double above ? $"DCD plus RSSI above {above:0} dBm" : "DCD only");
        try
        {
            _radio = TaitCcdiRadio.Open(Port, Baud);
        }
        catch (Exception e)
        {
            Error = e.Message;
            notice($"{ErrorPrefix}cannot open {Port}: {e.Message}. Running without radio carrier sense.");
            return;
        }

        _stopping = new CancellationTokenSource();
        _source = new RadioBusySource(
            _radio, BusyAboveDbm, TimeSpan.FromMilliseconds(500));
        CancellationToken token = _stopping.Token;
        _progress = EnableProgressAsync(_radio, notice, token);
        _poll = RunPollAsync(_source, token);
        if (BusyAboveDbm is null)
        {
            _rssi = PollRssiAsync(_radio, token);
        }
    }

    /// <summary>Opens the radio in <paramref name="settings"/>, or a carrier that reports why it
    /// could not and answers no opinion.</summary>
    public static RadioCarrier Open(CarrierSenseSettings settings, Action<string> notice) =>
        new(settings, notice);

    public string Port { get; }

    public int Baud { get; }

    public double? BusyAboveDbm { get; }

    public string Description { get; }

    /// <summary>Null when the port opened; otherwise why it did not.</summary>
    public string? Error { get; }

    public bool Opened => _radio is not null;

    public bool? Busy => _disposed ? null : _source?.Busy;

    public double? LastRssiDbm => _disposed ? null : _source?.LastRssiDbm ?? _rssiDbm;

    public BusyReading? BusyReading => _disposed ? null : _source?.BusyReading;

    public bool LinkDown =>
        _radio is null || _progressRefused || _radio.ConnectionState == TaitConnectionState.Faulted;

    public string? Problem
    {
        get
        {
            if (Error is { } error)
            {
                return $"cannot open {Port}: {error}";
            }

            if (_progressRefused)
            {
                return $"{Port}: the radio would not enable carrier-detect reports";
            }

            if (!_disposed && _radio?.ConnectionState == TaitConnectionState.Faulted)
            {
                return $"{Port}: the radio's control link is faulted";
            }

            return null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_stopping is not null)
        {
            await _stopping.CancelAsync().ConfigureAwait(false);
        }

        if (_radio is not null)
        {
            try
            {
                await _radio.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Disposal is best effort; the station is going away.
            }
        }

        _stopping?.Dispose();
    }

    private async Task EnableProgressAsync(TaitCcdiRadio radio, Action<string> notice, CancellationToken token)
    {
        try
        {
            await radio.SetProgressMessagesAsync(true, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e)
        {
            _progressRefused = true;
            notice($"{ErrorPrefix}the radio would not enable PROGRESS messages ({e.Message}); no DCD.");
        }
    }

    private async Task RunPollAsync(RadioBusySource source, CancellationToken token)
    {
        try
        {
            await source.StartAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            // RadioBusySource fails open; the audio fallback still stands.
        }
    }

    private async Task PollRssiAsync(TaitCcdiRadio radio, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                _rssiDbm = await radio.ReadRssiDbmAsync(token).ConfigureAwait(false);
                _rssiFailures = 0;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception)
            {
                if (++_rssiFailures >= 3)
                {
                    _rssiDbm = null;
                }
            }

            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500), token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}