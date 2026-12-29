using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Packet.Radio.Tait;
using Packet.SoundModem.CarrierSense;
using PdnWin.Core.Settings;
using PdnWin.Core.Stations;
using PdnWin.Core.Stations.SoundModem;

namespace PdnWin.Core.Tests;

/// <summary>
/// The real Tait CCDI driver over a loopback TCP byte pipe that stands in for the radio: progress
/// messages, DCD edges, a silent period that faults the link, the watchdog healing it when the
/// radio answers again, and PROGRESS being turned back on by the carrier.
/// </summary>
public class RadioCarrierDriverTests
{
    [Fact]
    public async Task The_real_driver_recovers_a_faulted_link_and_progress_is_enabled_again()
    {
        using var server = new FakeCcdiServer();
        server.Start();
        TaitCcdiRadio? radio = null;
        var audio = new AudioFallback();
        var notices = new ConcurrentQueue<string>();
        var settings = new CarrierSenseSettings
        {
            Kind = CarrierSenseKind.TaitCcdi,
            TaitPort = "loopback",
            TaitBaud = 28800,
        };
        var timing = new RadioCarrierTiming
        {
            RssiDisplayPoll = TimeSpan.FromMilliseconds(40),
            ProgressRecheck = TimeSpan.FromMilliseconds(800),
            ProbeRetry = TimeSpan.FromMilliseconds(80),
            FaultPoll = TimeSpan.FromMilliseconds(20),
        };
        var options = new TaitCcdiRadioOptions
        {
            KeepAliveInterval = TimeSpan.FromMilliseconds(200),
            FaultAfterConsecutivePingFailures = 1,
            TransactionTimeout = TimeSpan.FromMilliseconds(200),
            PromptErrorGrace = TimeSpan.Zero,
        };
        await using RadioCarrier carrier = RadioCarrier.OpenForTest(
            settings,
            notices.Enqueue,
            audio,
            _ =>
            {
                radio = TaitCcdiRadio.OpenTcp("127.0.0.1", server.Port, 28800, null, options, TimeProvider.System)
                    .GetAwaiter().GetResult();
                return new TaitRadioCarrierDevice(radio);
            },
            timing);

        await WaitUntilAsync(() => server.ProgressCount >= 1, "PROGRESS messages were enabled");
        server.Send("p0205C9\r");
        await WaitUntilAsync(() => carrier.RadioBusy == true, "the radio's busy report reaches the station");

        server.Reply = false;
        await WaitUntilAsync(
            () => radio!.ConnectionState == TaitConnectionState.Faulted && carrier.Problem?.Contains("faulted", StringComparison.Ordinal) == true,
            "a silent radio faults the link and the carrier falls open");
        carrier.RadioBusy.Should().BeNull();
        carrier.LinkDown.Should().BeTrue();

        int progressBefore = server.ProgressCount;
        server.Reply = true;
        await WaitUntilAsync(() => radio!.ConnectionState == TaitConnectionState.Healthy, "the watchdog heals the answered link");
        await WaitUntilAsync(
            () => carrier.Problem is null && server.ProgressCount > progressBefore,
            "PROGRESS messages are enabled again after the link heals");
        server.Send("p0206C8\r");
        await WaitUntilAsync(() => carrier.RadioBusy == false, "DCD reports flow from the recovered radio");
    }

    [Fact]
    public async Task The_real_driver_surfaces_a_radio_restart_and_progress_is_enabled_again()
    {
        using var server = new FakeCcdiServer();
        server.Start();
        var audio = new AudioFallback();
        var timing = new RadioCarrierTiming
        {
            RssiDisplayPoll = TimeSpan.FromMilliseconds(100),
            ProgressRecheck = TimeSpan.FromSeconds(30),
            ProbeRetry = TimeSpan.FromMilliseconds(100),
            FaultPoll = TimeSpan.FromMilliseconds(20),
        };
        var options = new TaitCcdiRadioOptions
        {
            KeepAliveInterval = TimeSpan.FromSeconds(30),
            TransactionTimeout = TimeSpan.FromSeconds(1),
            PromptErrorGrace = TimeSpan.Zero,
        };
        await using RadioCarrier carrier = RadioCarrier.OpenForTest(
            new CarrierSenseSettings { Kind = CarrierSenseKind.TaitCcdi, TaitPort = "loopback", TaitBaud = 28800 },
            _ => { },
            audio,
            _ =>
            {
                TaitCcdiRadio radio = TaitCcdiRadio.OpenTcp("127.0.0.1", server.Port, 28800, null, options, TimeProvider.System)
                    .GetAwaiter().GetResult();
                return new TaitRadioCarrierDevice(radio);
            },
            timing);

        await WaitUntilAsync(() => server.ProgressCount >= 1, "PROGRESS messages were enabled");
        server.Send("p0206C8\r");
        await WaitUntilAsync(() => carrier.RadioBusy == false, "the radio's clear reaches the carrier");

        int progressBefore = server.ProgressCount;
        server.Send("p021FB7\r");
        await WaitUntilAsync(
            () => carrier.RadioBusy is null && server.ProgressCount > progressBefore,
            "the real driver's RadioRestarted report clears the old verdict and PROGRESS is enabled again");

        server.Send("p0205C9\r");
        await WaitUntilAsync(() => carrier.RadioBusy == true, "a fresh busy report after the restart is believed");
        server.Send("p0206C8\r");
        await WaitUntilAsync(() => carrier.RadioBusy == false, "a fresh clear report after the restart is believed");
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string because)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(8);
        while (!condition())
        {
            if (DateTimeOffset.UtcNow > deadline)
            {
                throw new TimeoutException(because);
            }

            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }

    private sealed class AudioFallback : IChannelBusySource
    {
        public bool? Busy => false;
    }

    private sealed class FakeCcdiServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Lock _gate = new();
        private TcpClient? _client;
        private NetworkStream? _stream;
        private int _progressCount;
        private int _rssiCount;
        private volatile bool _reply = true;

        public FakeCcdiServer()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        }

        public int Port { get; }

        public bool Reply
        {
            get => _reply;
            set => _reply = value;
        }

        public int ProgressCount => Volatile.Read(ref _progressCount);

        public int RssiCount => Volatile.Read(ref _rssiCount);

        public void Start() => _ = Task.Run(AcceptAsync);

        public void Send(string ascii)
        {
            lock (_gate)
            {
                _stream?.Write(Encoding.ASCII.GetBytes(ascii));
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
            lock (_gate)
            {
                _stream?.Dispose();
                _client?.Dispose();
            }

            _stop.Dispose();
        }

        private async Task AcceptAsync()
        {
            try
            {
                using TcpClient client = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
                NetworkStream stream = client.GetStream();
                lock (_gate)
                {
                    _client = client;
                    _stream = stream;
                }

                var buffer = new byte[256];
                var pending = new StringBuilder();
                while (!_stop.IsCancellationRequested)
                {
                    int read = await stream.ReadAsync(buffer, _stop.Token).ConfigureAwait(false);
                    if (read <= 0)
                    {
                        break;
                    }

                    pending.Append(Encoding.ASCII.GetString(buffer, 0, read));
                    int end;
                    while ((end = pending.ToString().IndexOf('\r')) >= 0)
                    {
                        string line = pending.ToString(0, end);
                        pending.Remove(0, end + 1);
                        Handle(stream, line);
                    }
                }
            }
            catch (Exception) when (_stop.IsCancellationRequested || _client is null)
            {
            }
            catch (IOException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private void Handle(NetworkStream stream, string line)
        {
            string? response = null;
            if (line.StartsWith("f03041", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _progressCount);
                response = ".";
            }
            else if (line.StartsWith("q0450645", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _rssiCount);
                response = ".j07064-456C9\r.";
            }

            if (response is null || !_reply)
            {
                return;
            }

            try
            {
                stream.Write(Encoding.ASCII.GetBytes(response));
            }
            catch (IOException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }
}
