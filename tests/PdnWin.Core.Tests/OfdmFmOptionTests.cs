using PdnWin.Core.Settings;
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
    public async Task Audio_carrier_sense_says_what_it_is_and_a_missing_tait_port_falls_back_with_a_reason()
    {
        using var toRadio = new AudioWire(48000);
        using var fromRadio = new AudioWire(48000);
        var card = new WiredSoundCard("test", fromRadio, toRadio);
        await using (var audio = new SoundModemStation(card, new SoundModemStationOptions { Mode = "afsk1200" }))
        {
            audio.CarrierSense.Source.Should().Be(CarrierSenseSource.Audio);
            audio.CarrierSense.Description.Should().Contain("FM squelch shape");
            audio.CarrierSense.Problem.Should().BeNull();
        }

        string missing = Path.Combine(Path.GetTempPath(), "pdnwin-missing-tait-" + Guid.NewGuid().ToString("N"));
        await using var fallback = new SoundModemStation(_cardWith(fromRadio, toRadio), new SoundModemStationOptions
        {
            Mode = "afsk1200",
            CarrierSense = new CarrierSenseSettings
            {
                Kind = CarrierSenseKind.TaitCcdi,
                TaitPort = missing,
            },
        });
        fallback.CarrierSense.Source.Should().Be(CarrierSenseSource.Audio);
        fallback.CarrierSense.Problem.Should().Contain("Tait CCDI");
        fallback.CarrierSense.Problem.Should().Contain(missing);

        static WiredSoundCard _cardWith(AudioWire fromRadio, AudioWire toRadio) =>
            new("fallback", fromRadio, toRadio);
    }

    [Fact]
    public async Task A_warning_raised_while_the_station_is_constructed_reaches_a_later_subscriber()
    {
        using var toRadio = new AudioWire(48000);
        using var fromRadio = new AudioWire(48000);
        var card = new WiredSoundCard("construction", fromRadio, toRadio);
        string missing = Path.Combine(Path.GetTempPath(), "pdnwin-missing-tait-" + Guid.NewGuid().ToString("N"));
        await using var station = new SoundModemStation(card, new SoundModemStationOptions
        {
            Mode = "afsk1200",
            CarrierSense = new CarrierSenseSettings
            {
                Kind = CarrierSenseKind.TaitCcdi,
                TaitPort = missing,
            },
        });
        var warning = new TaskCompletionSource<StationNotice>();
        station.Notice += notice =>
        {
            if (notice.Text.Contains(missing, StringComparison.Ordinal))
            {
                warning.TrySetResult(notice);
            }
        };

        StationNotice raised = await warning.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        raised.Level.Should().Be(NoticeLevel.Warning);
        raised.Text.Should().Contain("cannot open");
        station.CarrierSense.LinkDown.Should().BeTrue();
    }

    [Fact]
    public async Task A_construction_warning_is_delivered_before_later_station_notices()
    {
        using var toRadio = new AudioWire(48000);
        using var fromRadio = new AudioWire(48000);
        var card = new WiredSoundCard("order", fromRadio, toRadio);
        string missing = Path.Combine(Path.GetTempPath(), "pdnwin-missing-tait-" + Guid.NewGuid().ToString("N"));
        await using var station = new SoundModemStation(card, new SoundModemStationOptions
        {
            Mode = "afsk1200",
            CarrierSense = new CarrierSenseSettings
            {
                Kind = CarrierSenseKind.TaitCcdi,
                TaitPort = missing,
            },
        });
        var seen = new List<StationNotice>();
        station.Notice += notice =>
        {
            lock (seen)
            {
                seen.Add(notice);
            }
        };
        await station.WhenNoticesDeliveredAsync().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        lock (seen)
        {
            seen.Should().Contain(n => n.Text.Contains("cannot open", StringComparison.Ordinal),
                "the construction warning is delivered to the first subscriber");
        }

        await station.SetModeAsync("afsk1200-il2p", TestContext.Current.CancellationToken);
        for (int i = 0; i < 100; i++)
        {
            lock (seen)
            {
                if (seen.Any(n => n.Text.Contains("mode afsk1200-il2p", StringComparison.Ordinal)))
                {
                    break;
                }
            }

            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        lock (seen)
        {
            int warning = seen.FindIndex(n => n.Text.Contains("cannot open", StringComparison.Ordinal));
            int mode = seen.FindIndex(n => n.Text.Contains("mode afsk1200-il2p", StringComparison.Ordinal));
            warning.Should().BeGreaterThanOrEqualTo(0);
            mode.Should().BeGreaterThan(warning, "the constructor warning comes before the later notice");
        }
    }

    [Fact]
    public async Task Waiting_for_notices_includes_one_that_is_being_delivered()
    {
        using var toRadio = new AudioWire(48000);
        using var fromRadio = new AudioWire(48000);
        var card = new WiredSoundCard("inflight", fromRadio, toRadio);
        string missing = Path.Combine(Path.GetTempPath(), "pdnwin-missing-tait-" + Guid.NewGuid().ToString("N"));
        await using var station = new SoundModemStation(card, new SoundModemStationOptions
        {
            Mode = "afsk1200",
            CarrierSense = new CarrierSenseSettings
            {
                Kind = CarrierSenseKind.TaitCcdi,
                TaitPort = missing,
            },
        });
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        station.Notice += _ =>
        {
            entered.Set();
            release.Wait();
        };

        entered.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken).Should().BeTrue();
        Task drained = station.WhenNoticesDeliveredAsync();
        await Task.Delay(50, TestContext.Current.CancellationToken);
        drained.IsCompleted.Should().BeFalse("the subscriber is still inside the notice delivery");

        release.Set();
        await drained.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Waiter_waits_for_an_inflight_notice_when_the_last_subscriber_detaches()
    {
        using var toRadio = new AudioWire(48000);
        using var fromRadio = new AudioWire(48000);
        var card = new WiredSoundCard("detach", fromRadio, toRadio);
        string missing = Path.Combine(Path.GetTempPath(), "pdnwin-missing-tait-" + Guid.NewGuid().ToString("N"));
        await using var station = new SoundModemStation(card, new SoundModemStationOptions
        {
            Mode = "afsk1200",
            CarrierSense = new CarrierSenseSettings
            {
                Kind = CarrierSenseKind.TaitCcdi,
                TaitPort = missing,
            },
        });
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        Action<StationNotice> handler = _ =>
        {
            entered.Set();
            release.Wait();
        };
        station.Notice += handler;

        entered.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken).Should().BeTrue();
        Task drained = station.WhenNoticesDeliveredAsync();
        station.Notice -= handler;
        await Task.Delay(50, TestContext.Current.CancellationToken);
        drained.IsCompleted.Should().BeFalse("the in-flight handler has not returned yet");

        release.Set();
        await drained.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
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
