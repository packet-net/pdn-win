namespace PdnWin.Core.Sessions;

/// <summary>
/// How a transport's current mode wants its links dialled. OFDM-FM dials extended (SABME) with
/// no pre-connect XID, as pdn-soundmodem's own tool and the packet.net node do; the catalogue
/// modes keep the plain SABM dial the rest of this app uses.
/// </summary>
internal interface ISessionModePolicy
{
    bool ExtendedConnect { get; }

    bool PreConnectXidNegotiatesSrej { get; }
}
