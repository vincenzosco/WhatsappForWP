using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using WhatsappApp.Protocol;
using WhatsappApp.Protocol.Client;
using WhatsappApp.Protocol.Media;
using WhatsappApp.Protocol.Signal;
using WhatsappApp.Protocol.Transport;
using WhatsappApp.Protocol.WaProto;
using WhatsappApp.Protocol.WABinary;

namespace WhatsappApp.Services
{
    /// <summary>
    /// The answer to asking WhatsApp for somebody's picture.
    ///
    /// Why a value and not a `byte[]` with an exception: two of the three answers are
    /// ordinary and not faults. `Refused` is the server answering `iq type="error"` - a LID
    /// it will not draw, a contact who hid theirs - and `NoSession` is the chat list's pass
    /// asking before the login has happened. Read as exceptions they cost two first-chance
    /// throws per refusal and one per row before the login, and the debugger prints every
    /// one of them. `Jpeg` is null for both, which is what the callers already draw.
    /// </summary>
    public sealed class AvatarAnswer
    {
        /// <summary>The JPEG, or null when there is no picture to draw.</summary>
        public byte[] Jpeg;

        /// <summary>No account yet: nothing was asked, and the caller should wait for the login.</summary>
        public bool NoSession;

        /// <summary>The server answered with an error: this chat has no picture to give.</summary>
        public bool Refused;
    }

    /// <summary>
    /// This phone's account, brought online: the login that follows a pairing, and the
    /// reading that keeps the connection a connection.
    ///
    /// It is a service rather than part of a page: pairing and starting the app are
    /// two different moments that need the same thing. `PairPage` has just written an
    /// account and the app has to come online with it; `App.OnLaunched` finds an account
    /// from a previous run and has to come online with that one. Both of them are the same
    /// call, and neither of them owns a socket loop.
    ///
    /// What the device taught (2026-10-10, Lumia): the pairing handshake is complete -
    /// `pair-success` verified against the ADV secret and the account signature, the device
    /// signed, the account written - and the phone that scanned the code still answered
    /// `Impossibile collegare il dispositivo`, because nothing ever logged in with what had
    /// just been written. `whatsmeow` says the same thing in its own way: `expectDisconnect`
    /// after the signature, then a *new* connection with the login payload.
    ///
    /// What it does not do yet, and Task 6 owns: the nodes the server pushes after the
    /// login are logged and not interpreted (the conversations, the message backlog), and
    /// presence waits for a push name the pairing of a personal account does not carry.
    /// </summary>
    public sealed class NativeConnection
    {
        private static NativeConnection _instance;

        public static NativeConnection Instance
        {
            get
            {
                if (_instance == null) _instance = new NativeConnection();
                return _instance;
            }
        }

        private readonly CredentialStore _store = new CredentialStore(new NativeCredentialStorage());
        private readonly IRandomSource _random = new DeviceRandomSource();
        private readonly SeenMessages _seen = new SeenMessages(NativeChats.SeenLimit);
        private readonly NativeChats _chats = new NativeChats(NameCache.Book);

        /// <summary>
        /// The keys the primary has shared for its app state, in memory for this run.
        ///
        /// What they are for: the names saved in the primary's address book. They travel in
        /// the app state, encrypted, and a device without a key can read none of it - which is
        /// why the phone shares them when it links a device (`MessageProtocol.AppStateSyncKeyShare`)
        /// and why they are kept with the account between runs (`Credentials.AppStateKeys`).
        /// </summary>
        private readonly AppStateKeyset _appStateKeys = new AppStateKeyset();

        /// <summary>
        /// The group messages that arrived before the sender key of their member.
        ///
        /// A key and the message it belongs to are two stanzas, and the order they arrive in
        /// is the server's, not the sender's: a `skmsg` that lands first used to be refused
        /// and answered with a retry receipt, so it appeared only if the sender sent it again
        /// (`IncomingRefusal.WaitsForSenderKey`, answered by `IncomingMessage.ReadGroup`).
        /// It waits here instead, unacknowledged, and the next stanza that brings that key
        /// opens it (`RetryHeldAsync`).
        /// </summary>
        private readonly HeldGroupMessages _held = new HeldGroupMessages();

        /// <summary>The answers this client is waiting for, by the id of the query it sent.</summary>
        private readonly Dictionary<string, TaskCompletionSource<BinaryNode>> _waiters =
            new Dictionary<string, TaskCompletionSource<BinaryNode>>();

        /// <summary>
        /// The queries whose refusal is an answer rather than a failure - the picture asks,
        /// where `iq type="error"` means "this chat has none to give" and a thrown exception
        /// only exists to be caught by the row that asked.
        /// </summary>
        private readonly HashSet<string> _refusalIsAnswer = new HashSet<string>();

        /// <summary>Trusted-contact tokens pushed by WhatsApp, keyed by their recipient JID.</summary>
        private readonly Dictionary<string, PrivacyToken> _privacyTokens =
            new Dictionary<string, PrivacyToken>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The messages this phone has written to the socket and the server has not yet
        /// acknowledged, by id.
        ///
        /// Why it is kept at all: an `<ack>` is the only thing on the wire that says the
        /// server has the message. Without this set the ack arrived, matched nothing and was
        /// dropped, so the bubble had to answer from the state of the socket - and on
        /// 2026-10-22 an operator watched a message that never left the phone sit there with
        /// a tick next to it. The id is what tells an ack for our message apart from an ack
        /// for one of our queries, which travels through the same branch.
        /// </summary>
        private readonly HashSet<string> _awaitingAck = new HashSet<string>();

        /// <summary>
        /// The call offers this run has sent, by the stanza id they went out with.
        ///
        /// Why a set of its own: `_awaitingAck` is the messages' - what the log calls "the
        /// server has message" - and a call offer is not a message. Two offers went out and
        /// the log had no line for either of them: whether the server took them was
        /// unknowable, which is why the next step was a guess. An ack that names one
        /// of these ids is the server answering, and it is now said out loud.
        /// </summary>
        private readonly HashSet<string> _offeredCalls = new HashSet<string>();

        /// <summary>
        /// Where each call's stanzas are addressed: the `to` the offer was built with. A call
        /// answers an address, not a person, and the one on the screen - the chat's row - can
        /// be the other spelling of it: the log of a call to MAMMA has the offer on
        /// `179585517920463@lid` and its terminate on `393492556507@s.whatsapp.net`, and the
        /// server answered `error="439"` to the second.
        /// </summary>
        private readonly Dictionary<string, string> _callJids = new Dictionary<string, string>();

        /// <summary>The call offers this run has already put in front of the user, by id.</summary>
        private readonly HashSet<string> _announcedCalls = new HashSet<string>();

        private readonly object _callCreatorGate = new object();
        private readonly Dictionary<string, string> _callCreators = new Dictionary<string, string>();
        private bool _resetForNewAccount;
        private const int MaxRememberedCallCreators = 16;

        /// <summary>
        /// Whether this is the first copy of this call in this run.
        ///
        /// The server re-sends what it has not been answered, and a phone that shows the same
        /// offer twice is a phone that rings twice for one call: the second copy is a line in
        /// the log and nothing else.
        /// </summary>
        private bool FirstTimeCall(string callId)
        {
            if (string.IsNullOrEmpty(callId)) return true;

            lock (_announcedCalls)
            {
                if (_announcedCalls.Count >= MaxAwaitingAck) _announcedCalls.Clear();
                return _announcedCalls.Add(callId);
            }
        }

        private void RememberCallCreator(string callId, string creatorJid)
        {
            if (string.IsNullOrEmpty(callId) || string.IsNullOrEmpty(creatorJid)) return;

            lock (_callCreatorGate)
            {
                if (_callCreators.ContainsKey(callId))
                {
                    _callCreators[callId] = creatorJid;
                    return;
                }

                if (_callCreators.Count >= MaxRememberedCallCreators) _callCreators.Clear();
                _callCreators.Add(callId, creatorJid);
            }
        }

        private string CallCreatorFor(string callId)
        {
            string creator;
            lock (_callCreatorGate)
            {
                if (!string.IsNullOrEmpty(callId) && _callCreators.TryGetValue(callId, out creator))
                    return creator;
            }

            throw new ProtocolException("the call " + callId + " has no creator to answer with");
        }

        private void ForgetCallCreator(string callId)
        {
            if (string.IsNullOrEmpty(callId)) return;
            lock (_callCreatorGate) _callCreators.Remove(callId);
        }

        /// <summary>
        /// Tells the server the stanza was read, which is what takes it out of the offline
        /// queue it is re-sent from.
        ///
        /// Fire and forget, like every send started from the read loop: a send that is waited
        /// for here is a socket that stops being read while it waits. The shape is the one the
        /// message path already uses (`IncomingMessage.Ack`): its own id back, to the JID it
        /// came from, with the stanza's tag as the class - `call`.
        /// </summary>
        private void AcknowledgeCall(BinaryNode node)
        {
            if (node == null || string.IsNullOrEmpty(node.Attrs["id"])) return;

            Guarded.RunGuarded("NativeConnection/ack a call", delegate
            {
                return SendSoonAsync(IncomingMessage.Ack(node));
            });
        }

        /// <summary>
        /// Refuses a call that ended before this device heard of it, so the caller's phone stops
        /// waiting for an answer it will never get.
        /// </summary>
        private void RefuseLateCall(CallSignal signal)
        {
            if (signal == null || string.IsNullOrEmpty(signal.From)) return;

            if (string.IsNullOrEmpty(signal.CallCreator))
            {
                Diag.Ok("native: cannot refuse late call " + signal.CallId + " without its creator");
                return;
            }

            Guarded.RunGuarded("NativeConnection/refuse a late call", delegate
            {
                return SendSoonAsync(CallSignaling.Reject(signal.CallId, signal.From,
                    signal.CallCreator, "timeout"));
            });
        }

        /// <summary>One stanza out, on a session opened for it: what a read-loop send needs.</summary>
        private async Task SendSoonAsync(BinaryNode node)
        {
            if (node == null) return;

            NativeSession session = OpenSession();
            await session.SendAsync(node);

            Diag.Ok("native: sent " + node.Tag + " " + node.Attrs["id"]
                + (string.IsNullOrEmpty(node.Attrs["class"]) ? "" : " (" + node.Attrs["class"] + ")")
                + " to " + node.Attrs["to"]);
        }

        /// <summary>Remembers a call offer, so its ack is read as the server's answer to it.</summary>
        private void KeepOfferedCall(string callId)
        {
            if (string.IsNullOrEmpty(callId)) return;

            lock (_offeredCalls)
            {
                if (_offeredCalls.Count >= MaxAwaitingAck) _offeredCalls.Clear();
                _offeredCalls.Add(callId);
            }
        }

        /// <summary>Whether this ack names a call offer, forgetting it either way.</summary>
        private bool TookOfferedCall(string id)
        {
            lock (_offeredCalls)
            {
                return _offeredCalls.Remove(id);
            }
        }

        /// <summary>Remembers where a call's stanzas go, under the call id.</summary>
        private void KeepCallJid(string callId, string jid)
        {
            if (string.IsNullOrEmpty(callId) || string.IsNullOrEmpty(jid)) return;

            lock (_callJids)
            {
                if (_callJids.Count >= MaxAwaitingAck) _callJids.Clear();
                _callJids[callId] = jid;
            }
        }

        /// <summary>
        /// Where a call's stanzas go, or null when the call was never offered from here - an
        /// incoming one answers the address its own offer named.
        /// </summary>
        private string CallJidFor(string callId)
        {
            if (string.IsNullOrEmpty(callId)) return null;

            lock (_callJids)
            {
                string jid;
                return _callJids.TryGetValue(callId, out jid) ? jid : null;
            }
        }

        /// <summary>Forgets where a call was addressed, when the call is over.</summary>
        private void ForgetCallJid(string callId)
        {
            if (string.IsNullOrEmpty(callId)) return;

            lock (_callJids)
            {
                _callJids.Remove(callId);
            }
        }

        // ── the calls this phone placed, and when ──────────────────────────────

        /// <summary>
        /// How long an unanswered offer waits before it is written again: once at five seconds,
        /// once ten seconds after that, inside the thirty a call is given to connect.
        ///
        /// Why the offer is repeated at all: a stanza the server drops and a peer whose phone
        /// never rang are the same silence at the caller - no `accept`, no `preaccept`, no
        /// `reject`, and a timeout line that says nothing about which of the two it was. The
        /// repetitions carry the same call id, so the peer's side reads them as one call, and
        /// the second copy is then the only thing that can turn the first hypothesis into a
        /// fact.
        /// </summary>
        private static readonly int[] OfferRepeatMs = new int[] { 5000, 10000 };

        /// <summary>
        /// A call this phone placed that nobody has answered: every offer stanza written for it
        /// and the elapsed time of every round. One at a time, because the app places one call at
        /// a time and a list would keep stanzas nobody is going to send.
        /// </summary>
        private sealed class PlacedCall
        {
            public string CallId;
            public string Jid;
            public long StartedMs;

            /// <summary>When the first node for this call came back, or zero.</summary>
            public long AnsweredMs;

            public readonly List<BinaryNode> Offers = new List<BinaryNode>();

            /// <summary>When each round went out, in milliseconds after the first.</summary>
            public readonly List<int> SentMs = new List<int>();
        }

        private readonly object _placedGate = new object();

        private PlacedCall _placed;

        /// <summary>Records the call being placed. A new call forgets the one before it.</summary>
        private void RememberPlacedCall(string callId, string jid)
        {
            var placed = new PlacedCall();
            placed.CallId = callId;
            placed.Jid = jid;
            placed.StartedMs = NowMilliseconds();
            placed.SentMs.Add(0);

            lock (_placedGate) { _placed = placed; }
        }

        /// <summary>Keeps one offer stanza, so a repeat sends the same one and not a new one.</summary>
        private void RememberOffer(BinaryNode offer)
        {
            lock (_placedGate)
            {
                if (_placed == null) return;
                _placed.Offers.Add(offer);
            }
        }

        /// <summary>
        /// A node for a call this phone placed. The first one is the answer - whoever sent it,
        /// whether they accepted, refused or gave up - and the time it took is what separates a
        /// peer that took eight seconds from a peer that never heard the call.
        /// </summary>
        private void RememberAnswer(CallSignal signal)
        {
            if (signal == null || string.IsNullOrEmpty(signal.CallId)) return;

            lock (_placedGate)
            {
                PlacedCall placed = _placed;
                if (placed == null || placed.AnsweredMs != 0) return;
                if (!string.Equals(placed.CallId, signal.CallId, StringComparison.Ordinal)) return;

                placed.AnsweredMs = NowMilliseconds();

                Diag.Ok("native: the call " + placed.CallId + " came back "
                    + (placed.AnsweredMs - placed.StartedMs) + " ms after its first offer, as "
                    + signal.Kind
                    + (string.IsNullOrEmpty(signal.Reason) ? "" : " reason " + signal.Reason));
            }
        }

        /// <summary>
        /// Writes the offer again while nobody has answered it, and stops the moment the call is
        /// answered, ended or replaced - the sender's own clock, at the intervals above.
        /// </summary>
        private async Task RepeatOffersAsync(string callId)
        {
            for (int round = 0; round < OfferRepeatMs.Length; round++)
            {
                await Task.Delay(OfferRepeatMs[round]);

                List<BinaryNode> offers;
                int elapsed;

                lock (_placedGate)
                {
                    PlacedCall placed = _placed;
                    if (placed == null || placed.Offers.Count == 0) return;
                    if (!string.Equals(placed.CallId, callId, StringComparison.Ordinal)) return;
                    if (placed.AnsweredMs != 0) return;

                    offers = new List<BinaryNode>(placed.Offers);

                    elapsed = (int)(NowMilliseconds() - placed.StartedMs);
                    placed.SentMs.Add(elapsed);
                }

                NativeSession session = OpenSession();
                for (int i = 0; i < offers.Count; i++)
                {
                    await session.SendAsync(offers[i]);
                }

                Diag.Ok("native: the offer for the call " + callId + " goes again, " + elapsed
                    + " ms after the first, to " + offers.Count + " device(s)");
            }
        }

        /// <summary>
        /// The line an unanswered call owes the log: how long it waited, how many rounds of the
        /// offer went out and when, and that nothing came back for it. Without it the log says
        /// "reason timeout" and leaves the reader to guess which half of the call failed.
        /// </summary>
        private void ForgetPlacedCall(string callId)
        {
            lock (_placedGate)
            {
                PlacedCall placed = _placed;
                if (placed == null) return;
                if (!string.Equals(placed.CallId, callId, StringComparison.Ordinal)) return;

                _placed = null;

                // An answered call needs no explanation here: what it did after the answer is
                // what `StopCallMedia` writes down.
                if (placed.AnsweredMs != 0) return;

                string times = "";
                for (int i = 0; i < placed.SentMs.Count; i++)
                {
                    if (i > 0) times = times + ", ";
                    times = times + placed.SentMs[i] + " ms";
                }

                Diag.Ok("native: the call " + placed.CallId + " to " + placed.Jid
                    + " ended with no answer after " + (NowMilliseconds() - placed.StartedMs)
                    + " ms: its offer was written " + placed.SentMs.Count + " time(s) (at "
                    + times + "), " + placed.Offers.Count
                    + " stanza(s) a time, and no call node for it ever came back");
            }
        }

        /// <summary>A monotonic count of milliseconds for the times above (the socket's own).</summary>
        private static long NowMilliseconds()
        {
            return DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
        }

        /// <summary>
        /// The last device list the server gave for an address, kept for the send that asks
        /// again while the server is slow.
        ///
        /// Why it is needed: the device list is one of the questions in front of the write, and
        /// the budget now gives it three seconds. Who a person's devices are does not change
        /// between two messages, so an answer from a moment ago is the honest fallback - a send
        /// that fails because the list was slow is a message the person has to write twice.
        /// </summary>
        private readonly Dictionary<string, BinaryNode> _lastDevices = new Dictionary<string, BinaryNode>();

        /// <summary>How many device lists are remembered before the map starts again.</summary>
        private const int MaxRememberedDevices = 64;

        /// <summary>
        /// The UDP port call media is offered on, and the socket that holds it.
        ///
        /// Why a socket and not a number: a candidate names a port the other phone will send
        /// to, and a port nobody holds is a call whose media goes to a closed door. This is the
        /// port and not yet the media: nothing reads what arrives (the audio path is the work
        /// the design doc lists as still missing), but the address in the offer is real.
        /// </summary>
        private WhatsappApp.Protocol.Transport.CallMediaSocket _callMediaSocket;

        private int _callMediaPort;

        /// <summary>
        /// The call whose relay candidates were already probed, so duplicate signaling does
        /// not repeat the reachability checks or latency reports.
        /// </summary>
        private string _relayProbeCall;

        /// <summary>Serializes candidate probes so duplicate call events cannot race.</summary>
        private readonly object _relayGate = new object();

        /// <summary>
        /// How long one relay is given to answer a probe. A call is ringing while these run,
        /// and a relay silent for this long is one this phone should not wait for.
        /// </summary>
        private const int RelayProbeTimeoutMs = 1200;

        /// <summary>
        /// How many local candidates the last offer or answer carried. The socket knows its own
        /// traffic but not this: the addresses are gathered in `CallCandidatesAsync` and written
        /// into a stanza, and a screen that says "0 candidates" when the stanza had two would be
        /// describing the wrong side of the call.
        /// </summary>
        private int _callCandidateCount;

        /// <summary>
        /// The path of the call that is up, attached to the socket above, or null when no call
        /// has media running. One at a time: a second call is refused while the first is up, so
        /// this is also the thing a new call replaces.
        /// </summary>
        private CallTransport _callMedia;

        /// <summary>
        /// The call key of the call this phone placed, kept until its media starts.
        ///
        /// Why not with the offer: the callee's certificate fingerprint arrives in the `accept`,
        /// and a DTLS client built before it could only be one that pins nothing. The key waits
        /// for that node.
        /// </summary>
        private byte[] _callKeyForMedia;

        /// <summary>
        /// The call key of a call this phone is **answering**, opened from the offer's `<enc>`,
        /// and the call it belongs to.
        ///
        /// Why it is kept: the key arrives with the offer, but the media cannot start there - the
        /// caller opens the handshake only after this phone's `accept`, which is also the node
        /// that gives the caller the address to open it on. The key waits for that answer.
        /// </summary>
        private byte[] _incomingCallKey;

        private string _incomingCallId;
        private CallSignal _incomingCallSignal;

        /// <summary>
        /// The pre-key responder exchange while it is still running. Accept waits for this
        /// task so a fast tap cannot send an answer for a key this device has not opened.
        /// </summary>
        private System.Threading.Tasks.Task _incomingKeyTask;

        /// <summary>
        /// The certificate this side signs a media handshake with, or null before it made one.
        /// It is what an `accept` names the fingerprint of.
        /// </summary>
        private DtlsIdentity _callMediaIdentity;

        /// <summary>
        /// The same ids in the order they were written, so an overflow forgets the oldest
        /// one instead of the whole table: emptying it dropped the ids of messages still
        /// waiting for their ack, and their ack then matched nothing - the bubble went to
        /// "failed" after twenty seconds for a message the server had taken. Entries left
        /// behind by an ack are dropped at the next send, so this does not grow on its own.
        /// </summary>
        private readonly Queue<string> _ackOrder = new Queue<string>();

        /// <summary>
        /// How many unanswered ids are remembered before the oldest one is forgotten. A
        /// phone sends a handful of messages per minute; this is the ceiling that keeps a
        /// phone that sent thousands into a server that never answered from growing a set
        /// forever.
        /// </summary>
        private const int MaxAwaitingAck = 200;

        /// <summary>
        /// The calls the history has brought, since the app opened.
        ///
        /// They are not asked for and they cannot be: WhatsApp puts the call log in the
        /// history sync (`HistorySync.callLogRecords`, field 13), which is why a call made
        /// while the phone was off is here the next time the app opens. What this holds is
        /// therefore the answer to "what has arrived", and `ScanCallsAsync` is that answer
        /// re-told to whoever just opened the page.
        /// </summary>
        private IList<CallLogEntryModel> _calls = new List<CallLogEntryModel>();

        /// <summary>
        /// The statuses that have arrived, since the app opened, newest first.
        ///
        /// They come from two places and hold the same shape either way: the history sync
        /// carries a `status@broadcast` conversation with the last day's updates in it, and a
        /// status posted while the app is open arrives as a live message. Ids are what keeps
        /// the history's re-sent chunks from showing the same update twice.
        /// </summary>
        private IList<StatusPost> _statuses = new List<StatusPost>();

        private NativeSession _session;

        /// <summary>Set when a login completes on the open socket, and cleared when that socket ends.</summary>
        private bool _loggedIn;

        private Credentials _account;
        private ISessionStorage _storage;
        private Task<ISessionStorage> _storageOpening;
        private PreKeyStore _preKeys;
        private SessionStore _sessions;
        private bool _running;

        /// <summary>
        /// The run of the loop that is alive, so a restart can wait for it instead of
        /// starting a second login beside it (see <see cref="RestartAsync"/>).
        /// </summary>
        private Task _loop;

        /// <summary>
        /// Which run of the loop is the current one. A restart bumps it so the loop that
        /// is still leaving knows it has been replaced and stops instead of retrying
        /// beside the new one (see <see cref="RestartAsync"/>).
        /// </summary>
        private int _generation;
        private DateTime _lastNode;

        private NativeConnection()
        {
            Status = "no account opened yet";

            // The protocol core says what it cannot model through the seam the app owns:
            // the log is where a real call becomes the capture the relay dialog is read from.
            CallWireProfile.WireLog = Diag.Ok;

            // And the id a call stanza goes out under: the reference gives every verb a
            // generated id, and this app already generates the ones its messages carry.
            CallSignaling.NewStanzaId = NewCallId;
        }

        /// <summary>True while an account is open. False before a login and after the end of one.</summary>
        public bool IsConnected
        {
            get
            {
                NativeSession session = _session;
                return session != null && session.IsOpen;
            }
        }

        /// <summary>
        /// True once this account's login has completed on the open socket.
        ///
        /// Why it is not `IsConnected`: the session is opened before the login begins and
        /// stays open while it runs, so `IsConnected` answers yes for a socket that no
        /// account has finished logging in on. A caller that wants something the account
        /// owns - a chat's full picture, for one - needs the second answer, and used to
        /// learn the difference from a `ProtocolException`: `there is no open account to
        /// send on`, in `PinnedTile/picture` at every start ().
        /// </summary>
        public bool IsLoggedIn
        {
            get
            {
                NativeSession session = _session;
                return _loggedIn && session != null && session.IsOpen;
            }
        }

        private string _status = "";

        /// <summary>
        /// The last thing that happened, in the client's own words: the Diagnostics page
        /// shows it, the account screen shows it, and the bar on the chat list reads it to
        /// know whether the socket is up.
        ///
        /// Every assignment goes through this setter, because those screens are **told**
        /// when it changes. It used to be an auto-property with an event nobody raised: a
        /// page that showed it would keep saying "connecting" for as long as it stayed
        /// open, however connected the client was.
        /// </summary>
        public string Status
        {
            get { return _status; }
            private set
            {
                if (_status == value) return;
                _status = value;

                var handler = ConnectionStatusChanged;
                if (handler != null) handler(this, value);
            }
        }

        /// <summary>
        /// This account's own JID, once it is open. It is what a message this phone sends is
        /// signed with, and what the pages show as "me".
        /// </summary>
        public string Jid
        {
            get
            {
                Credentials account = _account;
                return account == null ? null : account.Jid;
            }
        }

        /// <summary>
        /// The chats this client knows about, already ordered and de-duplicated. The store the
        /// pages bind reads it; nothing else should be a second source of the same list.
        /// </summary>
        public NativeChats Chats
        {
            get { return _chats; }
        }

        /// <summary>A chat row is new or has changed: the history brought it, or a message did.</summary>
        public event EventHandler<HistoryConversation> ChatArrived;

        /// <summary>A message this build cannot draw - a sticker, a poll, a contact card -
        /// arriving in a chat. The row takes the time and the place; the alert is this
        /// event, so the news travels even when the bubble cannot.</summary>
        public event EventHandler<IncomingMessage> AlertArrived;

        /// <summary>
        /// A chat that was keyed on a `@lid` is now keyed on its phone number. The pages that
        /// keep a row per JID (`DataService`, with its preferences and message collections)
        /// move theirs on this event.
        /// </summary>
        public event EventHandler<ChatMerge> ChatMerged;

        /// <summary>A message that has just arrived and is worth showing.</summary>
        public event EventHandler<HistoryMessage> MessageArrived;

        /// <summary>The server said the history is all here (`NativeChats.IsSyncComplete`).</summary>
        public event EventHandler<HistorySync> HistoryFinished;

        /// <summary>How far along the history sync is, as the server reports it (0-100).</summary>
        public event EventHandler<int> SyncProgress;

        /// <summary>The status line changed, for the screens that show it.</summary>
        public event EventHandler<string> ConnectionStatusChanged;

        /// <summary>
        /// The bytes of a media message, fetched and decrypted: a photo, a voice note, a
        /// document or a video, with the message it belongs to.
        /// </summary>
        public event EventHandler<MediaArrival> MediaArrived;

        /// <summary>
        /// The call log, every time a history sync brings more of it.
        /// </summary>
        public event EventHandler<IList<CallLogEntryModel>> CallsScanned;

        /// <summary>
        /// A status was posted: somebody else's update, from the history or live. It is the
        /// row, and the photo's bytes follow on <see cref="StatusMediaArrived"/> when it has
        /// one.
        /// </summary>
        public event EventHandler<StatusPost> StatusArrived;

        /// <summary>
        /// The bytes of a status, fetched and decrypted. `Jid` is the author and `Id` is the
        /// status message, because a status has no chat to be found in.
        /// </summary>
        public event EventHandler<MediaArrival> StatusMediaArrived;

        /// <summary>
        /// A receipt arrived for something this phone sent: the message was delivered, or it
        /// was read.
        /// </summary>
        public event EventHandler<MessageStatusUpdate> MessageStatusChanged;

        /// <summary>
        /// Somebody took a message back. The stanza is a message like any other whose payload
        /// is the revoke, so it is read on the same loop and announced here; the row it names
        /// is the listener's to remove.
        /// </summary>
        public event EventHandler<MessageRevocation> MessageRevoked;

        /// <summary>How long a query the server never answers is waited for before it is given up on.</summary>
        public const int AnswerSeconds = 20;

        /// <summary>
        /// Where the questions in front of a send start counting.
        ///
        /// Why a clock and not one wait per question: three questions at `AnswerSeconds` each
        /// are the minute a message took to leave, and what has to be bounded
        /// is the whole wait in front of the stanza, not each part of it.
        /// </summary>
        private static SendBudget SendClock()
        {
            return SendBudget.Start(DateTime.UtcNow.Ticks);
        }

        /// <summary>
        /// What a question asked now may take of what is left, and never zero: a question with
        /// no deadline is not a question but a failure decided in advance.
        /// </summary>
        private static int SecondsIn(SendBudget budget)
        {
            return Math.Max(1, budget.SecondsLeft(DateTime.UtcNow.Ticks));
        }

        /// <summary>
        /// Opens the stored account, if there is one, and starts reading.
        ///
        /// Safe to call from more than one place - the startup and the page that just
        /// paired both call it - and a no-op when there is no account at all: an install
        /// with no session shows the QR, and a login attempt written into its log would
        /// only be noise.
        /// </summary>
        public void Start()
        {
            if (_running) return;

            if (!_store.HasSession)
            {
                Status = "no account stored";
                return;
            }

            _running = true;
            int generation = ++_generation;

            // The phone's notification channel comes up with the connection: the
            // registration is a login sentence, and a login with no channel uri in
            // hand would send none (see AnnounceClientStateAsync).
            PushChannel.Start();
            PushChannel.UriChanged += OnPushUriChanged;

            // The loop runs for the life of the process, and it answers for its own
            // fault: `Guarded` records what it cannot survive, so nobody has to await
            // it here - which is what the pragma is for (C# 5 will not let a `void`
            // method express this). The task is kept anyway, because a restart has to
            // know when the old login has actually left.
            _loop = Guarded.StartGuarded("NativeConnection/start", delegate
            {
                return RunAsync(generation);
            });
        }

        /// <summary>
        /// Closes whatever account is open and opens the stored one again: the
        /// "link a different account" path, where the credentials on disk have just
        /// changed under a loop that read them once.
        ///
        /// Why the generation: `Stop` only sets a flag, and the loop that is inside a
        /// `ReadAsync` reaches its end a moment later. Starting the next loop beside it
        /// would leave two logins on one account - the old one retrying on a socket it
        /// no longer has. A loop whose generation is no longer the current one stops
        /// instead of retrying, and does not touch `_running` on its way out.
        /// </summary>
        public async Task RestartAsync()
        {
            Stop();

            // `Stop` only asks the loop to end; the old login may still be inside its read,
            // and a second login started beside it is two sessions on one account - the
            // stale one replacing `_session` under every send. The loop's own task is what
            // says it has left. The wait is bounded, because a socket that does not answer
            // must not park the pairing that asked for the restart.
            Task loop = _loop;
            if (loop != null)
            {
                await Task.WhenAny(loop, Task.Delay(TimeSpan.FromSeconds(5)));
            }

            Start();
        }

        /// <summary>Clears process-held protocol data before logging into another account.</summary>
        public void ResetForNewAccount()
        {
            _resetForNewAccount = true;
        }

        /// <summary>
        /// Ends the connection on purpose. A background task is one check and not a
        /// session: without this the login loop would sit in its wait and keep the
        /// process alive until the system kills it.
        ///
        /// The flag is what the loop reads between attempts; closing the session is
        /// what ends the read that is happening now, and its failure is the loop
        /// leaving, not a fault.
        /// </summary>
        public void Stop()
        {
            _running = false;

            // A loop that is between attempts must not come back: the generation is what
            // it compares itself to (see RestartAsync).
            _generation++;

            NativeSession session = _session;
            if (session != null) session.Close();

            Status = "stopped on request";
            Diag.Ok("native: stopped on request");
        }

        /// <summary>
        /// The account, kept open: one login, the reading that follows it, and - when the
        /// connection ends for a reason that is not the account's death - the wait and the
        /// next login.
        ///
        /// Why the retry is a loop around the whole connection and not a `goto` inside the
        /// reader: everything the login set up (the noise handshake, the pre-key floor check,
        /// presence) has to happen again on a new socket, and the only thing that must not
        /// happen twice is clearing the account.
        /// </summary>
        private async Task RunAsync(int generation)
        {
            if (_resetForNewAccount)
            {
                _seen.Clear();
                _chats.Reset();
                _appStateKeys.Clear();
                _held.Clear();
                _calls = new List<CallLogEntryModel>();
                _statuses = new List<StatusPost>();
                _refusalIsAnswer.Clear();
                _privacyTokens.Clear();
                _awaitingAck.Clear();
                _ackOrder.Clear();
                _offeredCalls.Clear();
                _announcedCalls.Clear();
                lock (_callCreatorGate) _callCreators.Clear();
                lock (_lastDevices) _lastDevices.Clear();
                lock (_senderKeysSent) _senderKeysSent.Clear();
                lock (_groupsAsked) _groupsAsked.Clear();
                _identityMissingSaid = false;
                _resetForNewAccount = false;
            }

            Credentials account;
            try
            {
                account = _store.Load();
            }
            catch (ProtocolException error)
            {
                // HasSession said yes and the read said no: a store that changed under us,
                // and nothing to log in with.
                Diag.Failed("NativeConnection/load", error);
                Status = Diag.Describe(error);
                _running = false;
                return;
            }

            int attempt = 0;

            while (_running && generation == _generation)
            {
                NativeSession session = null;
                try
                {
                    session = new NativeSession(new WebSocketTransport(), new ProtocolLog(), _random);
                    _session = session;
                    Status = "logging in as " + account.Jid;

                    BinaryNode welcome = await session.LoginAsync(account, WhatsAppSocket.DefaultUrl);
                    RememberServerLid(account, welcome);

                    _account = account;
                    _loggedIn = true;
                    _lastNode = DateTime.UtcNow;
                    Status = "logged in as " + account.Jid;
                    Diag.Ok("native: logged in as " + account.Jid);

                    await AnnounceClientStateAsync(session);
                    await AdoptSignedPreKeyAsync(account);
                    await PublishPreKeysAsync(session, account);
                    await session.GoAvailableAsync(account.PushName);

                    // The primary's address book, as the app state carries it. Off the login's
                    // own path and not awaited: it is one more query on a socket that is
                    // already useful, and a sync that fails (or that has no key yet) must not
                    // hold up the reading of messages.
                    RememberStoredAppStateKeys(account);
                    Guarded.RunGuarded("NativeConnection/app state", delegate
                    {
                        return SyncAppStateAsync(session);
                    });

                    // The subjects of the groups this list already has. Until this ran only at
                    // the end of a sync, a device that had been linked for days had no sync to
                    // wait for and kept `Gruppo 1203.` for ever.
                    NameTheGroups();

                    Guarded.RunGuarded("NativeConnection/keepalive", delegate
                    {
                        return KeepAliveAsync(session);
                    });

                    // A connection that worked resets the patience: the next drop waits a
                    // second again, not the half minute an hour of retrying had reached.
                    attempt = 0;

                    await ReadAsync(session, account, generation);
                }
                catch (ClientRefusedException refused)
                {
                    // The server refuses the *client*, not the account: this loop that
                    // retried it every second was the "reconnect loop that never says
                    // why" its own comment warns about. There is nothing to retry until
                    // the client announces a version the server accepts, so the run stops
                    // and the sentence is the status.
                    Diag.Ok("native: " + refused.Message);
                    Status = refused.Message;
                    break;
                }
                catch (SessionRefusedException refused)
                {
                    // WhatsApp took this account away: the phone was unlinked from another
                    // device, the primary is gone, or it is banned. Keeping the account would
                    // put the app on a chat list that can never fill, so it is cleared and the
                    // run is flagged - which is what sends `StartDecision` back to the QR.
                    Diag.Ok("native: " + refused.Message);
                    Status = refused.Message;

                    SessionState.Expired = true;
                    _store.Clear();

                    break;
                }
                catch (Exception error)
                {
                    Diag.Failed("NativeConnection/connection", error);
                    Status = Diag.Describe(error);
                }
                finally
                {
                    if (session != null) session.Close();
                    if (ReferenceEquals(_session, session)) _session = null;

                    // The socket is gone, so is the login on it. Set before the status below,
                    // because that status is what a listener reads to decide whether there is
                    // an account to ask anything of.
                    if (!IsConnected) _loggedIn = false;
                }

                if (!_running || generation != _generation) break;

                attempt++;
                int delay = ConnectionPolicy.ReconnectDelaySeconds(attempt);
                Status = Status + " - retrying in " + delay + "s";
                Diag.Ok("native: " + Status);

                await Task.Delay(TimeSpan.FromSeconds(delay));
            }

            // Only the loop that is still the current one clears the flag: a restart
            // that already started another loop must not be stopped by this tail.
            if (generation == _generation) _running = false;
            Diag.Ok("native: the account is closed (" + Status + ")");
        }

        /// <summary>
        /// Reads until the connection ends. The liveness probe is answered before anything
        /// else is asked of the node, because an unanswered one is the server closing a
        /// connection it believes is dead - which is how the pairing of 2026-10-10 was lost.
        ///
        /// A node that is neither a probe nor a refusal is left to the tasks that interpret
        /// it (the classifier, the history sync, the message path); this loop owns only the
        /// two answers that stop it.
        /// </summary>
        private async Task ReadAsync(NativeSession session, Credentials account, int generation)
        {
            while (true)
            {
                // The loop shares the ui thread with the pages - the socket was opened
                // from it and every continuation comes back to it - so it hands the
                // thread back once per node. Without this line a burst the server sends
                // in one message (the backlog it answers `offline_batch` with) is one
                // uninterrupted piece of work, and the phone stops answering for as long
                // as the server keeps talking.
                await Task.Yield();

                Diag.Step("native: waiting for a frame");
                BinaryNode node = await session.ReadNodeAsync();
                _lastNode = DateTime.UtcNow;

                InboundKind kind = InboundRouter.Classify(node);
                Diag.Step("native: a " + kind + " frame (" + (node == null ? "no node" : node.Tag) + ")");

                if (kind == InboundKind.Probe)
                {
                    Diag.Ok("native: the server asked whether this connection is alive");
                    Diag.Step("native: answering the probe");
                    await session.AnswerProbeAsync(node);
                    continue;
                }

                if (kind == InboundKind.Refusal)
                {
                    string ended = NativeSession.Refusal(node);

                    if (ConnectionPolicy.AccountIsGone(node))
                    {
                        throw new SessionRefusedException("WhatsApp ended this account: " + ended);
                    }

                    throw new ProtocolException("the connection ended: " + ended);
                }

                // `node` can be null here - `InboundRouter.Classify` answers Ignored for a
                // read that produced nothing, which is what the log line above already
                // handles - and reading `Tag` off it tore down the connection for a frame
                // the loop only had to skip.
                if (kind == InboundKind.Ack || (kind == InboundKind.Ignored && node != null && node.Tag == "iq"))
                {
                    CompleteWaiter(node);

                    // The same `ack` that answers a query also answers a message this phone
                    // sent. It is offered to the messages first: an id nobody is waiting on
                    // is not a message of this run, and nothing happens.
                    if (kind == InboundKind.Ack) AnnounceAck(node);
                    continue;
                }

                // A call node is read before the message path and never inside it: the verb
                // is a child of the node, the node carries no ciphertext, and an offer that
                // arrives while a message is being decrypted is still a phone that must ring
                // now. Nothing here throws - `AnnounceCall` reads and reports.
                if (kind == InboundKind.Call)
                {
                    AnnounceCall(node);
                    continue;
                }

                if (kind == InboundKind.Receipt)
                {
                    AnnounceReceipt(node);
                    continue;
                }

                try
                {
                    if (kind == InboundKind.Message)
                    {
                        Diag.Step("native: reading message " + node.Attrs["id"]);
                        await ReadMessageAsync(session, account, node, generation);

                        // A stanza can be the one that brings a member's sender key, and
                        // with it the answer to a message of theirs that landed first.
                        await RetryHeldAsync(session, account, node, generation);
                        continue;
                    }
                }
                catch (Exception error)
                {
                    // One stanza that cannot be read is one stanza: a session dropped over a
                    // message nobody can decrypt would turn a single bad frame into a phone
                    // that cannot stay online. The failure is named with the id it carries.
                    // The answer to it - a retry receipt - is sent by ReadMessageAsync, where
                    // C# 5 allows the await (a catch block may not contain one).
                    Diag.Failed("NativeConnection/message", error);
                    continue;
                }

                if (kind == InboundKind.Notification)
                {
                    Diag.Step("native: reading a notification");

                    // The notification path is read for the same reason the message path is
                    // survived, with one exception: the refusal of this client is a version
                    // problem, and retrying it as a network one is a reconnect loop that never
                    // says why.
                    try
                    {
                        await ReadNotificationAsync(session, node);
                    }
                    catch (ClientRefusedException)
                    {
                        throw;
                    }
                    catch (Exception error)
                    {
                        Diag.Failed("NativeConnection/notification", error);
                    }

                    continue;
                }

                // The rest is named and not read yet: naming what arrived is what makes the
                // next device run's log worth reading, which is exactly what the run of
                // 2026-10-10 lacked.
                //
                // The tag is asked for the way the line above asks for it: this is the
                // branch a node that is *not there* falls into (`Classify` answers Ignored
                // for it), and reading `Tag` off it here was an exception in the one place
                // whose whole job is to survive the frame - which the loop above turns into
                // a closed socket and a new login.
                Diag.Ok("native: " + kind + " (" + (node == null ? "no node" : node.Tag)
                    + ") arrived, and nothing reads it yet");
            }
        }

        /// <summary>
        /// One `ib`/`notification` off the wire: the channel the server's bootstrap, its
        /// routing addresses and the two commands that decide whether this login continues
        /// all arrive on.
        ///
        /// Why it is read now and not only named: every start of the app on 2026-10-17
        /// logged `native: Notification (ib) arrived, and nothing reads it yet` and then lost
        /// the connection about two seconds later, four runs in a row - so the one frame that
        /// could say why was the frame the log did not name. The child's tag is what the
        /// reference dispatches on (`encrypt`, `mediaretry`, `server_sync`, `offline`,
        /// `edge_routing`, `downgrade_webclient` and the rest), so it is what this log names
        /// now, together with the node itself.
        ///
        /// Every notification that carries an `id` is acknowledged, which the reference does
        /// too, in the `finally` of its own handler (`Socket/messages-recv.js`,
        /// `handleNotification`): without it the server keeps the node and hands it back at
        /// the next login.
        /// </summary>
        private async Task ReadNotificationAsync(NativeSession session, BinaryNode node)
        {
            // The `ack` goes out **first**, and the reason is the language: C# 5 may not
            // await in a `catch`, so a notification whose reading throws could never be
            // acknowledged afterwards - and the acknowledgement is what stops the server
            // sending it again. An `ack` means "arrived", not "understood", so it is also
            // the honest answer for one this build does not read yet.
            //
            // What the server was made to repeat: the `privacy_token`,
            // `<notification. id="535878910" offline="1|2|4|11|12">`, the same node in
            // every backlog five times over, because nothing ever answered it.
            //
            // A node with no `id` - an `ib` carrying `offline`, `edge_routing`, `dirty` -
            // asks for no answer and is left alone.
            string ackId = node == null ? null : node.Attrs["id"];
            if (!string.IsNullOrEmpty(ackId))
            {
                try
                {
                    await session.SendAsync(IncomingMessage.Ack(node));

                    // Named, because the log otherwise shows only what arrived: `whatsapp:
                    // read <notification.>` is the way in, and there is no line for the
                    // way out. The id is what the server stops re-sending, so it is the one
                    // worth printing.
                    Diag.Step("native: acked notification " + ackId + " (" + node.Attrs["type"] + ")");
                }
                catch (Exception error)
                {
                    Diag.Failed("NativeConnection/notification-ack", error);
                }
            }

            string type = InboundRouter.NotificationType(node);
            string text = node == null ? "" : node.ToString();
            if (text.Length > 240) text = text.Substring(0, 240) + "...";

            Diag.Ok("native: a notification arrived (" + (type == null ? "no child" : type) + "): " + text);

            if (ClientState.IsClientRefusal(node))
            {
                // The server is refusing the *client*, not the account: the reference ends the
                // connection here with a multi-device mismatch. It is thrown so the loop's own
                // failure line carries the sentence - a retry on its own reads as a network
                // problem, and this is a version problem.
                throw new ClientRefusedException("the server refused this client: the multi-device " +
                    "upgrade is not available to the version this app announces (" + ClientState.Downgrade + ")");
            }

            if (type == ClientState.OfflinePreview)
            {
                // The server asks how much backlog this client wants; a client that answers
                // nothing is a client it has no size for.
                await session.SendAsync(ClientState.OfflineBatch());
                Diag.Ok("native: asked the server for " + ClientState.OfflineBatchCount + " message(s) of the backlog");
                return;
            }

            if (type == ClientState.Offline)
            {
                // The reference flushes its buffered events here: this is the last frame of
                // the bootstrap, so everything before it is this account's state.
                Diag.Ok("native: the server's backlog is over");

                // And if it is over with nothing in it, that is the answer to "why is the
                // screen empty": WhatsApp sends the history when the device is linked and
                // never again, so an account whose first sync was missed has to be linked
                // again to get it. The line exists so the next device run says which of the
                // two it is instead of showing a blank list.
                if (_chats.Rows.Count == 0 && !_chats.IsSyncComplete)
                {
                    Diag.Ok("native: the backlog ended with no chat and no history: this device has "
                        + "to be linked again to receive the history (WhatsApp sends it once, at the pairing)");

                    // It does not have to be linked again: this account can ask its own
                    // devices for the whole history whenever it wants
                    // (`FULL_HISTORY_SYNC_ON_DEMAND`), and a login that brought nothing is
                    // the moment to. The answer is the same history sync a pairing gets.
                    //
                    // Off the read loop: the send's own questions (`RequestAsync`) are
                    // answered by this very loop, and awaiting one here would be the loop
                    // waiting for itself - the trap `NameTheGroups` documents and escapes
                    // the same way.
                    Guarded.RunGuarded("NativeConnection/full history", delegate
                    {
                        return RequestFullHistoryAsync("the backlog had no history");
                    });
                }

                // The status day is the other half of what a link is supposed to bring, and the
                // one list a person checks in the morning was the one nothing named: with the
                // link the server sent sync type 5 and type 0 and no status
                // sync at all, so the tab opened on whatever the phone had kept. There is no
                // request to ask for it - the reference clients have none either - so the line
                // is what turns "gli stati non compaiono" into a fact about this login.
                if (_statuses.Count == 0)
                {
                    Diag.Ok("native: this login brought no status at all (no type 1 sync and nothing "
                        + "live): the day of updates is sent once, with the link, and this one had none");
                }

                return;
            }

            if (type == "tokens" || type == "privacy_token")
            {
                PrivacyToken pushed = PrivacyTokens.ReadNotification(node);
                if (pushed == null || string.IsNullOrEmpty(pushed.Jid))
                {
                    Diag.Ok("native: privacy token notification had no usable token");
                }
                else
                {
                    StorePrivacyToken(pushed, pushed.Jid);
                    Diag.Ok("native: stored privacy token for " + pushed.Jid);
                }
                return;
            }

            if (type == ClientState.EdgeRouting)
            {
                // The reference keeps these addresses in its credentials. This client has no
                // field for them yet, and the line is what makes that a decision rather than
                // an omission.
                Diag.Ok("native: the server sent the edge routing for this client, which is not stored yet");
                return;
            }
        }

        /// <summary>
        /// The account the server says it opened, when it says more than this phone stored.
        ///
        /// `success` carries the account's `lid`, and the reference writes it into its own
        /// credentials on every login (`@whiskeysockets/baileys`, `Socket/socket.js`, the
        /// `CB:success` handler: `creds.update`, `me.lid`). This client decides whether a
        /// stanza is this account's own copy by comparing its user against the number *and*
        /// the LID (`IncomingMessage.IsMine`), and the history sync is applied only when that
        /// answer is yes - so a LID the server hands out and this phone keeps the older one of
        /// would make the account's own sync look like a contact's and drop it.
        ///
        /// A save that fails is undone and named: a better LID is not worth the connection.
        /// </summary>
        private void RememberServerLid(Credentials account, BinaryNode welcome)
        {
            if (account == null || welcome == null) return;

            string lid = welcome.Attrs["lid"];
            if (string.IsNullOrEmpty(lid) || lid == account.Lid) return;

            string before = account.Lid;
            account.Lid = lid;

            try
            {
                _store.Save(account);
                Diag.Ok("native: the server's LID replaced " + (before == null ? "(none)" : before));
            }
            catch (Exception error)
            {
                account.Lid = before;
                Diag.Failed("NativeConnection/lid", error);
            }
        }

        /// <summary>
        /// The two sentences a companion owes the server the moment its login is answered:
        /// that it is active, and which session it is.
        ///
        /// Why the first one is not optional: `ClientPayload.Login` asks to be brought up
        /// **passively** (`passive` and `pull` are 1 in the payload this app sends), and the
        /// reference completes that login with `sendPassiveIq('active')` on the `success` node
        /// (`@whiskeysockets/baileys`, `Socket/socket.js`). A device that logs in and then says
        /// nothing stays the passive half of its own login - which is what the phone shows:
        /// the login, two `ib` nodes, and the server hanging up about two seconds later, at
        /// every start.
        ///
        /// A failure here is named and survived: a sentence the server did not get is worth a
        /// log line, and it is not worth ending a connection that may still carry the history.
        /// </summary>
        private async Task AnnounceClientStateAsync(NativeSession session)
        {
            try
            {
                await session.SendAsync(ClientState.PassiveIq(ClientState.Active, _random));
                Diag.Ok("native: the client is active (the passive iq went out)");

                DateTime now = DateTime.UtcNow;
                await session.SendAsync(ClientState.UnifiedSession(now));
                Diag.Ok("native: unified session " + ClientState.UnifiedSessionId(now));

                // The third sentence: where to push. The phone's own notification
                // channel, registered with the server like the client reference does
                // at every login (`AppState.SendPushConfig`): from here on the platform
                // shows arriving notifications by itself, even with this app closed.
                // No uri, no sentence - the next login with one sends it.
                Uri pushUri = PushChannel.ChannelUri;
                if (pushUri != null)
                {
                    CultureInfo ui = CultureInfo.CurrentUICulture;
                    string lang = ui.TwoLetterISOLanguageName;
                    string locale = RegionInfo.CurrentRegion.TwoLetterISORegionName;
                    await session.SendAsync(ClientState.PushConfigIq(pushUri.ToString(), lang, locale, true, _random));
                    Diag.Ok("native: the push config went out");
                }
            }
            catch (Exception error)
            {
                Diag.Failed("NativeConnection/client state", error);
            }
        }

        /// <summary>
        /// The platform hands out a new channel uri from time to time, and a
        /// registration naming the old one points at nothing. The same sentence the
        /// login sends goes out again on the live socket; with no socket in hand the
        /// next login's sentence covers it.
        /// </summary>
        private void OnPushUriChanged(object sender, EventArgs args)
        {
            NativeSession session = _session;
            Uri pushUri = PushChannel.ChannelUri;
            if (session == null || pushUri == null || !IsLoggedIn) return;

#pragma warning disable 4014
            Guarded.RunGuardedAsync("NativeConnection/push config", ResendPushConfigAsync(session, pushUri));
#pragma warning restore 4014
        }

        /// <summary>The re-sent registration: the login's third sentence, on demand.</summary>
        private async Task ResendPushConfigAsync(NativeSession session, Uri pushUri)
        {
            CultureInfo ui = CultureInfo.CurrentUICulture;
            string lang = ui.TwoLetterISOLanguageName;
            string locale = RegionInfo.CurrentRegion.TwoLetterISORegionName;
            await session.SendAsync(ClientState.PushConfigIq(pushUri.ToString(), lang, locale, true, _random));
            Diag.Ok("native: the push config went out again (the channel uri changed)");
        }

        /// <summary>
        /// One `message` stanza: opened, acknowledged, and - depending on what it carries -
        /// counted as a chat row, turned into the history, or left for the media path.
        ///
        /// The order is the whole point: the read comes first and the acknowledgement after
        /// it. The ack is what stops the server re-sending, so acked-before-read would turn
        /// any failed open into a permanent loss - and when the stanza was the history sync,
        /// the chat list would never come back. A stanza that did not open is answered with
        /// `IncomingMessage.RetryReceipt`, which asks the sender to encrypt it again.
        /// </summary>
        private async Task ReadMessageAsync(NativeSession session, Credentials account, BinaryNode node, int generation)
        {
            IncomingMessage incoming = null;
            Exception failure = null;

            try
            {
                incoming = IncomingMessage.Read(node, account,
                    await SessionsAsync(), await PreKeysAsync(), _seen, _random);
            }
            catch (Exception error)
            {
                // C# 5 refuses an await inside a catch, so the failure is carried out of it
                // and answered below: one message that did not open must not take the
                // connection, and it must not be acknowledged as if it had.
                failure = error;
            }

            if (incoming != null && incoming.Refused == IncomingRefusal.WaitsForSenderKey)
            {
                // Not a failure and not an exception: the message is kept until the key it
                // needs arrives, which is usually one stanza later. It is not acknowledged
                // either - the server still owning it is what makes a phone that ends before
                // the key comes get it back - and it is not asked again, which would put the
                // message in a race with the key the sender has already sent.
                if (_held.Hold(incoming.Chat, incoming.Sender, incoming.Id, node))
                {
                    Diag.Ok("native: " + incoming.Id + " waits for the sender key of "
                        + incoming.Sender + " in " + incoming.Chat);
                }

                return;
            }

            if (failure != null)
            {
                Diag.Failed("NativeConnection/message", failure);

                // The answer is a retry, not an acknowledgement: the server re-sends what it
                // was not told was read, while an `ack` here tells it the message arrived and
                // the message is then gone for good - which is how a failed open could lose
                // the one history sync this account will ever get.
                await AskAgainAsync(session, node, account);
                return;
            }

            HistorySyncNotification history = incoming == null ? null : HistorySyncNotification.From(incoming.Content);
            if (history != null)
            {
                // The sync is this account's own: it is a peer-routed self stanza, sent by
                // another device of this account, and the reference reads it only from there.
                // The same stanza from a contact is a contact writing this phone's chat list,
                // its call log and its status feed, which is why the check is here, before
                // anything the notification carries is fetched or applied.
                if (!IncomingMessage.IsMine(incoming.From, account))
                {
                    Diag.Ok("native: a history sync from " + incoming.From
                        + " is not this account's, so it is left alone");
                    await session.SendAsync(IncomingMessage.Ack(node));
                    return;
                }

                // The acknowledgement of a sync comes **after** the sync is in the list, and
                // never before. The ack is what tells the server the stanza is delivered, and
                // WhatsApp pushes the story of a device once per link: an ack sent at the top
                // threw the rest of the chat list away the moment the blob behind it did not
                // download (or the process ended before it did). That is the phone of
                // 2026-10-23, where the bootstrap's five conversations were acked, the chunk
                // after them never arrived, and no reconnection ever brought it back.
                //
                // A sync that did not land is asked for again instead, like any stanza this
                // phone could not read: the server re-sends what nobody acknowledged.
                if (await ApplyHistoryAsync(history, generation)) await session.SendAsync(IncomingMessage.Ack(node));
                else await AskAgainAsync(session, node, account);

                return;
            }

            // The acknowledgement comes after the read, and it is what proves the read.
            // A duplicate is acknowledged too: it was read once already, and the second copy
            // is what proves the first ack was lost. This line is below the history sync on
            // purpose, and not only because a sync is answered above: whoever moves it up is
            // one `if` away from acking a sync that never landed, and the guard
            // (`tools/check-history-sync.js`) reads that order.
            await session.SendAsync(IncomingMessage.Ack(node));

            if (incoming == null) return;

            // The confirmation of delivery. The `ack` above answers the server, and the server
            // then stops bringing the stanza back - but the person who wrote the message is
            // told nothing, and a device that never confirms is a device the server has no
            // reason to push to. WhatsApp answers every message it can read with a `receipt`
            // of type `delivery`, and that is what makes the next message arrive without
            // restarting the app to collect what piled up.
            //
            // An echo of this account's own message is not confirmed: it came from another
            // device of ours, and a receipt for it would name a message the sender already
            // knows arrived.
            if (!incoming.IsOurEcho) await ConfirmDeliveryAsync(session, incoming);

            if (incoming.Refused == IncomingRefusal.AlreadyRead)
            {
                // The key this copy needed was spent the first time the message arrived, and a
                // retry cannot bring it back - every run the debugger stops leaves a few of
                // these. Asking for the stanza again was a loop that never ended (24 October
                // 2026: three group messages asked for on every connection, each one a red
                // line); the ack above has just stopped the re-delivery, and there is nothing
                // read to show.
                Diag.Ok("native: " + incoming.Id + " was already read; the copy is acknowledged");
                return;
            }

            if (incoming.Refused == IncomingRefusal.Channel)
            {
                // A channel's post: the ciphertext is the channel's own sender key and this
                // device is never handed it, so there is nothing to retry. The ack above has
                // already stopped the re-delivery; a line says that the row this app does not
                // draw was seen and left alone, which is the difference between a post nobody
                // can read and a post nobody received.
                Diag.Ok("native: " + incoming.Id + " in " + incoming.Chat
                    + " is a channel post, which this client cannot open; the copy is acknowledged");
                return;
            }

            if (incoming.Refused == IncomingRefusal.Unreadable)
            {
                // The ciphertext opened and what came out is not a message: the bytes are
                // damaged, and a retry brings the same bytes. Four group messages were asked for
                // on every connection for exactly this - the stanza is
                // acknowledged above, so the server stops bringing it back, and the line names
                // it once for the log.
                Diag.Ok("native: " + incoming.Id + " in " + incoming.Chat
                    + " opened and is not a message; the copy is acknowledged");
                return;
            }

            // The keys the primary shares with a device it has just linked. Read here, before
            // the rule below drops this account's own copies: the share **is** one of ours (the
            // phone writes it), and dropping it was dropping the only way to read the account's
            // own app state - the names saved in the primary's address book.
            LearnAppStateKeys(session, incoming, account);

            // A message taken back: its payload is the `ProtocolMessage` of type revoke and
            // the only thing it says is the id of another message. It has no bubble of its
            // own - the row it names is what goes. Read before the echo rule below would
            // matter and before the empty-content rule after it: a revoke carries no text and
            // no media, so every later check would treat it as a stanza with nothing in it.
            string revoked = MessageProtocol.RevokedId(
                incoming.Content == null ? null : incoming.Content.ProtocolMessage);
            if (revoked != null)
            {
                Diag.Ok("native: " + incoming.From + " took back " + revoked + " in " + incoming.Chat);

                var revocation = new MessageRevocation();
                revocation.Jid = incoming.Chat;
                revocation.Id = revoked;

                var listener = MessageRevoked;
                if (listener != null) listener(this, revocation);
                return;
            }

            // A copy of something this account sent from another device: shown by the phone
            // that wrote it, never by this one (see IncomingMessage.IsOurEcho).
            if (incoming.IsOurEcho) return;

            // Who wrote it, before it is shown: the name the stanza carries (`notify`) and the
            // phone number behind a LID (`sender_pn`/`participant_pn`). Both are on every
            // message and neither was read anywhere, which is why a chat list full of people
            // who had written looked like a list of phone numbers.
            LearnFrom(incoming);

            if (StatusFeed.IsStatus(incoming.From))
            {
                // A status is not a chat: a row for `status@broadcast` would sit at the top of
                // the list under the name "status" for every contact who posted this morning
                // (`StatusFeed.IsStatus`; Review Focus 5). It goes to the feed instead, and
                // the chat list never hears about it.
                await AnnounceStatusAsync(incoming);
                return;
            }

            if (incoming.Content == null && incoming.Text == null)
            {
                // A group stanza that carried nothing but a member's sender key: it was
                // stored on the way in, and there is nothing to show. Saying so keeps it out
                // of the media path, which would report it as a message it cannot read.
                Diag.Ok("native: a sender key arrived for " + incoming.From);
                return;
            }

            // A reaction is not a bubble and has no words: it is an emoji on a message this
            // chat already has. Without this it fell into the media path below, which has no
            // reader for it and reported "carries nothing this client reads yet" - the emoji
            // a person had just chosen was thrown away. It goes to the row it names
            // (`DataService.ApplyReaction`) and the conversation does not move.
            if (incoming.Content != null)
            {
                Message.Reaction reaction = incoming.Content.ReactionOf();
                // A reaction carries its target in the key and its emoji in the text;
                // an empty text is the other side taking the reaction back, and it is
                // a reaction all the same - the key is what says so, not the emoji.
                if (!string.IsNullOrEmpty(reaction.MessageId))
                {
                    var answered = new HistoryMessage();
                    answered.Jid = incoming.Chat;
                    answered.Encoded = incoming.Content.Encode();

                    if (MessageArrived != null) MessageArrived(this, answered);
                    Diag.Ok("native: reaction " + (reaction.Emoji == null || reaction.Emoji.Length == 0 ? "(removed)" : reaction.Emoji)
                        + " arrived for " + reaction.MessageId);
                    return;
                }
            }

            if (incoming.Text == null)
            {
                await ReadMediaAsync(incoming);
                return;
            }

            var message = new HistoryMessage();
            message.Id = incoming.Id;
            // The chat, not the address it came from: the stanza keeps the sender's device
            // and a row keyed on it would be a row per device (`IncomingMessage.Chat`).
            message.Jid = incoming.Chat;
            message.Text = NamedMentions(incoming);
            message.Timestamp = incoming.Timestamp;
            message.IsFromMe = false;
            message.IsViewOnce = incoming.Content != null && incoming.Content.IsViewOnce;
            // Who wrote it, for a group: the row's chat is the group, so the sender has to
            // travel with the message or the bubble would say the group wrote it. Without
            // its device, because this one is shown to a person, and on the canonical
            // address, so a bubble and a contact row key on the same JID.
            message.Sender = NameCache.Book.Canonical(incoming.Sender);
            // And what they call themselves, which is the only name a one-to-one chat has:
            // the history carries no name for a person (`ApplyChat` falls back to it).
            message.SenderName = incoming.PushName;

            if (!_chats.AddIncoming(message)) return;

            Diag.Ok("native: " + incoming.Id + " from " + incoming.From);

            HistoryConversation row = _chats.Find(message.Jid);
            if (row != null) _chats.RefreshName(row);
            if (row != null && ChatArrived != null) ChatArrived(this, row);
            if (MessageArrived != null) MessageArrived(this, message);

            // A pre-key message spent one of this device's one-time keys, and a server with
            // none left stops handing this phone out to peers.
            await PublishPreKeysAsync(session, account);
        }

        /// <summary>
        /// Asks the server something and waits for its answer, on the one socket both share.
        ///
        /// Why a waiter table and not a blocking read: every answer arrives in the same
        /// stream as the messages, on the loop that owns the socket, so the caller that wants
        /// one answer cannot be the loop - it has to leave a place for the loop to put it.
        /// The timeout is what keeps a server that never answers from parking the caller
        /// forever; the waiter is removed either way.
        /// </summary>
        private async Task<BinaryNode> RequestAsync(NativeSession session, BinaryNode query)
        {
            return await RequestAsync(session, query, false, AnswerSeconds);
        }

        /// <summary>
        /// The same, with the one choice that matters to a caller: whether an `error` answer
        /// is handed back as the node ("the answer to this question is no") or thrown ("the
        /// query failed"). See `_refusalIsAnswer`.
        /// </summary>
        private async Task<BinaryNode> RequestAsync(NativeSession session, BinaryNode query, bool refusalIsAnswer)
        {
            return await RequestAsync(session, query, refusalIsAnswer, AnswerSeconds);
        }

        /// <summary>
        /// The same question with a deadline of its own.
        ///
        /// Why the deadline is a parameter: a message took about a minute to
        /// leave, because every question in front of the write waited `AnswerSeconds` on its own
        /// and nothing bounded their sum - the device list, the bundles per device, the bundles
        /// per person, and the privacy token twice. `SendBudget` is that bound, and the only
        /// question that keeps the ordinary deadline is the one without which no stanza can
        /// exist at all.
        /// </summary>
        private async Task<BinaryNode> RequestAsync(NativeSession session, BinaryNode query, bool refusalIsAnswer, int seconds)
        {
            string id = query.Attrs["id"];
            if (string.IsNullOrEmpty(id)) throw new ProtocolException("a query with no id has no answer to wait for");

            var completion = new TaskCompletionSource<BinaryNode>();
            lock (_waiters)
            {
                _waiters[id] = completion;
                if (refusalIsAnswer) _refusalIsAnswer.Add(id);
            }

            try
            {
                await session.SendAsync(query);

                Task<BinaryNode> answer = completion.Task;
                Task finished = await Task.WhenAny(answer, Task.Delay(TimeSpan.FromSeconds(seconds)));
                if (finished != answer) throw new ProtocolException("the server did not answer " + id);

                return await answer;
            }
            finally
            {
                lock (_waiters)
                {
                    _waiters.Remove(id);
                    _refusalIsAnswer.Remove(id);
                }
            }
        }

        /// <summary>
        /// Hands an `iq` answer to whoever asked for it. An `error` answers with the Node
        /// itself so the caller's failure sentence carries what the server said, instead of a
        /// timeout twenty seconds later.
        /// </summary>
        private void CompleteWaiter(BinaryNode node)
        {
            string id = node.Attrs["id"];
            if (string.IsNullOrEmpty(id)) return;

            TaskCompletionSource<BinaryNode> completion;
            lock (_waiters)
            {
                if (!_waiters.TryGetValue(id, out completion)) return;
            }

            if (node.Attrs["type"] == "error")
            {
                bool anAnswer;
                lock (_waiters) anAnswer = _refusalIsAnswer.Contains(id);

                if (!anAnswer)
                {
                    completion.TrySetException(new ProtocolException("the server refused " + id + ": " + node));
                    return;
                }
            }

            completion.TrySetResult(node);
        }

        /// <summary>
        /// Keeps an id until the server acks it, so the ack can be recognised as ours.
        /// Registered before the stanza is written: the answer can only come after the
        /// write, but it can come before the write's `await` has returned.
        /// </summary>
        private void AwaitAck(string id)
        {
            if (string.IsNullOrEmpty(id)) return;

            lock (_awaitingAck)
            {
                // An id that has been acked is gone from the set and its place in the
                // order is stale; dropping those first keeps the queue bounded.
                while (_ackOrder.Count > 0 && !_awaitingAck.Contains(_ackOrder.Peek())) _ackOrder.Dequeue();

                while (_awaitingAck.Count >= MaxAwaitingAck && _ackOrder.Count > 0)
                {
                    _awaitingAck.Remove(_ackOrder.Dequeue());
                }

                _awaitingAck.Add(id);
                _ackOrder.Enqueue(id);
            }
        }

        /// <summary>An id the server will never ack, because the write that carried it failed.</summary>
        private void ForgetAck(string id)
        {
            if (string.IsNullOrEmpty(id)) return;

            lock (_awaitingAck) _awaitingAck.Remove(id);
        }

        /// <summary>
        /// Keeps the answer to "who is behind this chat" for the next send that asks while the
        /// server is slow. The answer is not a secret and not a moment in time: a device list
        /// from a second ago is the same list.
        /// </summary>
        private void RememberDevices(string address, BinaryNode answer)
        {
            if (string.IsNullOrEmpty(address) || answer == null) return;

            lock (_lastDevices)
            {
                // A ceiling, because this lives as long as the connection and an account can
                // write to hundreds of chats: past it every answer is older than the next one,
                // and starting over costs one round trip per chat - not a message.
                if (_lastDevices.Count >= MaxRememberedDevices && !_lastDevices.ContainsKey(address))
                {
                    _lastDevices.Clear();
                }

                _lastDevices[address] = answer;
            }
        }

        /// <summary>The last device list for an address, or null when this phone never had one.</summary>
        private BinaryNode LastDevices(string address)
        {
            if (string.IsNullOrEmpty(address)) return null;

            lock (_lastDevices)
            {
                BinaryNode remembered;
                return _lastDevices.TryGetValue(address, out remembered) ? remembered : null;
            }
        }

        /// <summary>
        /// One message written to the socket, with its id remembered until the server says
        /// it has it. The write failing and the server refusing are two different things, and
        /// both end with the bubble saying so; what used to happen was neither being said.
        /// </summary>
        private async Task WriteAsync(NativeSession session, string id, BinaryNode node)
        {
            AwaitAck(id);

            try
            {
                await session.SendAsync(node);
            }
            catch (Exception)
            {
                ForgetAck(id);
                throw;
            }
        }

        /// <summary>
        /// The server's answer for a message this phone sent: accepted (Sent), or refused
        /// with a code (Failed). Anything else it acks - a query, a read receipt of its own -
        /// is not in the set and is left to whoever asked for it.
        /// </summary>
        private void AnnounceAck(BinaryNode node)
        {
            string id = node == null ? null : node.Attrs["id"];
            if (string.IsNullOrEmpty(id)) return;

            bool ours;
            lock (_awaitingAck)
            {
                ours = _awaitingAck.Remove(id);
            }

            bool refused = node.Attrs["type"] == "error"
                || !string.IsNullOrEmpty(node.Attrs["error"])
                || !string.IsNullOrEmpty(node.Attrs["code"]);

            if (!ours && TookOfferedCall(id))
            {
                // The server answering the offer itself, accepted or refused: the one line the
                // log was missing for two calls in a row.
                if (refused)
                {
                    string offerCode = node.Attrs["error"];
                    if (string.IsNullOrEmpty(offerCode)) offerCode = node.Attrs["code"];
                    if (string.IsNullOrEmpty(offerCode)) offerCode = "no code";

                    Diag.Failed("native: the server refused the call offer " + id,
                        new ProtocolException("the server would not take the offer (" + offerCode + ")"));
                }
                else
                {
                    string offerClass = node.Attrs["class"];
                    Diag.Ok("native: the server has the call offer " + id
                        + (string.IsNullOrEmpty(offerClass) ? "" : " (" + offerClass + ")"));
                }

                return;
            }

            if (!ours)
            {
                // A call offer is not in `_awaitingAck` - that set is messages - so a refused
                // offer used to be dropped here as somebody else's ack, and the call then
                // ended on a timeout with nothing in the log to say why. The class names what
                // was refused (`call`), and the code is the reason the server gave.
                string refusedClass = node.Attrs["class"];
                if (refused && refusedClass != "message")
                {
                    string refusedCode = node.Attrs["error"];
                    if (string.IsNullOrEmpty(refusedCode)) refusedCode = node.Attrs["code"];
                    if (string.IsNullOrEmpty(refusedCode)) refusedCode = "no code";

                    Diag.Failed("native: the server refused " + id
                        + (string.IsNullOrEmpty(refusedClass) ? "" : " (" + refusedClass + ")"),
                        new ProtocolException("the server would not take it (" + refusedCode + ")"));
                }

                return;
            }

            if (refused)
            {
                string code = node.Attrs["error"];
                if (string.IsNullOrEmpty(code)) code = node.Attrs["code"];
                if (string.IsNullOrEmpty(code)) code = "no code";

                Diag.Failed("native: the server refused message " + id,
                    new ProtocolException("the server would not take it (" + code + ")"));
            }
            else
            {
                Diag.Ok("native: the server has message " + id);
            }

            if (MessageStatusChanged == null) return;

            var update = new MessageStatusUpdate();
            update.Id = id;
            update.IsAck = true;
            update.IsRefused = refused;

            MessageStatusChanged(this, update);
        }

        /// <summary>A receipt off the wire, as the status of the messages it names.</summary>
        private void AnnounceReceipt(BinaryNode node)
        {
            if (MessageStatusChanged == null) return;

            string jid = Conversation.From(node);
            IList<string> ids = Conversation.Ids(node);
            bool isRead = Conversation.IsRead(node);

            for (int i = 0; i < ids.Count; i++)
            {
                var update = new MessageStatusUpdate();
                update.Jid = jid;
                update.Id = ids[i];
                update.IsRead = isRead;

                MessageStatusChanged(this, update);
            }
        }

        /// <summary>
        /// A text to one chat: this device's message, the peer's devices, a session each.
        ///
        /// The devices are asked for on every send rather than cached, because a contact who
        /// linked a new phone - or removed one - would otherwise be written to at the device
        /// list they had yesterday. What is *not* re-done is the session: an established one
        /// is what the ratchet is for (`DeviceDirectory.Session`).
        /// </summary>
        public Task<string> SendTextAsync(string jid, string body)
        {
            return SendTextAsync(jid, body, null);
        }

        /// <summary>
        /// The members of a group, as JIDs, from the group's own query. The account's own JID
        /// is left out: nobody is mentioned from this device.
        /// </summary>
        public async Task<IList<string>> GroupMembersAsync(string groupJid)
        {
            if (!GroupDirectory.IsGroup(groupJid)) throw new ProtocolException("not a group: " + groupJid);

            NativeSession session = OpenSession();
            BinaryNode answer = await RequestAsync(session,
                GroupDirectory.Query(OutgoingMessage.Id(_random), groupJid), true);

            GroupInfo group = GroupDirectory.Read(groupJid, answer);

            var members = new List<string>();
            for (int i = 0; i < group.Participants.Count; i++)
            {
                if (group.Participants[i] == Jid) continue;
                members.Add(group.Participants[i]);
            }
            return members;
        }

        /// <summary>
        /// A text that names people: `mentionedJids` are the members the words mention, and
        /// the words carry each of them as `@number` (see `Message.TextMentioning`).
        /// </summary>
        public async Task<string> SendTextAsync(string jid, string body, IList<string> mentionedJids)
        {
            if (string.IsNullOrEmpty(jid)) throw new ProtocolException("a message needs a chat to go to");
            if (string.IsNullOrEmpty(body)) throw new ProtocolException("there is nothing to send");

            NativeSession session = OpenSession();
            Message message = Message.TextMentioning(body, mentionedJids);
            return await SendWordsAsync(session, jid, message, body);
        }

        /// <summary>
        /// A text answering one message: the words go as an extended text whose `contextInfo`
        /// names the message answered - its id, its author, its words (see
        /// `Message.TextReply`). It travels like any other text and the row it makes is a row
        /// like any other: the quote is inside that row, not a message of its own.
        /// </summary>
        public async Task<string> SendReplyAsync(string jid, string body, string quoteId, string quoteAuthor, string quoteText)
        {
            if (string.IsNullOrEmpty(jid)) throw new ProtocolException("a message needs a chat to go to");
            if (string.IsNullOrEmpty(body)) throw new ProtocolException("there is nothing to send");
            if (string.IsNullOrEmpty(quoteId)) throw new ProtocolException("a reply needs the message it answers");

            NativeSession session = OpenSession();
            Message message = Message.TextReply(body, quoteId, quoteAuthor, quoteText);
            return await SendWordsAsync(session, jid, message, body);
        }

        /// <summary>
        /// An emoji answering one message: a message whose only content is the reaction
        /// (`Message.React`). It goes out like a text but makes no row in the conversation
        /// and leaves the chat's preview where it was - a reaction answers a message, it does
        /// not say anything - so the row text handed to both paths is empty.
        /// </summary>
        public async Task<string> SendReactionAsync(string jid, string messageId, bool fromMe, string emoji)
        {
            if (string.IsNullOrEmpty(jid)) throw new ProtocolException("a reaction needs a chat to answer in");
            if (string.IsNullOrEmpty(messageId)) throw new ProtocolException("a reaction needs the message it answers");
            if (string.IsNullOrEmpty(emoji)) throw new ProtocolException("a reaction needs an emoji");

            NativeSession session = OpenSession();
            Message message = Message.React(jid, fromMe, messageId, emoji);

            if (OutgoingMessage.IsGroup(jid))
            {
                return await SendGroupAsync(session, jid, message, OutgoingMessage.TextType, null, "");
            }

            return await SendDirectAsync(session, jid, message, "");
        }

        /// <summary>
        /// Any text-shaped message to one chat: the group route or the direct one, whichever
        /// the chat is. Both add the row to the chat and return its id.
        /// </summary>
        private async Task<string> SendWordsAsync(NativeSession session, string jid, Message message, string rowText)
        {
            if (OutgoingMessage.IsGroup(jid))
            {
                return await SendGroupAsync(session, jid, message, OutgoingMessage.TextType, null, rowText);
            }

            return await SendDirectAsync(session, jid, message, rowText);
        }

        /// <summary>
        /// One message to one chat's devices. The devices are asked for on every send rather
        /// than cached, because a contact who linked a new phone - or removed one - would
        /// otherwise be written to at the device list they had yesterday. What is *not*
        /// re-done is the session: an established one is what the ratchet is for
        /// (`DeviceDirectory.Session`).
        /// </summary>
        private async Task<string> SendDirectAsync(NativeSession session, string jid, Message message, string rowText)
        {
            // The clock starts before the first question: what is bounded is the whole wait in
            // front of the stanza, not each question on its own (`SendBudget`).
            SendBudget budget = SendClock();
            DirectTarget target = await DevicesAsync(session, jid, budget);

            string id = OutgoingMessage.Id(_random);
            uint timestamp = NowSeconds();
            PrivacyToken privacyToken = await PrivacyTokenAsync(session, jid, timestamp, budget);
            Diag.Ok("native: direct text " + id + " has privacy token=" + (privacyToken == null ? "no" : "yes"));

            // The store is fetched before the write and not inside the `finally`: C# 5
            // answers CS1984 to an `await` in one, and this is the same object either way
            // (`SessionsAsync` opens it once).
            SessionStore store = await SessionsAsync();

            try
            {
                await WriteAsync(session, id, OutgoingMessage.Node(target.To, id, message, OutgoingMessage.TextType, null,
                    target.Devices, timestamp, _random, privacyToken, OurJids(), OurIdentity()));
            }
            finally
            {
                // The chains moved while that stanza was being built, whether it left or not
                // (`KeepSessions`).
                KeepSessions(target.Devices, store);
            }

            _chats.AddOutgoing(jid, id, rowText, timestamp);
            Diag.Ok("native: " + id + " to " + target.To + " over " + target.Devices.Count + " device(s) "
                + SealedFor(target.Devices));

            return id;
        }

        /// <summary>
        /// Takes a message back for everybody: a stanza of its own whose payload is the
        /// `ProtocolMessage` of type revoke, sent the way a text is.
        ///
        /// Why it goes through the same write: a revoke is an ordinary message to the
        /// server. It has an id, it is encrypted device by device, and the bubble that stays
        /// on screen while it is on its way is the one that already showed the message. Its
        /// id is not added to the chat's preview: the preview is stepped back when the
        /// message is deleted locally, and a row saying nothing would be worse than the
        /// sentence it replaces.
        /// </summary>
        public async Task<string> RevokeAsync(string jid, string messageId)
        {
            if (string.IsNullOrEmpty(jid)) throw new ProtocolException("a revoke needs the chat it happened in");
            if (string.IsNullOrEmpty(messageId)) throw new ProtocolException("a revoke needs the message it takes back");

            NativeSession session = OpenSession();
            Message payload = Message.Revoke(jid, messageId);

            // A group takes the sender key and the distribution; one person takes the device
            // list. Both end in one stanza, which is the same one a text would be.
            if (OutgoingMessage.IsGroup(jid))
            {
                return await SendGroupAsync(session, jid, payload, OutgoingMessage.TextType, null, "");
            }

            SendBudget budget = SendClock();
            DirectTarget target = await DevicesAsync(session, jid, budget);

            string id = OutgoingMessage.Id(_random);
            uint timestamp = NowSeconds();

            // The store is fetched before the write: C# 5 answers CS1984 to an `await`
            // inside a `finally`, and the store is the same object either way.
            SessionStore store = await SessionsAsync();

            try
            {
                await WriteAsync(session, id, OutgoingMessage.Node(target.To, id, payload,
                    OutgoingMessage.TextType, null, target.Devices, timestamp, _random,
                    CachedPrivacyToken(jid), OurJids(), OurIdentity()));
            }
            finally
            {
                KeepSessions(target.Devices, store);
            }

            Diag.Ok("native: revoke " + messageId + " as " + id + " to " + jid);
            return id;
        }

        /// <summary>
        /// A photo, a voice note, a video or a document: encrypted here, uploaded to
        /// WhatsApp's own media host, and then sent as a message that says where it is.
        ///
        /// Three round trips and not one, because each answers a different question: the
        /// device list asks *who*, the media connection asks *where* (and hands out the
        /// token, which has a lifetime, so it is asked for per send rather than cached), and
        /// the upload itself answers with the address the message carries.
        ///
        /// The bytes are handed over whole: the media format puts the signature of the
        /// ciphertext after it, so a sender cannot stream it either
        /// (`WhatsappApp.Protocol.Media.MediaUpload`).
        /// </summary>
        public async Task<string> SendMediaAsync(string jid, byte[] file, string mediaType, string mimeType,
            string fileName, string caption, uint seconds, bool voiceNote,
            int width, int height, byte[] thumbnail)
        {
            if (string.IsNullOrEmpty(jid)) throw new ProtocolException("a message needs a chat to go to");
            if (file == null || file.Length == 0) throw new ProtocolException("there is no file to send");
            if (string.IsNullOrEmpty(mediaType)) throw new ProtocolException("a file needs its media type");

            NativeSession session = OpenSession();

            // The media-connection query is a read, so a silent server is asked once more with
            // a fresh id before the send is given up. The device log had seven of these
            // timeouts, each one a message that never left.
            BinaryNode answer = null;
            try
            {
                answer = await RequestAsync(session, MediaConn.Query(OutgoingMessage.Id(_random)));
            }
            catch (ProtocolException silent)
            {
                Diag.Failed("native: media connection did not answer, asking again", silent);
            }
            if (answer == null)
            {
                answer = await RequestAsync(session, MediaConn.Query(OutgoingMessage.Id(_random)));
            }
            MediaConnInfo conn = MediaConn.Read(answer);

            UploadedMedia uploaded = await MediaUpload.SendAsync(new WinRtMediaFetcher(), conn, file,
                mediaType, mimeType, fileName, _random, width, height, thumbnail);

            // Named, because it is the half of a media send that leaves no other trace: a
            // stanza that carries an address and one that carries none look the same from
            // the ack.
            Diag.Ok("native: upload: " + (uploaded.Host == null ? "no host" : uploaded.Host)
                + " answered url=" + (string.IsNullOrEmpty(uploaded.Url) ? "no" : "yes")
                + ", direct path=" + (string.IsNullOrEmpty(uploaded.DirectPath) ? "no" : "yes"));

            // A voice note is only a voice note when the phone at the other end can play it
            // (`MediaUpload.CanBeVoiceNote`): a `ptt` that is not Ogg/Opus arrives as a
            // bubble nothing can play. This phone records AAC, so its notes go as ordinary
            // audio messages - the same seconds, the same bytes, and the receiver's player
            // opens them.
            bool asVoiceNote = voiceNote && MediaUpload.CanBeVoiceNote(mimeType);
            if (voiceNote && !asVoiceNote)
            {
                Diag.Ok("native: " + mimeType + " is not a voice note WhatsApp can play, "
                    + "so it goes as an audio message");
            }

            Message payload = MessageFor(uploaded, caption, seconds, asVoiceNote);
            string mediaWord = MediaWord(mediaType, asVoiceNote);
            string rowText = RowText(uploaded, caption);

            // The upload comes first and the routing after it: a group message is the same
            // file on the same host, and only the stanza that names it differs.
            if (OutgoingMessage.IsGroup(jid))
            {
                return await SendGroupAsync(session, jid, payload, OutgoingMessage.MediaType, mediaWord, rowText);
            }

            // The upload above is the slow half and the questions after it are the same the
            // text path asks, so they share the same bound (`SendBudget`).
            SendBudget budget = SendClock();
            DirectTarget target = await DevicesAsync(session, jid, budget);

            string id = OutgoingMessage.Id(_random);
            uint timestamp = NowSeconds();
            PrivacyToken privacyToken = await PrivacyTokenAsync(session, jid, timestamp, budget);
            Diag.Ok("native: direct media " + id + " has privacy token=" + (privacyToken == null ? "no" : "yes"));

            // The store is fetched before the write: C# 5 answers CS1984 to an `await`
            // inside a `finally`, and this is the same object either way.
            SessionStore store = await SessionsAsync();

            try
            {
                await WriteAsync(session, id, OutgoingMessage.Node(target.To, id, payload, OutgoingMessage.MediaType,
                    mediaWord, target.Devices, timestamp, _random, privacyToken, OurJids(), OurIdentity()));
            }
            finally
            {
                // The media path is where a throw between the encryption and the store was
                // seen for real:, `the platform's generator returned no
                // entropy` while the stanza was being built, and the next send re-encrypted a
                // key the receiver had already spent.
                KeepSessions(target.Devices, store);
            }

            _chats.AddOutgoing(jid, id, rowText, timestamp);
            Diag.Ok("native: " + id + " (" + mediaType + ", " + file.Length + " bytes"
                + (width > 0 ? ", " + width + "x" + height : ", no size")
                + (thumbnail != null ? ", " + thumbnail.Length + " byte(s) of thumbnail" : "")
                + ") to " + target.To
                + " over " + target.Devices.Count + " device(s) " + SealedFor(target.Devices));

            return id;
        }

        /// <summary>
        /// The trusted-contact token for a chat, or null when the server issues none.
        ///
        /// Why null is an answer and not a refusal: the privacy query is how a client asks
        /// for a token, and the server answers an `<iq type="result"/>` with no `tokens` in
        /// it for a contact it has not issued one for - which is what this device saw on
        /// every attempt (`diag.log`: `privacy token answer had no trusted-contact token`).
        /// Neither reference client waits for one or refuses to send without one
        /// (`Socket/messages-send.js`, `getPrivacyTokens`; `whatsmeow`, `tctoken`), so the
        /// stanza goes out with the token when there is one and without it when there is
        /// not. Making it a condition meant no direct message left this phone at all.
        /// </summary>
        private async Task<PrivacyToken> PrivacyTokenAsync(NativeSession session, string jid, uint timestamp, SendBudget budget)
        {
            string phoneJid = NameCache.Book.Canonical(jid);
            if (string.IsNullOrEmpty(phoneJid)) phoneJid = jid;

            IList<string> queryJids = PrivacyTokens.QueryJids(phoneJid, NameCache.Book.LidFor(phoneJid));
            for (int i = 0; i < queryJids.Count; i++)
            {
                string tokenJid = queryJids[i];
                if (i > 0) Diag.Ok("native: retrying privacy token with " + tokenJid);

                if (budget.IsSpent(DateTime.UtcNow.Ticks))
                {
                    // Optional on the wire: the reference clients send without a token and the
                    // server answers an empty result for most contacts
                    // (`Socket/messages-send.js`, `getPrivacyTokens`), so it is the first thing
                    // given up when the message is the one waiting.
                    Diag.Ok("native: no time left in front of this message for a privacy token; it goes without one");
                    return null;
                }
                PrivacyToken cached = CachedPrivacyToken(tokenJid);
                if (cached != null)
                {
                    Diag.Ok("native: reusing privacy token for " + tokenJid);
                    return cached;
                }

                try
                {
                    BinaryNode answer = await RequestAsync(session,
                        PrivacyTokens.Query(tokenJid, OutgoingMessage.Id(_random), timestamp), false,
                        SecondsIn(budget));
                    PrivacyToken token = PrivacyTokens.Read(answer);
                    if (token == null)
                    {
                        // The server may push it later as a `privacy_token` notification;
                        // that handler caches it, so the next message to this chat carries
                        // it. Waiting here would put eight seconds in front of a message
                        // the reference clients send at once.
                        Diag.Ok("native: privacy token answer had no trusted-contact token for " + tokenJid);
                        continue;
                    }

                    if (string.IsNullOrEmpty(token.Jid)) token.Jid = tokenJid;
                    StorePrivacyToken(token, tokenJid);
                    Diag.Ok("native: received privacy token for " + tokenJid);
                    return token;
                }
                catch (Exception error)
                {
                    Diag.Failed("native: privacy token request for " + tokenJid, error);
                }
            }

            return null;
        }

        /// <summary>
        /// This device's identity as the account signed it, for a stanza that opens a session -
        /// or null when the account was linked by a build that did not keep it.
        ///
        /// The null is named once per process on purpose: it is the one reason a send can be
        /// taken by the server and reach nobody, and an account in that state needs to be
        /// linked again (`OutgoingMessage.DeviceIdentityNode`).
        /// </summary>
        /// <summary>
        /// The pairwise sessions a stanza was encrypted against, written back to the store.
        ///
        /// Why: `Encrypt` advances the sending chain, and the store is the only thing that says
        /// where that chain is. A session left at its pre-send state re-encrypts the *same*
        /// message key on the next send, the recipient's device has already spent that key on
        /// the first copy, and it drops the second as a duplicate without answering anything -
        /// no receipt, no retry. That is the phone: three messages sent,
        /// `the server has message` for all three, one delivery and one read receipt.
        ///
        /// The group path had this rule for its sender key and not for these; the direct paths
        /// had it nowhere.
        ///
        /// It is called from a `finally` and not after the write, because a send can throw
        /// *after* the encryption: `the platform's generator returned no entropy` came out of
        /// building the stanza, and the store - the only thing that says
        /// where the chain is - was never told. The next message then re-encrypted a key the
        /// receiver had already spent, and was dropped as a duplicate. `tools/check-session-save.js`
        /// refuses a call that is not in a `finally`.
        /// </summary>
        private static void KeepSessions(IList<KeyValuePair<string, SessionRecord>> devices, SessionStore store)
        {
            if (devices == null || store == null) return;

            for (int i = 0; i < devices.Count; i++)
            {
                if (devices[i].Value == null) continue;

                store.Save(devices[i].Key, devices[i].Value);
            }
        }

        private byte[] OurIdentity()
        {
            if (_account != null && _account.DeviceIdentity != null && _account.DeviceIdentity.Length > 0)
            {
                return _account.DeviceIdentity;
            }

            if (!_identityMissingSaid)
            {
                _identityMissingSaid = true;
                Diag.Ok("native: this account carries no signed device identity, so a message that "
                    + "opens a session goes out without it - a recipient is entitled to ignore it. "
                    + "Linking this phone again is what brings it back (and the history with it)");
            }

            return null;
        }

        /// <summary>Whether the missing identity has already been named, so it is said once.</summary>
        private bool _identityMissingSaid;

        /// <summary>
        /// This account's two JIDs, which the stanza builder needs to tell this phone's own
        /// copies from the recipient's: the number and the LID are one account.
        /// </summary>
        private IList<string> OurJids()
        {
            var jids = new List<string>();
            if (_account == null) return jids;

            if (!string.IsNullOrEmpty(_account.Jid)) jids.Add(_account.Jid);
            if (!string.IsNullOrEmpty(_account.Lid)) jids.Add(_account.Lid);

            return jids;
        }

        private PrivacyToken CachedPrivacyToken(string jid)
        {
            lock (_privacyTokens)
            {
                PrivacyToken cached;
                if (_privacyTokens.TryGetValue(jid, out cached)) return cached;

                string canonical = NameCache.Book.Canonical(jid);
                if (!string.IsNullOrEmpty(canonical)
                    && _privacyTokens.TryGetValue(canonical, out cached)) return cached;

                string lid = NameCache.Book.LidFor(jid);
                if (!string.IsNullOrEmpty(lid) && _privacyTokens.TryGetValue(lid, out cached)) return cached;
            }

            return null;
        }

        private void StorePrivacyToken(PrivacyToken token, string fallbackJid)
        {
            if (token == null) return;

            string tokenJid = string.IsNullOrEmpty(token.Jid) ? fallbackJid : token.Jid;
            if (string.IsNullOrEmpty(tokenJid)) return;

            token.Jid = tokenJid;
            string canonical = NameCache.Book.Canonical(tokenJid);
            string lid = NameCache.Book.LidFor(canonical);

            lock (_privacyTokens)
            {
                _privacyTokens[tokenJid] = token;
                if (!string.IsNullOrEmpty(canonical)) _privacyTokens[canonical] = token;
                if (!string.IsNullOrEmpty(lid)) _privacyTokens[lid] = token;
            }
        }

        /// <summary>
        /// The group devices this phone has not handed its sender key to yet, per group and
        /// per run.
        ///
        /// Why a memory at all: the distribution has to reach every member device once, and
        /// a phone that re-sent twenty small encrypted nodes with every message would spend
        /// its battery on the group's membership. Why it is only in memory: after a restart
        /// every device gets the key once more, which costs one message and cannot leave
        /// anybody unable to read - the alternative is a file that can disagree with the
        /// server's own idea of who is in the group.
        /// </summary>
        private readonly Dictionary<string, HashSet<string>> _senderKeysSent =
            new Dictionary<string, HashSet<string>>();

        /// <summary>
        /// One message into a group: the metadata, this device's sender key, one device list
        /// for every member at once, one distribution per device that has not had it, and
        /// one group ciphertext for all of them.
        /// </summary>
        private async Task<string> SendGroupAsync(NativeSession session, string jid, Message payload,
            string type, string mediaType, string rowText)
        {
            GroupInfo group = GroupDirectory.Read(jid,
                await RequestAsync(session, GroupDirectory.Query(OutgoingMessage.Id(_random), jid)));

            SenderKeyRecord record = await SenderKeyAsync(jid);
            IList<string> devices = await MemberDevicesAsync(session, group);

            SessionStore store = await SessionsAsync();

            HashSet<string> handed;
            lock (_senderKeysSent)
            {
                if (!_senderKeysSent.TryGetValue(jid, out handed))
                {
                    handed = new HashSet<string>();
                    _senderKeysSent.Add(jid, handed);
                }
            }

            var targets = new List<string>();
            for (int i = 0; i < devices.Count; i++)
            {
                lock (_senderKeysSent)
                {
                    if (handed.Contains(devices[i])) continue;
                }

                targets.Add(devices[i]);
            }

            // The sessions for the devices that need the key, and a bundle asked for in one
            // request for the ones this phone has never talked to. A device the server has no
            // bundle for is skipped, named: a group message must not be abandoned because one
            // member cannot be reached (`AGroupWithAMemberWeCannotReachStillSends`).
            var distributions = new List<KeyValuePair<string, SessionRecord>>();

            if (targets.Count > 0)
            {
                var missing = new List<string>();
                for (int i = 0; i < targets.Count; i++)
                {
                    SessionRecord existing = store.Load(targets[i]);
                    if (existing == null || !existing.HasSession) missing.Add(targets[i]);
                }

                IList<KeyValuePair<string, PreKeyBundle>> bundles = null;
                if (missing.Count > 0)
                {
                    var incomplete = new List<string>();
                    bundles = DeviceDirectory.Bundles(await RequestAsync(session,
                        DeviceDirectory.BundleQuery(missing, _random)), true, incomplete);
                    for (int i = 0; i < incomplete.Count; i++)
                    {
                        Diag.Ok("native: the bundle of " + incomplete[i] + " is incomplete, so it is skipped");
                    }
                }

                for (int i = 0; i < targets.Count; i++)
                {
                    PreKeyBundle bundle = Find(bundles, targets[i]);

                    if (store.Load(targets[i]) == null && bundle == null)
                    {
                        Diag.Ok("native: no bundle for " + targets[i] + ", so it is not handed the key");
                        continue;
                    }

                    distributions.Add(new KeyValuePair<string, SessionRecord>(targets[i],
                        DeviceDirectory.Session(targets[i], bundle, _account, store, _random)));
                }
            }

            string id = OutgoingMessage.Id(_random);
            uint timestamp = NowSeconds();

            try
            {
                await WriteAsync(session, id, OutgoingMessage.Group(jid, id, payload, type, mediaType, record,
                    group.AddressingMode, distributions, timestamp, _random, OurIdentity()));
            }
            finally
            {
                // The same rule the sender key follows below, for the pairwise copies: each
                // `SessionRecord` was advanced by the encryption above, and only the file
                // knows it. In a `finally`, because a stanza that throws after encrypting has
                // moved that chain anyway and a store left behind re-sends a spent key.
                KeepSessions(distributions, store);

                // The chain has moved: `Encrypt` advanced the iteration in memory, and this
                // file is the only thing that says which one the next message uses. A record
                // that is not written back leaves every later message at iteration 0 - the
                // same key and the same IV as the first - which the other members refuse as
                // already read.
                store.SaveSenderKey(SenderKeyName(jid, _account == null ? null : _account.Jid), record);
            }

            lock (_senderKeysSent)
            {
                for (int i = 0; i < distributions.Count; i++) handed.Add(distributions[i].Key);
            }

            _chats.AddOutgoing(jid, id, rowText, timestamp);
            Diag.Ok("native: " + id + " to group " + group.DisplayName + " (" + devices.Count
                + " device(s), " + distributions.Count + " key(s) handed out)");

            return id;
        }

        /// <summary>
        /// This device's sender key for a group: the one on disk when there is one, and a
        /// new chain otherwise - a chain that then keeps its `keyId` for as long as the file
        /// lives, which is what lets a member read message 400 the way it read message 1.
        /// </summary>
        private async Task<SenderKeyRecord> SenderKeyAsync(string groupJid)
        {
            SessionStore store = await SessionsAsync();
            string name = SenderKeyName(groupJid, _account == null ? null : _account.Jid);

            SenderKeyRecord record = store.LoadSenderKey(name);
            if (record != null) return record;

            record = SenderKeyRecord.Create(groupJid, _random);
            store.SaveSenderKey(name, record);

            return record;
        }

        /// <summary>
        /// Where a member's sender key lives: the group and **the device that wrote it**.
        ///
        /// The device and not the phone number, because sender keys are per device - a
        /// contact with a phone and a tablet writes with two chains - and a name that stopped
        /// at the number would have the second device's messages read with the first's chain
        /// and refused for an iteration that never existed.
        /// </summary>
        private static string SenderKeyName(string groupJid, string deviceJid)
        {
            return groupJid + "/" + deviceJid;
        }

        /// <summary>
        /// Every device of every member, and of this account's own other devices, minus the
        /// one this code is running on.
        ///
        /// One `usync` for the whole group: the device list is asked for per member in one
        /// request, which is the reference's own way (`getUSyncDevices(participantsList,.)`).
        /// A hosted device (WhatsApp's own server-side ones) is skipped, and so is device 99,
        /// which is not a device but a placeholder the server puts in a list.
        /// </summary>
        private async Task<IList<string>> MemberDevicesAsync(NativeSession session, GroupInfo group)
        {
            IList<string> listed = DeviceDirectory.Devices(
                await RequestAsync(session, DeviceDirectory.Query(group.Participants, _random)));

            var devices = new List<string>();
            for (int i = 0; i < listed.Count; i++)
            {
                if (IsOurDevice(listed[i])) continue;
                if (IsHosted(listed[i])) continue;

                devices.Add(listed[i]);
            }

            return devices;
        }

        /// <summary>
        /// This account's own address, without its device, in the family `jid` is addressed
        /// in - or null when the account has no address of that family.
        ///
        /// The two are not interchangeable: `usync` answers with devices of the family it was
        /// asked about, and a direct stanza has to keep one family from the `to` down to every
        /// `to[jid]` (the server refuses the mixed shape with 479).
        /// </summary>
        private string OwnUserFor(string jid)
        {
            if (_account == null) return null;

            if (JidUtils.IsLid(jid))
            {
                return string.IsNullOrEmpty(_account.Lid) ? null : DeviceDirectory.UserJid(_account.Lid);
            }

            return string.IsNullOrEmpty(_account.Jid) ? null : DeviceDirectory.UserJid(_account.Jid);
        }

        /// <summary>Whether a device JID is this phone: nobody sends a message to themselves.</summary>
        private bool IsOurDevice(string deviceJid)
        {
            return _account != null && (deviceJid == _account.Jid || deviceJid == _account.Lid);
        }

        /// <summary>
        /// WhatsApp's server-side devices (`@hosted` and `@hosted.lid`) and the placeholder
        /// device 99: the reference leaves all three out of a group fan-out
        /// (`messages-send.js`: `isHostedLidUser`, `isHostedPnUser`, `device !== 99`).
        /// </summary>
        private static bool IsHosted(string deviceJid)
        {
            if (string.IsNullOrEmpty(deviceJid)) return true;
            if (deviceJid.EndsWith("@hosted", StringComparison.OrdinalIgnoreCase)) return true;
            if (deviceJid.EndsWith("@hosted.lid", StringComparison.OrdinalIgnoreCase)) return true;

            // The device is inside the JID (`name:99@server`), so the check parses it: a
            // prefix test on the string matched the phone number, never the device.
            return JidUtils.IsPlaceholderDevice(deviceJid);
        }

        /// <summary>The bundle of a device out of a bundle answer, or null.</summary>
        private static PreKeyBundle Find(IList<KeyValuePair<string, PreKeyBundle>> bundles, string deviceJid)
        {
            if (bundles == null) return null;

            for (int i = 0; i < bundles.Count; i++)
            {
                if (bundles[i].Key == deviceJid) return bundles[i].Value;
            }

            return null;
        }

        /// <summary>The message shape that matches the file: the four builders, chosen once.</summary>
        private static Message MessageFor(UploadedMedia uploaded, string caption, uint seconds, bool voiceNote)
        {
            if (uploaded.MediaType == MediaKeys.Image) return MediaUpload.Image(uploaded, caption);
            if (uploaded.MediaType == MediaKeys.Video) return MediaUpload.Video(uploaded, caption, seconds);
            if (uploaded.MediaType == MediaKeys.Audio) return MediaUpload.Audio(uploaded, seconds, voiceNote);

            return MediaUpload.Document(uploaded, caption);
        }

        /// <summary>
        /// The addresses a send was sealed for, as the log prints them.
        ///
        /// Why the addresses and not only their number: on 2026-11-01 the line said `over 2
        /// device(s)` and every one of them was spelled `…:0@…` - an address no device has -
        /// so the server took the stanza and nothing arrived. A count cannot be checked
        /// against what the phone should have received; an address can, and the phone is the
        /// bare user address.
        /// </summary>
        private static string SealedFor(IList<KeyValuePair<string, SessionRecord>> devices)
        {
            // And how the ciphertext for each of them is shaped: `pkmsg` opens a session and
            // carries the pre-keys, `msg` rides the one that is there. A device that answers
            // one and not the other is the difference between "the phone cannot read this" and
            // "the phone never got it", and a count of devices cannot say which.
            var text = new System.Text.StringBuilder("[");
            for (int i = 0; i < devices.Count; i++)
            {
                if (i > 0) text.Append(", ");
                text.Append(devices[i].Key);
                text.Append(devices[i].Value == null ? "=?"
                    : (devices[i].Value.PreKeyPending ? "=pkmsg" : "=msg"));
            }

            return text.Append("]").ToString();
        }

        /// <summary>The `mediatype` attribute: the reference's `getMediaType`, `ptt` included.</summary>
        private static string MediaWord(string mediaType, bool voiceNote)
        {
            if (mediaType == MediaKeys.Audio && voiceNote) return "ptt";

            return mediaType;
        }

        /// <summary>What the chat row shows: the caption, or the file's own name.</summary>
        private static string RowText(UploadedMedia uploaded, string caption)
        {
            if (!string.IsNullOrEmpty(caption)) return caption;
            if (!string.IsNullOrEmpty(uploaded.FileName)) return uploaded.FileName;

            return "[" + uploaded.MediaType + "]";
        }

        /// <summary>The session a send needs, or the sentence that says why there is none.</summary>
        private NativeSession OpenSession()
        {
            NativeSession session = _session;
            if (session == null || !session.IsOpen) throw new ProtocolException("there is no open account to send on");

            return session;
        }

        /// <summary>
        /// The sessions one chat's devices need, one per device, asked for on the wire every
        /// time.
        ///
        /// Why per send and not cached: a contact who linked a new phone - or removed one -
        /// would otherwise be written to at the device list they had yesterday. What is *not*
        /// re-done is the session itself: an established one is what the ratchet is for
        /// (`DeviceDirectory.Session`).
        /// </summary>
        private async Task<DirectTarget> DevicesAsync(NativeSession session, string jid, SendBudget budget)
        {
            // The address on the wire, which is not always the address of the row: a chat
            // whose `@lid` this phone knows is sent by that LID, because a device list for
            // the number it used to have is a list of devices nobody reads (`WireAddress`).
            string address = DirectSend.WireAddress(jid, NameCache.Book.LidFor(jid));
            Diag.Ok("native: " + jid + " is addressed by "
                + (address == jid ? "its number" : "its lid") + " " + address);

            // And when the number is the only address there is a device behind: a LID this
            // phone knows the pair of may still answer nothing (an account that has moved
            // back, a pair learned from a message and never used). A send that fails loudly
            // on the address that is only a guess is worse than one that falls back to the
            // address that did work, so the number is tried again before the send is given
            // up - and both answers are named in the log.
            if (address != jid)
            {
                try
                {
                    return await ResolveDevicesAsync(session, address, budget);
                }
                catch (ProtocolException error)
                {
                    Diag.Failed("native: no devices behind the lid of " + jid, error);
                    Diag.Ok("native: asking the number " + jid + " instead");
                }
            }

            return await ResolveDevicesAsync(session, jid, budget);
        }

        /// <summary>
        /// The same question asked of one address: who is behind it, what their keys are, and
        /// the sessions to seal for.
        /// </summary>
        private async Task<DirectTarget> ResolveDevicesAsync(NativeSession session, string address, SendBudget budget)
        {
            // Two questions, and they are two different answers. `Query` is the `usync`
            // device list (`user > devices > device-list > device[id]`); only
            // `BundleQuery` is answered with the keys (`registration`, `identity`,
            // `skey`, `key`). This used to hand the device list to `Bundles`, which is
            // the group path's second answer read as if it were the first: the first
            // `user.Child("registration")` is null there, so a text to one person ended
            // in a NullReferenceException before a stanza existed.
            //
            // The rule itself is `DirectSend`, in the protocol core: the desktop runner
            // tests it end to end, because this service needs the Windows Phone runtime
            // and the runner cannot build it.
            //
            // Two people are asked in one query, and the second one is this account. The
            // recipient's devices get the message, ours get the device-sent copy that makes
            // the words appear as sent on the phone (`Socket/messages-send.js`,
            // `getUSyncDevices([meId, jid])`): a send that skipped them left the phone's own
            // chat with no trace of anything written here. Both in the **same family** as the
            // destination: a phone-number stanza carrying `@lid` devices under it is the
            // mixed shape the server answers with 479.
            string ours = OwnUserFor(address);
            var asked = new List<string>();
            if (!string.IsNullOrEmpty(ours)) asked.Add(ours);
            asked.Add(address);

            // Within the send's budget, and with the last answer for this chat as the way out:
            // who a person's devices are does not change between two messages, and a send that
            // fails because the list was slow is worse than one written to the devices this
            // phone already knows (`RememberDevices`). A chat this phone has never written to
            // has no copy and the question is worth its whole deadline - but it is an answer
            // the send will not get twice. Its whole deadline is the query's own
            // (`AnswerSeconds`), not the few seconds left of the send budget: the first
            // message to a chat that met the budget's end failed outright, there being no
            // list to fall back on, and with it every message after it (nothing was
            // remembered to fall back on). A chat with a copy still goes at once.
            int secondsForList = LastDevices(address) == null ? AnswerSeconds : SecondsIn(budget);
            BinaryNode devicesAnswer = null;
            try
            {
                devicesAnswer = await RequestAsync(session, DeviceDirectory.Query(asked, _random), false,
                    secondsForList);
            }
            catch (ProtocolException silent)
            {
                devicesAnswer = LastDevices(address);
                if (devicesAnswer == null) throw;

                Diag.Failed("native: the device list of " + address + " did not answer within "
                    + secondsForList + " s, so the last one is used", silent);
            }
            RememberDevices(address, devicesAnswer);

            string ourJid = _account == null ? null : _account.Jid;
            string ourLid = _account == null ? null : _account.Lid;
            IList<string> targets = DirectSend.Targets(devicesAnswer, ourJid, ourLid);

            SessionStore store = await SessionsAsync();
            IList<string> missing = DirectSend.WithoutSession(targets, store);

            BinaryNode bundleAnswer = null;
            if (missing.Count > 0)
            {
                // Two shapes, because one of them can be ignored in silence: on
                // 2026-10-30 the per-device query went out and no answer ever came for its
                // id (`diag.log`: the device list answered, the bundle query did not), so
                // every one-to-one message ended in `the server did not answer`. A query a
                // server ignores is not a refusal - it is a dead end - so the same question
                // is asked again per person, which is the shape WhatsApp answers with the
                // bundles of every device that person has.
                // The catch does not await (C# 5 answers CS1985): it records why the
                // first shape failed, and the second ask happens after it.
                // The keys a device with no session needs, and the only question allowed to
                // outlast the budget: when every device of the chat is one this phone has never
                // written to, there is no message without an answer. One device out of several
                // is skipped and named instead - the others get the message.
                int secondsForBundles = missing.Count == targets.Count ? AnswerSeconds : SecondsIn(budget);
                ProtocolException silent = null;

                try
                {
                    bundleAnswer = await RequestAsync(session, DeviceDirectory.BundleQuery(missing, _random),
                        false, secondsForBundles);
                }
                catch (ProtocolException error)
                {
                    silent = error;
                }

                if (silent != null)
                {
                    Diag.Failed("native: the per-device bundle query", silent);

                    var people = new List<string>();
                    for (int i = 0; i < missing.Count; i++)
                    {
                        string person = DeviceDirectory.UserJid(missing[i]);
                        if (string.IsNullOrEmpty(person) || people.Contains(person)) continue;

                        people.Add(person);
                    }

                    Diag.Ok("native: asking the bundles per person instead (" + people.Count
                        + " of them), because a query with no answer is not a no");

                    bundleAnswer = await RequestAsync(session,
                        DeviceDirectory.BundleQueryForUser(people, _random), false, secondsForBundles);
                }
            }

            DirectSendPlan plan = DirectSend.Plan(targets, bundleAnswer, _account, store, _random);

            // A device the server hands no key for is skipped and named, exactly as the
            // group path does: one unreachable device must not take the message.
            for (int i = 0; i < plan.Skipped.Count; i++)
            {
                Diag.Ok("native: no bundle for " + plan.Skipped[i] + ", so it is not written to");
            }

            if (plan.Devices.Count == 0) throw new ProtocolException("the server handed no key for " + address);

            var target = new DirectTarget();
            target.To = address;
            target.Devices = plan.Devices;

            return target;
        }

        /// <summary>
        /// Reads the session store again for every device whose key would go out as a pre-key
        /// message, and keeps the stored record when the peer has answered since the plan was
        /// made: `pkmsg` and `msg` carry the same key under two wrappers, and the wrapper is
        /// what the offer is checked against.
        ///
        /// Nothing here can establish a session by itself - only a message the other phone
        /// sends and this one opens does that (`SessionRecord.Decrypt` lowers the flag). What
        /// this removes is the *stale* answer: a `pkmsg` written for a session the callee had
        /// already answered while the device list was being read.
        /// </summary>
        private async Task RefreshEstablishedAsync(DirectTarget target)
        {
            if (target == null || target.Devices == null) return;

            SessionStore store = await SessionsAsync();

            for (int i = 0; i < target.Devices.Count; i++)
            {
                string device = target.Devices[i].Key;
                SessionRecord planned = target.Devices[i].Value;

                if (string.IsNullOrEmpty(device) || planned == null || !planned.PreKeyPending) continue;

                SessionRecord stored = store.Load(device);
                if (stored == null || !stored.HasSession || stored.PreKeyPending) continue;

                target.Devices[i] = new KeyValuePair<string, SessionRecord>(device, stored);
                Diag.Ok("native: " + device + " has answered since its session was planned, so "
                    + "the call key goes out as a message and not as a pre-key message");
            }
        }

        /// <summary>
        /// The offer's own fields: `calls/wire` in the local settings, in the form
        /// `caller_pn=.;caller_country_code=.;joinable=false`.
        ///
        /// When nothing is written down yet, the values this account can state about itself are
        /// written once and used from then on (`CallWireProfile.ForAccount`): the caller is the
        /// number inside this account's own JID, and a call it places is one person calling one
        /// person, so it cannot be joined. The values are never learned from the callee's own
        /// offer - its `caller_pn` is *their* number.
        ///
        /// The one value the app cannot read off the account is the country. It is
        /// <see cref="SelfCountryCode"/>: a JID carries digits only, and the letter code is not
        /// derivable from them. The official engine keeps the same string in its own app
        /// settings - `tone_playback_manager: use self_country_code from app_settings` - so the
        /// shape is the reference's, and the value is this account's.
        /// </summary>
        private static CallWireProfile CallWireProfileFromStore(string ownJid)
        {
            object stored;
            string text = null;
            if (Windows.Storage.ApplicationData.Current.LocalSettings.Values.TryGetValue(CallWireKey, out stored))
            {
                text = stored as string;
            }

            CallWireProfile written = CallWireProfile.FromStore(text);
            if (written != null) return written;

            CallWireProfile seed = CallWireProfile.ForAccount();
            if (seed == null) return null;

            string line = seed.ToStore();
            if (string.IsNullOrEmpty(line)) return null;

            Windows.Storage.ApplicationData.Current.LocalSettings.Values[CallWireKey] = line;
            Diag.Ok("native: calls/wire was empty, so the offer now names this account: " + line);

            return seed;
        }

        /// <summary>Where the offer's own fields are written down, one line, no key ever.</summary>
        private const string CallWireKey = "calls/wire";

        /// <summary>
        /// The country this account's number belongs to, as the offer's `caller_country_code`
        /// carries it (the international code, without the plus: this account's number starts
        /// with 39). The app cannot derive it from the JID, so it is stated here once.
        /// </summary>
        private const string SelfCountryCode = "IT";

        /// <summary>
        /// The reader has seen this chat. The chat list keeps its own count so that a message
        /// arriving next is one, not the pile that was already read; the receipt below is the
        /// other half of the same decision.
        /// </summary>
        public void MarkChatRead(string jid)
        {
            _chats.MarkRead(jid);
        }

        /// <summary>Every conversation at once, for "read all".</summary>
        public void MarkAllChatsRead()
        {
            _chats.MarkAllRead();
        }

        /// <summary>How many messages of this chat are waiting, as the chat list counts them.</summary>
        public int UnreadFor(string jid)
        {
            return _chats.UnreadFor(jid);
        }

        /// <summary>
        /// The confirmation of delivery: the `receipt` that tells the one who wrote a message
        /// that it arrived. The shape is the reference's own (`FunXMPP.SendReceipt`): the
        /// first id on the node, `type` beside it, and the time only where the type means one
        /// - `read` carries the moment it was read, `delivery` needs none.
        ///
        /// It is the half this app was missing. The `ack` answers the server and the server
        /// then stops re-sending, but nobody told the sender, and a device that never confirms
        /// is one the server keeps feeding through the backlog instead of the socket - which
        /// is a message that arrives when the app restarts and not when it is sent.
        /// </summary>
        private async Task ConfirmDeliveryAsync(NativeSession session, IncomingMessage incoming)
        {
            if (incoming == null) return;
            if (string.IsNullOrEmpty(incoming.Id) || string.IsNullOrEmpty(incoming.From)) return;

            await session.SendAsync(IncomingMessage.Receipt(incoming.From,
                new List<string> { incoming.Id }, "delivery", NowSeconds()));

            Diag.Ok("native: confirmed " + incoming.Id + " to " + incoming.From
                + " as delivered");
        }

        /// <summary>Marks a chat's messages read: the receipt is what stops the peer's phone showing them unread.</summary>
        public async Task MarkReadAsync(string jid, IList<string> ids)
        {
            if (ids == null || ids.Count == 0) return;

            NativeSession session = _session;
            if (session == null || !session.IsOpen) return;

            await session.SendAsync(IncomingMessage.Receipt(jid, ids, "read", NowSeconds()));
        }

        /// <summary>This phone is typing in a chat, or has stopped.</summary>
        public async Task SendTypingAsync(string jid, bool typing)
        {
            NativeSession session = _session;
            if (session == null || !session.IsOpen) return;

            string ourJid = _account == null ? null : _account.Jid;
            await session.SendAsync(Conversation.Typing(ourJid, jid,
                typing ? Conversation.Composing : Conversation.Paused));
        }

        /// <summary>
        /// Says where this phone is: `available`, or `unavailable` when the app is going
        /// away. The push name is what the server passes on.
        ///
        /// Why the state is read and not assumed: the suspension sends `unavailable`, and
        /// this method used to answer every call with `available` - so the one moment the
        /// phone was frozen also told WhatsApp it was still there.
        /// </summary>
        public async Task SendPresenceAsync(string state)
        {
            NativeSession session = _session;
            if (session == null || !session.IsOpen) return;

            string type = state == SessionKeepAlive.Unavailable
                ? SessionKeepAlive.Unavailable
                : SessionKeepAlive.Available;

            await session.GoPresenceAsync(_account == null ? null : _account.PushName, type);
        }

        /// <summary>
        /// Ask the server for the messages this phone missed while it was suspended.
        ///
        /// WP8.1 freezes the process when the app is backgrounded: the socket stays open but
        /// nothing reads it, and the server queues what arrives. A resume that only pings
        /// proves the socket is alive and never asks for the queue, so the list stays on
        /// what it had - "le chat non si aggiornano". Sending `offline_batch` is what the
        /// answer to `offline_preview` is; the server treats a proactive one the same way.
        /// </summary>
        public async Task AskForBacklogAsync()
        {
            NativeSession session = _session;
            if (session == null || !session.IsOpen) return;

            await session.SendAsync(ClientState.OfflineBatch());
            Diag.Ok("native: asked the server for " + ClientState.OfflineBatchCount
                + " message(s) of the backlog (the app came back)");
        }

        /// <summary>
        /// How long a resume waits for the answer to its ping. Shorter than the keep-alive's
        /// ceiling: the app has just come back and a person is looking at a list that has not
        /// changed, so a connection that does not answer promptly is one to replace rather
        /// than one to wait on.
        /// </summary>
        private const int ResumeAnswerSeconds = 8;

        /// <summary>
        /// The app has come back to the foreground: is this connection still a connection?
        ///
        /// Why it is not left to the keep-alive: WP8.1 freezes the process while the app is
        /// suspended, and the socket is usually gone by the time it resumes - closed by the OS
        /// or dropped by the server for being silent. Nothing observes a socket closed from
        /// the outside, so the read sits in a frame that will never come and the app keeps
        /// drawing the list it had: "it does not update", which looks like a broken app and
        /// is a connection nobody checked.
        ///
        /// True when the server answered, which is also when it is worth telling it that this
        /// phone is here again.
        /// </summary>
        public async Task<bool> CheckAsync()
        {
            NativeSession session = _session;

            if (!_running)
            {
                Start();
                return false;
            }

            if (session == null || !session.IsOpen) return false;

            DateTime sent = DateTime.UtcNow;

            try
            {
                await session.PingAsync();
            }
            catch (Exception error)
            {
                // The send itself failed: the read that is waiting on this socket is about to
                // fail too, and the loop above takes it from there.
                Diag.Failed("NativeConnection/check", error);
                return false;
            }

            for (int waited = 0; waited < ResumeAnswerSeconds; waited++)
            {
                if (!session.IsOpen) return false;

                if (_lastNode > sent)
                {
                    Diag.Ok("native: the connection answered after the resume");
                    return true;
                }

                await Task.Delay(1000);
            }

            Diag.Ok("native: nothing came back after the resume - dialling again");
            Status = "the connection was lost while suspended - dialling again";

            Guarded.RunGuarded("NativeConnection/restart", RestartAsync);

            return false;
        }

        private static uint NowSeconds()
        {
            return (uint)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
        }

        /// <summary>
        /// The answer to a stanza this phone could not take: a `retry` receipt, which asks the
        /// sender to send it again, instead of the `ack` that would throw it away.
        ///
        /// Why it is one method and not two copies: the two callers are the stanza that did
        /// not open and the history sync that did not land, and both of them must leave the
        /// stanza unacknowledged for the same reason (the server re-sends what nobody
        /// acknowledged). A failure of the receipt itself is named and survived: the stanza is
        /// still unacknowledged, which is the answer that matters.
        /// </summary>
        private async Task AskAgainAsync(NativeSession session, BinaryNode node, Credentials account)
        {
            try
            {
                await session.SendAsync(IncomingMessage.RetryReceipt(node, NowSeconds(),
                    account == null ? 0 : account.RegistrationId));
                Diag.Ok("native: asked " + node.Attrs["from"] + " to send " + node.Attrs["id"] + " again");
            }
            catch (Exception again)
            {
                Diag.Failed("NativeConnection/retry receipt", again);
            }
        }

        /// <summary>
        /// A request to this account's own devices - the way a companion gets history after
        /// the pairing (`MessageProtocol`). It travels as a message to this account's own
        /// JID carrying the peer marks the reference gives one
        /// (`@whiskeysockets/baileys`, `Socket/messages-send.ts`, `sendPeerDataOperationMessage`),
        /// and the primary reads it out of its `deviceSentMessage` copy like anything else
        /// this phone writes.
        /// </summary>
        public async Task<string> SendPeerDataOperationAsync(byte[] protocolMessage)
        {
            if (protocolMessage == null || protocolMessage.Length == 0)
            {
                throw new ProtocolException("a peer request needs its bytes");
            }

            NativeSession session = OpenSession();
            Message message = Message.Carrying(protocolMessage);

            SendBudget budget = SendClock();

            // The account and not this phone's device: the reference addresses the request
            // to `jidNormalizedUser(creds.me.id)` (`Socket/messages-send.ts`,
            // `sendPeerDataOperationMessage`), and the device form would ask the device list
            // about one device and write that device into the stanza's `to` and into the
            // `deviceSentMessage` copy it carries.
            string mine = _account == null ? null : DeviceDirectory.UserJid(_account.Jid);
            if (string.IsNullOrEmpty(mine))
            {
                throw new ProtocolException("a peer request needs this account's own JID");
            }

            // The device list of this account, asked the way a send asks it: our own
            // devices are the audience (`DirectSend.Targets` drops this phone's own), and
            // the sessions of the ones we have never written to are opened from their
            // bundles like any other send's.
            DirectTarget target = await DevicesAsync(session, mine, budget);
            string id = OutgoingMessage.Id(_random);
            uint timestamp = NowSeconds();

            SessionStore store = await SessionsAsync();
            try
            {
                await WriteAsync(session, id, OutgoingMessage.PeerNode(target.To, id, message,
                    target.Devices, timestamp, _random, OurJids(), OurIdentity()));
            }
            finally
            {
                KeepSessions(target.Devices, store);
            }

            Diag.Ok("native: peer request " + id + " left for " + target.To
                + " over " + target.Devices.Count + " device(s) " + SealedFor(target.Devices));
            return id;
        }

        /// <summary>
        /// The whole history, asked for again (`FULL_HISTORY_SYNC_ON_DEMAND`). The pairing
        /// is no longer the one moment the history can arrive: a login that brought none is
        /// the moment to ask, and a request that does not go through is named in the log and
        /// leaves the pairing route unchanged.
        /// </summary>
        public async Task RequestFullHistoryAsync(string reason)
        {
            try
            {
                string requestId = OutgoingMessage.Id(_random);
                await SendPeerDataOperationAsync(MessageProtocol.FullHistorySyncOnDemandRequest(requestId));
                Diag.Ok("native: the whole history asked for (" + reason + "), request " + requestId);
            }
            catch (Exception asked)
            {
                Diag.Failed("NativeConnection/full history request", asked);
            }
        }

        /// <summary>
        /// One chat's history (`HISTORY_SYNC_ON_DEMAND`), the way a companion asks for what
        /// the sync did not bring (`Socket/messages-send.ts`, `fetchMessageHistory`): the
        /// answer arrives as the `ON_DEMAND` chunk of the history sync, which the reader
        /// already accepts. The chat is named by its wire address for the same reason a
        /// message is (`DirectSend.WireAddress`): the history of an account that moved to
        /// LIDs is filed under the LID.
        /// </summary>
        public async Task RequestChatHistoryAsync(string chatJid, int count)
        {
            if (string.IsNullOrEmpty(chatJid)) return;
            if (count <= 0) count = 100;

            try
            {
                string address = DirectSend.WireAddress(chatJid, NameCache.Book.LidFor(chatJid));
                await SendPeerDataOperationAsync(MessageProtocol.HistorySyncOnDemandRequest(address, null, false, count, 0));
                Diag.Ok("native: the history of " + address + " asked for, " + count + " message(s)");
            }
            catch (Exception asked)
            {
                Diag.Failed("NativeConnection/chat history request", asked);
            }
        }

        /// <summary>
        /// The messages of a group member that are waiting for their key, read now if it
        /// arrived.
        ///
        /// Why the trigger is every group stanza and not the one that carried the key: the key
        /// can come in a stanza of its own, inside `participants` of one that also carries a
        /// message, or in the copy another device of the same member sent - and all three end
        /// in the same store under the same name. Asking the store is one lookup, and a lookup
        /// with nothing to read is the ordinary case.
        ///
        /// Why the order matters: they are read oldest first, and each one goes through the
        /// path a stanza off the wire goes through - the ack, the row, the media - because by
        /// then it is exactly that. One that still cannot be opened - a chain that moved past it
        /// while the key was missing - is answered like any other stanza that did not open, with
        /// a retry receipt, and the one whose key is gone again is held again by
        /// `ReadMessageAsync`.
        /// </summary>
        private async Task RetryHeldAsync(NativeSession session, Credentials account, BinaryNode node, int generation)
        {
            if (node == null) return;

            string groupJid = node.Attrs["from"];
            string participant = node.Attrs["participant"];
            if (!GroupDirectory.IsGroup(groupJid) || string.IsNullOrEmpty(participant)) return;
            if (!_held.Has(groupJid, participant)) return;

            SessionStore store = await SessionsAsync();
            if (store.LoadSenderKey(groupJid + "/" + participant) == null) return;

            IList<BinaryNode> held = _held.Drain(groupJid, participant);
            if (held.Count == 0) return;

            Diag.Ok("native: the sender key of " + participant + " in " + groupJid
                + " arrived, reading " + held.Count + " held message(s)");

            for (int i = 0; i < held.Count; i++)
            {
                await ReadMessageAsync(session, account, held[i], generation);
            }
        }

        /// <summary>
        /// A message whose payload is media: the row first, then the bytes.
        ///
        /// The row goes out before the download is even started, because the bubble - a photo
        /// with its caption, or a voice note with its seconds - is what a person sees while
        /// the bytes are still coming, and a chat that stayed empty for the length of a 4 MB
        /// download would look like a message that never arrived.
        ///
        /// Every failure here is named and survived. A photo that cannot be downloaded - the
        /// phone lost its connection half way, the blob was taken down, the signature does not
        /// match - is a bubble that stays without its picture, and it must not be a session
        /// that ends. The message was acknowledged before this ran, so the server will not
        /// send it again either way.
        ///
        /// The encoded `Message` travels on the row, so the app reads a photo the same way
        /// whether it came in live or came out of the history: one decoder, one place the
        /// media type is worked out (`MediaMessages.Of`).
        /// </summary>
        private async Task ReadMediaAsync(IncomingMessage incoming)
        {
            MediaInfo info = MediaMessages.Of(incoming.Content);
            if (info == null)
            {
                // The chat is still a chat. A sticker, a poll, an edit, a contact card or a
                // media this build has no reader for says the conversation exists and just
                // moved, and dropping the row with the message left a group able to write
                // without ever appearing in the list (the phone of 2026-10-23). No bubble is
                // added: the row takes the time and the place, and says nothing else.
                NoteChatOf(incoming);

                Diag.Ok("native: message " + incoming.Id + " carries nothing this client reads yet");
                return;
            }

            var message = new HistoryMessage();
            message.Jid = incoming.Chat;
            message.Id = incoming.Id;
            message.Timestamp = incoming.Timestamp;
            message.Sender = NameCache.Book.Canonical(incoming.Sender);
            message.SenderName = incoming.PushName;
            message.IsViewOnce = incoming.Content.IsViewOnce;
            message.Encoded = incoming.Content.Encode();

            if (_chats.AddIncoming(message))
            {
                Diag.Ok("native: " + info.Type + " " + incoming.Id + " from " + incoming.From);

                HistoryConversation row = _chats.Find(message.Jid);
                if (row != null) _chats.RefreshName(row);
                if (row != null && ChatArrived != null) ChatArrived(this, row);
                if (MessageArrived != null) MessageArrived(this, message);
            }

            if (!info.IsFetchable)
            {
                Diag.Ok("native: the media of " + incoming.Id + " names no key or no address");
                return;
            }

            byte[] bytes;
            try
            {
                bytes = await MediaDownload.FetchAsync(new WinRtMediaFetcher(), info.MediaKey,
                    info.Type, info.DirectPath, info.Url, info.FileSha256, info.FileEncSha256, info.FileLength);
            }
            catch (Exception error)
            {
                // The bubble stays, without its picture. A tap asks again (the media info is
                // on the bubble), so a download that failed once is not a message that can
                // never be opened.
                Diag.Failed("NativeConnection/media " + incoming.Id, error);
                return;
            }

            Diag.Ok("native: " + bytes.Length + " byte(s) of " + info.Type + " for " + incoming.Id);

            AnnounceMedia(message.Jid, incoming.Id, info, bytes);
        }

        /// <summary>
        /// A chat that arrived with a message this build cannot draw: the row, and no bubble.
        ///
        /// False cases are the addresses that are not conversations - `status@broadcast`, a
        /// channel and the placeholder the server writes for "no account" - so this never puts
        /// a row on the list that WhatsApp itself would not show.
        /// </summary>
        private void NoteChatOf(IncomingMessage incoming)
        {
            if (incoming == null || incoming.Chat == null) return;
            if (!JidUtils.IsConversation(incoming.Chat)) return;
            if (!_chats.NoteIncoming(incoming.Chat, incoming.Timestamp)) return;

            HistoryConversation row = _chats.Find(incoming.Chat);
            if (row != null) _chats.RefreshName(row);

            // The row moved, but the news is still news: a sticker, a poll or a contact
            // card this build cannot draw is an unread message to whoever is not looking.
            // It counts and it alerts - what it does not do is add a bubble.
            if (!incoming.IsOurEcho)
            {
                if (row != null) row.UnreadCount++;
                if (AlertArrived != null) AlertArrived(this, incoming);
            }

            if (row != null && ChatArrived != null) ChatArrived(this, row);

            Diag.Ok("native: " + incoming.Chat + " is in the list from a message this build does not draw");
        }

        /// <summary>The bytes of a media message, for the app to put in the bubble.</summary>
        private void AnnounceMedia(string jid, string id, MediaInfo info, byte[] bytes)
        {
            if (MediaArrived == null) return;

            var arrival = new MediaArrival();
            arrival.Jid = jid;
            arrival.Id = id;
            arrival.Info = info;
            arrival.Bytes = bytes;

            MediaArrived(this, arrival);
        }

        /// <summary>
        /// The bytes of a media message this phone already knows about but has not got - a row
        /// from the history, or one whose download failed earlier.
        /// </summary>
        public Task<byte[]> DownloadMediaAsync(MediaInfo info)
        {
            if (info == null) throw new ProtocolException("there is no media to download");
            if (!info.IsFetchable) throw new ProtocolException("this media names no key or no address");

            return MediaDownload.FetchAsync(new WinRtMediaFetcher(), info.MediaKey, info.Type,
                info.DirectPath, info.Url, info.FileSha256, info.FileEncSha256, info.FileLength);
        }

        /// <summary>
        /// Somebody's picture: the query answers a URL, the URL answers the JPEG.
        ///
        /// Two round trips and not one, because that is the shape: the picture query is asked
        /// with `query="url"` and answers a signed, expiring address (`ProfilePictures`), so
        /// the bytes are fetched at once and it is the bytes the caller keeps.
        ///
        /// Null when there is no picture, which is an answer and not a failure - a contact
        /// with no photo is the ordinary case.
        /// </summary>
        public async Task<AvatarAnswer> RequestAvatarAsync(string jid, bool preview)
        {
            var picture = new AvatarAnswer();
            if (string.IsNullOrEmpty(jid)) return picture;

            // Asked before the socket, not after: the chat list's pass runs from the first
            // start, before the login, and one throw per row is what this answer replaces.
            if (!IsLoggedIn)
            {
                picture.NoSession = true;
                return picture;
            }

            NativeSession session = OpenSession();

            BinaryNode answer = await RequestAsync(session, ProfilePictures.Query(
                OutgoingMessage.Id(_random), jid, preview ? ProfilePictures.Preview : ProfilePictures.Image),
                true);

            if (answer.Attrs["type"] == "error")
            {
                // An answer, not a failure: this chat has no picture this account may see.
                picture.Refused = true;
                return picture;
            }

            string url = ProfilePictures.Read(answer);
            if (url == null)
            {
                Diag.Ok("native: " + jid + " has no picture");
                return picture;
            }

            picture.Jpeg = await new WinRtMediaFetcher().GetAsync(url);
            Diag.Ok("native: " + picture.Jpeg.Length + " byte(s) of picture for " + jid);

            return picture;
        }

        /// <summary>
        /// The history the server just sent, into the chat list.
        ///
        /// Two shapes, both the reference's: a bootstrap carries the compressed payload
        /// inline, and every later chunk is a download behind the media path (the notification
        /// carries a mediaKey and a directPath, and `HistoryBlob` decrypts and inflates it
        /// like any other media). A notification that names neither is named in the log - a
        /// field that is missing must not look like a history that was empty.
        ///
        /// The download is awaited, and the answer says whether it landed: the acknowledgement
        /// of the stanza is the caller's, and it goes out only on a true. It is the one thing
        /// the server takes as "this sync is delivered", and WhatsApp sends the story of a
        /// device once per link - so an ack over a blob that never downloaded is the rest of
        /// the chat list gone, with no way to ask for it again.
        /// </summary>
        private async Task<bool> ApplyHistoryAsync(HistorySyncNotification notification, int generation)
        {
            HistorySync sync;

            try
            {
                if (notification.InlinePayload != null)
                {
                    sync = HistorySync.Decode(Zlib.Inflate(notification.InlinePayload));
                }
                else if (notification.MediaKey != null && !string.IsNullOrEmpty(notification.DirectPath))
                {
                    byte[] blob = await HistoryBlob.FetchAsync(new WinRtMediaFetcher(), notification);
                    sync = HistorySync.Decode(blob);
                    Diag.Ok("native: " + blob.Length + " byte(s) of downloaded history");
                }
                else
                {
                    // Nothing to fetch: the notification names neither a payload nor a blob.
                    // It is answered (true) and not asked for again - a retry would get the
                    // same empty notification back at every login, which is a conversation
                    // with the server that repairs nothing. The line is what says so in the
                    // log instead of a list that stops at whatever was already there.
                    Diag.Ok("native: history sync type " + notification.SyncType
                        + " carries neither an inline payload nor a mediaKey/directPath");
                    return true;
                }
            }
            catch (Exception error)
            {
                // A blob that will not download, or will not open, must not end the login:
                // this runs on the socket loop every message arrives on, and the rest of the
                // sync still has a chat list to fill. The failure is named with its address,
                // so the phone's log says which blob to look at - and the answer is false, so
                // the stanza stays unacknowledged and the server offers it again.
                Diag.Failed("NativeConnection/history", error);
                return false;
            }

            // A blob download can outlive the connection that requested it. A replaced or
            // forgotten account must not receive rows from that old connection's continuation.
            if (generation != _generation)
            {
                Diag.Ok("native: history from a replaced connection was ignored");
                return false;
            }

            ApplySync(sync);

            return true;
        }

        /// <summary>
        /// A decoded sync into the pages, in the order they expect: the calls and the statuses
        /// first (each is a list of its own), then the chat rows, then the messages those rows
        /// added, then whoever is listening. Both shapes above end here, so neither one has its
        /// own version of this.
        ///
        /// The messages come after their rows and before the burst is declared closed. They are
        /// the conversation a person opens - a sync that only filled the list is a list of chats
        /// that all open empty - and they come from `_chats.ApplyHistory`'s answer rather than
        /// from the chunk, so a re-delivered chunk hands the app nothing twice.
        /// </summary>
        private void ApplySync(HistorySync sync)
        {
            ApplyCalls(sync);
            ApplyStatuses(sync);
            PersistNames(sync);

            IList<HistoryMessage> fromTheSync = _chats.ApplyHistory(sync);
            Diag.Ok("native: history sync type " + sync.SyncType + " carried "
                + sync.Conversations.Count + " conversation(s), " + _chats.Rows.Count + " row(s) now");

            if (sync.Conversations.Count == 0)
            {
                Diag.Ok("native: this history sync carried no conversations; existing chat rows were kept");
            }

            AnnounceRows();

            if (MessageArrived != null)
            {
                for (int i = 0; i < fromTheSync.Count; i++) MessageArrived(this, fromTheSync[i]);
            }

            Diag.Ok("native: " + fromTheSync.Count + " message(s) of the sync are in the chats");

            if (SyncProgress != null) SyncProgress(this, sync.Progress);

            if (_chats.IsSyncComplete && HistoryFinished != null) HistoryFinished(this, sync);

            NameTheGroups();
        }

        /// <summary>
        /// Every row, announced: how a name that was learned after its row existed reaches the
        /// screen.
        ///
        /// Every row and not only the ones a chunk named: a sync that carries no conversation
        /// at all still carries names - that is exactly what the push-name chunk is (`syncType`
        /// 4, 438 names and nothing else on the account of 2026-10-22), and a loop over
        /// `sync.Conversations` told the list about none of them, so the names were learned,
        /// saved, and never drawn. `ApplyChat` reads the name it is handed, so a row announced
        /// again is a row renamed.
        /// </summary>
        private void AnnounceRows()
        {
            if (ChatArrived == null) return;

            for (int i = 0; i < _chats.Rows.Count; i++) ChatArrived(this, _chats.Rows[i]);
        }

        /// <summary>How many nameless groups one pass asks the server about.</summary>
        private const int NamelessGroups = 15;

        /// <summary>
        /// The chat list this client holds, for the refresh the app runs while it is open
        /// (`DataService.RefreshChatList`).
        ///
        /// Handed out as it is: the run starts on the UI thread and its continuations stay
        /// there, so a caller walking it from a timer is not racing a writer.
        /// </summary>
        public IList<HistoryConversation> ChatRows
        {
            get { return _chats.Rows; }
        }

        /// <summary>
        /// The groups this process has already asked about. It is a memory and not a flag, so
        /// that a group whose row appears in a later chunk is still named, while a group the
        /// server refuses (one this account left) is asked once and not at every chunk.
        /// </summary>
        private readonly HashSet<string> _groupsAsked = new HashSet<string>();

        /// <summary>
        /// Groups the sync did not name, asked of the server that knows them.
        ///
        /// Why: a group chat is called by its subject, and the subject lives on the server
        /// (`GroupDirectory`). The history carries it for most groups, but one whose row was
        /// made by a live message - or whose chunk arrived without its `name` - stays
        /// "Gruppo 120363412599616890" while the official app shows the subject; on the account
        /// of 2026-10-24 that was three rows of forty.
        ///
        /// The answer is an `iq`, and
        /// an `iq` is read by the same loop this sync is running on, so awaiting one here would
        /// be the loop waiting for itself (`RequestAsync`). It is bounded, and a pass with
        /// nothing to ask for costs one walk over the rows.
        /// </summary>
        private void NameTheGroups()
        {
            // No wait for a sync that has completed: the rows are read from the client's own
            // list, which is filled by the copy on the phone as well. Gating on a sync was
            // why a phone linked for days never asked: it had no sync left to complete.
            NativeSession session = _session;
            if (session == null || !session.IsOpen) return;

            Guarded.RunGuarded("NativeConnection/group names", delegate
            {
                return NameGroupsAsync(session);
            });
        }

        /// <summary>
        /// One metadata query per group chat that has no subject yet, and the row renamed from
        /// the answer. A group this account has left answers `error`, which is an answer and
        /// not a failure: one line, and the row keeps the name it had.
        /// </summary>
        private async Task NameGroupsAsync(NativeSession session)
        {
            // The addresses are collected before the first query: every `await` below is a
            // window in which the loop that reads the socket can add rows to this list.
            var wanted = new List<string>();
            IList<HistoryConversation> rows = _chats.Rows;
            for (int i = 0; i < rows.Count && wanted.Count < NamelessGroups; i++)
            {
                HistoryConversation row = rows[i];
                if (row == null || !GroupDirectory.IsGroup(row.Jid)) continue;

                // A row named only after its own address - `Gruppo 1203634…` - is not named
                // either: it is the placeholder this list writes when nobody has said what the
                // group is called, and the server knows the subject that replaces it. Skipping
                // every row that had a name kept the placeholder for ever, which is what the
                // account of 2026-11-23 showed on every group row.
                if (!ChatListMerge.LooksLikeFallback(row.Name, row.Jid)) continue;

                // Read, not written: a group is marked asked when the server answers (below),
                // because a query that failed is a question still open.
                lock (_groupsAsked)
                {
                    if (_groupsAsked.Contains(row.Jid)) continue;
                }

                wanted.Add(row.Jid);
            }

            if (wanted.Count == 0) return;

            int named = 0;
            for (int i = 0; i < wanted.Count; i++)
            {
                try
                {
                    BinaryNode answer = await RequestAsync(session,
                        GroupDirectory.Query(OutgoingMessage.Id(_random), wanted[i]), true);

                    // Asked and answered - a subject, or the refusal of a group this account
                    // has left, which is an answer too. A query that threw (no answer, a
                    // timeout) never reaches this line, so the next pass asks again instead
                    // of leaving the row on its fallback for ever.
                    MarkGroupAsked(wanted[i]);

                    GroupInfo group = GroupDirectory.Read(wanted[i], answer);

                    string subject = NameBook.Clean(group.Subject);
                    if (subject == null) continue;

                    HistoryConversation row = _chats.Find(wanted[i]);
                    if (row == null || row.Name == subject) continue;

                    row.Name = subject;
                    named++;

                    if (ChatArrived != null) ChatArrived(this, row);
                }
                catch (Exception error)
                {
                    Diag.Ok("native: no subject for " + wanted[i] + " (" + error.Message + ")");
                }
            }

            Diag.Ok("native: " + named + " of " + wanted.Count + " nameless group(s) took their subject");

            // One pass names at most `NamelessGroups`: the next one takes the next batch, so a
            // list of forty groups is named in a few passes instead of eight of forty for ever.
            // A pass that named nothing has nothing more to do.
            if (named > 0) NameTheGroups();
        }

        /// <summary>Written down only when the server answered: see `NameGroupsAsync`.</summary>
        private void MarkGroupAsked(string jid)
        {
            if (string.IsNullOrEmpty(jid)) return;

            lock (_groupsAsked)
            {
                _groupsAsked.Add(jid);
            }
        }

        /// <summary>
        /// The keys this account's app state is read with, from the store into this run.
        ///
        /// They are kept with the account because the phone shares them **once**: a client that
        /// held them in memory only could read its own address book for one run and never
        /// again.
        /// </summary>
        private void RememberStoredAppStateKeys(Credentials account)
        {
            if (account == null || account.AppStateKeys == null) return;

            for (int i = 0; i < account.AppStateKeys.Count; i++) _appStateKeys.Add(account.AppStateKeys[i]);
        }

        /// <summary>
        /// The keys a device is sent when it is linked (`APP_STATE_SYNC_KEY_SHARE`), stored and
        /// synced.
        ///
        /// Why before the echo check and not after it: this stanza **is** one of this account's
        /// own - the phone writes it - and the rule that keeps a phone from showing its own
        /// messages would throw away the only copy of the keys its app state is readable with.
        /// True when the stanza carried keys, which is what the log line says.
        /// </summary>
        private bool LearnAppStateKeys(NativeSession session, IncomingMessage incoming, Credentials account)
        {
            if (incoming == null || incoming.Content == null || incoming.Content.ProtocolMessage == null) return false;

            MessageProtocol protocol;
            try
            {
                protocol = MessageProtocol.Decode(incoming.Content.ProtocolMessage);
            }
            catch (ProtocolException)
            {
                return false;
            }

            if (protocol.KeyShare == null) return false;

            IList<AppStateKey> shared = AppStateKeys.Read(protocol.KeyShare);
            int added = 0;

            for (int i = 0; i < shared.Count; i++)
            {
                AppStateKey key = shared[i];
                if (!_appStateKeys.Add(key)) continue;

                added++;
                if (account.AppStateKeys == null) break;
                account.AppStateKeys.Add(key);
            }

            if (added > 0 && account.AppStateKeys != null)
            {
                try
                {
                    _store.Save(account);
                }
                catch (Exception error)
                {
                    Diag.Failed("NativeConnection/app-state keys", error);
                }
            }

            Diag.Ok("app-state: " + shared.Count + " key(s) shared, " + added + " new, " + _appStateKeys.Count
                + " held - the primary's address book is readable");

            if (!_appStateKeys.IsEmpty)
            {
                Guarded.RunGuarded("NativeConnection/app state", delegate
                {
                    return SyncAppStateAsync(session);
                });
            }

            return shared.Count > 0;
        }

        /// <summary>
        /// The account's own app state, read: the names the primary saved in its address book.
        ///
        /// Why it is not awaited by the login: it is one more query on a socket that is already
        /// reading messages, and a sync that fails - or that has no key yet, the ordinary case
        /// of a the first start after a re-link - must not hold the chat list up. Every failure
        /// ends in a line, because the difference between "this account has no saved names"
        /// and "this device cannot read them" is the whole question the feature answers.
        ///
        /// Only the names are applied. The same collection carries the pins, the mutes and the
        /// archive setting, and those are this phone's own (`ChatPreferences`): a snapshot that
        /// set them would undo what a person did on this device.
        /// </summary>
        private async Task SyncAppStateAsync(NativeSession session)
        {
            if (_appStateKeys.IsEmpty)
            {
                Diag.Ok("app-state: no key has been shared with this device, so the primary's address book cannot be read");
                return;
            }

            IList<AppStateCollection> collections;
            try
            {
                // One retry on silence only: a server that let the first query pass in silence
                // often answers the second. A refusal is an answer and is never asked again.
                BinaryNode answer = null;
                for (int attempt = 1; ; attempt++)
                {
                    try
                    {
                        answer = await RequestAsync(session,
                            AppStateSync.Query(OutgoingMessage.Id(_random)), true);
                        break;
                    }
                    catch (ProtocolException silent)
                    {
                        if (attempt >= 2 || silent.Message.IndexOf("did not answer", StringComparison.Ordinal) < 0) throw;
                        Diag.Ok("app-state: " + silent.Message + ", asking again");
                    }
                }

                if (answer == null || answer.Attrs["type"] == "error")
                {
                    Diag.Ok("app-state: the server refused the sync (" + (answer == null ? "no answer" : answer.ToString()) + ")");
                    return;
                }

                // The collections that did not parse are named and the rest are still read:
                // this used to be one call that threw on the first bad snapshot, so a single
                // unreadable collection cost the names of the other four (see `Read`).
                IList<string> unreadable;
                collections = AppStateSync.Read(answer, out unreadable);

                for (int i = 0; i < unreadable.Count; i++)
                {
                    Diag.Ok("app-state: a collection was not read: " + unreadable[i]);
                }
            }
            catch (Exception error)
            {
                Diag.Failed("NativeConnection/app-state", error);
                return;
            }

            int names = 0;

            for (int i = 0; i < collections.Count; i++)
            {
                AppStateCollection collection = collections[i];
                if (collection.Snapshot == null && collection.SnapshotReference == null
                    && collection.Patches.Count == 0) continue;

                AppStateResult applied;
                try
                {
                    await AppStateSync.ResolveSnapshotAsync(collection, new WinRtMediaFetcher());
                    applied = AppStateSync.Apply(collection, _appStateKeys);
                }
                catch (ProtocolException error)
                {
                    // A collection that does not verify is not half applied: the names in it
                    // are this account's or nobody's, and a mix is worse than none.
                    Diag.Ok("app-state: " + collection.Name + " was not read: " + error.Message);
                    continue;
                }

                for (int c = 0; c < applied.Contacts.Count; c++)
                {
                    if (RememberSavedContact(applied.Contacts[c])) names++;
                }

                Diag.Ok("app-state: " + collection.Name + " at version " + applied.Version + " carried "
                    + applied.Contacts.Count + " saved contact(s)");
            }

            if (names == 0) return;

            // The rows are on screen already: the sync is a name for a chat that is there.
            AnnounceRows();
            Diag.Ok("app-state: " + names + " name(s) from the primary's address book are in the list");
        }

        /// <summary>
        /// One name from the app state, written into the book under every address the action
        /// names: the index's, the phone number's and the `@lid`'s.
        ///
        /// Three and not one because they are the same person seen from three sides, and a row
        /// keyed on whichever the server used that day has to find the name - `NameBook`
        /// resolves the pair, and writing all three means the pair is not needed to show it.
        /// </summary>
        private static bool RememberSavedContact(SavedContact contact)
        {
            if (contact == null || string.IsNullOrEmpty(contact.Name)) return false;

            bool any = false;

            if (!string.IsNullOrEmpty(contact.LidJid) && !string.IsNullOrEmpty(contact.PnJid))
            {
                NameCache.RememberMapping(contact.LidJid, contact.PnJid);
            }

            // `NameCache` answers nothing - it writes the book and, when the name is news,
            // tells the file to save itself - so what this method reports is whether there
            // was a name to write at all, and that is read off the addresses.
            if (!string.IsNullOrEmpty(contact.Address))
            {
                NameCache.RememberSavedName(contact.Address, contact.Name);
                any = true;
            }

            if (!string.IsNullOrEmpty(contact.PnJid))
            {
                NameCache.RememberSavedName(contact.PnJid, contact.Name);
                any = true;
            }

            if (!string.IsNullOrEmpty(contact.LidJid))
            {
                NameCache.RememberSavedName(contact.LidJid, contact.Name);
                any = true;
            }

            return any;
        }

        /// <summary>
        /// What a sync said about names, written down even before the rows are: the LID pairs
        /// (field 15), the address book the primary shared (field 20) and the push names
        /// (field 7).
        ///
        /// Why here and not only inside `NativeChats`: the books are one (`NameCache.Book`),
        /// but the file that survives a restart is written by this layer. A sync that named a
        /// contact and was not persisted is forgotten at the next launch, and the contact goes
        /// back to being a number until it writes.
        /// </summary>
        private static void PersistNames(HistorySync sync)
        {
            int mappings = 0;
            int saved = 0;

            for (int i = 0; i < sync.LidMappings.Count; i++)
            {
                LidMapping mapping = sync.LidMappings[i];
                if (mapping == null) continue;

                NameCache.RememberMapping(mapping.Lid, mapping.PhoneNumber);
                mappings++;
            }

            for (int i = 0; i < sync.InlineContacts.Count; i++)
            {
                InlineContact contact = sync.InlineContacts[i];
                if (contact == null) continue;

                NameCache.RememberMapping(contact.LidJid, contact.PnJid);

                string name = contact.FullName;
                if (string.IsNullOrEmpty(name)) name = contact.FirstName;
                if (string.IsNullOrEmpty(name)) continue;

                NameCache.RememberSavedName(contact.PnJid, name);
                NameCache.RememberSavedName(contact.LidJid, name);
                saved++;
            }

            for (int i = 0; i < sync.Conversations.Count; i++)
            {
                HistoryConversation conversation = sync.Conversations[i];
                if (conversation == null) continue;

                NameCache.RememberMapping(conversation.LidJid, conversation.PnJid);
            }

            for (int i = 0; i < sync.PushNames.Count; i++)
            {
                HistoryPushName push = sync.PushNames[i];
                if (push == null) continue;

                NameCache.RememberPushName(push.Jid, push.Name);
            }

            if (mappings > 0 || saved > 0 || sync.PushNames.Count > 0)
            {
                Diag.Ok("native: the sync named " + mappings + " LID pair(s), "
                    + saved + " saved contact(s), " + sync.PushNames.Count + " push name(s)");
            }
        }

        /// <summary>
        /// One live message, before it is shown: the name the stanza carries and the phone
        /// number behind a LID.
        ///
        /// Why the message and not a query: `notify` and `sender_pn`/`participant_pn` are on
        /// every stanza, and a client that ignores them has to draw a number for somebody whose
        /// name it was just told. A LID whose pair is learned here folds its row into the
        /// number's (`NativeChats.LearnMapping`) and the pages are told (`ChatMerged`).
        /// </summary>
        private void LearnFrom(IncomingMessage incoming)
        {
            if (incoming == null) return;

            string sender = string.IsNullOrEmpty(incoming.Sender) ? incoming.Chat : incoming.Sender;
            sender = _chats.Names.Canonical(JidUtils.Normalize(sender));
            if (sender == null) return;

            if (!string.IsNullOrEmpty(incoming.PhoneNumber))
            {
                string phone = JidUtils.Normalize(incoming.PhoneNumber);

                NameCache.RememberMapping(sender, phone);

                if (_chats.LearnMapping(sender, phone))
                {
                    string to = _chats.Names.Canonical(sender);
                    Diag.Ok("native: " + sender + " is " + to + ", one chat");

                    if (ChatMerged != null) ChatMerged(this, new ChatMerge(sender, to));
                }
            }

            if (!string.IsNullOrEmpty(incoming.PushName))
            {
                NameCache.RememberPushName(sender, incoming.PushName);
            }
        }

        /// <summary>
        /// The call log a sync brought, added to what is already here and told to whoever is
        /// listening.
        ///
        /// Two syncs both carry the same records - the history is re-sent in chunks and its
        /// call log with it - so the ids are what keeps a call from appearing twice. There is
        /// no ceiling on the list and there does not need to be: it is what WhatsApp sent, and
        /// WhatsApp's own call log is bounded by the phone's storage, not by this client's
        /// memory (the page's rows come from `DataService`, which is where the list a person
        /// sees lives).
        /// </summary>
        private void ApplyCalls(HistorySync sync)
        {
            // This account's own JID, because the record's creator is us on every call we
            // made (`Calls.FromHistory`).
            IList<CallLogEntryModel> arrived = Calls.FromHistory(sync, Jid);
            if (arrived.Count == 0) return;

            for (int i = 0; i < arrived.Count; i++)
            {
                bool known = false;
                for (int k = 0; k < _calls.Count; k++)
                {
                    if (_calls[k].Id == arrived[i].Id) { known = true; break; }
                }

                if (!known) _calls.Add(arrived[i]);
            }

            Diag.Ok("native: " + arrived.Count + " call(s) in the history, " + _calls.Count + " known");

            if (CallsScanned != null) CallsScanned(this, _calls);
        }

        /// <summary>
        /// The call log as it stands, told to whoever just asked for it.
        ///
        /// Why there is nothing to ask the server: the log arrived with the history (see
        /// `ApplyCalls`), and re-asking would be a query WhatsApp has no answer for. A page
        /// that opens before the first sync therefore shows an empty log and fills when the
        /// sync arrives - which is the same moment the chat list fills.
        /// </summary>
        public Task ScanCallsAsync()
        {
            if (CallsScanned != null) CallsScanned(this, _calls);

            Diag.Ok("native: the call log has " + _calls.Count + " entry(ies)");

            return Task.FromResult(0);
        }

        /// <summary>
        /// Refuses a call: the `call` node with a `reject` child, on the one socket.
        /// </summary>
        public async Task RejectCallAsync(string callId, string jid)
        {
            NativeSession session = OpenSession();
            string creator = CallCreatorFor(callId);

            await session.SendAsync(Calls.Reject(callId, jid, creator, null));
            ForgetCallCreator(callId);

            // A refused call never reaches its media, so the key it carried is forgotten here:
            // keeping it would let a later call inherit a key that was sealed for another one.
            _incomingCallKey = null;
            _incomingCallId = null;
            _incomingKeyTask = null;

            Diag.Ok("native: refused the call " + callId + " from " + jid);
        }

        /// <summary>
        /// A call node arrived: read it, say it in the log, and hand it to whoever is
        /// watching (the call banner, through `DataService`).
        ///
        /// The log line is the diagnostic this feature needs most: the shape of an offer is
        /// the part of the protocol this client is least sure of, and a line naming the verb,
        /// the id and whether it is video is what turns "the phone did not ring" into "the
        /// node said `transport`". Nothing here answers the node: the answer is a decision
        /// the user makes, in the banner.
        /// </summary>
        private void AnnounceCall(BinaryNode node)
        {
            CallSignal signal = CallSignaling.Read(node);

            if (signal == null || string.IsNullOrEmpty(signal.CallId))
            {
                Diag.Ok("native: a call node this client cannot read: " + (node == null ? "no node" : node.ToString()));
                return;
            }

            RememberCallCreator(signal.CallId, signal.CallCreator);
            if (string.IsNullOrEmpty(signal.CallCreator))
            {
                Diag.Ok("native: call " + signal.CallId + " has no call-creator identity");
            }

            // Acked before anything else is decided: what this device does not answer is what
            // the server keeps, and re-sends at every connection - the friend's call that came
            // back on four starts, thirteen minutes after it had ended.
            AcknowledgeCall(node);

            // The node as it arrived, by tag and attribute name: what a real phone writes is
            // the reference this client cannot get from a spec, and a call that did not ring on
            // this side is answered by comparing the two shapes line by line.
            Diag.Ok("native: the call node " + signal.CallId + " is " + CallSignaling.Describe(node));

            // The same node with every value: the shape says two calls differ, this says how.
            Diag.Ok("native: the call node " + signal.CallId + ", field by field: " + CallSignaling.Dump(node));

            // An offline copy older than any ring is a call that is over: announcing it would
            // put a banner on the screen for a phone that stopped ringing minutes ago, so it is
            // refused instead - which is also what tells the caller's phone to stop waiting.
            if (signal.Kind == CallKind.Offer && CallSignaling.IsStale(signal))
            {
                Diag.Ok("native: the call " + signal.CallId + " waited " + (signal.AgeSeconds / 60)
                    + " minute(s) in the offline queue, so it is refused instead of announced");
                RefuseLateCall(signal);
                return;
            }

            if (signal.Kind == CallKind.Offer && !FirstTimeCall(signal.CallId))
            {
                Diag.Ok("native: the call " + signal.CallId + " was already announced in this run");
                return;
            }

            if (signal.Kind == CallKind.Offer) _incomingCallSignal = signal;

            Diag.Ok("native: call " + signal.CallId + " " + signal.Kind
                + (signal.IsVideo ? " (video)" : "")
                + (string.IsNullOrEmpty(signal.From) ? "" : " from " + signal.From)
                + (string.IsNullOrEmpty(signal.Reason) ? "" : " reason " + signal.Reason)
                + (signal.Key == null ? "" : " with its key (" + signal.Key.Type + " v" + signal.Key.Version + ")")
                + (signal.Candidates == null ? "" : " and " + signal.Candidates.Count + " candidate(s)")
                + (signal.Audio == null ? "" : ", " + signal.Audio.Count + " audio")
                + (signal.RelayLatency == null ? "" : ", " + signal.RelayLatency.Count + " relay(s)"));

            // Whether the answer carried the network's relay list. Parsing and reporting a
            // candidate latency does not bind a relay or route media through it; the active
            // transport remains the separately negotiated ICE path.
            Diag.Ok("native: the call " + signal.CallId + " came with "
                + (signal.Rte == null ? "no rte" : "an rte")
                + " and " + (signal.Relays == null ? 0 : signal.Relays.Count) + " relay(s)");

            if (signal.Relays != null && signal.Relays.Count > 0)
            {
                if (_callMediaSocket == null)
                {
                    Diag.Ok("native: relay probing for call " + signal.CallId
                        + " is deferred until this device binds its media socket");
                }
                else
                {
                    Guarded.RunGuarded("native/call relay", delegate
                    {
                        return ProbeRelaysAsync(signal);
                    });
                }
            }

            // The `te` content is the one field of a call node whose shape this app writes from
            // the reference and cannot check: the hex of what a real phone sends is the sample
            // that settles it, so every received candidate is written out byte for byte. Capped
            // at four, because a candidate list is a handful and a log line per byte is not a
            // log.
            if (signal.Candidates != null)
            {
                int shown = Math.Min(4, signal.Candidates.Count);
                for (int i = 0; i < shown; i++)
                {
                    Diag.Ok("native: call " + signal.CallId + " candidate " + i + " priority "
                        + signal.Candidates[i].Priority + " hex " + CandidateHex(signal.Candidates[i].Data));
                }

                if (signal.Candidates.Count > shown)
                {
                    Diag.Ok("native: call " + signal.CallId + " and "
                        + (signal.Candidates.Count - shown) + " more candidate(s) not written out");
                }
            }

            // What came back for this call, and when: the accept, the refusal, or the peer's own
            // timeout. A call answered late and a call never answered end on the same screen.
            RememberAnswer(signal);

            // The answer names the certificate whose fingerprint this side pins. The path has
            // been on the socket since the offer (see AnnounceCall), so that a peer's checks are
            // answered; this is where it becomes a path that can be trusted, replacing the one
            // that had no fingerprint to pin.
            if (signal.Kind == CallKind.Accept && _callKeyForMedia != null)
            {
                byte[] key = _callKeyForMedia;
                string fingerprint = signal.Fingerprint;

                Guarded.RunGuarded("native/call media", delegate
                {
                    return StartCallMediaAsync(signal.CallId, key, true, fingerprint);
                });
            }

            // The other half of the key exchange: the offer's `<enc>` is sealed for one of this
            // phone's sessions with the caller, and without opening it an answered call has a
            // media port and no key to put audio through. The node does not name the device, so
            // the sessions are tried and the one that opens says which it was (see
            // `CallKeyExchange.UnwrapFrom`). Looked up on the read loop's own thread, off it:
            // the device list is a round trip, and the loop must keep reading while it runs.
            // An incoming call starts its own count: the socket keeps one port for the life of
            // the app, and the numbers an ended call reports are the socket's unless the call
            // zeroes them when it begins (see CallMediaSocket.Reset).
            if (signal.Kind == CallKind.Offer && _callMediaSocket != null)
            {
                _callMediaSocket.Reset();
            }

            if (signal.Kind == CallKind.Offer && signal.Key != null
                && _incomingCallKey == null && _incomingKeyTask == null)
            {
                // The id is remembered before the lookup starts: the offer can be answered in
                // the few hundred milliseconds it takes, and the answer has to know whether the
                // key it is about to wait for belongs to this call or to one already over.
                _incomingCallId = signal.CallId;
                _incomingKeyTask = Guarded.RunGuardedAsync("native/call key", ReceiveCallKeyAsync(signal));
            }

            if (CallSignalled != null) CallSignalled(this, signal);

            if (signal.Kind == CallKind.Reject || signal.Kind == CallKind.Terminate)
                ForgetCallCreator(signal.CallId);
        }

        /// <summary>
        /// Opens the call key an offer carried: the caller's devices are asked for (the same
        /// session path a message to them uses), and each session is tried until one opens.
        ///
        /// A key that opens nowhere is said and not thrown: the call still rings, and the caller
        /// answered a key this phone cannot read - which is the one failure of this exchange the
        /// log has to name, because the ring gives no sign of it.
        /// </summary>
        private async Task ReceiveCallKeyAsync(CallSignal signal)
        {
            using (LoadingActivity.Begin("incoming call key"))
            {
            string peer = string.IsNullOrEmpty(signal.From) ? signal.To : signal.From;

            try
            {
                Credentials account = _account;
                SessionStore sessions = await SessionsAsync();
                PreKeyStore preKeys = await PreKeysAsync();
                CallKeyReceived received = CallKeyExchange.UnwrapFrom(signal.Key, peer,
                    account, sessions, preKeys, _random);

                // The call can have ended while the device list was being asked for: a key that
                // arrives after its call is a key with no media to open, and keeping it would
                // start the next call on the wrong stream.
                if (!string.Equals(_incomingCallId, signal.CallId, StringComparison.Ordinal))
                {
                    Diag.Ok("native: the call " + signal.CallId
                        + " ended before its key was opened, so the key is dropped");
                    return;
                }

                _incomingCallKey = received.Key;

                Diag.Ok("native: the call " + signal.CallId + " key opened from sender device "
                    + received.DeviceJid);
            }
            catch (Exception ex)
            {
                Diag.Failed("native: the call key of " + signal.CallId + " from " + peer, ex);
            }
            }
        }

        /// <summary>
        /// A call node that arrived, for whoever draws the banner. Raised on the read loop:
        /// a handler must hand its work to the page, not wait for it (see `Guarded`).
        /// </summary>
        public event EventHandler<CallSignal> CallSignalled;

        /// <summary>
        /// Places a call: the `offer` node, and the id this app invents for it.
        ///
        /// The id is generated here and not by the page, because every later node of the
        /// call - the answer, the end - is addressed by it, and a page that made its own
        /// would be a second place the identity of a call can be wrong.
        ///
        /// What this does **not** do is set up the media: see
        /// `docs/superpowers/specs/2026-11-02-voice-and-video-calls-design.md`. The other
        /// phone rings on the strength of this stanza; whether it accepts a call whose
        /// offer carries no negotiation is the open question this feature exists to answer.
        /// </summary>
        public async Task<string> OfferCallAsync(string jid, bool video)
        {
            using (LoadingActivity.Begin("prepare call offer"))
            {
            if (string.IsNullOrEmpty(jid)) throw new ProtocolException("a call is made to somebody");

            string callId = NewCallId();
            NativeSession session = OpenSession();
            RememberCallCreator(callId, session.Jid);

            RememberPlacedCall(callId, jid);

            // The offer the official client sends: the media this phone can do, and the
            // 32-byte call key sealed into one `<enc>` per device of the peer. The key is the
            // difference between a phone that rings and a phone that rings and can decrypt
            // the media - without it the offer names streams nobody can open.
            //
            // Two streams, narrow then wide, in the order the server reads an offer: the
            // official client advertises both and lets the callee pick one from the list.
            var audio = new List<CallAudio>();
            audio.Add(new CallAudio { Codec = "opus", Rate = CallSignaling.NarrowAudioRate });
            audio.Add(new CallAudio { Codec = "opus", Rate = CallSignaling.DefaultAudioRate });

            var videos = new List<CallVideoDescription>();
            if (video)
            {
                videos.Add(new CallVideoDescription
                {
                    Codec = "h.264", ScreenWidth = 480, ScreenHeight = 800, Orientation = 0
                });
            }

            // The way back for the media, before the key that opens it: an offer that names no
            // transport is a phone that rings and has nowhere to send a single packet.
            IList<CallCandidate> candidates = await CallCandidatesAsync();

            CallKeyOffer keys = null;
            byte[] callKey = null;
            try
            {
                // The same bound the messages get: a call is not a reason to wait a minute on a
                // question the server may never answer.
                SendBudget budget = SendClock();

                // The LID-aware resolver the message path uses, not the raw address. The calls
                // that reach this account come from a `@lid` - the offer captured on 4 November
                // 2026 is `from="231790946025638@lid"` - and a device list asked of the number a
                // person used to have is a list nobody reads. The run of 15:29 shows what going
                // straight to the number costs: five offers on `393492556507@s.whatsapp.net`,
                // every key sealed as a pre-key message, and no answer of any kind.
                DirectTarget target = await DevicesAsync(session, jid, budget);

                // The plan was made when the device list was asked, and asking it costs
                // seconds. A phone that answered in the meantime has established its session
                // on both sides, and the plan would still seal the key as a pre-key message -
                // which is the one shape of a call key that leaves the callee's phone silent.
                // The store is therefore read once more, where the flag is about to be used.
                await RefreshEstablishedAsync(target);

                // Every later stanza of this call answers this address.
                KeepCallJid(callId, target.To);

                // The devices of the person being called, and none of this account's own: a
                // call is offered to somebody else, and a list that carries our own companions
                // spends four offers of five on this account (`DirectSend.CalleeOnly`).
                IList<KeyValuePair<string, SessionRecord>> callees =
                    DirectSend.CalleeOnly(target.Devices, OurJids());
                for (int i = 0; i < target.Devices.Count; i++)
                {
                    if (callees.Contains(target.Devices[i])) continue;

                    Diag.Ok("native: the call " + callId + " is not offered to " + target.Devices[i].Key
                        + ", which is one of this account's own devices");
                }

                if (callees.Count == 0)
                {
                    throw new ProtocolException("the device list of " + jid + " names nobody but this phone");
                }

                callKey = CallKeyExchange.NewCallKey(_random);
                keys = CallKeyExchange.Wrap(callKey, callees, _random);

                Diag.Ok("native: the call " + callId + " is sealed for " + target.Devices.Count
                    + " device(s) of " + jid);

                for (int i = 0; i < keys.Skipped.Count; i++)
                {
                    Diag.Ok("native: no session at all with " + keys.Skipped[i]
                        + ", so its copy of the call key is not sealed and that device cannot "
                        + "open the call");
                }

                // A key sealed on a session the peer has not answered is the one shape the
                // `whatsmeow` issue 555 report says the server drops. It is sent anyway - an
                // offer with no key rings nowhere - and named here by device, so a phone that
                // does not ring has a first suspect in the log instead of a wait that times
                // out. By device and not by count: the answer to "why did nobody ring" is
                // which JID still owes an ordinary message, and a total cannot be replied to.
                for (int i = 0; i < keys.Payloads.Count; i++)
                {
                    string device = i < keys.DeviceJids.Count ? keys.DeviceJids[i] : "?";
                    bool preKey = string.Equals(keys.Payloads[i].Type,
                        CallKeyExchange.PreKeyType, StringComparison.OrdinalIgnoreCase);

                    Diag.Ok("native: the call key for " + device + " goes out as a "
                        + (preKey ? "pre-key" : "session") + " message");
                }
            }
            catch (Exception ex)
            {
                // C# 5 cannot await inside catch (CS1985), so the failure is only recorded
                // here and the fallback offer goes out below, on its own await.
                Diag.Failed("native: the call key for " + jid, ex);
            }

            if (keys == null)
            {
                BinaryNode fallback = Calls.Offer(callId, jid, session.Jid, OurIdentity(), audio, videos,
                    new List<CallKeyPayload>(), candidates);

                string fallbackId = NewCallId();
                fallback.Attrs["id"] = fallbackId;

                KeepOfferedCall(fallbackId);
                Diag.Ok("native: offered a " + (video ? "video " : "") + "call " + callId
                    + " to " + jid + " with no key and " + candidates.Count + " candidate(s)");
                Diag.Ok("native: the offer " + fallbackId + " is " + CallSignaling.Describe(fallback));
                Diag.Ok("native: the offer " + fallbackId + ", field by field: " + CallSignaling.Dump(fallback));

                await session.SendAsync(fallback);

                return callId;
            }

            // One stanza per device, each carrying the one ciphertext that device can open.
            //
            // Why not one stanza with five `enc`: the offer captured from a
            // real Android phone arrived as a single node with a single `enc`, while that
            // account has several devices - so the sender writes one node per device and the
            // server delivers each to its own. One node holding five ciphertexts is a phone
            // handed a list it cannot tell its own key out of, which is a phone that does not
            // ring.
            //
            // Each stanza also gets its own transport `id`: the `call-id` inside the verb is
            // what ties the copies of one call together, and two stanzas with one id are one
            // stanza to a server that de-duplicates by it.
            // The fields of an offer this build cannot invent, from the store: `caller_pn`,
            // `caller_country_code`, `joinable`. Read once for the whole call, and null until
            // somebody writes down what a capture showed (`calls/wire`).
            CallWireProfile wire = CallWireProfileFromStore(session.Jid);

            for (int i = 0; i < keys.Payloads.Count; i++)
            {
                string device = i < keys.DeviceJids.Count ? keys.DeviceJids[i] : jid;

                var one = new List<CallKeyPayload>();
                one.Add(keys.Payloads[i]);

                BinaryNode offer = Calls.Offer(callId, device, session.Jid, OurIdentity(),
                    audio, videos, one, candidates, wire);

                string stanzaId = NewCallId();
                offer.Attrs["id"] = stanzaId;

                RememberOffer(offer);

                KeepOfferedCall(stanzaId);
                Diag.Ok("native: offered a " + (video ? "video " : "") + "call " + callId
                    + " to " + device + " with its key (" + keys.Payloads[i].Type + ") and "
                    + candidates.Count + " candidate(s)");
                Diag.Ok("native: the offer " + stanzaId + " is " + CallSignaling.Describe(offer));
                Diag.Ok("native: the offer " + stanzaId + ", field by field: " + CallSignaling.Dump(offer));

                await session.SendAsync(offer);
            }

            // The path opens with the offer, not with the answer.
            //
            // The answer is where the fingerprint travels, and a handshake that has to pin one
            // cannot be built before it arrives - but the ICE agent is what answers the checks a
            // candidate invites, and a peer that reaches this port before its `accept` is a
            // datagram this phone should meet with an answer instead of a drop. Nothing on this
            // path can be trusted: `DtlsClient.IsTrusted` wants the certificate the answer names,
            // so `SendAudio` refuses every frame until the answer replaces this transport with
            // the pinned one (see HandleCallSignal).
            //
            // The count starts here for the same reason the path does: the socket is the app's,
            // the number is the call's.
            if (_callMediaSocket != null) _callMediaSocket.Reset();

            // The offer goes out again while the call rings, and the times it did are what the
            // timeout line reports (see RepeatOffersAsync).
            Guarded.RunGuarded("native/call offers", delegate
            {
                return RepeatOffersAsync(callId);
            });

            Guarded.RunGuarded("native/call media early", delegate
            {
                return StartCallMediaAsync(callId, callKey, true, null);
            });

            // The key stays for the answer, which is still what the media is pinned against.
            _callKeyForMedia = callKey;

            return callId;
            }
        }

        /// <summary>
        /// The port this phone listens on for call media, bound once and kept for the session.
        /// The port is what a candidate names, so it has to be held by something.
        /// </summary>
        private async Task<int> CallMediaPortAsync()
        {
            if (_callMediaPort > 0) return _callMediaPort;

            // The socket that holds the port is the one that reads it. A port nobody reads is a
            // call whose media goes to a closed door, and this class is what answers the checks
            // the offer's candidates invite and drives the handshake they lead to.
            var media = new WhatsappApp.Protocol.Transport.CallMediaSocket();

            int port = await media.BindAsync();

            _callMediaPort = port;
            _callMediaSocket = media;
            return _callMediaPort;
        }

        /// <summary>
        /// The candidates an offer carries: one per local IPv4 address, all on the port above.
        /// The list can be empty - an adapter list that cannot be read is logged, not thrown -
        /// because a call without candidates still rings, while a call that fails because the
        /// address list was empty rings nowhere.
        /// </summary>
        private async Task<IList<CallCandidate>> CallCandidatesAsync()
        {
            var candidates = new List<CallCandidate>();

            try
            {
                int port = await CallMediaPortAsync();
                IReadOnlyList<Windows.Networking.HostName> hosts =
                    Windows.Networking.Connectivity.NetworkInformation.GetHostNames();

                for (int i = 0; i < hosts.Count; i++)
                {
                    Windows.Networking.HostName host = hosts[i];

                    // An address the phone is not attached to yet carries no IP information:
                    // offering it would be offering an interface that does not exist.
                    if (host.Type != Windows.Networking.HostNameType.Ipv4) continue;
                    if (host.IPInformation == null) continue;

                    candidates.Add(WhatsappApp.Protocol.Media.CallCandidates.Host(
                        host.CanonicalName, port, candidates.Count + 1));
                }
            }
            catch (Exception ex)
            {
                Diag.Failed("native: the call candidates", ex);
            }

            if (candidates.Count == 0)
            {
                Diag.Ok("native: no local IPv4 address to offer as a call candidate");
            }

            _callCandidateCount = candidates.Count;
            return candidates;
        }

        /// <summary>
        /// Starts one call's media on the socket the candidates already name: the ICE-lite agent
        /// that answers the peer's checks, the handshake that makes the SRTP keys, and the
        /// transport that drives both from the datagrams the socket reads.
        ///
        /// Why the credentials are derived and not signalled: there is no field for them in the
        /// call stanza - see `CallMediaSetup` - so both ends compute the same pair from the call
        /// key and the call id they already share.
        ///
        /// The role is the signalling's: the phone that placed the call is the DTLS client (the
        /// reference's own log line names that mapping), and the phone that answers is the
        /// server.
        /// </summary>
        public async Task StartCallMediaAsync(
            string callId, byte[] callKey, bool caller, string fingerprint = null)
        {
            using (LoadingActivity.Begin("prepare call media"))
            {
            if (string.IsNullOrEmpty(callId)) return;

            if (callKey == null || callKey.Length != CallKeys.CallKeyLength)
            {
                Diag.Ok("native: the call " + callId + " has no key, so its media is not started");
                return;
            }

            await CallMediaPortAsync();

            WhatsappApp.Protocol.Transport.CallMediaSocket socket = _callMediaSocket;
            if (socket == null)
            {
                Diag.Ok("native: no media socket for the call " + callId);
                return;
            }

            CallMediaSetup setup;
            IMediaHandshake handshake;

            try
            {
                setup = CallMediaSetup.Derive(callKey, callId, caller);

                // The peer's value, read as the 32 bytes the client compares its certificate
                // against; null when the answer named none, and then the handshake proves
                // nobody and `SendAudio` refuses to use it.
                byte[] expected = CallFingerprint.Parse(fingerprint);

                if (caller)
                {
                    handshake = new DtlsClientHandshake(
                        _random.Bytes(32), _random.Bytes(32), expected);
                }
                else
                {
                    // The certificate the `accept` already named, so the handshake proves the
                    // same one the caller pinned rather than a second one made here.
                    DtlsIdentity identity = _callMediaIdentity;
                    if (identity == null) identity = MediaIdentity();

                    handshake = new DtlsServerHandshake(
                        new DtlsServer(identity, _random.Bytes(32), _random.Bytes(32)));
                }
            }
            catch (Exception ex)
            {
                Diag.Failed("native: the media of the call " + callId, ex);
                return;
            }

            var ice = new IceLiteAgent(setup.LocalUfrag, setup.LocalPassword,
                setup.RemoteUfrag, setup.RemotePassword);

            var transport = new CallTransport(ice, handshake, setup.LocalSsrc, setup.RemoteSsrc);

            // The path this call already had goes first - its own, when the offer opened one
            // without a fingerprint - and so would a previous call's: one socket carries one path,
            // and a transport left behind keeps its handshake clock running on a call nobody is
            // on. The keys are not touched: they belong to the call and not to the path, and
            // `StopCallMedia` is what clears them when the call ends.
            CallTransport previous = _callMedia;
            _callMedia = null;
            if (previous != null) socket.Detach(previous);

            _callMedia = transport;
            socket.Attach(transport);

            Diag.Ok("native: the call " + callId + " takes its media on UDP " + socket.Port
                + " as the " + (caller ? "DTLS client" : "DTLS server")
                + ", SSRC " + setup.LocalSsrc + " to " + setup.RemoteSsrc
                + (fingerprint == null ? " without a fingerprint to pin" : " pinned to the peer's fingerprint"));
            }
        }

        /// <summary>
        /// Measures candidate reachability and reports successful RTT samples. This does not
        /// allocate a relay or change the active ICE media route.
        ///
        /// The candidate list arrives in call signaling, after this phone's media socket exists.
        /// A standard STUN Binding response is only a reachability measurement; relay allocation,
        /// authentication, and media routing require the separate WARP relay binding path.
        /// </summary>
        private async Task ProbeRelaysAsync(CallSignal signal)
        {
            if (signal == null || string.IsNullOrEmpty(signal.CallId)) return;

            string callId = signal.CallId;

            lock (_relayGate)
            {
                if (string.Equals(_relayProbeCall, callId, StringComparison.Ordinal)) return;
                _relayProbeCall = callId;
            }

            WhatsappApp.Protocol.Transport.CallMediaSocket socket = _callMediaSocket;
            if (socket == null)
            {
                Diag.Ok("native: the call " + callId + " names " + signal.Relays.Count
                    + " relay(s) and this phone holds no media socket to measure them from");

                // Do not retain the mark when no socket exists: a later duplicate event may
                // arrive after call media starts and can still measure the candidates.
                lock (_relayGate)
                {
                    if (string.Equals(_relayProbeCall, callId, StringComparison.Ordinal))
                        _relayProbeCall = null;
                }

                return;
            }

            string peer = string.IsNullOrEmpty(signal.From) ? signal.To : signal.From;
            var measured = new List<CallRelayLatency>();

            try
            {
                for (int i = 0; i < signal.Relays.Count; i++)
                {
                    CallRelay relay = signal.Relays[i];

                    if (relay == null || string.IsNullOrEmpty(relay.Host) || relay.Port <= 0
                        || relay.IsFallbackOnly || relay.AuthToken == null)
                    {
                        Diag.Ok("native: call " + callId + " relay " + i
                            + " is not an outbound latency candidate ("
                            + (relay == null || relay.Endpoint == null ? "no te2" : relay.Endpoint) + ")");
                        continue;
                    }

                    int roundTrip = await socket.ProbeAsync(relay.Host, relay.Port, RelayProbeTimeoutMs);

                    if (roundTrip < 0)
                    {
                        Diag.Ok("native: call " + callId + " relay " + i + " at " + relay.Endpoint
                            + " did not answer in " + RelayProbeTimeoutMs + " ms");
                        continue;
                    }

                    Diag.Ok("native: call " + callId + " relay " + i + " at " + relay.Endpoint
                        + " answered in " + roundTrip + " ms");

                    measured.Add(new CallRelayLatency
                    {
                        Latency = roundTrip,
                        RelayName = relay.RelayName,
                        Data = relay.PackedAddress
                    });
                }

                if (measured.Count == 0)
                {
                    Diag.Ok("native: the call " + callId + " offered " + signal.Relays.Count
                        + " relay(s) and none answered; the current ICE media route is unchanged");
                    return;
                }

                if (string.IsNullOrEmpty(signal.CallCreator))
                {
                    Diag.Ok("native: the call " + callId + " has no call-creator, so relay reports are not sent");
                    return;
                }

                for (int i = 0; i < measured.Count; i++)
                {
                    await SendRelayLatencyAsync(callId, signal.CallCreator, peer, measured[i]);
                }

                int best = CallSignaling.Election(measured);
                if (best >= 0)
                {
                    Diag.Ok("native: call " + callId + " measured relay " + measured[best].RelayName
                        + " fastest at " + measured[best].Latency + " ms; no relay was bound or selected");
                }
            }
            catch (Exception ex)
            {
                Diag.Failed("native: the relays of the call " + callId, ex);
            }
        }

        /// <summary>
        /// Takes this call's media path off the socket. The socket and its port stay - the next
        /// offer names the same one - and the transport is left with no timer driving it.
        /// </summary>
        /// <summary>
        /// The media path of the call on screen, or null while no socket exists. A page asks for
        /// it on its own tick: a datagram arriving and a handshake step are not events anything
        /// raises, so there is nothing to subscribe to, and a one-second copy is enough for a
        /// number a person reads.
        /// </summary>
        public CallMediaStatus MediaStatus()
        {
            WhatsappApp.Protocol.Transport.CallMediaSocket socket = _callMediaSocket;
            if (socket == null) return null;

            CallMediaStatus status = socket.Snapshot();
            status.Candidates = _callCandidateCount;
            return status;
        }

        /// <summary>
        /// The audio of the call this phone is on, or null while its handshake has not made the
        /// keys. A page asks for it on the same tick it draws the path, and starts the two
        /// directions of the call from what it gets back.
        /// </summary>
        public CallMediaSession CallAudio
        {
            get
            {
                CallTransport transport = _callMedia;
                return transport == null ? null : transport.Media;
            }
        }

        /// <summary>
        /// One Opus frame to the peer of the call on screen. False means the path is not up or
        /// has not proved the peer, which is the answer the sender counts and moves on from.
        /// </summary>
        public bool SendCallAudio(byte[] opusFrame)
        {
            WhatsappApp.Protocol.Transport.CallMediaSocket socket = _callMediaSocket;
            return socket != null && socket.SendAudio(opusFrame);
        }

        public void StopCallMedia()
        {
            CallTransport transport = _callMedia;
            _callMedia = null;

            // No key outlives the call it was made for: a media path that starts later belongs
            // to another call, and a stale key is a handshake that opens on the wrong stream.
            _callKeyForMedia = null;
            _incomingCallKey = null;
            _incomingCallId = null;
            _incomingKeyTask = null;

            // The next call measures its own candidates: a call id is unique among calls, and
            // a retained probe mark would prevent those reachability checks.
            lock (_relayGate) { _relayProbeCall = null; }
            _incomingCallSignal = null;

            if (transport == null) return;

            WhatsappApp.Protocol.Transport.CallMediaSocket socket = _callMediaSocket;

            // The last numbers the path had, written down before it is taken off the socket:
            // a call that never got an answer and a call whose handshake failed leave the same
            // empty screen, and the log is the only place the difference survives.
            if (socket != null)
            {
                CallMediaStatus last = socket.Snapshot();

                Diag.Ok("native: the media of the call was " + last.State
                    + (last.Peer == null ? " with no peer" : " with the peer " + last.Peer)
                    + ", " + last.Received + " datagram(s) in and " + last.Sent + " out"
                    + (last.Failure == null ? "" : ", and it stopped: " + last.Failure));
            }

            if (socket != null) socket.Detach(transport);

            Diag.Ok("native: the call media path is stopped");
        }

        /// <summary>
        /// A P-256 key for the certificate a DTLS server signs with. Redrawn until the curve
        /// accepts it, because the random source answers bytes and not a field element.
        /// </summary>
        private DtlsIdentity MediaIdentity()
        {
            for (int attempt = 0; attempt < 8; attempt++)
            {
                byte[] scalar = _random.Bytes(WhatsappApp.Protocol.Crypto.EcP256.CoordinateLength);

                if (WhatsappApp.Protocol.Crypto.EcP256.PublicPoint(scalar) != null)
                {
                    return new DtlsIdentity(scalar, "whatsapp-wp");
                }
            }

            throw new ProtocolException("a certificate key is 1..n-1");
        }

        /// <summary>A byte string as hex, for the log: the candidates a real phone sends.</summary>
        private static string CandidateHex(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0) return "(empty)";

            var text = new System.Text.StringBuilder(bytes.Length * 2);
            for (int i = 0; i < bytes.Length; i++) text.Append(bytes[i].ToString("X2"));

            return text.ToString();
        }

        /// <summary>The callee's phone says it has the offer and is preparing its side.</summary>
        public async Task PreAcceptCallAsync(string callId, string jid)
        {
            NativeSession session = OpenSession();
            string creator = CallCreatorFor(callId);

            await session.SendAsync(Calls.PreAccept(callId, jid, creator));
            Diag.Ok("native: pre-accepted the call " + callId);
        }

        private async Task<byte[]> RequireIncomingCallKeyAsync(
            NativeSession session, string callId, string jid, string creator)
        {
            if (string.Equals(_incomingCallId, callId, StringComparison.Ordinal))
            {
                System.Threading.Tasks.Task keyTask = _incomingKeyTask;
                if (keyTask != null) await keyTask;

                byte[] key = _incomingCallKey;
                if (key != null && string.Equals(_incomingCallId, callId, StringComparison.Ordinal))
                    return key;
            }

            Credentials account = _account;
            uint registrationId = account == null ? 0 : account.RegistrationId;
            await session.SendAsync(Calls.RejectUndecryptable(callId, jid, creator, 0, registrationId));
            ForgetCallCreator(callId);
            StopCallMedia();

            throw new ProtocolException("the call " + callId
                + " was refused because this device could not open its call key");
        }

        /// <summary>
        /// This phone answers only after opening the call key. It then says the same streams
        /// and address the offer expects, so an accept cannot claim a media path with no key.
        /// </summary>
        public async Task AcceptCallAsync(string callId, string jid)
        {
            using (LoadingActivity.Begin("prepare call acceptance"))
            {
            NativeSession session = OpenSession();
            string creator = CallCreatorFor(callId);
            byte[] key = await RequireIncomingCallKeyAsync(session, callId, jid, creator);

            // The same two streams the offer names, in the same order.
            var audio = new List<CallAudio>();
            audio.Add(new CallAudio { Codec = "opus", Rate = CallSignaling.NarrowAudioRate });
            audio.Add(new CallAudio { Codec = "opus", Rate = CallSignaling.DefaultAudioRate });

            IList<CallCandidate> candidates = await CallCandidatesAsync();

            // The answer names the certificate this side will sign the media handshake with: its
            // fingerprint is the one pin the caller has, and a certificate generated at handshake
            // time could not be named here.
            if (_callMediaIdentity == null) _callMediaIdentity = MediaIdentity();

            string fingerprint = CallFingerprint.Format(
                CallFingerprint.Of(_callMediaIdentity.Certificate));

            await session.SendAsync(Calls.Accept(callId, jid, creator, audio, null, candidates, fingerprint));
            Diag.Ok("native: accepted the call " + callId + " from " + jid
                + " with " + candidates.Count + " candidate(s)");

            CallSignal incoming = _incomingCallSignal;
            if (incoming != null && string.Equals(incoming.CallId, callId, StringComparison.Ordinal)
                && incoming.Relays != null && incoming.Relays.Count > 0)
            {
                Guarded.RunGuarded("native/call relay", delegate
                {
                    return ProbeRelaysAsync(incoming);
                });
            }

            // The caller opens the handshake on the port the candidates published. The key
            // was already verified before the accept went out, so this path cannot strand the
            // remote hello on a key that did not open locally.
            await StartCallMediaAsync(callId, key, false, null);
            }
        }

        /// <summary>
        /// Hangs up, with the reason the other side's log reads: `timeout` for a call that
        /// was never answered, `reject` for a refusal, and whatever the end of a live call
        /// is called - the word matters, because it is what the two logs agree on.
        /// </summary>
        public async Task TerminateCallAsync(string callId, string jid, string reason)
        {
            NativeSession session = OpenSession();
            string creator = CallCreatorFor(callId);
            string to = CallJidFor(callId);
            if (to == null) to = jid;

            await session.SendAsync(Calls.Terminate(callId, to, creator, reason));
            ForgetPlacedCall(callId);
            ForgetCallCreator(callId);
            ForgetCallJid(callId);
            StopCallMedia();
            Diag.Ok("native: ended the call " + callId + " reason " + reason);
        }

        /// <summary>
        /// Hangs up with the two facts the official node adds to a live call: how long it
        /// lasted and what the video was doing when it ended. They are what the other phone's
        /// call log shows, and a terminate without them is a zero-second call that never had
        /// video - even when it had both.
        /// </summary>
        public async Task TerminateCallAsync(
            string callId, string jid, string reason, int durationSeconds, int videoState)
        {
            NativeSession session = OpenSession();
            string creator = CallCreatorFor(callId);
            string to = CallJidFor(callId);
            if (to == null) to = jid;

            await session.SendAsync(Calls.Terminate(callId, to, creator, reason, durationSeconds, videoState));
            ForgetPlacedCall(callId);
            ForgetCallCreator(callId);
            ForgetCallJid(callId);
            StopCallMedia();
            Diag.Ok("native: ended the call " + callId + " reason " + reason
                + " after " + durationSeconds + " s");
        }

        /// <summary>
        /// A call placed with the media the engine negotiated, the call key encrypted to the
        /// peer's devices and the candidates that reach this phone. The official offer is this
        /// node; the shorter `OfferCallAsync` is what a caller without keys sends.
        /// </summary>
        public async Task<string> OfferCallAsync(
            string jid,
            IList<CallAudio> audio,
            IList<CallVideoDescription> video,
            CallKeyPayload key,
            IList<CallCandidate> candidates)
        {
            if (string.IsNullOrEmpty(jid)) throw new ProtocolException("a call is made to somebody");

            string callId = NewCallId();
            NativeSession session = OpenSession();
            RememberCallCreator(callId, session.Jid);

            BinaryNode offer = Calls.Offer(callId, jid, session.Jid, OurIdentity(), audio, video, key, candidates);
            KeepOfferedCall(callId);
            Diag.Ok("native: offered the call " + callId + " to " + jid
                + (key == null ? " with no key" : " with its key")
                + (candidates == null ? "" : " and " + candidates.Count + " candidate(s)"));
            Diag.Ok("native: the offer " + callId + " is " + CallSignaling.Describe(offer));
            Diag.Ok("native: the offer " + callId + ", field by field: " + CallSignaling.Dump(offer));

            await session.SendAsync(offer);

            return callId;
        }

        /// <summary>A pre-accept that says the media this side will use.</summary>
        public async Task PreAcceptCallAsync(
            string callId, string jid, IList<CallAudio> audio, IList<CallVideoDescription> video)
        {
            NativeSession session = OpenSession();
            string creator = CallCreatorFor(callId);

            await session.SendAsync(Calls.PreAccept(callId, jid, creator, audio, video));
            Diag.Ok("native: pre-accepted the call " + callId);
        }

        /// <summary>This phone answers, naming its stream and how it can be reached.</summary>
        public async Task AcceptCallAsync(
            string callId,
            string jid,
            IList<CallAudio> audio,
            IList<CallVideoDescription> video,
            IList<CallCandidate> candidates)
        {
            NativeSession session = OpenSession();
            string creator = CallCreatorFor(callId);
            await RequireIncomingCallKeyAsync(session, callId, jid, creator);

            await session.SendAsync(Calls.Accept(callId, jid, creator, audio, video, candidates, null));
            Diag.Ok("native: accepted the call " + callId + " from " + jid);
        }

        /// <summary>
        /// Refuses a call whose key this phone could not decrypt, and asks for it again with
        /// the registration id the other side's session needs (`reason="enc"`).
        /// </summary>
        public async Task RejectUndecryptableCallAsync(
            string callId, string jid, uint retryCount, uint registrationId)
        {
            NativeSession session = OpenSession();
            string creator = CallCreatorFor(callId);

            await session.SendAsync(Calls.RejectUndecryptable(callId, jid, creator, retryCount, registrationId));
            Diag.Ok("native: refused the call " + callId + " as undecryptable, retry " + retryCount);
        }

        /// <summary>Fresh candidates, once the engine has measured them.</summary>
        public async Task SendCallTransportAsync(string callId, string jid, IList<CallCandidate> candidates)
        {
            NativeSession session = OpenSession();
            string creator = CallCreatorFor(callId);

            await session.SendAsync(Calls.Transport(callId, jid, creator, candidates));
            Diag.Ok("native: sent " + candidates.Count + " candidate(s) for the call " + callId);
        }

        /// <summary>Reports one measured relay candidate without changing the media route.</summary>
        public async Task SendRelayLatencyAsync(
            string callId, string creatorJid, string jid, CallRelayLatency relay)
        {
            NativeSession session = OpenSession();

            await session.SendAsync(Calls.RelayLatency(callId, creatorJid, jid, relay, null));
            Diag.Ok("native: reported relay " + relay.RelayName + " at " + relay.Latency
                + " ms for the call " + callId);
        }

        /// <summary>The legacy relay-election action, with the call creator echoed.</summary>
        public async Task SendRelayElectionAsync(
            string callId, string jid, int latency, byte[] token)
        {
            NativeSession session = OpenSession();
            string creator = CallCreatorFor(callId);

            await session.SendAsync(Calls.RelayElection(callId, jid, creator, latency, token));
            Diag.Ok("native: elected a relay at " + latency + " ms for the call " + callId);
        }

        /// <summary>Video on, off, or turned: the other phone redraws its screen on this.</summary>
        public async Task SendVideoStateAsync(string callId, string jid, int state, int orientation)
        {
            NativeSession session = OpenSession();
            string creator = CallCreatorFor(callId);

            await session.SendAsync(Calls.Video(callId, jid, creator, state, orientation));
            Diag.Ok("native: video state " + state + " for the call " + callId);
        }

        /// <summary>This phone's battery, which the other side shows during a call.</summary>
        public async Task SendBatteryAsync(string callId, string jid, int batteryState)
        {
            NativeSession session = OpenSession();
            string creator = CallCreatorFor(callId);

            await session.SendAsync(Calls.Notify(callId, jid, creator, batteryState));
        }

        /// <summary>The call was put on hold, or picked up again.</summary>
        public async Task SendCallInterruptionAsync(string callId, string jid, bool begin)
        {
            NativeSession session = OpenSession();
            string creator = CallCreatorFor(callId);

            await session.SendAsync(Calls.Interruption(callId, jid, creator, begin));
            Diag.Ok("native: call " + callId + (begin ? " interrupted" : " resumed"));
        }

        /// <summary>The call was muted, or unmuted.</summary>
        public async Task SendCallMuteAsync(string callId, string jid, bool muted)
        {
            NativeSession session = OpenSession();
            string creator = CallCreatorFor(callId);

            await session.SendAsync(Calls.Mute(callId, jid, creator, muted));
            Diag.Ok("native: call " + callId + (muted ? " muted" : " unmuted"));
        }

        /// <summary>
        /// A call's id: sixteen upper-case hex characters, made the same way the rest of this
        /// client names a stanza. It is not a message id and does not go through the message
        /// id path: a call id only has to be unique among calls.
        /// </summary>
        private static string NewCallId()
        {
            return System.Guid.NewGuid().ToString("N").Substring(0, 16).ToUpperInvariant();
        }

        /// <summary>
        /// The words of a message with each mention shown as the name the contact uses, not
        /// as the number WhatsApp writes into the text. A mention with no known name stays as
        /// the number it was written with.
        /// </summary>
        private static string NamedMentions(IncomingMessage incoming)
        {
            string text = incoming.Text;
            if (incoming.Content == null || text == null) return text;

            foreach (string jid in incoming.Content.Mentions())
            {
                string name = NameCache.Book.NameFor(jid);
                if (string.IsNullOrEmpty(name)) continue;

                string number = JidUtils.Normalize(jid);
                int at = number.IndexOf('@');
                if (at > 0) number = number.Substring(0, at);

                text = ReplaceWholeNumber(text, number, name);
            }

            return text;
        }

        /// <summary>
        /// Replaces `@number` with `@name`, but only where the number ends: `@3911` must not
        /// be cut out of `@39111222`, which is a different contact.
        /// </summary>
        private static string ReplaceWholeNumber(string text, string number, string name)
        {
            string mention = "@" + number;
            var result = new System.Text.StringBuilder();
            int from = 0;
            int at;

            while ((at = text.IndexOf(mention, from, System.StringComparison.Ordinal)) >= 0)
            {
                int end = at + mention.Length;
                bool wholeNumber = end >= text.Length || !char.IsDigit(text[end]);

                result.Append(text, from, at - from);
                result.Append(wholeNumber ? "@" + name : mention);
                from = end;
            }

            result.Append(text, from, text.Length - from);
            return result.ToString();
        }

        /// <summary>
        /// One status off the wire: into the feed, and its photo fetched if it carries one.
        ///
        /// The row goes out before the bytes, exactly as a media message's does, so the page
        /// draws the update and fills in the picture when it arrives. A status whose bytes
        /// cannot be fetched - no key, the blob taken down, the connection died - is still an
        /// update on screen, and a tap asks again (the media info travels with the row).
        /// </summary>
        private async Task AnnounceStatusAsync(IncomingMessage incoming)
        {
            var post = new StatusPost();
            // The author, without their device: it is a name the feed shows.
            post.Author = JidUtils.Normalize(string.IsNullOrEmpty(incoming.Sender)
                ? incoming.From : incoming.Sender);
            post.Id = incoming.Id;
            post.Timestamp = incoming.Timestamp;
            post.Text = incoming.Text;

            // The poster's own name, off the same stanza: a status often arrives from a
            // `@lid`, and the feed showing fourteen digits where the official app shows a
            // name is the report.
            post.Name = incoming.PushName;

            if (incoming.Content != null) post.Encoded = incoming.Content.Encode();

            if (!KnownStatus(post.Id)) _statuses.Insert(0, post);

            Diag.Ok("native: a status from " + post.Author + " (" + post.Id + ")");

            if (StatusArrived != null) StatusArrived(this, post);

            if (incoming.Content == null) return;

            MediaInfo info = MediaMessages.Of(incoming.Content);
            if (info == null || !info.IsFetchable) return;

            byte[] bytes;
            try
            {
                bytes = await MediaDownload.FetchAsync(new WinRtMediaFetcher(), info.MediaKey,
                    info.Type, info.DirectPath, info.Url, info.FileSha256, info.FileEncSha256, info.FileLength);
            }
            catch (Exception error)
            {
                // The update stays on screen without its picture. A tap asks again, and the
                // log says which one failed rather than the feed going quiet.
                Diag.Failed("NativeConnection/status " + post.Id, error);
                return;
            }

            AnnounceStatusMedia(post.Author, post.Id, info, bytes);
        }

        /// <summary>The bytes of a status, told to whoever draws it.</summary>
        private void AnnounceStatusMedia(string author, string id, MediaInfo info, byte[] bytes)
        {
            if (StatusMediaArrived == null) return;

            var arrival = new MediaArrival();
            arrival.Jid = author;
            arrival.Id = id;
            arrival.Info = info;
            arrival.Bytes = bytes;

            StatusMediaArrived(this, arrival);
        }

        /// <summary>
        /// The statuses a sync brought, each one only the first time it is seen.
        ///
        /// The history is re-sent in chunks with its status conversation in every one of
        /// them, so the id is what keeps an update from being drawn two or three times.
        /// </summary>
        private void ApplyStatuses(HistorySync sync)
        {
            IList<StatusPost> arrived = StatusFeed.FromHistory(sync);
            if (arrived.Count == 0) return;

            int fresh = 0;
            for (int i = 0; i < arrived.Count; i++)
            {
                if (KnownStatus(arrived[i].Id)) continue;

                _statuses.Add(arrived[i]);
                fresh++;

                if (StatusArrived != null) StatusArrived(this, arrived[i]);
            }

            Diag.Ok("native: " + arrived.Count + " status(es) in the history, " + fresh + " new");
        }

        private bool KnownStatus(string id)
        {
            if (string.IsNullOrEmpty(id)) return true;

            for (int i = 0; i < _statuses.Count; i++)
            {
                if (_statuses[i].Id == id) return true;
            }

            return false;
        }

        /// <summary>The statuses that have arrived, newest first, for a page that just opened.</summary>
        public IList<StatusPost> StatusPosts
        {
            get { return _statuses; }
        }

        /// <summary>
        /// The feed as it stands, told to whoever just asked for it. Like the call log there
        /// is nothing to ask the server: statuses arrive with the history and with the live
        /// messages, and a page that opens before either shows an empty feed until one does.
        /// </summary>
        public Task ScanStatusesAsync()
        {
            if (StatusArrived != null)
            {
                for (int i = 0; i < _statuses.Count; i++) StatusArrived(this, _statuses[i]);
            }

            Diag.Ok("native: the feed has " + _statuses.Count + " status(es)");

            return Task.FromResult(0);
        }

        /// <summary>
        /// Watches a status: the `read` receipt to the broadcast list that names it, which is
        /// what fills the author's ring (`StatusFeed.Viewed`).
        /// </summary>
        public async Task ViewStatusAsync(string author, string id)
        {
            NativeSession session = OpenSession();

            await session.SendAsync(StatusFeed.Viewed(author, id));
            Diag.Ok("native: watched the status " + id + " by " + author);
        }

        /// <summary>
        /// Makes the signed pre-key in the store the account's, and says so when it had to.
        ///
        /// Why it is not left to the upload: the upload only runs when the one-time pre-keys are
        /// running out, so a store that still has plenty would never be looked at - and a store
        /// left from a previous pairing holds this account's own signed pre-key id over the
        /// previous identity's private key. The responder path compares the id a message names
        /// and nothing else, so that pair agrees on paper and half the agreement is the wrong
        /// key: the sender's root is not this phone's root, and every message fails its MAC
        /// (the phone of 2026-10-18, message after message, with no line saying why).
        /// </summary>
        private async Task AdoptSignedPreKeyAsync(Credentials account)
        {
            try
            {
                PreKeyStore store = await PreKeysAsync();
                if (!PreKeyUpload.AdoptSignedPreKey(account, store)) return;

                Diag.Ok("native: the signed pre-key in the store was not this account's "
                    + "(same id, another key), so it was replaced - sessions started against the "
                    + "published key were failing every MAC");
            }
            catch (Exception error)
            {
                Diag.Failed("NativeConnection/signed-pre-key", error);
            }
        }

        /// <summary>
        /// Publishes one-time pre-keys when the server is running low on them, once per
        /// login.
        ///
        /// A failure here is named and survived: a phone that cannot publish pre-keys can
        /// still send and read, it is *being written to for the first time* that stops
        /// working - and that is not worth ending a working connection over.
        /// </summary>
        private async Task PublishPreKeysAsync(NativeSession session, Credentials account)
        {
            try
            {
                PreKeyStore store = await PreKeysAsync();
                if (!ConnectionPolicy.NeedsPreKeys(store.Remaining)) return;

                // The ids are taken back if the write fails: they were published into the
                // store before the node could be sent, and counting them as keys the server
                // has would keep `Remaining` above the floor for ever - the phone would stop
                // refilling while the server's supply ran down.
                var published = new List<uint>();
                BinaryNode upload = PreKeyUpload.Node(account, store, _random, PreKeyUpload.RefillCount, published);

                try
                {
                    await session.SendAsync(upload);
                }
                catch (Exception sendFailure)
                {
                    for (int i = 0; i < published.Count; i++) store.Unpublish(published[i]);

                    Diag.Failed("NativeConnection/prekeys-send", sendFailure);
                    return;
                }
                Diag.Ok("native: published " + PreKeyUpload.RefillCount + " pre-key(s), "
                    + store.Remaining + " in the store");
            }
            catch (Exception error)
            {
                Diag.Failed("NativeConnection/prekeys", error);
            }
        }

        /// <summary>
        /// The pre-key store, opened once and kept: it reads every blob in the folder when it
        /// opens, so opening it per login would re-read the whole protocol directory every
        /// time the Wi-Fi blinked.
        /// </summary>
        private async Task<PreKeyStore> PreKeysAsync()
        {
            if (_preKeys != null) return _preKeys;

            _preKeys = new PreKeyStore(await StorageAsync());

            return _preKeys;
        }

        /// <summary>
        /// Where sessions and pre-keys live: the phone's own folder, opened once. Both stores
        /// read every blob when they open, so a second copy would double the bytes in memory
        /// and could drift from the first.
        /// </summary>
        private async Task<SessionStore> SessionsAsync()
        {
            if (_sessions != null) return _sessions;

            _sessions = new SessionStore(await StorageAsync(), _random, NameCache.Book.Canonical);

            return _sessions;
        }

        /// <summary>
        /// The storage, opened once - and opened **once**, which is the part that needs more
        /// than a null check: the first call leaves an `await` in the middle of the open, and
        /// a second caller that arrives meanwhile would open a second copy over the same
        /// folder. Two copies read every blob at their own open, so a session one writes is a
        /// session the other never sees, and the next message starts a new ratchet for a peer
        /// that already has one. The task is kept instead of the result so both callers await
        /// the same open.
        /// </summary>
        private async Task<ISessionStorage> StorageAsync()
        {
            if (_storage != null) return _storage;

            Task<ISessionStorage> opening = _storageOpening;
            if (opening == null)
            {
                opening = OpenStorageAsync();
                _storageOpening = opening;
            }

            return await opening;
        }

        /// <summary>One open, shared by every caller; a failed open is retried by the next.</summary>
        private async Task<ISessionStorage> OpenStorageAsync()
        {
            try
            {
                ISessionStorage opened = await FileSessionStorage.OpenAsync();
                _storage = opened;
                return opened;
            }
            finally
            {
                _storageOpening = null;
            }
        }

        /// <summary>
        /// Keeps the connection alive while the reader waits: one ping per silent interval.
        ///
        /// It is a task of its own because the reader is blocked on a frame and cannot also
        /// look at the clock - and it deliberately only **sends**. Reading is the other
        /// task's job, and two readers on one socket would take the frames out of order
        /// (the transport is documented as one reader, one writer).
        /// </summary>
        private async Task KeepAliveAsync(NativeSession session)
        {
            while (session.IsOpen)
            {
                Diag.Step("native: keepalive waiting");
                await Task.Delay(TimeSpan.FromSeconds(SessionKeepAlive.PingSeconds));

                if (!session.IsOpen) return;
                if (!ConnectionPolicy.ConnectionIsStale(_lastNode, DateTime.UtcNow)) continue;

                Diag.Step("native: sending a ping");
                DateTime sent = DateTime.UtcNow;
                await session.PingAsync();

                // And then wait for something to come back. Sending into a socket the
                // other end has already dropped works: the bytes go out and nothing ever
                // answers, which is why "the ping was sent" was never the same as "the
                // connection is alive" and why this loop could sit on a dead connection
                // for hours while the app showed nothing new.
                while (session.IsOpen
                    && _lastNode <= sent
                    && !ConnectionPolicy.PingUnanswered(sent, _lastNode, DateTime.UtcNow))
                {
                    await Task.Delay(1000);
                }

                if (session.IsOpen && ConnectionPolicy.PingUnanswered(sent, _lastNode, DateTime.UtcNow))
                {
                    // Closing is what ends the read the other task is waiting in; the loop
                    // above takes that as the connection to be made again.
                    Diag.Ok("native: the ping went unanswered for " + ConnectionPolicy.AnswerSeconds
                        + " s - the connection is gone");
                    Status = "the server stopped answering - dialling again";
                    session.Close();
                    return;
                }
            }
        }
    }

    /// <summary>
    /// A media message's bytes, with the message they belong to.
    ///
    /// The bytes and not a decoded image: what to do with a voice note, a video and a PDF is
    /// three different things, and the app is where those three are known.
    /// </summary>
    public sealed class MediaArrival
    {
        /// <summary>The chat it arrived in.</summary>
        public string Jid;

        /// <summary>The message it belongs to, which is what the bubble is found by.</summary>
        public string Id;

        /// <summary>What the media says about itself: type, MIME type, file name, seconds.</summary>
        public MediaInfo Info;

        /// <summary>The decrypted file.</summary>
        public byte[] Bytes;
    }

    /// <summary>
    /// The news a receipt brings: which message, in which chat, and whether it was read.
    ///
    /// It is deliberately not the `ChatMessage` itself: the caller that owns the bubble is
    /// the app (`Services/DataService`), and a protocol event that carried a UI model would
    /// put a `BitmapImage` in the core.
    /// </summary>
    public sealed class MessageStatusUpdate
    {
        /// <summary>The chat the message belongs to.</summary>
        public string Jid;

        /// <summary>The message the receipt names.</summary>
        public string Id;

        /// <summary>True when it says read and not merely delivered.</summary>
        public bool IsRead;

        /// <summary>
        /// True when this is the server's answer for a message this phone sent, and not a
        /// receipt about a peer's. An ack names no chat (it is about our own stanza), so the
        /// handler finds the bubble by the id alone.
        /// </summary>
        public bool IsAck;

        /// <summary>True when that answer is a refusal: the server would not take it.</summary>
        public bool IsRefused;
    }

    /// <summary>
    /// A message somebody took back: the chat it happened in and the id of the message.
    ///
    /// The id is the whole of it - a revoke carries no words, no media and no hint of who
    /// wrote the message it names - which is why the row is found by the id inside the chat
    /// and not by anything else.
    /// </summary>
    public sealed class MessageRevocation
    {
        /// <summary>The chat the revoked message belongs to.</summary>
        public string Jid;

        /// <summary>The message that was taken back.</summary>
        public string Id;
    }
}
