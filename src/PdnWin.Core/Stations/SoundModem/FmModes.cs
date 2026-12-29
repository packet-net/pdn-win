using System.Globalization;
using Packet.SoundModem.Modems;
using Packet.SoundModem.Modems.OfdmFmStation;

namespace PdnWin.Core.Stations.SoundModem;

/// <summary>
/// The soundmodem modes this app offers: every mode pdn-soundmodem marks for an FM radio's audio
/// or its 9600 data socket, read from the library's own catalogue so a mode the pinned library
/// brings appears here without a list to edit. The adaptive OFDM-FM station is not an
/// <c>IModem</c> catalogue mode, so it is named here as well; it runs on an FM radio too and the
/// station runs it as a pipeline of its own.
/// </summary>
public static class FmModes
{
    /// <summary>The default: 1200 baud AFSK, what APRS and most VHF packet runs.</summary>
    public const string Default = "afsk1200";

    /// <summary>The adaptive OFDM-FM station mode.</summary>
    public const string OfdmFm = OfdmFmFramePort.ModeName;

    /// <summary>The one-line descriptions for the modes worth saying more about. A mode without an
    /// entry here is described from its FM profile instead, so a new mode still appears in the
    /// picker when the library brings one.</summary>
    private static readonly Dictionary<string, string> KnownDescriptions = new(StringComparer.Ordinal)
    {
        ["afsk1200"] = "1200 AFSK, AX.25 - VHF packet and APRS",
        ["afsk1200-multi"] = "1200 AFSK, AX.25 - with an offset-diversity receive bank",
        ["afsk1200-il2p"] = "1200 AFSK, IL2P+CRC - NinoTNC mode 0111, Dire Wolf IL2P",
        ["afsk1200-il2p-nocrc"] = "1200 AFSK, IL2P without CRC - plain IL2P stations",
        ["afsk1200-fx25"] = "1200 AFSK, AX.25 + FX.25 FEC - Dire Wolf FX.25",
        ["afsk1200-fx25rx"] = "1200 AFSK, AX.25, FX.25 on receive only",
        ["qpsk3600"] = "3600 QPSK, IL2P+CRC - NinoTNC; 2.5 kHz deviation, a 12.5 kHz channel",
        ["fsk9600"] = "9600 GFSK, AX.25 - through a radio's 9600 data socket",
        ["fsk9600-il2p"] = "9600 GFSK, IL2P+CRC - through a radio's 9600 data socket",
        ["fsk4800-il2p"] = "4800 GFSK, IL2P+CRC - through a radio's data socket",
        ["c4fsk9600"] = "9600 4-level FSK, IL2P+CRC - through a radio's 9600 data socket",
        ["c4fsk19200"] = "19200 4-level FSK, IL2P+CRC - through a radio's data socket",
        [OfdmFm] = "Adaptive OFDM-FM - fast data over an ordinary FM radio; one station per radio",
    };

    /// <summary>Each offered mode with a one-line description for the picker.</summary>
    public static IReadOnlyList<(string Mode, string Description)> All { get; } = Build();

    /// <summary>The mode names alone.</summary>
    public static IReadOnlyList<string> Names { get; } = All.Select(m => m.Mode).ToList();

    /// <summary>Whether this app offers <paramref name="mode"/>.</summary>
    public static bool IsOffered(string mode) => Names.Contains(mode, StringComparer.Ordinal);

    private static List<(string Mode, string Description)> Build()
    {
        var modes = new List<(string Mode, string Description)>();
        foreach (string mode in ModemCatalog.AllModes)
        {
            if (ModemCatalog.RadioPathFor(mode) == RadioPath.Fm)
            {
                modes.Add((mode, Describe(mode)));
            }
        }

        // OFDM-FM is a station of its own, not a catalogue IModem, so it comes from the FM
        // profile table's non-catalogue entries rather than from ModemCatalog.AllModes.
        if (FmModeProfiles.IsFmMode(OfdmFm) && !modes.Any(m => m.Mode == OfdmFm))
        {
            modes.Add((OfdmFm, Describe(OfdmFm)));
        }

        return modes;
    }

    internal static string Describe(string mode)
    {
        if (KnownDescriptions.TryGetValue(mode, out string? description))
        {
            return description;
        }

        string name = ModeNames.Display(mode);
        if (FmModeProfiles.For(mode) is { } profile)
        {
            string channel = (profile.ChannelSpacingHz / 1000).ToString("0.#", CultureInfo.InvariantCulture);
            string deviation = (profile.PeakDeviationHz / 1000).ToString("0.#", CultureInfo.InvariantCulture);
            return $"{name} - FM, {channel} kHz channel, {deviation} kHz deviation";
        }

        return FmModeProfiles.IsFmMode(mode) ? $"{name} - FM" : name;
    }
}
