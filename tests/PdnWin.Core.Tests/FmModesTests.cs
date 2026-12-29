using Packet.SoundModem.Modems;
using Packet.SoundModem.Modems.OfdmFmStation;
using PdnWin.Core.Stations.SoundModem;

namespace PdnWin.Core.Tests;

public class FmModesTests
{
    [Fact]
    public void The_offered_modes_follow_the_soundmodem_catalogue_and_include_ofdm_fm()
    {
        string[] catalogueFm = [.. ModemCatalog.KnownModes.Where(m => ModemCatalog.RadioPathFor(m) == RadioPath.Fm)];

        FmModes.Names.Should().Contain(catalogueFm, "every FM mode the catalogue knows is offered");
        FmModes.Names.Should().Contain(OfdmFmFramePort.ModeName, "the adaptive OFDM-FM station runs on FM too");
        FmModes.Names.Should().OnlyHaveUniqueItems();
        FmModes.Names.Should().NotContain("bpsk1200", "SSB modes are for another radio path");
        FmModes.All.Should().OnlyContain(m => !string.IsNullOrWhiteSpace(m.Description));
        FmModes.All.Select(m => m.Mode).Should().Equal(FmModes.Names);
        FmModes.IsOffered(FmModes.Default).Should().BeTrue();
        FmModes.IsOffered(OfdmFmFramePort.ModeName).Should().BeTrue();
    }

    [Fact]
    public void A_mode_without_curated_words_gets_a_description_from_its_fm_profile()
    {
        FmModes.All.Should().Contain(m => m.Mode == "afsk1200" && m.Description.Contains("1200 AFSK", StringComparison.Ordinal));
        FmModes.All.Should().Contain(m => m.Mode == "qpsk3600" && m.Description.Contains("12.5 kHz", StringComparison.Ordinal));
        FmModes.All.Should().Contain(m => m.Mode == OfdmFmFramePort.ModeName && m.Description.Contains("OFDM-FM", StringComparison.Ordinal));

        string generated = FmModes.Describe("fsk9600-a-mode-from-a-newer_library");
        generated.Should().Contain("FM", "a mode with no curated description still says what it is");
        generated.Should().Contain("kHz", "and the FM profile gives its channel and deviation");
    }
}
