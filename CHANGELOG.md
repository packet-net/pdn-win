# Changelog

Each release's notes are its section here, taken word for word by the release pipeline: a tag
`x.y.z` publishes the `## x.y.z` section, and a tag with no section is refused. Write for the
operator: what they can now do, what changed that they will notice, what was fixed. See
[docs/releasing.md](docs/releasing.md).

## 0.6.0

- **Hear the receiver in the app.** A Listen button in the control strip plays the received audio on
  the computer's default playback output (the default playback device on Windows, the ALSA default
  on Linux), with a volume slider from -40 to 0 dB. It is muted while transmitting, and stopping or
  losing the output says so in the console. The level defaults to -12 dB and is remembered.
- **See what the modem is doing.** The console carries the modem's own decisions as they happen.
  For OFDM-FM that is the measured signal, each speed and format choice, path reports, key-up
  lead/TXDELAY learning, hiss-floor and receiver-level hints; other modes report their notices and
  diagnostics. Noisy detail is rate limited with a note when lines are held back, and startup
  warnings are kept until the console can show them.
- **Carrier sense from a Tait radio.** Settings > Carrier sense can use the receiver audio's FM
  squelch shape (the default) or a Tait TM8100/TM8200 on its CCDI control port: port, baud (1200 to
  115200) and an optional RSSI threshold, polled every 100 ms for short bursts, or 0 for DCD only.
  The DCD lamp shows `AUDIO`, `RADIO` or `NONE` (no station running) and the radio's RSSI, with a
  tooltip saying what the source is and what is wrong. The station falls back to audio whenever the
  radio cannot answer: a port that will not open, refused or lost PROGRESS messages, a faulted link,
  a reset, or a timed-out or rejected poll. It turns PROGRESS messages back on after a restart or a
  recovery and keeps a fresh DCD verdict across routine checks. Settings are normalised on load, and
  the simulator never opens a configured radio port.

## 0.5.0

- **The mode list now comes from pdn-soundmodem.** Instead of six hand-picked modes, pdn-lin and
  pdn-win offer every mode the library marks for an FM radio: the 1200 AFSK family, 3600 QPSK, the
  FSK and C4FSK modes for a radio's data socket, and the adaptive OFDM-FM station. A
  pdn-soundmodem update that adds an FM mode puts it in the picker without an app change.
- **OFDM-FM.** The adaptive OFDM-FM modem runs inside the app: fast data over an ordinary FM radio,
  with the link's window and retry timer following what the modem measures and the station owning
  its own channel access. Settings has OFDM-FM's occupied-bandwidth cap (11 kHz for a 12.5 kHz
  channel, 16 kHz for a 25 kHz channel, 0 for uncapped; 11 kHz by default), and TXTAIL still
  applies while TXDELAY does not. The station identifies in band, keeps the last identification
  time across restarts, and tells you to keep the squelch open with the receiver hiss around
  -24 dBFS rms using the Levels helper.
- **The band and waterfall fit the mode.** Passbands are measured from the modem, baseband 9600
  modes draw from DC upward and non-default audio centres move the marks, and the display widens
  for OFDM-FM and the wide modes instead of assuming 1200 AFSK's 3 kHz window. qpsk3600's
  description now matches the library's 2.5 kHz recommendation on a 12.5 kHz channel.

## 0.4.1

- **Fresh libraries and modem stack.** pdn-win moves to packet.net 0.59.0 and pdn-soundmodem 0.128.0, with Avalonia 12.2.2 and System.IO.Ports 10.0.16 alongside. The AX.25 stack carries the last few months of link fixes: dialling, XID negotiation, saved inputs during a connect, disconnect handling and timer behaviour are all steadier, and the modem library brings its accumulated fixes since 0.89.1. No pdn-win feature change.

## 0.4.0

- **It tells you when a new version is out.** A little after it starts, and then once a day, it
  looks for a newer release. When there is one, "0.x.y available" appears beside the version in the
  title bar, and a line in the console. Click it for what to do: on Windows, the release page with
  the installer; on Linux, the apt command to copy if you installed from the packet-net apt
  repository, or the release page if not. It never installs anything itself, and says nothing when
  it cannot find out.

## 0.3.0

- **Replies go when the channel is clear, not ten seconds later.** On an FM radio with its squelch
  open, the station took the channel to be busy for about ten seconds after everything it heard,
  so a reply to a node could wait 5 to 18 seconds, or on a busy channel not go at all, and links
  retried and gave up. Carrier sense now listens to the receiver's audio as pdn-soundmodem means
  it to, at the sound card's own rate; on air, replies went within a second.
- **Settings say what saving will do, and do only that.** The button is Save, and beside it the
  dialog says what happens: the station starts, if it is not running; it restarts, dropping any
  connected sessions, if you changed the callsign or the interface; otherwise the changes (mode,
  TXDELAY, TXTAIL, the session options, the beacon) are made on the running station and nothing
  drops. A save made while the station was still starting is no longer lost.
- **Persistence and slot time are no longer settings.** They are the channel's, not the
  station's: they only work if every station on the channel uses the same, and one that shortens
  its slot or raises its persistence takes the channel from the rest. They are fixed at the usual
  63 and 100 ms, including where an earlier version saved something else. TXDELAY and TXTAIL,
  which suit your radio, stay.
- **Steadier links.** pdn-win now runs on packet.net 0.54 and pdn-soundmodem 0.89.1. The link no
  longer resets when a SABM or UA is heard twice, or when you and the other station call each other
  at once; a connect made while the other station is already calling you keeps its session; and a
  frame longer than PACLEN is split rather than sent oversize.

## 0.2.0

pdn-win now runs on Linux too, where it is called **pdn-lin**: the same app, the same window, the
same station, from the packet-net apt repository (`sudo apt install pdn-lin`) or a `.deb` here.

- **pdn-lin for Linux**, amd64 and arm64 (a PC, or a Raspberry Pi 4 or 5 on a 64-bit OS). Plug in
  an AIOC or a CM108 interface and it is found as one thing (sound card, PTT and serial port
  together), its mixer is put right (nothing above 0 dB, AGC and mic boost off, the CM108 monitor
  path closed) and its levels are the sliders. The package lets you key the radio without root
  and keeps the desktop's sound server off the AIOC. If something still holds the card, pdn-lin
  says what, and goes through PipeWire when it is PipeWire. Anything it cannot open is named,
  with the fix, before the station starts. Tried on air to GB7RDG from Linux and from Windows.
- **Why a frame waited.** One of your frames that waited a second or more for the channel says so in
  the monitor, with how long and why ("HELD 6.5s", "held: 6.5s channel busy"): the usual reason a
  link retried.
- **Plug and unplug.** A station waiting for its interface comes up the moment it is plugged in,
  on Windows and Linux, and the settings dialog's list updates by itself. Unplugging a running
  interface stops the station and it waits, saying so once rather than every few seconds.
- **A new front-end, the same app.** pdn-win is rebuilt on Avalonia so that one app serves both
  platforms. It looks and works as before, and a few things are better:
  - the callsign box remembers the stations you connected to and connects on Enter;
  - the monitor and the transcripts have Copy and Select all on the right-click menu, and copy in
    the order the lines are in;
  - the mode list says what each mode is;
  - the settings dialog shows only the PTT fields for the PTT you chose;
  - session tabs scroll instead of wrapping onto new rows;
  - the title bar has a window menu on right-click;
  - a pane being dragged can be put back with Escape.
- **Windows**: the MSI now needs the .NET 10 Runtime rather than the Desktop Runtime (Windows still
  offers it on first start). The portable exe needs nothing, as before.

Settings carry over on Windows (`%APPDATA%\pdn-win`); on Linux they are kept in
`~/.config/pdn-lin`.

## 0.1.0

First release: a Windows packet radio terminal with pdn-soundmodem running inside it, for an FM
handheld on an AIOC or CM108 interface.

- **Plug in and go.** The interface is found by itself, audio and PTT together (an AIOC shows up
  as "AIOC Audio, HID PTT, COM8"). Set your callsign, pick a mode, and the station is on the air.
- **FM modes**: 1200 AFSK (plain, multi-decoder, IL2P+CRC, FX.25) and 3600 QPSK (NinoTNC-compatible
  IL2P+CRC). 3600 QPSK has held a full session with GB7RDG on air.
- **Sessions in tabs.** Connect to several stations at once, each in its own tab with a
  transcript, disconnect and reconnect buttons. A console tab takes `C CALLSIGN` to connect and
  `U DEST[,DIGI] text` for unproto. Stations that connect to you get their own tab and a welcome
  text.
- **Monitor**: every frame heard or sent, BPQ style, coloured by kind, with the modem's own
  diagnostics under each received frame (SNR, frequency offset, level, FEC corrections) and a badge
  when a frame arrived too loud or too quiet.
- **Heard list**: who is on the channel, most recent first.
- **Spectrum and waterfall** in the pdn-soundmodem station page's look, as two separate panes, with
  every decoded frame labelled on the waterfall with its callsign and SNR. The waterfall's colours
  follow the noise floor, so open-squelch hiss reads as a dark ground.
- **Levels helper**: sets a handheld's volume by its open-squelch hiss (aim for -18 to -9 dBFS, never
  clipping) and then transmit deviation by Bessel null with a test tone.
- **Windows audio put right on start**: nothing above 0 dB, audio enhancements off, hardware AGC off,
  the CM108 mic-to-speaker monitor path closed, "Listen to this device" off. Spatial sound is
  reported if it is on.
- **Beacon**, off by default: never sent at start-up and never more often than every 5 minutes.
- **Your layout**: drag any pane by its tab onto another pane's centre or edge, resize, close panes
  and bring them back from View. It is remembered, with the window.
- **Try it without a radio**: `pdn-win --simulate` runs against a simulated channel with a node,
  GB7SIM, that accepts connects and echoes what you type.

Known limits: connects are direct (no digipeater path yet); FM only; no floating windows.
