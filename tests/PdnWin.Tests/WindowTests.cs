using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using M0LTE.Radio.Audio;
using PdnWin.App;
using PdnWin.App.Controls;
using PdnWin.App.Views;
using PdnWin.Core;
using PdnWin.Core.Settings;
using PdnWin.Core.Stations.SoundModem;
using PdnWin.Core.Updates;
using PdnWin.Hosting;
using PdnWin.ViewModels;

namespace PdnWin.Tests;

[Collection("ui")]
public sealed class WindowTests(Ui ui) : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("pdnwin-ui-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public Task The_main_window_on_the_simulator_names_itself_and_shows_every_pane() => ui.Run(async () =>
    {
        var model = new MainViewModel(Store(new AppSettings()), new AvaloniaUiThread(), hardware: null) { Simulate = true };
        var window = new MainWindow(model);
        window.Show();
        Ui.Settle();

        try
        {
            window.Title.Should().Be(AppIdentity.Name);
            window.GetVisualDescendants().OfType<SpectrumView>().Should().ContainSingle();
            window.GetVisualDescendants().OfType<WaterfallView>().Should().ContainSingle();
            window.GetVisualDescendants().OfType<LogList>().Should().NotBeEmpty("the monitor and the console transcript");
            window.GetVisualDescendants().OfType<TextBox>().Should().Contain(t => t.Name == "Line", "the input line");
        }
        finally
        {
            await model.DisposeAsync();
            window.Close();
        }
    });

    [Fact]
    public Task The_mode_picker_follows_the_soundmodem_catalogue_and_runs_ofdm_fm() => ui.Run(async () =>
    {
        var stored = new AppSettings { MyCall = "M0LTE" };
        var model = new MainViewModel(Store(stored), new AvaloniaUiThread(), hardware: null) { Simulate = true };
        var window = new MainWindow(model);
        window.Show();
        Ui.Settle();

        try
        {
            model.Modes.Select(m => m.Mode).Should().Contain(FmModes.OfdmFm, "OFDM-FM is an FM mode the library knows");
            bool OffersOfdmFm(ComboBox box) => box.ItemsSource is IEnumerable<ModeChoice> choices && choices.Any(m => m.Mode == FmModes.OfdmFm);
            window.GetVisualDescendants().OfType<ComboBox>().Any(OffersOfdmFm).Should().BeTrue("the picker lists what the mode list offers");

            model.SelectedMode = model.Modes.Single(m => m.Mode == FmModes.OfdmFm);
            model.Settings.Modem.Mode.Should().Be(FmModes.OfdmFm);

            await model.StartAsync();
            model.Status.Should().Be(StationStatus.Live);
            model.StatusText.Should().Contain(FmModes.OfdmFm);
            model.Sessions.Console.Lines.Should().Contain(l => l.Text.Contains("ofdm-fm: the modem owns channel access", StringComparison.Ordinal));
            model.Sessions.Console.Lines.Should().Contain(l => l.Text.Contains("carrier sense: FM squelch shape", StringComparison.Ordinal));
            model.Sessions.Console.Lines.Should().NotContain(l => l.Text.Contains("no station", StringComparison.Ordinal));
            model.CarrierSourceLabel.Should().Be("AUDIO");
            model.CarrierSenseDetail.Should().Contain("FM squelch shape");

            await model.ApplySettingsAsync(model.Settings with { Modem = model.Settings.Modem with { Mode = "afsk1200" } });
            model.Status.Should().Be(StationStatus.Live, "a mode change is taken on the running station");
            model.SelectedMode!.Mode.Should().Be("afsk1200");
            for (int i = 0; i < 100 && !model.StatusText.Contains("afsk1200", StringComparison.Ordinal); i++)
            {
                await Task.Delay(50);
                Ui.Settle();
            }

            model.StatusText.Should().Contain("afsk1200", "the running station really changed mode");
        }
        finally
        {
            await model.DisposeAsync();
            window.Close();
        }
    });

    [Fact]
    public Task Listening_to_rx_audio_plays_the_receiver_and_stops_cleanly() => ui.Run(async () =>
    {
        var output = new CapturingOutput(48000);
        var hardware = new MonitorHardware(output);
        var model = new MainViewModel(Store(new AppSettings { MyCall = "M0LTE" }), new AvaloniaUiThread(), hardware) { Simulate = true };
        await model.StartAsync();
        try
        {
            model.ToggleRxMonitorCommand.Execute(null);
            model.RxMonitorOn.Should().BeTrue();
            for (int i = 0; i < 40 && output.Samples == 0; i++)
            {
                await Task.Delay(50);
                Ui.Settle();
            }

            output.Samples.Should().BeGreaterThan(0, "received audio reaches the monitor output");

            model.ToggleRxMonitorCommand.Execute(null);
            model.RxMonitorOn.Should().BeFalse();
            output.Disposed.Should().BeTrue("stopping the monitor closes its playback output");
            model.Sessions.Console.Lines.Should().Contain(l => l.Text.Contains("RX monitor: listening", StringComparison.Ordinal));
            model.Sessions.Console.Lines.Should().Contain(l => l.Text.Contains("RX monitor: off", StringComparison.Ordinal));
        }
        finally
        {
            await model.DisposeAsync();
        }
    });

    [Fact]
    public Task Stopping_a_stuck_monitor_keeps_the_closing_guard_until_the_grace_expires() => ui.Run(async () =>
    {
        var output = new BlockingOutput(48000);
        var hardware = new MonitorHardware(output);
        var model = new MainViewModel(Store(new AppSettings { MyCall = "M0LTE" }), new AvaloniaUiThread(), hardware) { Simulate = true };
        await model.StartAsync();
        try
        {
            model.ToggleRxMonitorCommand.Execute(null);
            model.RxMonitorOn.Should().BeTrue();
            for (int i = 0; i < 100 && !output.Entered.Task.IsCompleted; i++)
            {
                await Task.Delay(20);
                Ui.Settle();
            }

            output.Entered.Task.IsCompleted.Should().BeTrue("the monitor is inside a blocking write");
            model.ToggleRxMonitorCommand.Execute(null);
            model.RxMonitorOn.Should().BeFalse();
            output.DisposedCount.Should().Be(0, "the blocked output stays owned by its writer");

            model.ToggleRxMonitorCommand.Execute(null);
            model.RxMonitorOn.Should().BeFalse("Listen is refused while the old output is still closing");
            model.Sessions.Console.Lines.Should().Contain(l => l.Text.Contains("still closing", StringComparison.Ordinal));

            await Task.Delay(TimeSpan.FromMilliseconds(2200));
            Ui.Settle();
            model.ToggleRxMonitorCommand.Execute(null);
            model.RxMonitorOn.Should().BeTrue("after the grace a new output can be opened");
            model.Sessions.Console.Lines.Should().Contain(l => l.Text.Contains("did not close", StringComparison.Ordinal));
        }
        finally
        {
            output.Release.Set();
            await Task.Delay(100);
            Ui.Settle();
            await model.DisposeAsync();
        }
    });

    [Fact]
    public Task Rapid_mode_selections_settle_on_the_last_mode() => ui.Run(async () =>
    {
        var stored = new AppSettings { MyCall = "M0LTE", Modem = new ModemSettings { Mode = "afsk1200" } };
        var model = new MainViewModel(Store(stored), new AvaloniaUiThread(), hardware: null) { Simulate = true };
        await model.StartAsync();
        try
        {
            ModeChoice ofdm = model.Modes.Single(m => m.Mode == FmModes.OfdmFm);
            ModeChoice afsk = model.Modes.Single(m => m.Mode == "afsk1200");
            model.SelectedMode = ofdm;
            model.SelectedMode = afsk;
            model.SelectedMode = ofdm;

            for (int i = 0; i < 100 && !model.StatusText.Contains(FmModes.OfdmFm, StringComparison.Ordinal); i++)
            {
                await Task.Delay(50);
                Ui.Settle();
            }

            await Task.Delay(250);
            Ui.Settle();
            model.SelectedMode.Should().Be(ofdm);
            model.StatusText.Should().Contain(FmModes.OfdmFm, "the station finished on the last mode chosen");
        }
        finally
        {
            await model.DisposeAsync();
        }
    });

    [Fact]
    public Task A_newer_release_shows_in_the_title_bar_with_how_to_get_it() => ui.Run(async () =>
    {
        var model = new MainViewModel(Store(new AppSettings()), new AvaloniaUiThread(), hardware: null) { Simulate = true };
        var window = new MainWindow(model);
        window.Show();
        Ui.Settle();

        try
        {
            Button update = window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "UpdateButton");
            update.IsVisible.Should().BeFalse("nothing has been found");

            model.UpdateFound(new AvailableUpdate("0.3.0", "0.3.1", UpdateCheck.ReleasesUrl + "/tag/0.3.1", UpdateCheck.AptCommand));
            Ui.Settle();

            update.IsVisible.Should().BeTrue();
            update.Flyout!.ShowAt(update);
            Ui.Settle();
            var texts = ((Control)((Flyout)update.Flyout).Content!).GetLogicalDescendants().OfType<TextBlock>().ToList();
            texts.Should().Contain(t => t.Text == UpdateCheck.AptCommand);
            texts.Should().Contain(t => t.Inlines!.Count > 0 && t.Inlines.Text!.Contains("0.3.1 is out. You have 0.3.0.", StringComparison.Ordinal));
            model.Sessions.Console.Lines.Should().Contain(l => l.Text.Contains("0.3.1 is available", StringComparison.Ordinal));
        }
        finally
        {
            await model.DisposeAsync();
            window.Close();
        }
    });

    [Fact]
    public Task A_saved_window_size_comes_back() => ui.Run(async () =>
    {
        var settings = new AppSettings { Ui = new UiSettings { WindowBounds = [40, 30, 1234, 777] } };
        var model = new MainViewModel(Store(settings), new AvaloniaUiThread(), hardware: null);
        var window = new MainWindow(model);

        try
        {
            window.Width.Should().Be(1234);
            window.Height.Should().Be(777);
        }
        finally
        {
            await model.DisposeAsync();
            window.Close();
        }
    });

    [Fact]
    public Task The_settings_show_the_ptt_fields_for_the_kind_chosen() => ui.Run(() =>
    {
        var model = new SettingsViewModel(new AppSettings { Interface = new InterfaceSettings { Ptt = PttKind.Cm108Hid } }, null);
        var window = new SettingsWindow(model);
        window.Show();
        Ui.Settle();

        try
        {
            Visible(window, "GpioBox").Should().BeTrue("HID keys on a GPIO pin");
            SerialRowVisible(window).Should().BeFalse();

            model.Ptt = PttKind.Serial;
            Ui.Settle();
            Visible(window, "GpioBox").Should().BeFalse();
            SerialRowVisible(window).Should().BeTrue("serial keys on the port's lines");

            model.Ptt = PttKind.None;
            Ui.Settle();
            Visible(window, "GpioBox").Should().BeFalse();
            SerialRowVisible(window).Should().BeFalse();
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    [Fact]
    public Task The_settings_show_the_carrier_sense_source_and_edit_the_tait_fields() => ui.Run(() =>
    {
        var stored = new AppSettings
        {
            MyCall = "M0LTE",
            Interface = new InterfaceSettings { ContainerId = "aioc", CaptureEndpointId = "in", RenderEndpointId = "out" },
        };
        var model = new SettingsViewModel(stored, null) { StationRunning = true };
        var window = new SettingsWindow(model);
        window.Show();
        Ui.Settle();

        try
        {
            model.CarrierSenseKind.Should().Be(CarrierSenseKind.Audio);
            model.IsTaitCarrier.Should().BeFalse();
            model.SaveEffect.Should().Be("Saving applies these to the running station.");
            ComboBox source = window.GetVisualDescendants().OfType<ComboBox>()
                .Single(c => Avalonia.Automation.AutomationProperties.GetName(c) == "Carrier sense source");
            source.SelectedItem.Should().Be(CarrierSenseKind.Audio);
            Control port = window.GetVisualDescendants().OfType<Control>()
                .Single(c => Avalonia.Automation.AutomationProperties.GetName(c) == "Tait control port");
            port.IsEffectivelyVisible.Should().BeFalse();

            source.SelectedItem = CarrierSenseKind.TaitCcdi;
            Ui.Settle();
            model.CarrierSenseKind.Should().Be(CarrierSenseKind.TaitCcdi, "the picker drives the view model");
            model.IsTaitCarrier.Should().BeTrue();
            port.IsEffectivelyVisible.Should().BeTrue();
            model.SaveEffect.Should().Be("Saving restarts the station, which drops any connected sessions.");

            model.TaitPort = "/dev/ttyUSB0";
            model.TaitBaud = 28800;
            model.TaitBusyAboveDbm = -75;
            CarrierSenseSettings built = model.Build().CarrierSense;
            built.Kind.Should().Be(CarrierSenseKind.TaitCcdi);
            built.TaitPort.Should().Be("/dev/ttyUSB0");
            built.TaitBaud.Should().Be(28800);
            built.TaitBusyAboveDbm.Should().Be(-75);

            model.TaitBaud = 50;
            model.TaitBusyAboveDbm = 5;
            built = model.Build().CarrierSense;
            built.TaitBaud.Should().Be(1200, "the Tait's slowest command rate is 1200");
            built.TaitBusyAboveDbm.Should().Be(0, "a positive threshold means DCD only");
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    [Fact]
    public Task The_simulator_ignores_a_configured_tait_port_and_the_carrier_lamp_stays_quiet_offline() => ui.Run(async () =>
    {
        string missing = Path.Combine(Path.GetTempPath(), "pdnwin-missing-tait-" + Guid.NewGuid().ToString("N"));
        var stored = new AppSettings
        {
            MyCall = "M0LTE",
            CarrierSense = new CarrierSenseSettings
            {
                Kind = CarrierSenseKind.TaitCcdi,
                TaitPort = missing,
            },
        };
        var model = new MainViewModel(Store(stored), new AvaloniaUiThread(), hardware: null) { Simulate = true };
        Ui.Settle();

        try
        {
            model.Sessions.Console.Lines.Should().NotContain(l => l.Text.Contains("carrier sense:", StringComparison.Ordinal));
            model.CarrierSourceLabel.Should().Be("NONE");
            await Task.Delay(250);
            Ui.Settle();
            model.Sessions.Console.Lines.Should().NotContain(l => l.Text.Contains("no station", StringComparison.Ordinal),
                "offline carrier-sense ticks are ignored");

            await model.StartAsync();
            Ui.Settle();
            model.CarrierSourceLabel.Should().Be("AUDIO");
            model.CarrierSenseDetail.Should().Contain("FM squelch shape");
            model.CarrierSenseDetail.Should().NotContain(missing, "the simulator never opens the configured control port");
            model.Sessions.Console.Lines.Should().Contain(l => l.Text.Contains("carrier sense: FM squelch shape", StringComparison.Ordinal));

            await model.StopAsync();
            Ui.Settle();
            model.CarrierSourceLabel.Should().Be("NONE");
            model.CarrierSenseDetail.Should().Be("Carrier sense: none");
            model.Sessions.Console.Lines.Should().NotContain(l => l.Text.Contains("no station", StringComparison.Ordinal));
        }
        finally
        {
            await model.DisposeAsync();
        }
    });

    [Fact]
    public Task The_settings_show_only_the_controls_that_apply_to_ofdm_fm() => ui.Run(() =>
    {
        var model = new SettingsViewModel(new AppSettings(), null);
        var window = new SettingsWindow(model);
        window.Show();
        Ui.Settle();

        try
        {
            model.IsOfdmFm.Should().BeFalse();
            model.ChannelAccessApplies.Should().BeTrue();
            Control ofdmCap = window.GetVisualDescendants().OfType<Control>()
                .Single(c => Avalonia.Automation.AutomationProperties.GetName(c) == "OFDM-FM occupied bandwidth");
            ofdmCap.IsEffectivelyVisible.Should().BeFalse();

            model.Mode = FmModes.OfdmFm;
            Ui.Settle();
            model.IsOfdmFm.Should().BeTrue();
            model.ChannelAccessApplies.Should().BeFalse("OFDM-FM owns its channel access");
            ofdmCap.IsEffectivelyVisible.Should().BeTrue();

            model.OfdmFmBandwidthKhz = 5;
            model.Build().Modem.OfdmFmBandwidthKhz.Should().Be(9);
            model.OfdmFmBandwidthKhz = -5;
            model.Build().Modem.OfdmFmBandwidthKhz.Should().Be(11);
            model.OfdmFmBandwidthKhz = 0;
            model.Build().Modem.OfdmFmBandwidthKhz.Should().Be(0);
            model.OfdmFmBandwidthKhz = 16;
            model.Build().Modem.OfdmFmBandwidthKhz.Should().Be(16);
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    [Fact]
    public Task The_band_and_span_follow_the_mode_including_ofdm_fm_and_baseband_modes() => ui.Run(async () =>
    {
        var stored = new AppSettings
        {
            MyCall = "M0LTE",
            Modem = new ModemSettings { Mode = FmModes.OfdmFm, OfdmFmBandwidthKhz = 16 },
        };
        var model = new MainViewModel(Store(stored), new AvaloniaUiThread(), hardware: null);

        try
        {
            model.Passband!.LowHz.Should().Be(0);
            model.Passband.HighHz.Should().Be(16000);
            model.SpanHz.Should().Be(16000);

            model.SelectedMode = model.Modes.Single(m => m.Mode == "fsk9600");
            Ui.Settle();
            model.Passband!.LowHz.Should().BeLessThan(500);
            model.Passband.HighHz.Should().BeGreaterThan(3000);
            model.SpanHz.Should().BeGreaterThan(3000, "the waterfall widens to show the baseband mode");
            model.ModeCentreHz.Should().BeApproximately((model.Passband.LowHz + model.Passband.HighHz) / 2, 0.1);
        }
        finally
        {
            await model.DisposeAsync();
        }

        var shifted = new MainViewModel(Store(new AppSettings
        {
            MyCall = "M0LTE",
            Modem = new ModemSettings { Mode = "afsk1200", CentreFrequencyHz = 2000 },
        }), new AvaloniaUiThread(), hardware: null);
        try
        {
            shifted.ModeCentreHz.Should().BeApproximately(2000, 80, "the passband follows a non-default audio centre");
            shifted.Passband!.Marks.Should().Contain(m => Math.Abs(m - 1500) < 1);
            shifted.Passband.Marks.Should().Contain(m => Math.Abs(m - 2500) < 1);
        }
        finally
        {
            await shifted.DisposeAsync();
        }
    });

    [Fact]
    public Task The_settings_say_what_saving_will_do_to_the_station() => ui.Run(() =>
    {
        var stored = new AppSettings { MyCall = "M0LTE", Interface = new InterfaceSettings { ContainerId = "aioc", CaptureEndpointId = "in", RenderEndpointId = "out" } };
        var idle = new SettingsViewModel(stored, null);
        var running = new SettingsViewModel(stored, null) { StationRunning = true };
        var window = new SettingsWindow(running);
        window.Show();
        Ui.Settle();

        try
        {
            idle.SaveEffect.Should().Be("Saving starts the station.");
            SaveLine(window).Should().Be("Saving applies these to the running station.");

            running.BeaconText = "{MYCALL} on the air";
            running.TxDelayMs = 500;
            running.Mode = "qpsk3600";
            Ui.Settle();
            SaveLine(window).Should().Be("Saving applies these to the running station.");

            running.MyCall = "M0LTE-1";
            Ui.Settle();
            SaveLine(window).Should().Be("Saving restarts the station, which drops any connected sessions.");
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    [Fact]
    public Task Saving_settings_changes_a_running_station_and_restarts_it_only_for_a_new_callsign() => ui.Run(async () =>
    {
        var model = new MainViewModel(Store(new AppSettings()), new AvaloniaUiThread(), hardware: null) { Simulate = true };
        await model.StartAsync();

        try
        {
            model.Status.Should().Be(StationStatus.Live);
            await model.ApplySettingsAsync(model.Settings with
            {
                Beacon = model.Settings.Beacon with { Text = "changed" },
                Sessions = model.Settings.Sessions with { WelcomeText = "Hello" },
            });
            Ui.Settle();
            OnTheAir(model).Should().Be(1, "a beacon or welcome text change is taken as the station runs");

            await model.ApplySettingsAsync(model.Settings with { MyCall = "M0LTE-5" });
            Ui.Settle();
            OnTheAir(model).Should().Be(2, "the station is opened with its callsign");
            model.Status.Should().Be(StationStatus.Live);
        }
        finally
        {
            await model.DisposeAsync();
        }
    });

    [Fact]
    public Task A_start_asked_for_while_one_is_under_way_happens_after_it_rather_than_being_lost() => ui.Run(async () =>
    {
        var stored = new AppSettings { MyCall = "M0LTE", Interface = new InterfaceSettings { CaptureEndpointId = "in", RenderEndpointId = "out" } };
        var hardware = new SlowHardware();
        var model = new MainViewModel(Store(stored), new AvaloniaUiThread(), hardware);

        try
        {
            Task first = model.StartAsync();
            hardware.Opens.Should().Be(1, "the first start is waiting for the interface");

            await model.StartAsync();
            hardware.Opens.Should().Be(1, "the second waits for the first");

            hardware.Gate.SetResult();
            await first;
            hardware.Opens.Should().Be(2, "the first start read the settings before the second was asked for");
        }
        finally
        {
            await model.DisposeAsync();
        }
    });

    [Fact]
    public Task The_tone_test_says_how_long_it_sends_for() => ui.Run(() =>
    {
        var pane = new LevelHelperPane();
        var window = new Window { Content = pane };
        window.Show();
        Ui.Settle();

        try
        {
            window.GetVisualDescendants().OfType<TextBox>()
                .Should().Contain(t => Avalonia.Automation.AutomationProperties.GetName(t) == "Tone seconds");
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    private static bool Visible(Window window, string automationId) =>
        window.GetVisualDescendants().OfType<Control>()
            .Single(c => Avalonia.Automation.AutomationProperties.GetAutomationId(c) == automationId)
            .IsEffectivelyVisible;

    private static string? SaveLine(Window window) =>
        window.GetVisualDescendants().OfType<TextBlock>()
            .Single(t => Avalonia.Automation.AutomationProperties.GetAutomationId(t) == "SaveEffect").Text;

    private static int OnTheAir(MainViewModel model) =>
        model.Sessions.Console.Lines.Count(l => l.Text.StartsWith("*** station on the air", StringComparison.Ordinal));

    private static bool SerialRowVisible(Window window) =>
        window.GetVisualDescendants().OfType<ComboBox>()
            .Single(c => Avalonia.Automation.AutomationProperties.GetName(c) == "Serial port")
            .IsEffectivelyVisible;

    // An interface that takes as long to open as the test says, and then is not there.
    private sealed class SlowHardware : IStationHardware
    {
        public event Action? DevicesChanged { add { } remove { } }

        public TaskCompletionSource Gate { get; } = new();

        public int Opens { get; private set; }

        public Task<DiscoveryResult> DiscoverAsync(InterfaceSettings current, CancellationToken cancellationToken = default) =>
            Task.FromResult(new DiscoveryResult([], null, string.Empty, []));

        public InterfaceSettings Suggest(InterfaceOption option, InterfaceSettings previous) => previous;

        public async Task<OpenedInterface?> OpenAsync(
            InterfaceSettings settings, Action<string> note, Action<Exception> faulted, CancellationToken cancellationToken = default)
        {
            Opens++;
            await Gate.Task;
            return null;
        }

        public IAudioOutput OpenMonitorOutput(int sampleRate) => throw new NotSupportedException();
    }

    private sealed class MonitorHardware(IAudioOutput output) : IStationHardware
    {
        public event Action? DevicesChanged { add { } remove { } }

        public Task<DiscoveryResult> DiscoverAsync(InterfaceSettings current, CancellationToken cancellationToken = default) =>
            Task.FromResult(new DiscoveryResult([], null, string.Empty, []));

        public InterfaceSettings Suggest(InterfaceOption option, InterfaceSettings previous) => previous;

        public Task<OpenedInterface?> OpenAsync(
            InterfaceSettings settings, Action<string> note, Action<Exception> faulted, CancellationToken cancellationToken = default) =>
            Task.FromResult<OpenedInterface?>(null);

        public IAudioOutput OpenMonitorOutput(int sampleRate) => output;
    }

    private sealed class BlockingOutput(int sampleRate) : IAudioOutput, IDisposable
    {
        private int _disposed;

        public int SampleRate { get; } = sampleRate;

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ManualResetEventSlim Release { get; } = new(false);

        public int DisposedCount => Volatile.Read(ref _disposed);

        public void Write(ReadOnlySpan<float> samples)
        {
            Entered.TrySetResult();
            Release.Wait();
        }

        public void Drain()
        {
        }

        public void Dispose() => Interlocked.Increment(ref _disposed);
    }

    private sealed class CapturingOutput(int sampleRate) : IAudioOutput, IDisposable
    {
        private long _samples;
        private volatile bool _disposed;

        public int SampleRate { get; } = sampleRate;

        public long Samples => Interlocked.Read(ref _samples);

        public bool Disposed => _disposed;

        public void Write(ReadOnlySpan<float> samples) => Interlocked.Add(ref _samples, samples.Length);

        public void Drain()
        {
        }

        public void Dispose() => _disposed = true;
    }

    private SettingsStore Store(AppSettings settings)
    {
        var store = new SettingsStore(Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".json"));
        store.Save(settings);
        return store;
    }
}
