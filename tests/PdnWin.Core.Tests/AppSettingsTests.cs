using PdnWin.Core.Settings;
using PdnWin.Core.Stations;

namespace PdnWin.Core.Tests;

public class AppSettingsTests
{
    private static readonly AppSettings OnAir = new()
    {
        MyCall = "M0LTE",
        Interface = new InterfaceSettings
        {
            Name = "AIOC Audio",
            ContainerId = "b59cde31",
            CaptureEndpointId = "capture",
            RenderEndpointId = "render",
            HidPath = "/dev/hidraw0",
        },
    };

    [Fact]
    public void A_new_callsign_or_another_interface_needs_the_station_restarting()
    {
        OnAir.NeedsRestartFor(OnAir with { MyCall = "M0LTE-1" }).Should().BeTrue();
        OnAir.NeedsRestartFor(OnAir with { Interface = OnAir.Interface with { ContainerId = "other", CaptureEndpointId = "c2" } }).Should().BeTrue();
        OnAir.NeedsRestartFor(OnAir with { Interface = OnAir.Interface with { Ptt = PttKind.Serial, SerialPort = "COM8" } }).Should().BeTrue();
    }

    [Fact]
    public void The_mode_channel_access_sessions_beacon_and_levels_change_on_a_running_station()
    {
        AppSettings next = OnAir with
        {
            MyCall = "m0lte",
            Interface = OnAir.Interface with { Name = "AIOC", CaptureLevelDb = -6, RenderLevelDb = -3 },
            Modem = OnAir.Modem with { Mode = "qpsk3600", ChannelAccess = new ChannelAccess(TxDelayMs: 500, TxTailMs: 50) },
            Sessions = OnAir.Sessions with { AcceptIncoming = false, WelcomeText = "Hello", Paclen = 64, RecentCalls = ["GB7RDG"] },
            Beacon = new BeaconSettingsModel { Enabled = true, Text = "hello" },
            Ui = OnAir.Ui with { SpanHz = 6000 },
        };

        OnAir.NeedsRestartFor(next).Should().BeFalse();
    }

    [Fact]
    public void Persistence_and_slot_time_are_always_the_channel_defaults_whatever_the_file_says()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, """
            { "MyCall": "M0LTE", "Modem": { "Mode": "afsk1200",
              "ChannelAccess": { "TxDelayMs": 450, "Persistence": 255, "SlotTimeMs": 10, "TxTailMs": 40 } } }
            """);
        try
        {
            AppSettings loaded = new SettingsStore(path).Load();

            loaded.Modem.ChannelAccess.Should().Be(new ChannelAccess(TxDelayMs: 450, Persistence: 63, SlotTimeMs: 100, TxTailMs: 40));
            (loaded.Modem with { ChannelAccess = new ChannelAccess(Persistence: 200, SlotTimeMs: 20) }).ChannelAccess
                .Should().Be(new ChannelAccess());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void The_ofdm_fm_bandwidth_cap_defaults_narrowband_safe_and_never_goes_below_the_modem_minimum()
    {
        new AppSettings().Modem.OfdmFmBandwidthKhz.Should().Be(11);
        (new AppSettings().Modem with { OfdmFmBandwidthKhz = 16 }).OfdmFmBandwidthKhz.Should().Be(16);
        (new AppSettings().Modem with { OfdmFmBandwidthKhz = 0 }).OfdmFmBandwidthKhz.Should().Be(0, "0 leaves it uncapped");
        (new AppSettings().Modem with { OfdmFmBandwidthKhz = 5 }).OfdmFmBandwidthKhz.Should().Be(9);
        (new AppSettings().Modem with { OfdmFmBandwidthKhz = -5 }).OfdmFmBandwidthKhz.Should().Be(11, "a negative value falls back to the safe default, not uncapped");
    }

    [Fact]
    public void Changing_the_ofdm_fm_bandwidth_cap_restarts_the_station_only_for_ofdm_fm()
    {
        AppSettings ofdm = OnAir with { Modem = OnAir.Modem with { Mode = "ofdm-fm" } };
        ofdm.NeedsRestartFor(ofdm with { Modem = ofdm.Modem with { OfdmFmBandwidthKhz = 16 } }).Should().BeTrue();
        ofdm.NeedsRestartFor(ofdm with { Modem = ofdm.Modem with { OfdmFmBandwidthKhz = 0 } }).Should().BeTrue();
        AppSettings afsk = OnAir with { Modem = OnAir.Modem with { Mode = "afsk1200" } };
        afsk.NeedsRestartFor(afsk with { Modem = afsk.Modem with { OfdmFmBandwidthKhz = 16 } }).Should().BeFalse("the cap is ignored by catalogue modes");
    }

    [Fact]
    public void Carrier_sense_defaults_to_audio_and_a_source_change_restarts_the_station()
    {
        new AppSettings().CarrierSense.Kind.Should().Be(CarrierSenseKind.Audio);
        new AppSettings().CarrierSense.TaitBaud.Should().Be(28800);
        AppSettings tait = OnAir with
        {
            CarrierSense = new CarrierSenseSettings
            {
                Kind = CarrierSenseKind.TaitCcdi,
                TaitPort = "/dev/ttyUSB0",
                TaitBusyAboveDbm = -75,
            },
        };
        OnAir.NeedsRestartFor(tait).Should().BeTrue();
        tait.NeedsRestartFor(tait with { CarrierSense = tait.CarrierSense with { TaitBusyAboveDbm = -80 } }).Should().BeTrue();
    }

    [Fact]
    public void Tait_port_baud_and_threshold_from_a_file_are_normalized()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, """
            { "MyCall": "M0LTE", "CarrierSense": { "Kind": "TaitCcdi", "TaitPort": " /dev/ttyUSB1 ",
              "TaitBaud": 50, "TaitBusyAboveDbm": 5 } }
            """);
        try
        {
            AppSettings loaded = new SettingsStore(path).Load();

            loaded.CarrierSense.Kind.Should().Be(CarrierSenseKind.TaitCcdi);
            loaded.CarrierSense.TaitPort.Should().Be("/dev/ttyUSB1");
            loaded.CarrierSense.TaitBaud.Should().Be(1200, "the Tait's slowest command rate is 1200");
            loaded.CarrierSense.TaitBusyAboveDbm.Should().Be(0, "a positive threshold means DCD only");
        }
        finally
        {
            File.Delete(path);
        }

        new CarrierSenseSettings { TaitBaud = 0 }.TaitBaud.Should().Be(28800);
        new CarrierSenseSettings { TaitBaud = 400000 }.TaitBaud.Should().Be(115200);
        new CarrierSenseSettings { TaitPort = "  " }.TaitPort.Should().BeNull();
    }

    [Fact]
    public void Rx_monitor_volume_defaults_to_minus_12_db_and_never_goes_above_zero()
    {
        new AppSettings().Ui.RxMonitorDb.Should().Be(-12);
        (new AppSettings().Ui with { RxMonitorDb = 6 }).RxMonitorDb.Should().Be(0);
        (new AppSettings().Ui with { RxMonitorDb = -80 }).RxMonitorDb.Should().Be(-40);
    }
}
