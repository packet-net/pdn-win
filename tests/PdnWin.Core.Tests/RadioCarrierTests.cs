using System.Collections.Concurrent;
using Packet.Radio;
using Packet.Radio.Tait;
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
    public async Task Before_the_radio_reports_the_audio_detector_decides_until_dcd_is_known()
    {
        var audio = new AudioFallback { Busy = true };
        var radio = new FakeRadio();
        await using RadioCarrier carrier = RadioCarrier.OpenForTest(
            Tait, _ => { }, audio, _ => radio, FastTiming());

        await WaitUntilAsync(() => radio.ProgressCalls > 0, "the progress enable was sent");
        carrier.RadioBusy.Should().BeNull("the radio has not reported a carrier state yet");
        carrier.Busy.Should().BeTrue("the audio detector is still deciding");
        carrier.Problem.Should().BeNull();

        radio.SetBusy(false);
        carrier.RadioBusy.Should().BeFalse();
        carrier.Busy.Should().BeFalse("the radio's clear overrules the audio detector");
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

        radio.SetBusy(false);
        refuse = false;
        await WaitUntilAsync(
            () => carrier.Problem is null && carrier.RadioBusy == false,
            "PROGRESS is retried and the radio takes over");
        carrier.Busy.Should().BeFalse();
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
            ProgressRecheck = TimeSpan.FromMilliseconds(60),
            ProbeRetry = TimeSpan.FromMilliseconds(20),
            FaultPoll = TimeSpan.FromMilliseconds(10),
        };
        await using RadioCarrier carrier = RadioCarrier.OpenForTest(
            Tait, _ => { }, audio, _ => radio, timing);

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

        radio.ConnectionState = TaitConnectionState.Healthy;
        await WaitUntilAsync(
            () => carrier.Problem is null && carrier.Busy == false,
            "the healed link enables PROGRESS again and the radio decides");
        radio.ProgressCalls.Should().BeGreaterThan(progressBefore, "PROGRESS is enabled again after recovery");
        carrier.RadioBusy.Should().BeFalse();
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
            ProgressRecheck = TimeSpan.FromMilliseconds(80),
            ProbeRetry = TimeSpan.FromMilliseconds(20),
            FailuresBeforeUnknown = 2,
        };
        await using RadioCarrier carrier = RadioCarrier.OpenForTest(
            settings, _ => { }, audio, _ => radio, timing);

        await WaitUntilAsync(() => carrier.RadioBusy == true, "RSSI above the threshold is busy");
        BusyReading? reading = carrier.BusyReading;
        reading.Should().NotBeNull();
        reading!.Value.LevelDb.Should().Be(-60);
        reading.Value.ThresholdDb.Should().Be(-75);

        int polls = radio.RssiCalls;
        await WaitUntilAsync(() => radio.RssiCalls >= polls + 2, "threshold polling keeps pace with short bursts");
        rssi = -90f;
        await WaitUntilAsync(() => carrier.RadioBusy == false, "RSSI below the threshold is clear");

        radio.SetBusy(true);
        carrier.RadioBusy.Should().BeTrue("DCD busy still holds when RSSI is clear");
        radio.SetBusy(null);

        rssiError = new TimeoutException("silent radio");
        await WaitUntilAsync(
            () => carrier.Problem?.Contains("RSSI reads failing", StringComparison.Ordinal) == true && carrier.LinkDown,
            "an RSSI read failure is shown as a source problem");
        await WaitUntilAsync(() => carrier.Busy == true, "an unknown radio falls open to audio");

        rssiError = null;
        rssi = -70f;
        await WaitUntilAsync(
            () => carrier.Problem is null && carrier.RadioBusy == true,
            "RSSI polls recover and the threshold asserts busy again");
    }

    [Fact]
    public async Task A_busy_held_past_the_bound_falls_open_until_the_radio_reports_a_change()
    {
        var audio = new AudioFallback { Busy = false };
        var radio = new FakeRadio();
        radio.SetBusy(true);
        var timing = FastTiming() with
        {
            RssiDisplayPoll = TimeSpan.FromMilliseconds(10),
            ProgressRecheck = TimeSpan.FromMilliseconds(100),
            BusyBound = TimeSpan.FromMilliseconds(80),
        };
        await using RadioCarrier carrier = RadioCarrier.OpenForTest(
            Tait, _ => { }, audio, _ => radio, timing);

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
