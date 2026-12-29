using Packet.Ax25.Session;

namespace PdnWin.Core.Sessions;

/// <summary>
/// A transport that tunes a session when the listener builds it, such as a station whose modem
/// reports the link's window and acknowledgement timer. The listener's ConfigureSession hook
/// calls it before the session goes to work.
/// </summary>
internal interface ISessionTuningHost
{
    /// <summary>Attaches <paramref name="session"/> to whatever tuning the transport currently
    /// has, if any.</summary>
    void ConfigureSession(Ax25Session session);
}
