using Packet.Core;
using PdnWin.Core.Sessions;
using PdnWin.Core.Stations;
using PdnWin.Core.Stations.Simulation;
using PdnWin.Core.Stations.SoundModem;

namespace PdnWin.Core.Tests;

/// <summary>The adaptive OFDM-FM station over real-time audio wires: the pipeline of its own the
/// station builds when the mode is ofdm-fm, not an IModem on the channel.</summary>
public sealed class OfdmFmStationTests : IAsyncDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(90);

    private readonly AudioWire _oneToTwo = new(48000, noiseRms: 0.03f, gain: 0.2f);
    private readonly AudioWire _twoToOne = new(48000, noiseRms: 0.03f, gain: 0.2f);
    private readonly WiredSoundCard _cardOne;
    private readonly WiredSoundCard _cardTwo;
    private readonly SoundModemStation _one;
    private readonly SoundModemStation _two;

    public OfdmFmStationTests()
    {
        _cardOne = new WiredSoundCard("one", fromRadio: _twoToOne, toRadio: _oneToTwo);
        _cardTwo = new WiredSoundCard("two", fromRadio: _oneToTwo, toRadio: _twoToOne);
        _one = new SoundModemStation(_cardOne, new SoundModemStationOptions
        {
            Mode = FmModes.OfdmFm,
            Callsign = "M0LTE-1",
            ChannelAccess = new ChannelAccess(TxDelayMs: 150, Persistence: 255, SlotTimeMs: 50, TxTailMs: 30),
        });
        _two = new SoundModemStation(_cardTwo, new SoundModemStationOptions
        {
            Mode = FmModes.OfdmFm,
            Callsign = "M0LTE-2",
            ChannelAccess = new ChannelAccess(TxDelayMs: 150, Persistence: 255, SlotTimeMs: 50, TxTailMs: 30),
        });
    }

    public async ValueTask DisposeAsync()
    {
        await _one.DisposeAsync();
        await _two.DisposeAsync();
        _oneToTwo.Dispose();
        _twoToOne.Dispose();
    }

    [Fact]
    public async Task Two_ofdm_fm_stations_exchange_a_ui_frame_over_audio()
    {
        _one.DspRate.Should().Be(48000);
        _two.DspRate.Should().Be(48000);
        var heard = new TaskCompletionSource<HeardFrame>();
        _two.FrameHeard += frame =>
        {
            if (frame.Direction == FrameDirection.Received)
            {
                heard.TrySetResult(frame);
            }
        };
        await using var sessions = new SessionManager(_one.Transport, new SessionOptions { MyCall = Callsign.Parse("M0LTE-1") });

        await sessions.SendUiAsync(Callsign.Parse("BEACON"), "hello in ofdm-fm", cancellationToken: TestContext.Current.CancellationToken);

        HeardFrame frame = await heard.Task.WaitAsync(Patience, TestContext.Current.CancellationToken);
        frame.Quality!.Mode.Should().Be(FmModes.OfdmFm);
        System.Text.Encoding.ASCII.GetString(frame.Bytes).Should().Contain("hello in ofdm-fm");
        _cardOne.Counting.Keyups.Should().BeGreaterThan(0, "station one keyed its PTT to send it");
    }

    [Fact]
    public async Task Changing_from_ofdm_fm_to_a_catalogue_mode_and_back_keeps_the_transport()
    {
        await _one.SetModeAsync("afsk1200", TestContext.Current.CancellationToken);
        await _two.SetModeAsync("afsk1200", TestContext.Current.CancellationToken);
        var first = new TaskCompletionSource<HeardFrame>();
        _two.FrameHeard += frame =>
        {
            if (frame.Direction == FrameDirection.Received && frame.Quality?.Mode == "afsk1200")
            {
                first.TrySetResult(frame);
            }
        };
        await using var sessions = new SessionManager(_one.Transport, new SessionOptions { MyCall = Callsign.Parse("M0LTE-1") });
        await sessions.SendUiAsync(Callsign.Parse("BEACON"), "in afsk1200", cancellationToken: TestContext.Current.CancellationToken);
        (await first.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)).Quality!.Mode.Should().StartWith("afsk1200");

        await _one.SetModeAsync(FmModes.OfdmFm, TestContext.Current.CancellationToken);
        await _two.SetModeAsync(FmModes.OfdmFm, TestContext.Current.CancellationToken);
        var second = new TaskCompletionSource<HeardFrame>();
        _two.FrameHeard += frame =>
        {
            if (frame.Direction == FrameDirection.Received && frame.Quality?.Mode == FmModes.OfdmFm)
            {
                second.TrySetResult(frame);
            }
        };
        await sessions.SendUiAsync(Callsign.Parse("BEACON"), "back in ofdm-fm", cancellationToken: TestContext.Current.CancellationToken);
        HeardFrame back = await second.Task.WaitAsync(Patience, TestContext.Current.CancellationToken);
        System.Text.Encoding.ASCII.GetString(back.Bytes).Should().Contain("back in ofdm-fm");
    }
}