using Packet.Ax25.Sdl;
using Packet.Ax25.Session;
using OfdmFmLinkTuning = Packet.Ax25.OfdmFm.OfdmFmLinkTuning;

namespace PdnWin.Core.Stations.SoundModem;

/// <summary>The AX.25 timer and window values a session had before OFDM-FM tuned it.</summary>
internal readonly record struct SessionDefaults(int K, TimeSpan Srt, TimeSpan T1V);

/// <summary>
/// Keeps AX.25 sessions attached to one OFDM-FM station's link tuning: the window and T1 the
/// modem reports are applied when a link is made or its path changes, and a link that ends is
/// detached. The station switches to a new instance when the pipeline is built again.
/// </summary>
internal sealed class OfdmFmSessionTuning : IDisposable
{
    private readonly OfdmFmLinkTuning _tuning;
    private readonly HashSet<Ax25Session> _attached = [];
    private readonly HashSet<Ax25Session> _pendingRetune = [];
    private readonly Dictionary<Ax25Session, bool> _retuneAtEndOfTransition = [];
    private readonly Dictionary<Ax25Session, SessionDefaults> _original = [];
    private readonly Lock _gate = new();
    private bool _disposed;

    public OfdmFmSessionTuning(OfdmFmLinkTuning tuning)
    {
        ArgumentNullException.ThrowIfNull(tuning);
        _tuning = tuning;
    }

    /// <summary>
    /// The listener's ConfigureSession hook: attaches a freshly built session. A session that is
    /// already live is marked for retuning at its next transition on its own stack thread, not
    /// from the caller's thread.
    /// </summary>
    public void ConfigureSession(Ax25Session session)
    {
        ArgumentNullException.ThrowIfNull(session);
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _original.TryAdd(session, new SessionDefaults(session.Context.K, session.Context.Srt, session.Context.T1V));
            _tuning.Attach(session);
            _attached.Add(session);
            if (!string.Equals(session.CurrentState, "Disconnected", StringComparison.Ordinal))
            {
                _pendingRetune.Add(session);
            }
        }
    }

    /// <summary>
    /// Attaches a session that was built while another mode was running, so a mode change to
    /// OFDM-FM keeps it. Its next transition on the stack thread applies the tuning; nothing is
    /// written to its context from the mode-switching thread. When <paramref name="defaults"/> is
    /// given the session's pre-OFDM-FM values are kept for a later restore.
    /// </summary>
    public void AttachExisting(Ax25Session session, SessionDefaults? defaults = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _original.TryAdd(
                session,
                defaults ?? new SessionDefaults(session.Context.K, session.Context.Srt, session.Context.T1V));
            _tuning.Attach(session);
            _attached.Add(session);
            if (!string.Equals(session.CurrentState, "Disconnected", StringComparison.Ordinal))
            {
                _pendingRetune.Add(session);
            }
        }
    }

    /// <summary>A data-link signal from a session we are following.</summary>
    public void OnSignal(Ax25Session session, DataLinkSignal signal)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(signal);
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            switch (signal)
            {
                case DataLinkConnectIndication:
                case DataLinkConnectConfirm:
                    // A link state may have arrived while this link was dialling, or before it
                    // was remade. Attach now so reports reach the link, but retune only once the
                    // transition has finished: the establishment chain still has to run its own
                    // SRT := Initial Default and T1V := 2 * SRT, which would undo a retune made
                    // here.
                    _tuning.Attach(session);
                    _attached.Add(session);
                    _retuneAtEndOfTransition[session] = true;
                    break;
                case DataLinkDisconnectIndication:
                case DataLinkDisconnectConfirm:
                    ForgetLocked(session);
                    break;
            }
        }
    }

    /// <summary>A completed state transition of a session we are following.</summary>
    public void OnTransition(Ax25Session session, TransitionSpec transition)
    {
        ArgumentNullException.ThrowIfNull(session);
        bool retune = false;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            bool due = _retuneAtEndOfTransition.TryGetValue(session, out bool flagged) && flagged;
            if (due)
            {
                _retuneAtEndOfTransition.Remove(session);
            }

            if (string.Equals(session.CurrentState, "Disconnected", StringComparison.Ordinal))
            {
                ForgetLocked(session);
                return;
            }

            if (_pendingRetune.Remove(session))
            {
                retune = true;
            }

            if (IsDialStep(session, transition))
            {
                // A dial on a new or cached session gets the modem's first-contact window and
                // timer (or the latest reported link state) before its SABM(E) goes out, so a
                // cold exchange is not cut short by the catalogue-mode 6 s T1. This listener is
                // not rebuilt when the station changes mode, so the tuning supplies those
                // first-contact figures itself rather than relying on listener options.
                _tuning.Attach(session);
                _attached.Add(session);
                retune = true;
            }
            else if (due)
            {
                retune = true;
            }
        }

        if (retune)
        {
            Retune(session);
        }
    }

    /// <summary>Detaches every session this tuning held and returns it with the AX.25 values it had
    /// before OFDM-FM tuned it, so the station can restore them on the stack thread.</summary>
    public IReadOnlyList<(Ax25Session Session, SessionDefaults? Defaults)> DetachAllWithOriginals()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return [];
            }

            var sessions = new List<(Ax25Session, SessionDefaults?)>(_attached.Count);
            foreach (Ax25Session session in _attached)
            {
                _tuning.Detach(session);
                sessions.Add((session, _original.TryGetValue(session, out SessionDefaults original) ? original : null));
            }

            _attached.Clear();
            _pendingRetune.Clear();
            _retuneAtEndOfTransition.Clear();
            _original.Clear();
            return sessions;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            foreach (Ax25Session session in _attached)
            {
                _tuning.Detach(session);
            }

            _attached.Clear();
            _pendingRetune.Clear();
            _retuneAtEndOfTransition.Clear();
            _original.Clear();
        }
    }

    private void Retune(Ax25Session session)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _original.TryAdd(session, new SessionDefaults(session.Context.K, session.Context.Srt, session.Context.T1V));
        }

        try
        {
            _tuning.Retune(session);
        }
        catch (ObjectDisposedException)
        {
            // The tuning went with its pipeline while this session was still letting go of it.
        }
    }

    private void ForgetLocked(Ax25Session session)
    {
        if (_original.TryGetValue(session, out SessionDefaults original))
        {
            // A signal or transition handler runs on the session's own stack thread, so restoring
            // here is safe even when the station has already left OFDM-FM.
            session.Context.K = original.K;
            session.Context.Srt = original.Srt;
            session.Context.T1V = original.T1V;
        }

        _attached.Remove(session);
        _pendingRetune.Remove(session);
        _retuneAtEndOfTransition.Remove(session);
        _original.Remove(session);
        _tuning.Detach(session);
    }

    private static bool IsDialStep(Ax25Session session, TransitionSpec transition) =>
        session.CurrentState is "AwaitingConnection" or "AwaitingV22Connection"
        && session.CurrentTrigger is DlConnectRequest or DmReceived
        && !string.Equals(transition.From, transition.Next, StringComparison.Ordinal);
}
