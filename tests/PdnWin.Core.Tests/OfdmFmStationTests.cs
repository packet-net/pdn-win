using Packet.Ax25.Session;
using Packet.Core;
using Packet.SoundModem.Modems.OfdmFmStation;
using PdnWin.Core.Sessions;
using PdnWin.Core.Stations;
using PdnWin.Core.Stations.Simulation;
using PdnWin.Core.Stations.SoundModem;
using FrameDirection = PdnWin.Core.Stations.FrameDirection;

namespace PdnWin.Core.Tests;

/// <summary>The adaptive OFDM-FM station over real-time audio wires: the pipeline of its own the
/// station builds when the mode is ofdm-fm, its link tuning, identification note and mode swaps.</summary>
[Collection("audio")]
public sealed class OfdmFmStationTests : IAsyncDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(90);

    private readonly string _stateDir = Directory.CreateTempSubdirectory("pdnwin-ofdm-").FullName;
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
            OccupiedBandwidthKhz = 11,
            StateDirectory = _stateDir,
            ChannelAccess = new ChannelAccess(TxDelayMs: 150, Persistence: 255, SlotTimeMs: 50, TxTailMs: 30),
        });
        _two = new SoundModemStation(_cardTwo, new SoundModemStationOptions
        {
            Mode = FmModes.OfdmFm,
            Callsign = "M0LTE-2",
            OccupiedBandwidthKhz = 11,
            StateDirectory = _stateDir,
            ChannelAccess = new ChannelAccess(TxDelayMs: 150, Persistence: 255, SlotTimeMs: 50, TxTailMs: 30),
        });
    }

    public async ValueTask DisposeAsync()
    {
        await _one.DisposeAsync();
        await _two.DisposeAsync();
        _oneToTwo.Dispose();
        _twoToOne.Dispose();
        try
        {
            Directory.Delete(_stateDir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task Two_ofdm_fm_stations_exchange_ui_frames_across_a_mode_change_and_record_the_identification()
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

        string notePath = Path.Combine(_stateDir, "ofdm-fm", IdentificationNote.FileName("M0LTE-1", "one"));
        var note = new IdentificationNote(notePath, TimeProvider.System, _ => { });
        DateTimeOffset? recorded = null;
        for (int i = 0; i < 100 && recorded is null; i++)
        {
            await Task.Delay(50, TestContext.Current.CancellationToken);
            recorded = note.Read();
        }

        recorded.Should().NotBeNull("the identification time is kept so a restart does not identify again");

        await _one.SetModeAsync("afsk1200", TestContext.Current.CancellationToken);
        await _two.SetModeAsync("afsk1200", TestContext.Current.CancellationToken);
        var catalogue = new TaskCompletionSource<HeardFrame>();
        _two.FrameHeard += f =>
        {
            if (f.Direction == FrameDirection.Received && f.Quality?.Mode == "afsk1200")
            {
                catalogue.TrySetResult(f);
            }
        };
        await sessions.SendUiAsync(Callsign.Parse("BEACON"), "in afsk1200", cancellationToken: TestContext.Current.CancellationToken);
        (await catalogue.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)).Quality!.Mode.Should().StartWith("afsk1200");

        await _one.SetModeAsync(FmModes.OfdmFm, TestContext.Current.CancellationToken);
        await _two.SetModeAsync(FmModes.OfdmFm, TestContext.Current.CancellationToken);
        var back = new TaskCompletionSource<HeardFrame>();
        _two.FrameHeard += f =>
        {
            if (f.Direction == FrameDirection.Received && f.Quality?.Mode == FmModes.OfdmFm)
            {
                back.TrySetResult(f);
            }
        };
        await sessions.SendUiAsync(Callsign.Parse("BEACON"), "back in ofdm-fm", cancellationToken: TestContext.Current.CancellationToken);
        HeardFrame returned = await back.Task.WaitAsync(Patience, TestContext.Current.CancellationToken);
        System.Text.Encoding.ASCII.GetString(returned.Bytes).Should().Contain("back in ofdm-fm");
    }

    [Fact]
    public async Task Two_ofdm_fm_stations_hold_a_connected_session_with_the_modem_link_tuning()
    {
        await using var a = new SessionManager(_one.Transport, new SessionOptions { MyCall = Callsign.Parse("M0LTE-1") });
        await using var b = new SessionManager(_two.Transport, new SessionOptions { MyCall = Callsign.Parse("M0LTE-2") });
        await a.StartAsync(TestContext.Current.CancellationToken);
        await b.StartAsync(TestContext.Current.CancellationToken);
        var incoming = new TaskCompletionSource<PacketSession>();
        b.SessionOpened += s => incoming.TrySetResult(s);

        PacketSession outgoing = await a.ConnectAsync(Callsign.Parse("M0LTE-2"), TestContext.Current.CancellationToken);
        outgoing.State.Should().Be(LinkState.Connected);
        PacketSession theirs = await incoming.Task.WaitAsync(Patience, TestContext.Current.CancellationToken);

        (int K, TimeSpan T1V)? applied = _one.AppliedOfdmTuningFor("M0LTE-1", "M0LTE-2");
        applied.Should().NotBeNull("the connected session is tuned from the modem's link state");
        Ax25Session? link = a.SessionFor(Callsign.Parse("M0LTE-2"));
        link.Should().NotBeNull();
        link!.Context.K.Should().Be(applied!.Value.K);
        link.Context.T1V.Should().Be(applied.Value.T1V);

        var line = new TaskCompletionSource<string>();
        theirs.Line += (_, l) =>
        {
            if (l.Kind == SessionLineKind.Received)
            {
                line.TrySetResult(l.Text);
            }
        };
        outgoing.Send("73 de M0LTE-1");
        (await line.Task.WaitAsync(Patience, TestContext.Current.CancellationToken)).Should().Be("73 de M0LTE-1");
    }
}