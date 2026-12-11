# ChatKit (Godot C# addon)

Session text chat for Godot 4 / C#: a pure sanitize/length/escape policy,
separated from the `CanvasLayer` autoload that relays messages over RPC and
draws a small reusable log + input HUD. Dependency-free — only `using Godot`
/ `System` / `System.Collections.Generic`, and every `.Instance` reference is
to the module's own singleton.

## Files

| File | Role |
|------|------|
| `TextChatManager.cs` | `ChatPolicy` (pure statics: `MaxLength`, `Sanitize`, `EscapeBbCode`) and `TextChatManager : CanvasLayer` (the autoload). |
| `IChatContext.cs` | `IChatContext` — the seam a host attaches to supply session gating, peer-roster and display-name lookups, and gameplay-input suppression. New in this module; see Porting caveats. |
| `Log.cs` | Minimal `GD.PushWarning` shim, tagged `[ChatKit]`. Used by the RPC guard checks `RequestMessage` duplicates in-line (see below) — it ships because it's called. |

## Install

```bash
git submodule add git@repo.billbert.co:artifactory/ChatKit.git addons/ChatKit
```

Submodule only: do not copy or edit the kit's files. If you already committed the
folder inline, `git rm -r --cached addons/ChatKit` first; `git submodule add`
refuses a path that is already in the index.

## Wiring

Register the autoload in `project.godot`:

```ini
[autoload]
TextChatManager="*res://addons/ChatKit/TextChatManager.cs"
```

Then attach a context that tells the chat who is in the session:

```csharp
using Godot;
using ChatKit;

public partial class Main : Node, IChatContext
{
    public bool ChatAllowed => true;
    public bool IsKnownPeer(long peerId) => true;
    public string DisplayNameFor(long peerId) => $"Player {peerId}";
    public void SetGameplaySuppressed(bool suppressed) => SetProcessUnhandledInput(!suppressed);

    public override void _Ready()
    {
        var chat = TextChatManager.Instance;   // the autoload printed "[ChatKit] live"
        chat.AttachContext(this);
        chat.MessageReceived += (peerId, name, text) => GD.Print($"{name}: {text}");
    }
}
```

Running the game prints `[ChatKit] live` once, from the autoload's `_Ready`.
Call `TextChatManager.Instance.Close()` when a match ends.

## Setup

1. Install the submodule (see Install).
2. Register the autoload **script-first** (it's a single `CanvasLayer` with
   no scene) in `project.godot`:
   ```ini
   [autoload]
   TextChatManager="*res://addons/ChatKit/TextChatManager.cs"
   ```
3. Attach a context: `TextChatManager.Instance.AttachContext(yourContext)`.
   Without one attached, the module stays inert but safe rather than
   throwing — see "Inert without a context" below.
4. Call `TextChatManager.Instance.Close()` when your session's match ends,
   to close the chat box and lift gameplay-input suppression. See
   "Match-ended cleanup" below.

`TextChatManager._UnhandledInput` opens the chat box on a raw `Key.Enter`
keypress — it does **not** read an InputMap action name, so no
`project.godot` `[input]` entry is needed for it (unlike some other modules
in this library that do expect one).

## API

```csharp
using ChatKit;

// Pure policy — no Node, no engine, testable off-engine:
string safe = ChatPolicy.Sanitize(untrustedText);      // trim, collapse CRLF/CR/LF to spaces, truncate to MaxLength
string displayed = ChatPolicy.EscapeBbCode(safe);       // neutralise [ and ] so it can't inject BBCode tags

// The autoload half, once registered and given a context:
TextChatManager.Instance.AttachContext(myContext);
TextChatManager.Instance.SubmitText("hello");            // local UI or programmatic submit
TextChatManager.Instance.MessageReceived += (peerId, name, text) => { /* ... */ };  // see below
bool typing = TextChatManager.IsTyping;                   // true while the chat input has focus

// Call when a match/session ends to close chat and lift gameplay-input suppression:
TextChatManager.Instance.Close();
```

`MessageReceived(long peerId, string senderName, string text)` is a Godot
`[Signal]`, so GDScript and the editor's connect panel can reach it. Every
parameter is a primitive Godot can marshal, so nothing is flattened and no
typed C# counterpart is needed — Godot's source generator emits a C# event
of the same name and signature, which is what the `+=` line above binds to.

## `IChatContext`

```csharp
public interface IChatContext
{
    bool ChatAllowed { get; }
    bool IsKnownPeer(long peerId);
    string DisplayNameFor(long peerId);
    void SetGameplaySuppressed(bool suppressed);
}
```

## Porting caveats

`ChatPolicy` is pure and unit-testable off the engine; the `Node` only
relays. The host supplies an `IChatContext` covering session gating, peer
roster and display names, and gameplay-input suppression — **three** host
singletons in the original (`SessionManager.Instance`,
`LocalInputContext.Instance`, `PlayerIdentityService.Instance`) collapsed
into **one** seam. Without a context attached the module is inert but safe
(see below), never throws.

**The catalog undercounted the coupling.** The row listed `SessionManager.Instance`
×5, `LocalInputContext.Instance` ×2 and `PlayerIdentityService.Instance` ×1 —
eight references. The source actually has `SessionManager.Instance` at five
call sites plus three separate references to `SessionManager.SessionState`
*as a type* (the `RequireState` call's parameter and two `allowed` enum
values), and a call to `RpcSecurity.RequireState(...)` — `RpcSecurity` is
`RpcGuardKit`'s source, already shipped in this library. So two of the
"three singletons" the catalog's row half-credits are actually references to
modules the library already ships, not raw host types. Neither became a
dependency; both are handled below.

**All five `SessionManager.Instance` call sites, accounted for:**

| Source site | What it did | What replaced it |
|---|---|---|
| `TextChatManager.cs:53` (`_Ready`) | `SessionManager.Instance.MatchEnded += CloseInput;` | `TextChatManager.Close()` is now public; the host calls it itself on match end. See "Match-ended cleanup" below. |
| `:131` (`RequestMessage`, via `RpcSecurity.RequireState`) | Gated the relay on session state | `IChatContext.ChatAllowed` |
| `:144` (`AcceptMessage`) | `Players.ContainsKey(peerId)` | `IChatContext.IsKnownPeer(peerId)` |
| `:147` (`AcceptMessage`) | `Players.DisplayName(peerId)` | `IChatContext.DisplayNameFor(peerId)` |
| `:159` (`Append`) | `Players.TryGetValue(peerId, ...)`, feeding a mute lookup | Dropped — see "Muting was not ported" below |

**`IChatContext`'s shape differs from a naive 1:1 port of the three
singletons**, because two of `SessionManager`'s five call sites
(`Players.ContainsKey(peerId)` at the server-relay gate, and
`Players.TryGetValue(peerId, out var data)` feeding a mute lookup) query the
peer *roster*, not just a state flag. A single `ChatAllowed` boolean can't
express "is this peer known," so `IsKnownPeer(long peerId)` is a separate
member. The `TryGetValue` call is dropped entirely rather than kept — see
"Muting was not ported" below for why.

**`ChatAllowed` is checked only on the server-authoritative relay path**
(`RequestMessage`), matching the original: the original's `SessionManager`
state gate (`RequireState(..., Lobby, Loading, Playing)`) only ever guarded
the incoming-RPC handler, never a locally-submitted or locally-echoed
message. `IChatContext.ChatAllowed` preserves that placement rather than
gating everything, so a host's local echo/self-chat isn't newly restricted
by a rule the original never applied to it.

**`RpcSecurity.RequireServer` / `RequireKnownSender` / `Reject` and
`RpcRateLimiter` are duplicated inline, not referenced.** `RpcSecurity` is
`RpcGuardKit`'s source, and depending on `RpcGuardKit` here would be the
exact library-references-library mistake the coupling rule forbids (Task 5
hit the identical trap porting a different source file into `ConnQualityKit`
and resolved it the same way). The minimal slice `RequestMessage` actually
needs — "is this really the server," "does a sender id resolve," and a
fixed-window rate check — is duplicated as private helpers in
`TextChatManager.cs` instead. `RequireServer`'s original also implicitly
relied on `Multiplayer.IsServer()` alone; the duplicate folds in the
offline-peer fix (see below) directly. `RequireKnownSender`'s original also
checked `SessionManager.Instance.Players.ContainsKey(sender)` — a second,
host-specific coupling — which is dropped here for the same reason
`RpcGuardKit` and `ConnQualityKit` each dropped it porting this exact source
file: a peer id resolving at all (`sender > 0`) is what's left. A host
wanting "is this peer actually registered" on top of that composes it via
`IChatContext.IsKnownPeer`, which `AcceptMessage` still checks.

**Muting was intentionally not ported — neither sundering's model nor
3DMultiplayerTemplate's own.** The catalog row rates sundering's mute model
(`ChatMuteList` + `ChatRateLimiter`) above 3DMultiplayerTemplate's, but this
row extracts 3DMultiplayerTemplate's source, whose `Append` also had its own
mute check: `PlayerIdentityService.Instance.IsMuted(PlayerIdentity.FromDictionary(...))`,
backed by a per-player `user://social_profile.cfg`. Porting *that* would mean
either depending on a host identity/config system this module has no
business knowing about, or reimplementing a persistent per-player mute store
inline — far more than "the minimal slice" the `RpcSecurity` precedent calls
for. It's dropped outright: `Append` no longer suppresses any message, so
`ChatKit` delivers everything it accepts. **Muting is not covered by this
module.** A consumer wanting it should filter in its own `MessageReceived`
subscriber and, if the built-in HUD's own log needs to
respect it too, fork `Append` or add mute state as a host-side policy layered
on top — this module doesn't provide a hook for it. Treat this as an
explicit gap, not an oversight to assume is handled.

**The inlined rate limiter has no eviction path.** `_rateWindows` (the
`(peerId, action) -> (windowStart, count)` table `AllowMessage` reads and
writes) is a duplicated slice of `RpcGuardKit.RpcRateLimiter` — see the
provenance comment on `RequestMessage` — but the duplicate omits
`RpcRateLimiter.Forget(peerId)`. This module owns no disconnect hook to call
it from, so an entry is created for every peer that ever sends a chat message
and is never removed: entries accumulate one per peer for the process
lifetime. On a short-lived session this is noise; on a long-running dedicated
server that never restarts, it is a slow, unbounded memory leak proportional
to total distinct peers seen across the server's lifetime, not concurrent
peers. A host that cares should evict on its own disconnect signal (e.g. by
forking `AllowMessage`/`_rateWindows` or layering an equivalent check
upstream) — this module doesn't provide the hook.

**Match-ended cleanup: `Close()` is public because the original subscribed
directly to a host session's match-ended event**
(`SessionManager.Instance.MatchEnded += CloseInput`, the fifth
`SessionManager.Instance` call site — see the table above). That subscription
is cut; call `TextChatManager.Instance.Close()` yourself when a match ends
(the same pattern `ConnQualityKit` uses for its own `Reset()`). Skipping this
call is a real behavioural regression, not a cosmetic one: without it, a chat
box a player opened before the match ended stays open and gameplay input
stays suppressed indefinitely, with no way to recover short of forking the
module. `Close()`'s suppression-lift (`_context?.SetGameplaySuppressed(false)`)
always runs — even headless, even if the chat UI was never built — so a host
that calls it on every match end can rely on gameplay input being
un-suppressed regardless of whether chat was ever opened that match.

**Inert without a context.** `TextChatManager.AttachContext` is optional; the
module never throws for lacking one. Without a context: `RequestMessage`
(the server-authoritative relay handler) rejects every incoming request
outright, since `_context is not { ChatAllowed: true }` is true for a null
context. Locally-submitted/-accepted messages still work, falling back to a
`"Peer N"` display name and an unrestricted roster check (`AcceptMessage`
only consults `IsKnownPeer` when a context is actually attached). This makes
the module smoke-testable with zero configuration, per the library's
"can't require setup before it can even be constructed" rule.

### The `OfflineMultiplayerPeer` trap

Godot 4.6 auto-attaches an `OfflineMultiplayerPeer` to every `SceneTree`, so
`Multiplayer.HasMultiplayerPeer()` and `Multiplayer.IsServer()` both report
`true` even with no real peer connected. This module relays chat over RPC, so
the trap applies to two decision points, both fixed with the same
`Multiplayer.MultiplayerPeer is not null and not OfflineMultiplayerPeer`
exclusion (`HasRealPeer()`) `NetClockKit`, `RpcGuardKit` and `ConnQualityKit`
each use for their own instance of this trap:

- **`Relay()`** (backing both `SubmitText` and the local UI's Enter-to-send):
  the original chose "am I the server" vs. "RPC the server" purely on
  `Multiplayer.IsServer()`. Left unguarded, a single-player/no-network run
  would take the "I am the server" branch and then `Rpc()` out to a session
  that was never established. Now, without a genuine non-offline peer, the
  message is accepted locally directly — no server/client branch is taken at
  all, and no RPC is attempted.
- **`AcceptMessage`**'s broadcast (`Rpc(nameof(ReceiveMessage), ...)`) is
  gated on the same `HasRealPeer()` check, so a locally-accepted message
  never even attempts to go out over RPC without a real peer to receive it.
- **`RequestMessage`**'s server-authority guard (the duplicated
  `RequireServer` slice) folds the same exclusion into `HasRealPeer() &&
  Multiplayer.IsServer()`.

**One site does *not* need the fix and doesn't have it:** `_UnhandledInput`'s
original `!Multiplayer.HasMultiplayerPeer()` early-out (now removed
entirely) only ever gated whether the chat *input box* could be opened at
all — it makes no authority decision and attempts no relay, so treating a
solo/no-network run as able to open its own chat box locally is harmless (and
arguably correct: you can type to yourself before anyone else joins your
lobby). It's also moot in the headless builds this module is smoke-tested
in: the very next condition in that method already bails out on
`DisplayServer.GetName() == "headless"` before any peer state is consulted.

The demo's smoke harness covers this directly: with an `IChatContext`
attached but still no real multiplayer peer, `SubmitText` neither throws nor
silently drops the message — it's delivered locally via `MessageReceived`,
proving the "no real peer" branch takes the safe local-accept path instead
of pretending to relay. A second assertion covers `Close()`: with the
context's suppression flag set to simulate an open chat box, calling
`TextChatManager.Instance.Close()` and observing the flag flip back to
`false` proves the match-ended cleanup path actually reaches the context,
not just that it doesn't throw.

**Not exercised by the demo:** the chat-open/close *UI* path specifically
(`_UnhandledInput`'s `Key.Enter` handling), because `_UnhandledInput` is a
no-op in headless builds (the `DisplayServer.GetName() == "headless"`
early-out) — `Close()`'s effect on the attached context *is* covered, as
described above, just not by way of that UI path. Also not exercised:
`RequestMessage`'s server-authority/rate-limit/known-sender guards, which
need a real connected peer to receive an actual RPC call — the same honest
gap `RpcGuardKit`'s own README discloses for its analogous checks. Verify
these in a windowed, networked build of your own project.
