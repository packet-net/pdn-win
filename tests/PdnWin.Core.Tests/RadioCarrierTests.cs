using System.Collections.Concurrent;
using Packet.Radio;
using Packet.Radio.Tait;
using Packet.Radio.Tait.Ccdi;
using Packet.SoundModem.CarrierSense;
using PdnWin.Core.Settings;
using PdnWin.Core.Stations;
using PdnWin.Core.Stations.SoundModem;

namespace PdnWin.Core.Tests;

public class RadioCarrierTests
{
    private static readonly CarrierSenseSettings Tait = new()
    {
        Kind = CarrierSenseKind.TaitCcdi,
        TaitPort = "COM9",
        TaitBaud = 28800,
    };

    [Fact]
    public async Task Before_the_radio_reports_the_audio_detector_decides_until_a_fresh_dcd_report()
    {
        var audio = new AudioFallback { Busy = true };
        var radio = new FakeRadio();
        await using RadioCarrier carrier = RadioCarrier.OpenForTest(
            Tait, _ => { }, audio, _ => radio, FastTiming());

        await WaitUntilAsync(() => radio.ProgressCalls > 0, "the progress enable was sent");
        carrier.RadioBusy.Should().BeNull("the radio has not reported a carrier state yet");
        carrier.Busy.Should().BeTrue("the audio detector is still deciding");
        carrier.RadioOnly.Busy.Should().BeNull("no radio indication is given to OFDM-FM yet");
        carrier.Problem.Should().BeNull();

        radio.SetBusy(false);
        carrier.RadioBusy.Should().BeFalse();
        carrier.Busy.Should().BeFalse("the radio's clear overrules the audio detector");
        carrier.RadioOnly.Busy.Should().BeFalse("a fresh DCD clear is a radio indication for OFDM-FM");

        radio.SetBusy(true);
        carrier.RadioOnly.Busy.Should().BeTrue("a DCD busy is a radio assertion");
        carrier.Busy.Should().BeTrue();
    }

    [Fact]
    public async Task A_radio_whose_progress_is_refused_falls_open_to_audio_and_retries_until_it_answers()
    {
        var audio = new AudioFallback { Busy = true };
        var radio = new FakeRadio();
        bool refuse = true;
        radio.OnSetProgress = _ => refuse
            ? Task.FromException(new TimeoutException("no prompt"))
            : Task.CompletedTask;
        var notices = new ConcurrentQueue<string>();
        await using RadioCarrier carrier = RadioCarrier.OpenForTest(
            Tait, notices.Enqueue, audio, _ => radio, FastTiming());

        await WaitUntilAsync(
            () => carrier.Problem?.Contains("would not enable carrier-detect reports", StringComparison.Ordinal) == true,
            "the refused PROGRESS enable is reported");
        carrier.RadioBusy.Should().BeNull();
        carrier.Busy.Should().BeTrue("audio carries on while the radio has no opinion");
        carrier.LinkDown.Should().BeTrue();
        notices.Should().Contain(n => n.Contains("PROGRESS messages", StringComparison.Ordinal));

        refuse = false;
        await WaitUntilAsync(
            () => carrier.Problem is null && radio.ProgressCalls > 1,
            "PROGRESS is retried and enabled");
        radio.SetBusy(false);
        await WaitUntilAsync(() => carrier.RadioBusy == false, "a fresh report lets the radio decide");
        carrier.Busy.Should().BeFalse("the radio's clear overrules the audio detector");
        radio.ProgressCalls.Should().BeGreaterThan(1, "a refused enable is retried, not permanent");
    }

    [Fact]
    public async Task A_faulted_link_falls_open_pauses_rssi_polling_and_recovers_when_healthy()
    {
        var audio = new AudioFallback { Busy = true };
        var radio = new FakeRadio();
        radio.SetBusy(false);
        var timing = FastTiming() with
        {
            RssiDisplayPoll = TimeSpan.FromMilliseconds(10),
            ProgressRecheck = TimeSpan.FromSeconds(30),
            ProbeRetry = TimeSpan.FromMilliseconds(20),
            FaultPoll = TimeSpan.FromMilliseconds(10),
        };
        var notices = new ConcurrentQueue<string>();
        await using RadioCarrier carrier = RadioCarrier.OpenForTest(
            Tait, notices.Enqueue, audio, _ => radio, timing);

        await WaitUntilAsync(() => radio.ProgressCalls > 0, "progress enabled");
        radio.SetBusy(false);
        await WaitUntilAsync(() => carrier.RadioBusy == false, "progress on and DCD clear");
        int progressBefore = radio.ProgressCalls;
        radio.ConnectionState = TaitConnectionState.Faulted;
        await WaitUntilAsync(
            () => carrier.Problem?.Contains("faulted", StringComparison.Ordinal) == true && carrier.Busy == true,
            "a faulted link falls open to audio");
        carrier.RadioBusy.Should().BeNull();
        carrier.LinkDown.Should().BeTrue();

        int rssiAtFault = radio.RssiCalls;
        await Task.Delay(100, TestContext.Current.CancellationToken);
        radio.RssiCalls.Should().Be(rssiAtFault, "all polling pauses while faulted so the driver watchdog can heal the link");

        audio.Busy = false;
        radio.ConnectionState = TaitConnectionState.Healthy;
        await WaitUntilAsync(
            () => carrier.Problem is null && carrier.Busy == false && radio.ProgressCalls > progressBefore,
            "the healed link enables PROGRESS again and the audio detector decides until a fresh report");
        carrier.RadioBusy.Should().BeNull("an old DCD value is not trusted after PROGRESS is re-enabled");
        radio.SetBusy(false);
        await WaitUntilAsync(() => carrier.RadioBusy == false, "a fresh report after recovery is believed");
        notices.Should().Contain(n => n.Contains("radio is answering, PROGRESS messages on", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Periodic_progress_checks_turn_progress_on_again_without_a_fault()
    {
        var audio = new AudioFallback { Busy = false };
        var radio = new FakeRadio();
        var timing = FastTiming() with { ProgressRecheck = TimeSpan.FromMilliseconds(30) };
        await using RadioCarrier carrier = RadioCarrier.OpenForTest(
            Tait, _ => { }, audio, _ => radio, timing);

        await WaitUntilAsync(() => radio.ProgressCalls >= 3, "the periodic recheck re-enables PROGRESS while healthy");
        radio.ConnectionState.Should().Be(TaitConnectionState.Healthy);
        carrier.Problem.Should().BeNull();
    }

    [Fact]
    public async Task A_routine_progress_recheck_keeps_the_fresh_dcd_verdict()
    {
        var audio = new AudioFallback { Busy = true };
        var radio = new FakeRadio();
        var timing = FastTiming() with
        {
            RssiDisplayPoll = TimeSpan.FromMilliseconds(10),
            ProgressRecheck = TimeSpan.FromMilliseconds(40),
        };
        await using RadioCarrier carrier = RadioCarrier.OpenForTest(
            Tait, _ => { }, audio, _ => radio, timing);

        await WaitUntilAsync(() => radio.ProgressCalls > 0, "progress enabled");
        radio.SetBusy(false);
        int progressAtReport = radio.ProgressCalls;
        await WaitUntilAsync(() => radio.ProgressCalls >= progressAtReport + 2, "two routine rechecks ran");
        carrier.RadioBusy.Should().BeFalse("a routine PROGRESS re-assert does not discard a fresh report");
        carrier.Busy.Should().BeFalse("the radio clear still overrules audio");
    }

    [Fact]
    public async Task An_rssi_timeout_invalidates_the_dcd_verdict_until_a_fresh_report()
    {
        var audio = new AudioFallback { Busy = true };
        var radio = new FakeRadio();
        bool timingOut = false;
        radio.OnRssi = _ => timingOut
            ? ValueTask.FromException<float>(new TimeoutException("no reply"))
            : ValueTask.FromResult(-90f);
        var timing = FastTiming() with { ProgressRecheck = TimeSpan.FromSeconds(30) };
        await using RadioCarrier carrier = RadioCarrier.OpenForTest(
            Tait, _ => { }, audio, _ => radio, timing);

        await WaitUntilAsync(() => radio.ProgressCalls > 0, "progress enabled");
        radio.SetBusy(false);
        carrier.RadioBusy.Should().BeFalse();
        carrier.Busy.Should().BeFalse();

        timingOut = true;
        await WaitUntilAsync(() => carrier.RadioBusy is null, "a timed-out transaction clears the old DCD verdict");
        carrier.Busy.Should().BeTrue("the audio detector decides while the radio is not answering");

        timingOut = false;
        await WaitUntilAsync(() => carrier.Problem is null, "the RSSI poll recovers");
        carrier.RadioBusy.Should().BeNull("the old clear is not trusted again until a fresh report");

        radio.SetBusy(false);
        carrier.RadioBusy.Should().BeFalse("a fresh report is believed");
        carrier.Busy.Should().BeFalse();
    }

    [Fact]
    public async Task A_radio_restart_notice_invalidates_the_dcd_until_a_fresh_report()
    {
        var audio = new AudioFallback { Busy = true };
        var radio = new FakeRadio();
        var timing = FastTiming() with { ProgressRecheck = TimeSpan.FromSeconds(30) };
        await using RadioCarrier carrier = RadioCarrier.OpenForTest(
            Tait, _ => { }, audio, _ => radio, timing);

        await WaitUntilAsync(() => radio.ProgressCalls > 0, "progress enabled");
        radio.SetBusy(false);
        carrier.RadioBusy.Should().BeFalse();
        carrier.Busy.Should().BeFalse();
        int progressBefore = radio.ProgressCalls;

        radio.Restart();
        await WaitUntilAsync(
            () => carrier.RadioBusy is null && radio.ProgressCalls > progressBefore,
            "a restarted radio loses its old DCD verdict and gets PROGRESS enabled again");
        carrier.Busy.Should().BeTrue("the audio detector decides until a fresh report");

        radio.SetBusy(false);
        carrier.RadioBusy.Should().BeFalse("a fresh report after the restart is believed");
        carrier.Busy.Should().BeFalse();
    }

    [Fact]
    public async Task A_failed_progress_enable_after_a_restart_warns_and_recovery_is_announced()
    {
        var audio = new AudioFallback { Busy = false };
        var radio = new FakeRadio();
        bool refuse = false;
        radio.OnSetProgress = _ => refuse
            ? Task.FromException(new TimeoutException("still booting"))
            : Task.CompletedTask;
        var notices = new ConcurrentQueue<string>();
        var timing = FastTiming() with
        {
            ProgressRecheck = TimeSpan.FromSeconds(30),
            ProbeRetry = TimeSpan.FromMilliseconds(20),
            FaultPoll = TimeSpan.FromMilliseconds(10),
        };
        await using RadioCarrier carrier = RadioCarrier.OpenForTest(
            Tait, notices.Enqueue, audio, _ => radio, timing);

        await WaitUntilAsync(() => radio.ProgressCalls > 0, "progress enabled");
        radio.SetBusy(false);
        refuse = true;
        radio.Restart();
        await WaitUntilAsync(
            () => notices.Any(n => n.Contains("would not enable PROGRESS messages", StringComparison.Ordinal)),
            "the failed PROGRESS enable after the restart is reported");

        refuse = false;
        await WaitUntilAsync(
            () => notices.Any(n => n.Contains("radio is answering, PROGRESS messages on", StringComparison.Ordinal)),
            "the recovery after the failed enable is announced");
    }

    [Fact]
    public async Task A_control_port_out_of_command_mode_falls_open_until_it_returns()
    {
        var audio = new AudioFallback { Busy = true };
        var radio = new FakeRadio();
        var timing = FastTiming() with { ProgressRecheck = TimeSpan.FromSeconds(30) };
        await using RadioCarrier carrier = RadioCarrier.OpenForTest(
            Tait, _ => { }, audio, _ => radio, timing);

        await WaitUntilAsync(() => radio.ProgressCalls > 0, "progress enabled");
        radio.SetBusy(true);
        await WaitUntilAsync(() => carrier.RadioBusy == true, "DCD busy from the radio");
        radio.Mode = TaitProtocolMode.Ccr;
        carrier.RadioBusy.Should().BeNull();
        carrier.Busy.Should().BeTrue("audio decides while the control port is out of command mode");
        carrier.Problem.Should().Contain("not in command mode");
        carrier.RadioOnly.Busy.Should().BeNull();

        radio.Mode = TaitProtocolMode.Command;
        carrier.RadioBusy.Should().BeTrue();
        carrier.Problem.Should().BeNull();
    }

    [Fact]
    public async Task OFDM_FM_is_given_only_the_radios_own_verdict_not_the_audio_fallback()
    {
        var audio = new AudioFallback { Busy = true };
        var radio = new FakeRadio();
        var timing = FastTiming() with { ProgressRecheck = TimeSpan.FromSeconds(30) };
        await using RadioCarrier carrier = RadioCarrier.OpenForTest(
            Tait, _ => { }, audio, _ => radio, timing);
        await WaitUntilAsync(() => radio.ProgressCalls > 0, "progress enabled");

        IChannelBusySource? ofdm = SoundModemStation.CarrierSourceFor(ofdmFm: true, carrier, audio);
        IChannelBusySource? other = SoundModemStation.CarrierSourceFor(ofdmFm: false, carrier, audio);
        ofdm.Should().BeSameAs(carrier.RadioOnly);
        ofdm!.Busy.Should().BeNull("before a report, the audio fallback must not reach OFDM-FM as a radio indication");
        other.Should().BeSameAs(carrier);
        other!.Busy.Should().BeTrue("non-OFDM modes fall back to audio");

        radio.SetBusy(false);
        ofdm.Busy.Should().BeFalse("a fresh DCD clear is passed on to OFDM-FM");
        other.Busy.Should().BeFalse("the radio's clear overrules audio for non-OFDM modes too");
    }

    [Fact]
    public void The_tait_driver_watchdog_is_configured_to_notice_and_heal_a_link_within_seconds()
    {
        TaitCcdiRadioOptions options = RadioCarrier.DriverOptions();
        options.KeepAliveInterval.Should().Be(TimeSpan.FromSeconds(3));
        options.FaultAfterConsecutivePingFailures.Should().Be(2);
    }

    [Fact]
    public async Task Rssi_threshold_polls_fast_combines_with_dcd_and_surfaces_read_failures()
    {
        RadioCarrierTiming.Default.RssiThresholdPoll.Should().Be(TimeSpan.FromMilliseconds(100), "short bursts must not fall between polls");
        RadioCarrierTiming.Default.RssiDisplayPoll.Should().Be(TimeSpan.FromMilliseconds(100), "a reset cannot hide between polls");

        var audio = new AudioFallback { Busy = true };
        var radio = new FakeRadio();
        float rssi = -60f;
        Exception? rssiError = null;
        radio.OnRssi = _ => rssiError is null
            ? ValueTask.FromResult(rssi)
            : ValueTask.FromException<float>(rssiError);
        var settings = Tait with { TaitBusyAboveDbm = -75 };
        var timing = FastTiming() with
        {
            RssiThresholdPoll = TimeSpan.FromMilliseconds(10),
            RssiDisplayPoll = TimeSpan.FromMilliseconds(10),
            ProgressRecheck = TimeSpan.FromSeconds(30),
            ProbeRetry = TimeSpan.FromMilliseconds(20),
        };
        await using RadioCarrier carrier = RadioCarrier.OpenForTest(
            settings, _ => { }, audio, _ => radio, timing);

        await WaitUntilAsync(() => radio.ProgressCalls > 0, "progress enabled");
        await WaitUntilAsync(() => carrier.RadioBusy == true, "RSSI above the threshold is busy with DCD unknown");
        BusyReading? reading = carrier.BusyReading;
        reading.Should().NotBeNull();
        reading!.Value.LevelDb.Should().Be(-60);
        reading.Value.ThresholdDb.Should().Be(-75);

        int polls = radio.RssiCalls;
        await WaitUntilAsync(() => radio.RssiCalls >= polls + 2, "threshold polling keeps pace with short bursts");
        rssi = -90f;
        await WaitUntilAsync(() => carrier.RadioBusy == false, "a fresh RSSI below the threshold is clear even with DCD unknown");
        carrier.RadioOnly.Busy.Should().BeFalse("a freshly polled RSSI below the threshold confirms clear");

        radio.SetBusy(true);
        carrier.RadioBusy.Should().BeTrue("DCD busy still holds when RSSI is clear");
        radio.SetBusy(null);
        carrier.RadioBusy.Should().BeFalse("the fresh RSSI clear stands when DCD has no report");

        int progressBefore = radio.ProgressCalls;
        rssiError = new TimeoutException("silent radio");
        await WaitUntilAsync(
            () => carrier.Problem?.Contains("RSSI reads failing", StringComparison.Ordinal) == true,
            "an RSSI read failure is shown as a source problem");
        carrier.LinkDown.Should().BeFalse("a failed RSSI poll alone is not a faulted control link");
        await WaitUntilAsync(() => carrier.Busy == true, "an unknown radio falls open to audio");
        radio.SetBusy(true);
        carrier.RadioBusy.Should().BeTrue("DCD busy still asserts while RSSI reads fail");
        radio.SetBusy(null);

        rssiError = null;
        rssi = -70f;
        await WaitUntilAsync(
            () => carrier.Problem is null && carrier.RadioBusy == true,
            "RSSI polls recover and the threshold asserts busy again");
        await WaitUntilAsync(
            () => radio.ProgressCalls > progressBefore,
            "a successful RSSI poll after failures rechecks PROGRESS without waiting for the periodic recheck");
    }

    [Fact]
    public async Task In_dcd_only_mode_rssi_display_failures_keep_dcd_working_and_never_mark_the_link_down()
    {
        var audio = new AudioFallback { Busy = true };
        var radio = new FakeRadio();
        Exception? rssiError = new TaitCcdiException("q0450645C", new CcdiErrorMessage('0', 0x01));
        radio.OnRssi = _ => rssiError is null
            ? ValueTask.FromResult(-90f)
            : ValueTask.FromException<float>(rssiError);
        var timing = FastTiming() with { ProgressRecheck = TimeSpan.FromSeconds(30) };
        await using RadioCarrier carrier = RadioCarrier.OpenForTest(
            Tait, _ => { }, audio, _ => radio, timing);

        await WaitUntilAsync(() => radio.ProgressCalls > 0, "progress enabled");
        radio.SetBusy(false);
        carrier.Busy.Should().BeFalse("the radio's clear overrules the audio detector");

        await WaitUntilAsync(
            () => carrier.Problem?.Contains("RSSI reads failing", StringComparison.Ordinal) == true,
            "the failed RSSI display poll is reported");
        carrier.LinkDown.Should().BeFalse("DCD is still working");
        carrier.RadioBusy.Should().BeFalse();
        carrier.Busy.Should().BeFalse("a working DCD verdict is not disabled by RSSI display failures");

        radio.SetBusy(true);
        carrier.RadioBusy.Should().BeTrue("DCD busy is still authoritative while RSSI display polls fail");
        carrier.Busy.Should().BeTrue();

        radio.SetBusy(false);
        carrier.Busy.Should().BeFalse("DCD clear still overrules audio while RSSI display polls fail");

        rssiError = null;
        await WaitUntilAsync(() => carrier.Problem is null, "the RSSI poll recovers");
    }

    [Fact]
    public async Task A_radio_error_reply_during_boot_or_a_bad_frame_invalidates_the_dcd_like_a_timeout()
    {
        var audio = new AudioFallback { Busy = true };
        var radio = new FakeRadio();
        Exception? rssiError = null;
        radio.OnRssi = _ => rssiError is null
            ? ValueTask.FromResult(-90f)
            : ValueTask.FromException<float>(rssiError);
        var timing = FastTiming() with { ProgressRecheck = TimeSpan.FromSeconds(30) };
        await using RadioCarrier carrier = RadioCarrier.OpenForTest(
            Tait, _ => { }, audio, _ => radio, timing);

        await WaitUntilAsync(() => radio.ProgressCalls > 0, "progress enabled");
        radio.SetBusy(false);
        carrier.RadioBusy.Should().BeFalse();

        rssiError = new TaitCcdiException("q0450645C", new CcdiErrorMessage('0', 0x05));
        await WaitUntilAsync(() => carrier.RadioBusy is null, "a not-ready reply clears the old DCD verdict");
        carrier.Busy.Should().BeTrue("the audio detector decides while the radio is not answering properly");

        rssiError = null;
        await WaitUntilAsync(() => carrier.Problem is null, "the RSSI poll recovers");
        carrier.RadioBusy.Should().BeNull("the old clear is not trusted again until a fresh report");
        radio.SetBusy(false);
        carrier.RadioBusy.Should().BeFalse();

        rssiError = new FormatException("bad frame");
        await WaitUntilAsync(() => carrier.RadioBusy is null, "a malformed reply clears the old DCD verdict");
        rssiError = null;
        await WaitUntilAsync(() => carrier.Problem is null, "the RSSI poll recovers again");
        radio.SetBusy(false);
        carrier.RadioBusy.Should().BeFalse();
    }

    [Fact]
    public async Task A_configuration_rejection_on_rssi_keeps_the_dcd_verdict()
    {
        var audio = new AudioFallback { Busy = true };
        var radio = new FakeRadio();
        Exception? rssiError = new TaitCcdiException("q0450645C", new CcdiErrorMessage('0', 0x06));
        radio.OnRssi = _ => rssiError is null
            ? ValueTask.FromResult(-90f)
            : ValueTask.FromException<float>(rssiError);
        var timing = FastTiming() with { ProgressRecheck = TimeSpan.FromSeconds(30) };
        await using RadioCarrier carrier = RadioCarrier.OpenForTest(
            Tait, _ => { }, audio, _ => radio, timing);

        await WaitUntilAsync(() => radio.ProgressCalls > 0, "progress enabled");
        radio.SetBusy(false);
        await WaitUntilAsync(
            () => carrier.Problem?.Contains("RSSI reads failing", StringComparison.Ordinal) == true,
            "the rejected RSSI query is reported");
        carrier.RadioBusy.Should().BeFalse("a deterministic configuration rejection does not invalidate DCD");
        carrier.Busy.Should().BeFalse("the radio's clear still overrules audio");

        rssiError = null;
        await WaitUntilAsync(() => carrier.Problem is null, "the RSSI poll recovers");
    }

    [Fact]
    public async Task Without_an_audio_detector_a_fresh_dcd_clear_still_says_clear()
    {
        var radio = new FakeRadio();
        var timing = FastTiming() with { ProgressRecheck = TimeSpan.FromSeconds(30) };
        await using RadioCarrier carrier = RadioCarrier.OpenForTest(
            Tait, _ => { }, audio: null, _ => radio, timing);

        await WaitUntilAsync(() => radio.ProgressCalls > 0, "progress enabled");
        radio.SetBusy(false);
        carrier.RadioBusy.Should().BeFalse();
        carrier.Busy.Should().BeFalse("with no audio detector the radio's clear is the clear verdict");
        carrier.RadioOnly.Busy.Should().BeFalse();

        radio.SetBusy(true);
        carrier.Busy.Should().BeTrue();
    }

    [Fact]
    public async Task A_busy_held_past_the_bound_falls_open_until_the_radio_reports_a_change()
    {
        var audio = new AudioFallback { Busy = false };
        var radio = new FakeRadio();
        var timing = FastTiming() with
        {
            RssiDisplayPoll = TimeSpan.FromMilliseconds(10),
            ProgressRecheck = TimeSpan.FromSeconds(30),
            BusyBound = TimeSpan.FromMilliseconds(80),
        };
        await using RadioCarrier carrier = RadioCarrier.OpenForTest(
            Tait, _ => { }, audio, _ => radio, timing);

        await WaitUntilAsync(() => radio.ProgressCalls > 0, "progress enabled");
        radio.SetBusy(true);
        await WaitUntilAsync(() => carrier.RadioBusy == true, "the radio reports busy");
        await WaitUntilAsync(() => carrier.RadioBusy is null, "a busy with no change expires");
        carrier.Busy.Should().BeFalse("the audio detector decides again");
        carrier.Problem.Should().Contain("reported busy");

        radio.SetBusy(false);
        carrier.RadioBusy.Should().BeFalse("a change is believed again");
        carrier.Problem.Should().BeNull();
    }

    [Fact]
    public async Task Disposing_the_carrier_stops_its_loop_and_disposes_the_radio()
    {
        var radio = new FakeRadio();
        var carrier = RadioCarrier.OpenForTest(Tait, _ => { }, null, _ => radio, FastTiming());
        await WaitUntilAsync(() => radio.ProgressCalls > 0, "the monitor loop started");

        await carrier.DisposeAsync();

        radio.Disposed.Should().BeTrue();
        int progress = radio.ProgressCalls;
        int rssi = radio.RssiCalls;
        await Task.Delay(60, TestContext.Current.CancellationToken);
        radio.ProgressCalls.Should().Be(progress);
        radio.RssiCalls.Should().Be(rssi);
        carrier.Busy.Should().BeNull();
    }

    private static RadioCarrierTiming FastTiming() => new()
    {
        RssiThresholdPoll = TimeSpan.FromMilliseconds(10),
        RssiDisplayPoll = TimeSpan.FromMilliseconds(10),
        ProgressRecheck = TimeSpan.FromMilliseconds(80),
        ProbeRetry = TimeSpan.FromMilliseconds(20),
    };

    private static async Task WaitUntilAsync(Func<bool> condition, string because)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTimeOffset.UtcNow > deadline)
            {
                throw new TimeoutException(because);
            }

            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }

    private sealed class AudioFallback : IChannelBusySource, IBusyReadingSource
    {
        private int _busy = -1;

        public bool? Busy
        {
            get => Volatile.Read(ref _busy) switch
            {
                1 => true,
                0 => false,
                _ => null,
            };
            set => Volatile.Write(ref _busy, value is true ? 1 : value is false ? 0 : -1);
        }

        public BusyReading? BusyReading => Busy is null ? null : new BusyReading(-50, -45);
    }

    private sealed class FakeRadio : IRadioCarrierDevice
    {
        private bool? _busy;
        private int _progressCalls;
        private int _rssiCalls;
        private volatile bool _disposed;

        public RadioCapabilities Capabilities { get; set; } =
            RadioCapabilities.CarrierSense | RadioCapabilities.RssiRead;

        public bool? ChannelBusy => _busy;

        public TaitProtocolMode Mode { get; set; } = TaitProtocolMode.Command;

        public TaitConnectionState ConnectionState { get; set; } = TaitConnectionState.Healthy;

        public bool Disposed
        {
            get => _disposed;
            private set => _disposed = value;
        }

        public int ProgressCalls => Volatile.Read(ref _progressCalls);

        public int RssiCalls => Volatile.Read(ref _rssiCalls);

        public Func<CancellationToken, Task>? OnSetProgress { get; set; }

        public Func<CancellationToken, ValueTask<float>>? OnRssi { get; set; }

        public event EventHandler<CarrierSenseChange>? CarrierSenseChanged;

        public event EventHandler<CcdiProgressMessage>? ProgressReceived;

        public void Restart() =>
            ProgressReceived?.Invoke(this, new CcdiProgressMessage(CcdiProgressType.RadioRestarted, string.Empty));

        public void SetBusy(bool? busy)
        {
            _busy = busy;
            CarrierSenseChanged?.Invoke(this, new CarrierSenseChange(busy == true, DateTimeOffset.UtcNow));
        }

        public Task SetProgressMessagesAsync(bool enable, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _progressCalls);
            return OnSetProgress?.Invoke(cancellationToken) ?? Task.CompletedTask;
        }

        public ValueTask<float> ReadRssiDbmAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _rssiCalls);
            return OnRssi?.Invoke(cancellationToken) ?? ValueTask.FromResult(-90f);
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
