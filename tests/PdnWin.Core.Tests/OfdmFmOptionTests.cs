using PdnWin.Core.Stations;
using PdnWin.Core.Stations.Simulation;
using PdnWin.Core.Stations.SoundModem;

namespace PdnWin.Core.Tests;

[Collection("audio")]
public class OfdmFmOptionTests
{
    [Fact]
    public void An_ofdm_fm_bandwidth_cap_below_the_minimum_is_refused()
    {
        using var toRadio = new AudioWire(48000);
        using var fromRadio = new AudioWire(48000);
        var card = new WiredSoundCard("test", fromRadio, toRadio);
        Action make = () => new SoundModemStation(card, new SoundModemStationOptions
        {
            Mode = FmModes.OfdmFm,
            OccupiedBandwidthKhz = 5,
        });

        make.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task Catalogue_modes_ignore_the_ofdm_fm_cap_and_pick_up_a_change_before_switching_to_it()
    {
        using var toRadio = new AudioWire(48000);
        using var fromRadio = new AudioWire(48000);
        var card = new WiredSoundCard("test", fromRadio, toRadio);
        await using var station = new SoundModemStation(card, new SoundModemStationOptions
        {
            Mode = "afsk1200",
            OccupiedBandwidthKhz = 5,
        });
        station.OccupiedBandwidthKhz.Should().Be(5, "the cap is ignored while a catalogue mode runs");
        await station.SetOccupiedBandwidthAsync(11, TestContext.Current.CancellationToken);
        await station.SetModeAsync(FmModes.OfdmFm, TestContext.Current.CancellationToken);
        station.OccupiedBandwidthKhz.Should().Be(11, "the mode built later uses the current cap");
    }

    [Fact]
    public async Task A_quiet_input_in_ofdm_fm_warns_that_carrier_sense_needs_hiss()
    {
        using var toRadio = new AudioWire(48000);
        using var fromRadio = new AudioWire(48000);
        var card = new WiredSoundCard("quiet", fromRadio, toRadio);
        await using var station = new SoundModemStation(card, new SoundModemStationOptions
        {
            Mode = FmModes.OfdmFm,
            Callsign = "M0LTE",
        });
        var warning = new TaskCompletionSource<StationNotice>();
        station.Notice += notice =>
        {
            if (notice.Text.Contains("carrier sense may not clear", StringComparison.Ordinal))
            {
                warning.TrySetResult(notice);
            }
        };

        StationNotice raised = await warning.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        raised.Level.Should().Be(NoticeLevel.Warning);
        raised.Text.Should().Contain("ofdm-fm");
    }
}
