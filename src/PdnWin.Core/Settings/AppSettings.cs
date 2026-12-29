using System.Text.Json;
using System.Text.Json.Serialization;
using PdnWin.Core.Stations;
using PdnWin.Core.Stations.SoundModem;

namespace PdnWin.Core.Settings;

/// <summary>How the transmitter is keyed.</summary>
public enum PttKind
{
    /// <summary>No PTT line (VOX).</summary>
    None,

    /// <summary>CM108-compatible HID GPIO (CM108 dongles, the AIOC).</summary>
    Cm108Hid,

    /// <summary>A serial port's control lines.</summary>
    Serial,
}

/// <summary>Everything the app remembers. Stored as JSON in <see cref="AppIdentity.DataDirectory"/>.</summary>
public sealed record AppSettings
{
    /// <summary>Our callsign with SSID; empty until the operator sets it.</summary>
    public string MyCall { get; init; } = string.Empty;

    /// <summary>The radio interface and how it is keyed.</summary>
    public InterfaceSettings Interface { get; init; } = new();

    /// <summary>The modem.</summary>
    public ModemSettings Modem { get; init; } = new();

    /// <summary>The session layer.</summary>
    public SessionSettings Sessions { get; init; } = new();

    /// <summary>The beacon.</summary>
    public BeaconSettingsModel Beacon { get; init; } = new();

    /// <summary>The window, the dock layout and other display choices.</summary>
    public UiSettings Ui { get; init; } = new();

    /// <summary>Where carrier sense comes from.</summary>
    public CarrierSenseSettings CarrierSense { get; init; } = new();

    /// <summary>Whether enough is set to put a station on the air.</summary>
    [JsonIgnore]
    public bool IsComplete =>
        MyCall.Length > 0 && Interface.CaptureEndpointId is not null && Interface.RenderEndpointId is not null;

    /// <summary>
    /// Whether a running station has to be restarted to go from these settings to
    /// <paramref name="next"/>. It is opened with the callsign and the interface, so a change to
    /// either means starting again, and dropping any connected sessions. The OFDM-FM bandwidth
    /// cap is fixed when its pipeline is built too. Everything else is taken on the air as it
    /// runs: the mode, TXDELAY and TXTAIL, the session options and the beacon.
    /// The levels are set as they change, and the name is only for display.
    /// </summary>
    public bool NeedsRestartFor(AppSettings next)
    {
        ArgumentNullException.ThrowIfNull(next);
        return !string.Equals(MyCall, next.MyCall, StringComparison.OrdinalIgnoreCase)
            || Opened(Interface) != Opened(next.Interface)
            || Modem.CentreFrequencyHz != next.Modem.CentreFrequencyHz
            || CarrierSense != next.CarrierSense
            || ((string.Equals(Modem.Mode, FmModes.OfdmFm, StringComparison.Ordinal)
                    || string.Equals(next.Modem.Mode, FmModes.OfdmFm, StringComparison.Ordinal))
                && Modem.OfdmFmBandwidthKhz != next.Modem.OfdmFmBandwidthKhz);

        static InterfaceSettings Opened(InterfaceSettings i) => i with { Name = null, CaptureLevelDb = null, RenderLevelDb = null };
    }
}

/// <summary>Where the station reads carrier detect from.</summary>
public enum CarrierSenseKind
{
    /// <summary>The shape of the receiver's audio (the squelch quieting of an FM receiver).</summary>
    Audio,

    /// <summary>A Tait TM8100/TM8200 radio's control port: its own DCD events and RSSI meter.</summary>
    TaitCcdi,
}

/// <summary>Carrier-sense settings: the audio fallback, or a Tait radio's control channel.</summary>
public sealed record CarrierSenseSettings
{
    /// <summary>Which source to use.</summary>
    public CarrierSenseKind Kind { get; init; } = CarrierSenseKind.Audio;

    /// <summary>The Tait radio's CCDI serial port (for example /dev/ttyUSB0 or COM4).</summary>
    public string? TaitPort
    {
        get;
        init => field = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    /// <summary>The Tait control port's speed, 1200 to 115200 (the radio's programmed rate); 28800
    /// is the factory default.</summary>
    public int TaitBaud
    {
        get;
        init => field = value <= 0 ? 28800 : Math.Clamp(value, 1200, 115200);
    } = 28800;

    /// <summary>Also call the channel busy when the Tait's RSSI is above this many dBm; 0 means
    /// the radio's DCD events alone (a positive value is clamped to 0).</summary>
    public int TaitBusyAboveDbm
    {
        get;
        init => field = value < 0 ? value : 0;
    }
}

/// <summary>Which devices make up the radio interface.</summary>
public sealed record InterfaceSettings
{
    /// <summary>The interface's name, for display ("AIOC Audio").</summary>
    public string? Name { get; init; }

    /// <summary>What identifies the physical device, for finding it again if its endpoint or HID
    /// paths change (a serial-less CM108 moved to another USB port): the Windows container ID, or
    /// on Linux the interface's key (USB IDs and serial number, or USB port).</summary>
    public string? ContainerId { get; init; }

    /// <summary>The capture device: a WASAPI endpoint ID, or an ALSA device string.</summary>
    public string? CaptureEndpointId { get; init; }

    /// <summary>The playback device: a WASAPI endpoint ID, or an ALSA device string.</summary>
    public string? RenderEndpointId { get; init; }

    /// <summary>How PTT is done.</summary>
    public PttKind Ptt { get; init; } = PttKind.Cm108Hid;

    /// <summary>The HID device path (a Windows device path, or <c>/dev/hidrawN</c>), for <see cref="PttKind.Cm108Hid"/>.</summary>
    public string? HidPath { get; init; }

    /// <summary>The CM108 GPIO pin.</summary>
    public int Gpio { get; init; } = 3;

    /// <summary>The serial port, for <see cref="PttKind.Serial"/>.</summary>
    public string? SerialPort { get; init; }

    /// <summary>Key with RTS.</summary>
    public bool SerialRts { get; init; }

    /// <summary>Key with DTR (the AIOC's serial PTT is DTR set, RTS clear).</summary>
    public bool SerialDtr { get; init; } = true;

    /// <summary>The system capture level to hold (the Windows endpoint, or the ALSA mixer), in dB
    /// (never above 0); null leaves it alone.</summary>
    public double? CaptureLevelDb { get; init; }

    /// <summary>The system playback level to hold, in dB (never above 0); null leaves it alone.</summary>
    public double? RenderLevelDb { get; init; }
}

/// <summary>The modem and channel access.</summary>
public sealed record ModemSettings
{
    /// <summary>The mode.</summary>
    public string Mode { get; init; } = FmModes.Default;

    /// <summary>The audio centre for modes that take one; null for the mode's default.</summary>
    public double? CentreFrequencyHz { get; init; }

    /// <summary>OFDM-FM's occupied bandwidth cap in kHz: 11 suits a 12.5 kHz channel, 16 a 25 kHz
    /// one; 0 leaves it uncapped. Only OFDM-FM uses it.</summary>
    public int OfdmFmBandwidthKhz
    {
        get;
        init => field = value < 0 ? 11 : value == 0 ? 0 : Math.Max(value, 9);
    } = 11;

    /// <summary>
    /// TXDELAY and TXTAIL, which are the radio's: handhelds want a longer TXDELAY than the 300 ms
    /// default. Persistence and slot time are the channel's, not the station's. They only work if
    /// every station sharing the channel uses the same, and a station that shortens its slot or
    /// raises its persistence takes the channel from the rest; so they are always the usual 63 and
    /// 100 ms, whatever the file says (0.2.0 and earlier offered them in Settings).
    /// </summary>
    public ChannelAccess ChannelAccess
    {
        get;
        init => field = value with { Persistence = ChannelDefaults.Persistence, SlotTimeMs = ChannelDefaults.SlotTimeMs };
    } = new(TxDelayMs: 400);

    private static ChannelAccess ChannelDefaults { get; } = new();
}

/// <summary>The session layer.</summary>
public sealed record SessionSettings
{
    /// <summary>Whether other stations may connect to us.</summary>
    public bool AcceptIncoming { get; init; } = true;

    /// <summary>Sent to a station that connects to us.</summary>
    public string WelcomeText { get; init; } = $"Welcome to {{MYCALL}}, running {AppIdentity.Name}.";

    /// <summary>Information bytes per frame.</summary>
    public int Paclen { get; init; } = 128;

    /// <summary>Recently connected callsigns, most recent first.</summary>
    public IReadOnlyList<string> RecentCalls { get; init; } = [];
}

/// <summary>The beacon, as stored.</summary>
public sealed record BeaconSettingsModel
{
    /// <summary>Whether it is sent.</summary>
    public bool Enabled { get; init; }

    /// <summary>Minutes between beacons.</summary>
    public int IntervalMinutes { get; init; } = 30;

    /// <summary>Destination and digipeaters, comma separated: "BEACON" or "ID,GB7RDG".</summary>
    public string Path { get; init; } = "BEACON";

    /// <summary>The text; {MYCALL} is replaced.</summary>
    public string Text { get; init; } = $"{{MYCALL}} packet station, {AppIdentity.Name}";
}

/// <summary>Display state.</summary>
public sealed record UiSettings
{
    /// <summary>The dock layout, as the dock host serialises it.</summary>
    public JsonElement? Layout { get; init; }

    /// <summary>The window's normal bounds: left, top, width, height.</summary>
    public double[]? WindowBounds { get; init; }

    /// <summary>Whether the window was maximised.</summary>
    public bool Maximized { get; init; }

    /// <summary>Show RR/RNR frames in the monitor.</summary>
    public bool MonitorSupervisory { get; init; } = true;

    /// <summary>Waterfall floor, dBFS.</summary>
    public double WaterfallFloorDb { get; init; } = -90;

    /// <summary>Waterfall top, dBFS.</summary>
    public double WaterfallTopDb { get; init; } = -30;

    /// <summary>Spectrum and waterfall span, Hz from 0.</summary>
    public double SpanHz { get; init; } = 3000;

    /// <summary>RX monitor volume, dB (never above 0).</summary>
    public double RxMonitorDb
    {
        get;
        init => field = Math.Clamp(value, -40, 0);
    } = -12;
}

/// <summary>Loads and saves <see cref="AppSettings"/>.</summary>
public sealed class SettingsStore(string path)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>The usual place: settings.json in <see cref="AppIdentity.DataDirectory"/>.</summary>
    public static SettingsStore Default { get; } = new(Path.Combine(AppIdentity.DataDirectory, "settings.json"));

    /// <summary>Where the file is.</summary>
    public string FilePath { get; } = path;

    /// <summary>Reads the settings, or returns defaults when there is no file or it is unreadable.</summary>
    public AppSettings Load()
    {
        try
        {
            return File.Exists(FilePath)
                ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Json) ?? new AppSettings()
                : new AppSettings();
        }
        catch (JsonException)
        {
            // Keep the broken file for the operator to look at rather than overwrite it silently.
            File.Copy(FilePath, FilePath + ".broken", overwrite: true);
            return new AppSettings();
        }
    }

    /// <summary>Writes the settings atomically.</summary>
    public void Save(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        string temp = FilePath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(settings, Json));
        File.Move(temp, FilePath, overwrite: true);
    }
}
