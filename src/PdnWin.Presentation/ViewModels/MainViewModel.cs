using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Packet.Core;
using Packet.SoundModem.Modems;
using PdnWin.Core.Beacons;
using PdnWin.Core.Monitoring;
using PdnWin.Core.Sessions;
using PdnWin.Core.Settings;
using PdnWin.Core.Stations;
using PdnWin.Core.Stations.Simulation;
using PdnWin.Core.Stations.SoundModem;
using PdnWin.Core.Updates;
using PdnWin.Hosting;
using PdnWin.Presentation;

namespace PdnWin.ViewModels;

/// <summary>Where the station is.</summary>
public enum StationStatus
{
    /// <summary>Not configured, or stopped.</summary>
    Offline,

    /// <summary>Opening the interface.</summary>
    Starting,

    /// <summary>Receiving and ready to transmit.</summary>
    Live,

    /// <summary>Something is wrong; <see cref="MainViewModel.StatusText"/> says what.</summary>
    Fault,
}

/// <summary>A mode in the picker.</summary>
/// <param name="Mode">The soundmodem mode name.</param>
/// <param name="Description">What it is.</param>
public sealed record ModeChoice(string Mode, string Description)
{
    /// <inheritdoc />
    public override string ToString() => Mode;
}

/// <summary>
/// The window's state and the station's lifecycle: opens the interface, runs the soundmodem and
/// the session layer, and fans their events out to the panes.
/// </summary>
public sealed partial class MainViewModel : ObservableObject, IAsyncDisposable
{
    private readonly IUiThread _ui;
    private readonly IStationHardware? _hardware;
    private readonly SettingsStore _store;
    private readonly IDisposable _fast;
    private readonly IDisposable _slow;
    private readonly IDisposable _retry;
    private readonly BeaconScheduler _beacon;
    private ISoundCard? _card;
    private SimulatedChannel? _simulation;
    private SoundModemStation? _station;
    private SessionManager? _sessions;
    private ILevelControl? _rxLevel;
    private ILevelControl? _txLevel;
    private bool _retryArmed;
    private string? _lastFault;
    private DateTime _clipUntil;
    private bool _applyingLevels;
    private bool _starting;
    private bool _startAgain;
    private volatile bool _transmittingNow;
    private int _generation;
    private string? _requestedMode;
    private bool _modeSwitching;
    private static readonly TimeSpan RxMonitorCloseGrace = TimeSpan.FromSeconds(5);
    private RxAudioMonitor? _rxMonitor;
    private RxAudioMonitor? _closingRxMonitor;
    private DateTime _closingRxMonitorSince;
    private SoundModemStation? _rxMonitorStation;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLive))]
    private StationStatus _status = StationStatus.Offline;

    [ObservableProperty]
    private string _statusText = "Not started";

    [ObservableProperty]
    private string _interfaceName = "No interface";

    [ObservableProperty]
    private string _myCall = string.Empty;

    [ObservableProperty]
    private ModeChoice? _selectedMode;

    [ObservableProperty]
    private Passband? _passband;

    [ObservableProperty]
    private double _modeCentreHz = 1700;

    [ObservableProperty]
    private double _spanHz = 3000;

    private static readonly Dictionary<(string Mode, double? CentreHz), (double LowHz, double HighHz)?> MeasuredBands = [];

    [ObservableProperty]
    private bool _levelsAvailable;

    [ObservableProperty]
    private double _rxLevelDb;

    [ObservableProperty]
    private double _rxMinDb = -60;

    [ObservableProperty]
    private double _rxMaxDb;

    [ObservableProperty]
    private double _txLevelDb;

    [ObservableProperty]
    private double _txMinDb = -60;

    [ObservableProperty]
    private double _txMaxDb;

    [ObservableProperty]
    private double _peakDb = -120;

    [ObservableProperty]
    private double _rmsDb = -120;

    [ObservableProperty]
    private string _levelText = "no reading";

    [ObservableProperty]
    private bool _clipping;

    [ObservableProperty]
    private bool _transmitting;

    [ObservableProperty]
    private bool _channelBusy;

    [ObservableProperty]
    private TxTestPreset _selectedPreset = TxTestPreset.All[1];

    [ObservableProperty]
    private double _txTestSeconds = 5;

    [ObservableProperty]
    private bool _txTestRunning;

    [ObservableProperty]
    private int _framesHeard;

    [ObservableProperty]
    private int _framesSent;

    [ObservableProperty]
    private string _lastNotice = string.Empty;

    [ObservableProperty]
    private string _carrierSourceLabel = "NONE";

    [ObservableProperty]
    private string _carrierSenseDetail = "Carrier sense: none";

    [ObservableProperty]
    private string _signalText = string.Empty;

    [ObservableProperty]
    private bool _rxMonitorOn;

    [ObservableProperty]
    private double _rxMonitorDb;

    private string? _lastCarrierState;

    [ObservableProperty]
    private string? _hygieneWarning;

    /// <summary>A newer release than this one, once the update check has found it; null until then.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UpdateAdvice))]
    private AvailableUpdate? _update;

    /// <summary>Creates the view model; <see cref="StartAsync"/> puts the station on.</summary>
    /// <param name="store">Where settings live.</param>
    /// <param name="ui">The front-end's UI thread.</param>
    /// <param name="hardware">The platform's radio interfaces, or null where there is no support
    /// yet (only the simulator then runs).</param>
    public MainViewModel(SettingsStore store, IUiThread ui, IStationHardware? hardware)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(ui);
        _store = store;
        _ui = ui;
        _hardware = hardware;
        Settings = store.Load();
        MyCall = Settings.MyCall;
        _rxMonitorDb = Settings.Ui.RxMonitorDb;
        Modes = FmModes.All.Select(m => new ModeChoice(m.Mode, m.Description)).ToList();
        _selectedMode = Modes.FirstOrDefault(m => m.Mode == Settings.Modem.Mode) ?? Modes[0];
        if (!string.Equals(_selectedMode.Mode, Settings.Modem.Mode, StringComparison.Ordinal))
        {
            // A mode an older version saved that the pinned library no longer offers: start on
            // what the picker shows rather than fail when the station opens.
            Save(Settings with { Modem = Settings.Modem with { Mode = _selectedMode.Mode } });
        }

        UpdatePassband(_selectedMode.Mode);

        Sessions = new SessionsViewModel(() => _sessions, RememberCall);
        foreach (string call in Settings.Sessions.RecentCalls)
        {
            Sessions.RecentCalls.Add(call);
        }

        _beacon = new BeaconScheduler(SendBeaconAsync);
        _beacon.SendFailed += ex => OnUi(() => Sessions.Console.Note("beacon not sent: " + ex.Message));

        _fast = ui.StartTimer(TimeSpan.FromMilliseconds(100), FastTick);
        _slow = ui.StartTimer(TimeSpan.FromSeconds(5), Heard.Tick);

        // A station waiting for its interface retries the moment a device arrives, and on a slow
        // timer as well in case a notification is missed (or a fix is not a device at all, such
        // as a udev rule taking effect).
        _retry = ui.StartTimer(TimeSpan.FromSeconds(10), () => _ = RetryAsync());
        if (hardware is not null)
        {
            hardware.DevicesChanged += OnDevicesChanged;
        }
    }

    /// <summary>What the app is called here: pdn-win, or pdn-lin on Linux.</summary>
    public string ProductName => Core.AppIdentity.Name;

    /// <summary>The wordmark's second half: "-win" or "-lin".</summary>
    public string ProductSuffix => Core.AppIdentity.Suffix;

    /// <summary>The hardware this front-end runs on; null where there is none.</summary>
    public IStationHardware? Hardware => _hardware;

    /// <summary>A settings dialog's model over the stored settings, which rescans for interfaces
    /// as they come and go. The dialog disposes it.</summary>
    public SettingsViewModel CreateSettings() => new(Settings, _hardware, _ui) { StationRunning = Running };

    /// <summary>What is stored.</summary>
    public AppSettings Settings { get; private set; }

    /// <summary>Run against the built-in simulated channel rather than a radio (--simulate).</summary>
    public bool Simulate { get; init; }

    /// <summary>
    /// With the simulator, a scripted session typed into the input line one entry at a time
    /// (--demo), so two front-ends can be compared doing the same thing. Null for none.
    /// </summary>
    public IReadOnlyList<string>? DemoScript { get; init; }

    /// <summary>The script --demo runs: connect to the simulated node, talk, leave.</summary>
    public static IReadOnlyList<string> DefaultDemo { get; } =
        ["C GB7SIM", $"hello from {Core.AppIdentity.Name}", "73 and thanks for the echo", "BYE"];

    /// <summary>The app's version, as the release pipeline stamped it ("0.0.0-dev" from a plain build).</summary>
    public string Version { get; } =
        (System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(typeof(MainViewModel).Assembly)
            ?.InformationalVersion ?? "dev").Split('+')[0];

    /// <summary>How to get <see cref="Update"/> here, beside the apt command when there is one.</summary>
    public string UpdateAdvice => Update switch
    {
        null => string.Empty,
        { AptCommand: not null } => "You installed it from the packet-net apt repository, so this upgrades it:",
        _ when OperatingSystem.IsWindows() => "Download the installer (.msi) or the portable .exe from the release page. The installer upgrades this one in place.",
        _ => "Download the .deb or the tarball from the release page, or install from the packet-net apt repository and it updates with the rest of the system.",
    };

    /// <summary>Takes what the update check found (from any thread): shown in the title bar, and
    /// said once in the console.</summary>
    public void UpdateFound(AvailableUpdate update)
    {
        ArgumentNullException.ThrowIfNull(update);
        OnUi(() =>
        {
            if (Update?.Available != update.Available)
            {
                Sessions.Console.Note($"{ProductName} {update.Available} is available (you have {update.Installed}); see the title bar");
            }

            Update = update;
        });
    }

    /// <summary>Whether the station is up.</summary>
    public bool IsLive => Status == StationStatus.Live;

    /// <summary>The modes on offer.</summary>
    public IReadOnlyList<ModeChoice> Modes { get; }

    /// <summary>The transmit test presets.</summary>
    public IReadOnlyList<TxTestPreset> TxTestPresets => TxTestPreset.All;

    /// <summary>Spectrum and waterfall lines.</summary>
    public BandFeed Band { get; } = new();

    /// <summary>The monitor pane.</summary>
    public MonitorViewModel Monitor { get; } = new();

    /// <summary>The heard list.</summary>
    public HeardViewModel Heard { get; } = new();

    /// <summary>The sessions pane and input line.</summary>
    public SessionsViewModel Sessions { get; }

    /// <summary>The level helper.</summary>
    public LevelHelperViewModel Levels { get; } = new();

    /// <summary>Raised when the operator asks for settings; the view opens the dialog.</summary>
    public event Action? SettingsRequested;

    /// <summary>Raised when the operator asks for the level helper; the view shows the pane.</summary>
    public event Action? LevelHelperRequested;

    /// <summary>Puts the station on the air with the stored settings, taking it off first if it
    /// is on. Asked while a start is under way, it starts again once that one is done: that one
    /// read the settings before whatever made this call changed them.</summary>
    public async Task StartAsync()
    {
        if (_starting)
        {
            _startAgain = true;
            return;
        }

        _starting = true;
        try
        {
            do
            {
                _startAgain = false;
                await StartOnceAsync();
            }
            while (_startAgain);
        }
        finally
        {
            _starting = false;
        }
    }

    private async Task StartOnceAsync()
    {
        await StopAsync();
        int generation = ++_generation;
        try
        {
            _retryArmed = false;
            if (Simulate)
            {
                await StartSimulatedAsync(generation);
                return;
            }

            if (!Settings.IsComplete)
            {
                Status = StationStatus.Offline;
                StatusText = Settings.MyCall.Length == 0 ? "Set your callsign in Settings" : "Choose an interface in Settings";
                return;
            }

            if (_hardware is null)
            {
                Fault("radio interfaces are not supported on this platform yet; run with --simulate", retry: false);
                return;
            }

            Status = StationStatus.Starting;
            StatusText = "Opening the interface...";
            InterfaceName = Settings.Interface.Name ?? "Interface";

            OpenedInterface? opened = await _hardware.OpenAsync(
                Settings.Interface,
                note => OnUi(() => Sessions.Console.Note(note)),
                ex => OnUi(() =>
                {
                    if (generation == _generation)
                    {
                        Fault($"{InterfaceName} stopped: {ex.Message}", retry: true);
                        _ = StopAsync();
                    }
                }));
            if (opened is null)
            {
                Fault($"{Settings.Interface.Name ?? "The interface"} is not plugged in; waiting for it", retry: true);
                return;
            }

            if (opened.Interface != Settings.Interface)
            {
                Save(Settings with { Interface = opened.Interface });
            }

            HygieneWarning = opened.Warnings.Count == 0 ? null : string.Join(" ", opened.Warnings);
            foreach (string warning in opened.Warnings)
            {
                Sessions.Console.Note("check: " + warning);
            }

            _card = opened.Card;
            OpenLevels(opened.Receive, opened.Transmit);
            await RunStationAsync(opened.Card, generation);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or System.ComponentModel.Win32Exception
                                       or System.Runtime.InteropServices.COMException or UnauthorizedAccessException
                                       or ArgumentException)
        {
            await StopAsync();
            Fault(ex.Message, retry: false);
        }
    }

    private async Task StartSimulatedAsync(int generation)
    {
        Status = StationStatus.Starting;
        InterfaceName = "Simulator";
        if (Settings.MyCall.Length == 0)
        {
            MyCall = "N0CALL";
            Settings = Settings with { MyCall = MyCall };
        }

        _simulation = await SimulatedChannel.StartAsync(Settings.Modem.Mode);
        Sessions.Console.Note($"simulator: a channel with {SimulatedChannel.NodeCall} on it; try C {SimulatedChannel.NodeCall}");
        await RunStationAsync(_simulation.Card, generation, simulated: true);
        if (DemoScript is { Count: > 0 } script)
        {
            _ = RunDemoAsync(script, generation);
        }
    }

    private async Task RunDemoAsync(IReadOnlyList<string> script, int generation)
    {
        foreach (string line in script)
        {
            // Long enough for each exchange to finish on a 1200 baud channel before the next.
            await Task.Delay(TimeSpan.FromSeconds(9));
            if (generation != _generation)
            {
                return;
            }

            OnUi(() =>
            {
                Sessions.Input = line;
                Sessions.SendCommand.Execute(null);
            });
        }
    }

    private async Task RunStationAsync(ISoundCard card, int generation, bool simulated = false)
    {
        var station = new SoundModemStation(card, new SoundModemStationOptions
        {
            Mode = Settings.Modem.Mode,
            CentreFrequencyHz = Settings.Modem.CentreFrequencyHz,
            Callsign = Settings.MyCall,
            OccupiedBandwidthKhz = Settings.Modem.OfdmFmBandwidthKhz <= 0 ? null : Settings.Modem.OfdmFmBandwidthKhz,
            StateDirectory = Path.GetDirectoryName(_store.FilePath) ?? Core.AppIdentity.DataDirectory,
            // The simulator never opens the real radio control port the operator configured.
            CarrierSense = simulated ? new CarrierSenseSettings() : Settings.CarrierSense,
            ChannelAccess = Settings.Modem.ChannelAccess,
            Modes = FmModes.Names,
        });
        _station = station;
        _requestedMode = station.Mode;
        _modeSwitching = false;
        Band.Clear();
        station.FrameHeard += frame => OnFrame(frame, generation);
        station.TransmittingChanged += keyed => OnUi(() =>
        {
            if (generation == _generation)
            {
                Transmitting = keyed;
            }
        });
        station.TransmittingChanged += keyed => Volatile.Read(ref _rxMonitor)?.SetMuted(keyed);
        station.Notice += notice => OnUi(() =>
        {
            if (generation == _generation)
            {
                Note(notice);
            }
        });
        try
        {
            await station.WhenNoticesDeliveredAsync().WaitAsync(TimeSpan.FromSeconds(1));
            var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _ui.Post(() => drained.TrySetResult());
            await drained.Task.WaitAsync(TimeSpan.FromSeconds(1));
        }
        catch (TimeoutException)
        {
        }

        UpdateCarrierSense(announce: true);
        if (string.Equals(Settings.Modem.Mode, FmModes.OfdmFm, StringComparison.Ordinal))
        {
            Note(new StationNotice(NoticeLevel.Info, SoundModemStation.OfdmFmGuidance));
        }

        station.SpectrumLine += line => Band.Push(line, _transmittingNow);
        station.InputLevel += reading => OnUi(() => OnLevel(reading));
        station.TransmittingChanged += keyed => _transmittingNow = keyed;

        var sessions = new SessionManager(station.Transport, new SessionOptions
        {
            MyCall = Callsign.Parse(Settings.MyCall),
            AcceptIncoming = Settings.Sessions.AcceptIncoming,
            WelcomeText = Welcome(),
            Paclen = Settings.Sessions.Paclen,
        });
        sessions.SessionOpened += session => OnUi(() => Sessions.Attach(session, OnUi));
        await sessions.StartAsync();
        _sessions = sessions;
        ConfigureBeacon();

        Sessions.Online = true;
        _lastFault = null;
        Status = StationStatus.Live;
        StatusText = $"{InterfaceName} - {station.Mode} - {Settings.MyCall}";
        Sessions.Console.Note($"station on the air as {Settings.MyCall}, {station.Mode} on {InterfaceName}");
    }

    /// <summary>Takes the station off the air and releases the interface.</summary>
    public async Task StopAsync()
    {
        _generation++;
        _beacon.Configure(new BeaconSettings(false, TimeSpan.FromHours(1), Callsign.Parse("BEACON"), [], string.Empty));
        StopRxMonitor(note: false);
        _closingRxMonitor = null;
        Sessions.Online = false;
        SessionManager? sessions = _sessions;
        SoundModemStation? station = _station;
        ISoundCard? card = _card;
        _sessions = null;
        _station = null;
        _card = null;
        _requestedMode = null;
        _modeSwitching = false;
        if (sessions is not null)
        {
            await sessions.DisposeAsync();
        }

        if (station is not null)
        {
            // The station disposes its card.
            await station.DisposeAsync();
        }
        else
        {
            card?.Dispose();
        }

        if (_simulation is { } simulation)
        {
            _simulation = null;
            await simulation.DisposeAsync();
        }

        _rxLevel?.Dispose();
        _txLevel?.Dispose();
        _rxLevel = null;
        _txLevel = null;
        LevelsAvailable = false;
        Transmitting = false;
        ChannelBusy = false;
        CarrierSourceLabel = "NONE";
        SignalText = string.Empty;
        CarrierSenseDetail = "Carrier sense: none";
        _lastCarrierState = null;
        if (Status != StationStatus.Fault)
        {
            Status = StationStatus.Offline;
        }
    }

    /// <summary>
    /// Stores new settings and puts them into effect. A running station takes them as it runs,
    /// keeping its sessions, unless they change what it was opened with (see
    /// <see cref="AppSettings.NeedsRestartFor"/>); then it is restarted, and a station that is not
    /// running is started.
    /// </summary>
    public async Task ApplySettingsAsync(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        AppSettings before = Settings;
        bool running = Running;
        Save(settings);
        UpdatePassband(settings.Modem.Mode);
        MyCall = settings.MyCall;
        if (running && !before.NeedsRestartFor(settings) && _station is { } station && _sessions is { } sessions)
        {
            await station.SetOccupiedBandwidthAsync(
                settings.Modem.OfdmFmBandwidthKhz <= 0 ? null : settings.Modem.OfdmFmBandwidthKhz);
            SelectMode(settings.Modem.Mode);
            station.SetChannelAccess(settings.Modem.ChannelAccess);
            sessions.AcceptIncoming = settings.Sessions.AcceptIncoming;
            sessions.WelcomeText = Welcome();
            sessions.Paclen = settings.Sessions.Paclen;
            ConfigureBeacon();
            return;
        }

        Levels.Reset();
        await StartAsync();

        // After the start, which used the stored mode, so the old station is not switched on its way out.
        SelectMode(settings.Modem.Mode);
    }

    /// <summary>Remembers the dock layout and window placement.</summary>
    public void SaveUi(UiSettings ui) => Save(Settings with { Ui = ui });

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        _fast.Dispose();
        _slow.Dispose();
        _retry.Dispose();
        if (_hardware is not null)
        {
            _hardware.DevicesChanged -= OnDevicesChanged;
        }

        _beacon.Dispose();
        await StopAsync();
    }

    partial void OnSelectedModeChanged(ModeChoice? value)
    {
        if (value is null)
        {
            return;
        }

        UpdatePassband(value.Mode);
        if (Settings.Modem.Mode != value.Mode)
        {
            Save(Settings with { Modem = Settings.Modem with { Mode = value.Mode } });
        }

        if (_station is { } station)
        {
            string wanted = _requestedMode ?? station.Mode;
            if (!string.Equals(wanted, value.Mode, StringComparison.Ordinal))
            {
                _requestedMode = value.Mode;
                if (!_modeSwitching)
                {
                    _modeSwitching = true;
                    _ = ApplyModeSwitchesAsync(station);
                }
            }
        }
    }

    partial void OnRxLevelDbChanged(double value)
    {
        if (_applyingLevels || _rxLevel is null)
        {
            return;
        }

        _rxLevel.LevelDb = value;
        Save(Settings with { Interface = Settings.Interface with { CaptureLevelDb = Math.Round(value, 1) } });
    }

    partial void OnTxLevelDbChanged(double value)
    {
        if (_applyingLevels || _txLevel is null)
        {
            return;
        }

        _txLevel.LevelDb = value;
        Save(Settings with { Interface = Settings.Interface with { RenderLevelDb = Math.Round(value, 1) } });
    }

    partial void OnRxMonitorDbChanged(double value)
    {
        double clamped = Math.Clamp(value, -40, 0);
        if (clamped != value)
        {
            RxMonitorDb = clamped;
            return;
        }

        Volatile.Read(ref _rxMonitor)?.VolumeDb = clamped;
        if (Settings.Ui.RxMonitorDb != clamped)
        {
            Save(Settings with { Ui = Settings.Ui with { RxMonitorDb = clamped } });
        }
    }

    [RelayCommand]
    private void OpenSettings() => SettingsRequested?.Invoke();

    [RelayCommand]
    private void ShowLevelHelper() => LevelHelperRequested?.Invoke();

    [RelayCommand]
    private void ToggleRxMonitor()
    {
        if (_rxMonitor is not null)
        {
            StopRxMonitor(note: true);
            return;
        }

        if (_station is not { } station || !IsLive)
        {
            Sessions.Console.Note("RX monitor: start the station first");
            return;
        }

        if (_hardware is null)
        {
            Sessions.Console.Note("RX monitor: audio playback is not available on this platform");
            return;
        }

        if (station is not IReceiveAudioFeature audio)
        {
            Sessions.Console.Note("RX monitor: this station does not offer receive audio");
            return;
        }

        if (_closingRxMonitor is { } closing)
        {
            if (closing.Closed.IsCompleted)
            {
                _closingRxMonitor = null;
            }
            else if (DateTime.UtcNow - _closingRxMonitorSince < RxMonitorCloseGrace)
            {
                Sessions.Console.Note("RX monitor: the previous output is still closing");
                return;
            }
            else
            {
                _closingRxMonitor = null;
                Sessions.Console.Note("RX monitor: the previous output did not close; opening a new one");
            }
        }

        try
        {
            var output = _hardware.OpenMonitorOutput(audio.ReceiveAudioRate);
            RxAudioMonitor monitor;
            try
            {
                monitor = new RxAudioMonitor(output, audio.ReceiveAudioRate, ex => OnUi(() => OnRxMonitorFault(ex)))
                {
                    VolumeDb = RxMonitorDb,
                };
            }
            catch
            {
                try
                {
                    (output as IDisposable)?.Dispose();
                }
                catch (Exception)
                {
                }

                throw;
            }

            monitor.SetMuted(Transmitting);
            _rxMonitor = monitor;
            _rxMonitorStation = station;
            audio.ReceiveAudio += OnStationReceiveAudio;
            RxMonitorOn = true;
            Sessions.Console.Note("RX monitor: listening on the default output");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Sessions.Console.Note("RX monitor: " + ex.Message);
        }
    }

    private void OnStationReceiveAudio(ReadOnlyMemory<float> samples) =>
        Volatile.Read(ref _rxMonitor)?.Write(samples.Span);

    private void OnRxMonitorFault(Exception ex)
    {
        StopRxMonitor(note: false);
        Sessions.Console.Note("RX monitor stopped: " + ex.Message);
    }

    private void StopRxMonitor(bool note)
    {
        RxAudioMonitor? monitor = _rxMonitor;
        _rxMonitor = null;
        if (_rxMonitorStation is { } station)
        {
            _rxMonitorStation = null;
            if (station is IReceiveAudioFeature audio)
            {
                audio.ReceiveAudio -= OnStationReceiveAudio;
            }
        }

        RxMonitorOn = false;
        monitor?.Dispose();
        if (monitor is not null && !monitor.Closed.IsCompleted)
        {
            _closingRxMonitor = monitor;
            _closingRxMonitorSince = DateTime.UtcNow;
        }

        if (note)
        {
            Sessions.Console.Note("RX monitor: off");
        }
    }

    [RelayCommand]
    private Task Restart() => StartAsync();

    [RelayCommand]
    private async Task ToggleTxTestAsync()
    {
        if (_station is not { } station)
        {
            return;
        }

        if (station.TxTestRunning)
        {
            station.StopTxTest();
            return;
        }

        TxTestRunning = true;
        try
        {
            await station.RunTxTestAsync(new TxTestRequest(false, SelectedPreset.ToneHz, TxTestSeconds));
        }
        catch (InvalidOperationException ex)
        {
            Sessions.Console.Note(ex.Message);
        }
        finally
        {
            TxTestRunning = false;
        }
    }

    [RelayCommand]
    private async Task SendBeaconNowAsync()
    {
        if (_sessions is null)
        {
            Sessions.Console.Note("the station is not running");
            return;
        }

        await SendBeaconAsync(BeaconFromSettings());
        Sessions.Console.Note("beacon sent");
    }

    private async Task ApplyModeSwitchesAsync(SoundModemStation station)
    {
        try
        {
            while (ReferenceEquals(_station, station))
            {
                string? target = _requestedMode;
                if (target is null || string.Equals(station.Mode, target, StringComparison.Ordinal))
                {
                    break;
                }

                if (!await SetModeAsync(station, target))
                {
                    _requestedMode = station.Mode;
                    break;
                }

                if (_simulation is { } simulation)
                {
                    try
                    {
                        await simulation.SetModeAsync(target);
                    }
                    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
                    {
                        Sessions.Console.Note("simulator mode not changed: " + ex.Message);
                    }
                }
            }
        }
        finally
        {
            _modeSwitching = false;
            if (ReferenceEquals(_station, station)
                && _requestedMode is { } latest
                && !string.Equals(station.Mode, latest, StringComparison.Ordinal))
            {
                _modeSwitching = true;
                _ = ApplyModeSwitchesAsync(station);
            }
        }
    }

    private async Task<bool> SetModeAsync(SoundModemStation station, string mode)
    {
        try
        {
            await station.SetModeAsync(mode);
            if (ReferenceEquals(_station, station))
            {
                StatusText = $"{InterfaceName} - {station.Mode} - {Settings.MyCall}";
            }

            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            if (ex is not ObjectDisposedException)
            {
                Sessions.Console.Note("mode not changed: " + ex.Message);
            }

            return false;
        }
    }

    private void UpdatePassband(string mode)
    {
        double low;
        double high;
        double centre;
        var marks = new List<double>();
        double? requestedCentre = ModemCatalog.AcceptsCentreFrequency(mode) ? Settings.Modem.CentreFrequencyHz : null;
        if (string.Equals(mode, FmModes.OfdmFm, StringComparison.Ordinal))
        {
            // The station holds its bursts under the cap; with no cap show a nominal 16 kHz view.
            double bandwidthKhz = Settings.Modem.OfdmFmBandwidthKhz > 0
                ? Math.Max(Settings.Modem.OfdmFmBandwidthKhz, M0LTE.OfdmFm.Station.MinimumOccupiedBandwidthKhz)
                : 16;
            low = 0;
            high = bandwidthKhz * 1000;
            centre = (low + high) / 2;
        }
        else if (MeasureBand(mode, requestedCentre) is { } band)
        {
            low = band.LowHz;
            high = band.HighHz;
            centre = (low + high) / 2;
            if (mode.StartsWith("afsk1200", StringComparison.Ordinal))
            {
                double toneCentre = requestedCentre ?? ModemCatalog.DefaultCentreFrequencyFor(mode) ?? 1700;
                marks.Add(toneCentre - 500);
                marks.Add(toneCentre + 500);
            }
        }
        else
        {
            centre = requestedCentre ?? ModemCatalog.DefaultCentreFrequencyFor(mode) ?? 1700;
            if (mode.StartsWith("afsk1200", StringComparison.Ordinal))
            {
                low = centre - 800;
                high = centre + 800;
                marks.Add(centre - 500);
                marks.Add(centre + 500);
            }
            else
            {
                low = centre - 1300;
                high = centre + 1300;
            }
        }

        ModeCentreHz = centre;
        Passband = new Passband(low, high, $"0 {mode}", marks);
        SpanHz = Math.Max(Settings.Ui.SpanHz, Math.Ceiling(high / 500.0) * 500);
    }

    private static (double LowHz, double HighHz)? MeasureBand(string mode, double? centreHz)
    {
        (string Mode, double? CentreHz) key = (mode, centreHz);
        lock (MeasuredBands)
        {
            if (MeasuredBands.TryGetValue(key, out (double LowHz, double HighHz)? known))
            {
                return known;
            }
        }

        (double LowHz, double HighHz)? measured = null;
        try
        {
            int rate = ModemCatalog.DspRateFor(mode);
            IModem modem = ModemCatalog.Create(mode, rate, _ => { }, new ModemOptions(CentreFrequencyHz: centreHz));
            if (ModemBandProbe.TryMeasure(modem, rate, out double low, out double high) && high > low)
            {
                measured = (low, high);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException)
        {
            // Fall back to the mode's nominal centre and passband below.
        }

        lock (MeasuredBands)
        {
            MeasuredBands[key] = measured;
        }

        return measured;
    }

    private void OpenLevels(ILevelControl? receive, ILevelControl? transmit)
    {
        if (receive is null || transmit is null)
        {
            receive?.Dispose();
            transmit?.Dispose();
            LevelsAvailable = false;
            return;
        }

        _applyingLevels = true;
        try
        {
            _rxLevel = receive;
            _txLevel = transmit;
            RxMinDb = Math.Max(receive.MinDb, -60);
            RxMaxDb = receive.CeilingDb;
            TxMinDb = Math.Max(transmit.MinDb, -60);
            TxMaxDb = transmit.CeilingDb;
            ReadLevels();
            receive.Changed += () => OnUi(ReadLevels);
            transmit.Changed += () => OnUi(ReadLevels);
            LevelsAvailable = true;
        }
        finally
        {
            _applyingLevels = false;
        }
    }

    private void ReadLevels()
    {
        if (_rxLevel is null || _txLevel is null)
        {
            return;
        }

        _applyingLevels = true;
        try
        {
            // Something else on the machine may have pushed a level above the ceiling; put it
            // back, since nothing above 0 dB is ever right for a radio interface.
            if (_rxLevel.LevelDb > _rxLevel.CeilingDb + 0.01)
            {
                _rxLevel.LevelDb = _rxLevel.CeilingDb;
            }

            if (_txLevel.LevelDb > _txLevel.CeilingDb + 0.01)
            {
                _txLevel.LevelDb = _txLevel.CeilingDb;
            }

            RxLevelDb = Math.Round(_rxLevel.LevelDb, 1);
            TxLevelDb = Math.Round(_txLevel.LevelDb, 1);
        }
        finally
        {
            _applyingLevels = false;
        }
    }

    private void OnFrame(HeardFrame frame, int generation)
    {
        MonitorEntry entry = MonitorFormatter.Format(frame);
        if (entry.Direction == FrameDirection.Received && entry.Source is { } source)
        {
            string snr = frame.Quality?.SnrDb is { } s ? string.Create(CultureInfo.InvariantCulture, $" {s:0.0} dB") : string.Empty;
            double hz = ModeCentreHz + (frame.Quality?.FrequencyOffsetHz ?? 0);
            Band.Tag(hz, MonitorFormatter.Callsign(source) + snr, transmitted: false);
        }
        else if (entry.Direction == FrameDirection.Transmitted && entry.Source is { } me)
        {
            Band.Tag(ModeCentreHz, MonitorFormatter.Callsign(me) + " tx", transmitted: true);
        }

        OnUi(() =>
        {
            if (generation != _generation)
            {
                return;
            }

            Monitor.Add(entry);
            Heard.Add(entry);
            if (entry.Direction == FrameDirection.Received)
            {
                FramesHeard++;
            }
            else
            {
                FramesSent++;
            }
        });
    }

    private void OnLevel(LevelReading reading)
    {
        PeakDb = reading.PeakDbFs;
        RmsDb = reading.RmsDbFs;
        LevelText = reading.PeakDbFs <= -119 ? "no signal" : string.Create(CultureInfo.InvariantCulture, $"{reading.PeakDbFs:0.0} dBFS");
        if (reading.Clipped)
        {
            // Latched: a clip is one reading in five a second and would blink past unseen.
            _clipUntil = DateTime.UtcNow.AddSeconds(3);
            Clipping = true;
        }

        Levels.Add(reading);
    }

    private void FastTick()
    {
        ChannelBusy = _station is { } station && station.ChannelBusy && !Transmitting;
        UpdateCarrierSense(announce: false);
        if (Clipping && DateTime.UtcNow > _clipUntil)
        {
            Clipping = false;
        }

        TxTestRunning = _station?.TxTestRunning ?? false;
    }

    private async Task RetryAsync()
    {
        if (_retryArmed && Status == StationStatus.Fault && !_starting)
        {
            await StartAsync();
        }
    }

    private void OnDevicesChanged() => OnUi(() => _ = RetryAsync());

    private void Fault(string text, bool retry)
    {
        // Once in the console per fault, not once per retry: a station waiting for its interface
        // would otherwise say so every few seconds for as long as it waits.
        if (text != _lastFault)
        {
            Sessions.Console.Note(text);
            _lastFault = text;
        }

        Status = StationStatus.Fault;
        StatusText = text;
        _retryArmed = retry;
    }

    private void Note(StationNotice notice)
    {
        LastNotice = notice.Text;
        Sessions.Console.Note(notice.Text);
    }

    private void UpdateCarrierSense(bool announce)
    {
        if (_station is not ICarrierSenseFeature feature)
        {
            return;
        }

        CarrierSenseStatus status = feature.CarrierSense;
        CarrierSourceLabel = status.Source switch
        {
            CarrierSenseSource.Radio => "RADIO",
            CarrierSenseSource.Audio => "AUDIO",
            _ => "NONE",
        };
        SignalText = status.RssiDbm is double dbm
            ? string.Create(CultureInfo.InvariantCulture, $"{dbm:0} dBm")
            : string.Empty;
        string unit = status.Source == CarrierSenseSource.Radio ? "dBm" : "dB";
        string detail = "Carrier sense: " + status.Description;
        if (status.DetectorLevelDb is double level)
        {
            detail += status.DetectorThresholdDb is double threshold
                ? string.Create(CultureInfo.InvariantCulture, $"; reading {level:0.0} {unit}, fires at {threshold:0.0} {unit}")
                : string.Create(CultureInfo.InvariantCulture, $"; reading {level:0.0} {unit}");
        }

        if (status.Problem is { } problem)
        {
            detail += " - " + problem;
        }

        CarrierSenseDetail = detail;
        string state = string.Create(
            CultureInfo.InvariantCulture,
            $"{(int)status.Source}|{status.Problem}|{(status.LinkDown ? "link down" : string.Empty)}");
        if (announce || !string.Equals(state, _lastCarrierState, StringComparison.Ordinal))
        {
            _lastCarrierState = state;
            string reason = status.Problem ?? (status.LinkDown ? "link down" : string.Empty);
            Sessions.Console.Note("carrier sense: " + status.Description + (reason.Length > 0 ? " - " + reason : string.Empty));
        }
    }

    /// <summary>Whether the station is on the air: settings then change it as it runs.</summary>
    private bool Running => Status == StationStatus.Live && _station is not null && _sessions is not null;

    private void SelectMode(string mode) => SelectedMode = Modes.FirstOrDefault(m => m.Mode == mode) ?? SelectedMode;

    private string Welcome() => Settings.Sessions.WelcomeText.Replace("{MYCALL}", Settings.MyCall, StringComparison.OrdinalIgnoreCase);

    private void ConfigureBeacon() => _beacon.Configure(BeaconFromSettings());

    private BeaconSettings BeaconFromSettings()
    {
        BeaconSettingsModel b = Settings.Beacon;
        string[] path = b.Path.ToUpperInvariant().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Callsign destination = path.Length > 0 && Callsign.TryParse(path[0], out Callsign d) ? d : Callsign.Parse("BEACON");
        var via = path.Skip(1).Select(p => Callsign.TryParse(p, out Callsign c) ? c : (Callsign?)null).OfType<Callsign>().ToList();
        return new BeaconSettings(b.Enabled, TimeSpan.FromMinutes(b.IntervalMinutes), destination, via,
            b.Text.Replace("{MYCALL}", Settings.MyCall, StringComparison.OrdinalIgnoreCase));
    }

    private Task SendBeaconAsync(BeaconSettings beacon) =>
        _sessions?.SendUiAsync(beacon.Destination, beacon.Text, beacon.Via) ?? Task.CompletedTask;

    private void RememberCall(string call)
    {
        var recent = Settings.Sessions.RecentCalls.Where(c => !string.Equals(c, call, StringComparison.OrdinalIgnoreCase)).Prepend(call).Take(20).ToList();
        Save(Settings with { Sessions = Settings.Sessions with { RecentCalls = recent } });
    }

    private void Save(AppSettings settings)
    {
        Settings = settings;
        try
        {
            _store.Save(settings);
        }
        catch (IOException ex)
        {
            LastNotice = "settings not saved: " + ex.Message;
        }
    }

    private void OnUi(Action action) => _ui.Run(action);
}
