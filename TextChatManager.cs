using Godot;
using System;
using System.Collections.Generic;

namespace ChatKit;

/// <summary>Pure sanitize/length policy for chat text — no engine, no Node, unit-testable off-engine.</summary>
public static class ChatPolicy
{
    public const int MaxLength = 256;

    public static string Sanitize(string text)
    {
        var safe = text.Trim().Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ');
        return safe.Length > MaxLength ? safe[..MaxLength] : safe;
    }

    public static string EscapeBbCode(string value)
    {
        var escaped = new System.Text.StringBuilder(value.Length);
        foreach (var character in value)
            escaped.Append(character switch
            {
                '[' => "[lb]",
                ']' => "[rb]",
                _ => character
            });
        return escaped.ToString();
    }
}

/// <summary>Server-relayed session chat with a small reusable in-game HUD.</summary>
public partial class TextChatManager : CanvasLayer
{
    public static TextChatManager Instance { get; private set; } = null!;
    public static bool IsTyping => Instance != null && Instance.ClientUiEnabled && Instance._input.Visible;
    public bool ClientUiEnabled => ProcessMode != ProcessModeEnum.Disabled;

#nullable enable
    // A Godot [Signal] rather than a C# event, so GDScript and the editor's
    // connect panel can reach it. Godot's source generator emits a C# event of
    // the same name and signature, so `chat.MessageReceived += handler` still
    // compiles unchanged. No typed counterpart is needed — every parameter is
    // already a primitive Godot can marshal.
    [Signal] public delegate void MessageReceivedEventHandler(long peerId, string senderName, string text);
    private IChatContext? _context;
#nullable restore

    private RichTextLabel _log = null!;
    private LineEdit _input = null!;
    private readonly Dictionary<(long Peer, string Action), (long StartedMs, int Count)> _rateWindows = new();

    public override void _Ready()
    {
        Instance = this;
        GD.Print("[ChatKit] live");
        if (DisplayServer.GetName() == "headless")
        {
            ProcessMode = ProcessModeEnum.Disabled;
            return;
        }
        Layer = 20;
        BuildUi();
    }

    public override void _ExitTree()
    {
        if (Instance == this) Instance = null!;
    }

    /// <summary>
    /// Wires this manager to its host. Until attached, the module stays inert
    /// but safe: the server-authoritative relay path (<see cref="RequestMessage"/>)
    /// rejects every request rather than guessing at session state, and
    /// locally-submitted/received messages fall back to a "Peer N" display
    /// name and an unrestricted roster check. Nothing throws either way.
    /// </summary>
    public void AttachContext(IChatContext context) => _context = context;

    // Godot 4.6 auto-attaches an OfflineMultiplayerPeer to every SceneTree, so
    // Multiplayer.HasMultiplayerPeer() and Multiplayer.IsServer() both report
    // true even with no real peer connected. This module relays chat over RPC,
    // so it matters here: see Relay() and RequestMessage() below for where the
    // exclusion is applied and why.
    private bool HasRealPeer() => Multiplayer.MultiplayerPeer is not null and not OfflineMultiplayerPeer;

    public override void _UnhandledInput(InputEvent @event)
    {
        if (@event is not InputEventKey key || DisplayServer.GetName() == "headless" ||
            !key.Pressed || key.Echo || key.Keycode != Key.Enter) return;

        if (!_input.Visible)
        {
            _input.Visible = true;
            _input.GrabFocus();
            _context?.SetGameplaySuppressed(true);
        }
        else
        {
            SendCurrent();
        }
        GetViewport().SetInputAsHandled();
    }

    private void BuildUi()
    {
        var margin = new MarginContainer();
        margin.SetAnchorsPreset(Control.LayoutPreset.BottomLeft);
        margin.Position = new Vector2(18, -238);
        margin.CustomMinimumSize = new Vector2(520, 220);
        AddChild(margin);
        var box = new VBoxContainer();
        margin.AddChild(box);
        _log = new RichTextLabel
        {
            BbcodeEnabled = true,
            FitContent = false,
            ScrollActive = true,
            CustomMinimumSize = new Vector2(520, 180),
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        box.AddChild(_log);
        _input = new LineEdit { PlaceholderText = "Message…", MaxLength = 256, Visible = false };
        _input.TextSubmitted += _ => SendCurrent();
        box.AddChild(_input);
    }

    private void SendCurrent()
    {
        var text = _input.Text.Trim();
        _input.Clear();
        Close();
        if (text.Length == 0) return;
        Relay(text);
    }

    public void SubmitText(string text)
    {
        text = ChatPolicy.Sanitize(text);
        if (text.Length == 0) return;
        Relay(text);
    }

    /// <summary>
    /// Sends locally-originated text either straight to the local log (if this
    /// process is the server) or over RPC to the server (if it isn't).
    ///
    /// Without a genuine, non-offline peer, this never attempts a relay at
    /// all — it just accepts the message locally. Left unguarded,
    /// Multiplayer.IsServer() would report true against the auto-attached
    /// OfflineMultiplayerPeer in a single-player/no-network run, and this
    /// method would take the "I am the server" branch for a session that was
    /// never established.
    /// </summary>
    private void Relay(string text)
    {
        if (!HasRealPeer()) { AcceptMessage(Multiplayer.GetUniqueId(), text); return; }
        if (Multiplayer.IsServer()) AcceptMessage(Multiplayer.GetUniqueId(), text);
        else RpcId(1, nameof(RequestMessage), text);
    }

    /// <summary>
    /// Closes the chat input box and lifts gameplay-input suppression. The original
    /// subscribed this directly to a host session's match-ended event
    /// (<c>SessionManager.Instance.MatchEnded += CloseInput</c>); that subscription is
    /// cut — call <c>TextChatManager.Instance.Close()</c> yourself when a match ends
    /// (same pattern ConnQualityKit uses for its own <c>Reset()</c>). Safe to call at
    /// any time. The suppression-lift always runs, even headless / before the UI has
    /// ever built, so a host that calls this on match end can rely on gameplay input
    /// being un-suppressed regardless of whether the chat box was ever opened.
    /// </summary>
    public void Close()
    {
        if (_input != null)
        {
            _input.Visible = false;
            _input.ReleaseFocus();
        }
        _context?.SetGameplaySuppressed(false);
    }

    [Rpc(MultiplayerApi.RpcMode.AnyPeer, CallLocal = false,
        TransferMode = MultiplayerPeer.TransferModeEnum.Reliable, TransferChannel = 3)]
    private void RequestMessage(string text)
    {
        // The original gated this handler on RpcSecurity.RequireServer,
        // RpcSecurity.RequireKnownSender and an RpcRateLimiter instance —
        // all three now live in this library's own RpcGuardKit module.
        // Depending on RpcGuardKit here would be the exact
        // library-references-library mistake the coupling rule forbids, so
        // the minimal slice of guard logic this handler actually needs — "is
        // this really the server," "does a sender id resolve," and a
        // fixed-window rate check — is duplicated inline instead of
        // referenced (same call RpcGuardKit and ConnQualityKit each made
        // porting this exact source file). RequireServer's own offline-peer
        // fix is folded into HasRealPeer() above.
        //
        // Minimal slice of RpcGuardKit.RpcRateLimiter, duplicated rather than
        // referenced (the spec forbids inter-module dependencies). Deliberate
        // omission: Forget(peerId) — this module has no disconnect hook, so
        // _rateWindows entries accumulate one per peer for the process
        // lifetime. See README porting caveats.
        if (!(HasRealPeer() && Multiplayer.IsServer()))
        {
            Log.Warn($"Rejected {nameof(RequestMessage)}: handler is not running on the server");
            return;
        }
        var sender = Multiplayer.GetRemoteSenderId();
        if (sender <= 0)
        {
            Log.Warn($"Rejected {nameof(RequestMessage)}: unable to resolve a remote sender");
            return;
        }
        if (_context is not { ChatAllowed: true })
        {
            Log.Warn($"Rejected {nameof(RequestMessage)} from peer {sender}: chat not allowed");
            return;
        }
        if (!AllowMessage(sender, nameof(RequestMessage), 5, 4000))
        {
            Log.Warn($"Rejected {nameof(RequestMessage)} from peer {sender}: rate limit exceeded");
            return;
        }
        AcceptMessage(sender, text);
    }

    /// <summary>Fixed-window per-(peer, action) rate check — the minimal slice of
    /// RpcGuardKit's RpcRateLimiter this handler needs, duplicated rather than referenced.
    /// Deliberately omits RpcRateLimiter.Forget(peerId): see the provenance comment
    /// on RequestMessage above and the README porting caveats.</summary>
    private bool AllowMessage(long peerId, string action, int maximum, long windowMs)
    {
        if (maximum <= 0 || windowMs <= 0) return false;
        var now = (long)Time.GetTicksMsec();
        var key = (peerId, action);
        if (!_rateWindows.TryGetValue(key, out var window) || now - window.StartedMs >= windowMs)
        {
            _rateWindows[key] = (now, 1);
            return true;
        }
        if (window.Count >= maximum) return false;
        _rateWindows[key] = (window.StartedMs, window.Count + 1);
        return true;
    }

    private void AcceptMessage(long peerId, string text)
    {
        if (_context != null && !_context.IsKnownPeer(peerId)) return;
        text = ChatPolicy.Sanitize(text);
        if (text.Length == 0) return;
        var name = _context?.DisplayNameFor(peerId) ?? $"Peer {peerId}";
        Append(peerId, name, text);
        // Only broadcast if a genuine peer could possibly be listening — see Relay()'s doc comment.
        if (HasRealPeer()) Rpc(nameof(ReceiveMessage), peerId, name, text);
    }

    [Rpc(MultiplayerApi.RpcMode.Authority, CallLocal = false,
        TransferMode = MultiplayerPeer.TransferModeEnum.Reliable, TransferChannel = 3)]
    private void ReceiveMessage(long peerId, string name, string text) => Append(peerId, name, text);

    private void Append(long peerId, string name, string text)
    {
        EmitSignal(SignalName.MessageReceived, peerId, name, text);
        if (!ClientUiEnabled || _log == null) return;
        _log.AppendText($"[color=#8fd3ff]{ChatPolicy.EscapeBbCode(name)}[/color]: " +
                        $"{ChatPolicy.EscapeBbCode(text)}\n");
        _log.ScrollToLine(Mathf.Max(0, _log.GetLineCount() - 1));
    }
}
