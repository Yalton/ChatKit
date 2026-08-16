namespace ChatKit;

/// <summary>
/// Everything this module needs from its host. Deliberately one interface
/// rather than three references (the original coupled to
/// <c>SessionManager.Instance</c>, <c>LocalInputContext.Instance</c> and
/// <c>PlayerIdentityService.Instance</c>): the library's coupling rule is
/// flat and zero-dependency, so the host adapts whatever it already has.
/// Note <c>LocalInputContext</c> is CursorKit's source — this module must NOT
/// depend on CursorKit; a host using both wires them together itself.
/// </summary>
public interface IChatContext
{
    /// <summary>False while chat should be refused (e.g. wrong session state). Checked on the
    /// server-authoritative relay path only — matches the original, which never gated a
    /// locally-submitted/locally-echoed message on session state, only an incoming RPC request.</summary>
    bool ChatAllowed { get; }

    /// <summary>True if peerId is a currently known/registered player. Used to reject a relay
    /// request for a peer the host no longer recognises (e.g. one that just disconnected).</summary>
    bool IsKnownPeer(long peerId);

    /// <summary>Display name for a peer id, for message attribution.</summary>
    string DisplayNameFor(long peerId);

    /// <summary>Called with true while the chat input has focus, so the host can suppress
    /// gameplay input; called with false when it loses focus or closes.</summary>
    void SetGameplaySuppressed(bool suppressed);
}
