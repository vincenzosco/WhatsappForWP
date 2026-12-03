using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Navigation;
using System.Windows.Threading;
using Microsoft.Phone.Controls;
using Microsoft.Phone.Shell;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.Storage.Pickers;
using Windows.System;
using WhatsappApp.Models;
using WhatsappApp.Protocol.Client;
using WhatsappApp.Protocol.WABinary;
using WhatsappApp.Services;

namespace WhatsappApp.Pages
{
    public sealed partial class ChatPage : PhoneApplicationPage
    {
        private Contact _contact;
        private bool _messageSelectionMode;
        private readonly List<ChatMessage> _selectedMessages = new List<ChatMessage>();
        // The members picked from the @ menu for the message being written.
        private readonly List<string> _pendingMentions = new List<string>();
        private ObservableCollection<ChatMessage> _messages;

        /// <summary>
        /// The rows the list shows: the newest page of the conversation, and the older pages
        /// the reader pulls in.
        ///
        /// Why a second collection: `_messages` is the whole conversation (`DataService`
        /// ceilings it at `MaxMessagesPerChat`), and binding it means asking XAML to measure
        /// every row of it before the newest is on screen. On a 512 MB phone that is the most
        /// expensive thing this page does, and the reader is looking at one screenful.
        /// `_shown` is what is bound; `_messages` stays the truth.
        /// </summary>
        private ObservableCollection<ChatMessage> _shown;

        /// <summary>The index in `_messages` of `_shown[0]`: everything before it is older.</summary>
        private int _shownFrom;
        // The handler put on ConnectionEstablished while this chat is open: a
        // chat opened before the socket is up asks for nothing, and this is what
        // gives it its history when the connection arrives.
        // The chosen attachment: the name of the file copied into the app folder,
        // plus what is needed to send it. Not the bytes: a whole video in memory
        // is the heaviest thing this page could hold, and it is what used to close
        // the app when sharing a video (see AttachmentInbox).
        private string _selectedLocalFileName;
        private string _selectedMediaFileName;
        private string _selectedMediaMimeType;
        private bool _selectedIsVoiceNote;
        private uint _selectedSeconds;
        // The conversation's view state: the bind, the scroll and the viewer.
        // It is a module because all three touch the same three things, and the
        // E_UNEXPECTED that left a chat empty lived exactly there.
        private readonly ConversationView _view;

        // What WhatsApp last said about the person in this chat (the three dots).
        private bool _contactTyping;
        private Storyboard _typingStoryboard;

        // Our own typing, toward the contact: whether "composing" has been said
        // and not yet taken back, and when the last key was pressed.
        private bool _typingSent;
        private DispatcherTimer _typingTimer;
        private DateTime _lastKeystroke;
        private const int TypingRefreshSeconds = 4;

        /// <summary>
        /// When the keyboard's return was last taken as a send. One press raises two
        /// events on a hardware keyboard, and the second one is not a second message.
        /// </summary>
        private DateTime _lastReturnAt;

        /// <summary>How long after a return another one is still the same press.</summary>
        private const int ReturnRepeatMilliseconds = 300;

        // A message left below because the conversation was being read somewhere
        // else: it is told to the server when the reader gets to it, not before.
        private bool _markReadPending;

        // The recording of a voice note: the state machine that owns idle,
        // starting and recording, plus the half-second timer that draws how long
        // it has been going. The timer is the page's because it only draws; the
        // transitions are the module's.
        private readonly RecordingSession _recording;
        private DispatcherTimer _recordTimer;

        /// <summary>
        /// The two lanes a send belongs to, and when each one started. Two flags and not one:
        /// a text typed while a video is uploading must leave now - the upload is a minute of
        /// work on a Lumia, and waiting behind it was a message that never went - while two
        /// sends of the same kind still wait for each other, which is what the flag is for
        /// (the attachment slot stays filled until the local decode is done, so a double tap
        /// used to add two bubbles for one file).
        /// </summary>
        private bool _sendingText;
        private DateTime _textSince;

        private bool _sendingAttachment;
        private DateTime _attachmentSince;

        /// <summary>
        /// How long a lane may stay taken. Past this the send is stuck, and the lane is
        /// released instead of keeping the composer deaf until the page is left.
        /// </summary>
        private const int SendStallSeconds = 90;

        /// <summary>
        /// Takes the lane for a send, or says in the log why the tap is dropped: "a send of
        /// this kind is already in flight" and "the lane was stuck and is now free" are two
        /// different things to read in `diag.log`, and both used to be a silent `return`.
        /// </summary>
        private bool BeginSend(bool attachment)
        {
            bool busy = attachment ? _sendingAttachment : _sendingText;
            DateTime since = attachment ? _attachmentSince : _textSince;
            string kind = attachment ? "an attachment" : "a text";

            if (busy)
            {
                int waited = (int)(DateTime.Now - since).TotalSeconds;

                if (waited < SendStallSeconds)
                {
                    Diag.Ok("send: ignored, " + kind + " has been in flight for " + waited + " s");
                    return false;
                }

                Diag.Ok("send: " + kind + " was still in flight after " + waited
                    + " s, so that lane is released");
            }

            if (attachment)
            {
                _sendingAttachment = true;
                _attachmentSince = DateTime.Now;
            }
            else
            {
                _sendingText = true;
                _textSince = DateTime.Now;
            }

            return true;
        }

        /// <summary>Releases the lane the send took, whatever it did.</summary>
        private void EndSend(bool attachment)
        {
            if (attachment) _sendingAttachment = false;
            else _sendingText = false;
        }

        /// <summary>
        /// True once the page has been left. A start or a capture that finishes after
        /// this paints nothing and deposits nothing: the page it belonged to is gone.
        /// </summary>
        private bool _left;

        private Microsoft.Phone.Controls.ContextMenu _actionMenu;
        private Popup _promptPopup;

        // The bars live in Resources, where the x:Name fields the generator writes are
        // left null because FindName never looks inside a ResourceDictionary. The page
        // takes the bars by key (the way HomePage takes its own) and reaches the bar's
        // buttons through its Buttons list, so no null field can hide the bar or stop
        // OnNavigatedTo halfway.
        private readonly Microsoft.Phone.Shell.ApplicationBar _chatAppBar;
        private readonly Microsoft.Phone.Shell.ApplicationBar _selectedMessagesAppBar;
        private readonly Microsoft.Phone.Shell.ApplicationBarIconButton _callHeaderButton;
        private readonly Microsoft.Phone.Shell.ApplicationBarIconButton _forwardButton;
        private readonly Microsoft.Phone.Shell.ApplicationBarIconButton _copyButton;
        private readonly Microsoft.Phone.Shell.ApplicationBarIconButton _deleteButton;

        private sealed class PopupAction
        {
            public string Text;
            public object Tag;
            public Action Invoke;
            public RoutedEventHandler Click;
        }

        public ChatPage()
        {
            this.InitializeComponent();
            SystemTray.IsVisible = true;
            _chatAppBar = (Microsoft.Phone.Shell.ApplicationBar)Resources["ChatApplicationBar"];
            _selectedMessagesAppBar = (Microsoft.Phone.Shell.ApplicationBar)Resources["SelectedMessagesApplicationBar"];
            _callHeaderButton = (Microsoft.Phone.Shell.ApplicationBarIconButton)_chatAppBar.Buttons[2];
            _forwardButton = (Microsoft.Phone.Shell.ApplicationBarIconButton)_selectedMessagesAppBar.Buttons[0];
            _copyButton = (Microsoft.Phone.Shell.ApplicationBarIconButton)_selectedMessagesAppBar.Buttons[1];
            _deleteButton = (Microsoft.Phone.Shell.ApplicationBarIconButton)_selectedMessagesAppBar.Buttons[2];
            ApplicationBar = _chatAppBar;

            AutomationProperties.SetName(ClearImageButton, Loc.Get("ChatPage_ClearImageTooltip", "Remove the image"));
            AutomationProperties.SetName(RecordButton, Loc.Get("ChatPage_RecordTooltip", "Record a voice note"));
            AutomationProperties.SetName(StopRecordButton, Loc.Get("ChatPage_StopRecordTooltip", "Stop the recording"));
            AutomationProperties.SetName(RecentMessagesButton, Loc.Get("ChatPage_JumpToRecentTooltip", "Jump to the newest messages"));
            AutomationProperties.SetName(ContactHeader, Loc.Get("ChatPage_ContactInfoTooltip", "Contact info"));
            MessagePlaceholderText.Text = Loc.Get("ChatPage_Input.PlaceholderText", "Type a message");
            RecordingLabelText.Text = Loc.Get("ChatPage_RecordingLabel.Text", "Recording");
            AttachmentAlbumsLabel.Text = Loc.Get("ChatMessage_Albums", "Album");
            AttachmentPhotoLabel.Text = Loc.Get("ChatMessage_Photo", "Photo");
            AttachmentVideoLabel.Text = Loc.Get("ChatMessage_Video", "Video");
            AttachmentAudioLabel.Text = Loc.Get("ChatMessage_Audio", "Audio");
            AttachmentLocationLabel.Text = Loc.Get("ChatMessage_Location", "Posizione");
            AttachmentContactLabel.Text = Loc.Get("ChatMessage_Contact", "Contatto");
            AutomationProperties.SetName(AttachmentPickerDismissButton, Loc.Get("ChatPage_Cancel", "Cancel"));
            AutomationProperties.SetName(AttachmentAlbumsButton, AttachmentAlbumsLabel.Text);
            AutomationProperties.SetName(AttachmentPhotoButton, AttachmentPhotoLabel.Text);
            AutomationProperties.SetName(AttachmentVideoButton, AttachmentVideoLabel.Text);
            AutomationProperties.SetName(AttachmentAudioButton, AttachmentAudioLabel.Text);
            AutomationProperties.SetName(AttachmentLocationButton, AttachmentLocationLabel.Text);
            AutomationProperties.SetName(AttachmentContactButton, AttachmentContactLabel.Text);

            // The list is handed to the view module now, before it has a source:
            // binding happens later, once the saved copy is in.
            _view = new ConversationView(MessagesListView, Dispatcher);
            _recording = new RecordingSession();
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);

            _left = false;
            ApplyTheme();

            Contact contact = null;
            object navigationParameter;
            const string navigationParameterKey = "WhatsappApp.NavigationParameter";
            if (PhoneApplicationService.Current.State.TryGetValue(navigationParameterKey, out navigationParameter))
            {
                PhoneApplicationService.Current.State.Remove(navigationParameterKey);
                contact = navigationParameter as Contact;
            }

            // A tile names its chat without a page argument: the request rides in
            // SessionService. It is served once - a fresh arrival is the tap, and the
            // frame's replay of the tile route on the way back drops it.
            _openedFromTile = false;
            if (contact == null && !string.IsNullOrEmpty(SessionService.PendingChatId))
            {
                if (e.NavigationMode == NavigationMode.New)
                {
                    contact = DataService.Instance.ContactFor(
                        SessionService.PendingChatId, SessionService.PendingChatName);
                    _openedFromTile = contact != null;
                }
                SessionService.ClearPendingChat();
            }
            if (contact == null) contact = DataService.Instance.SelectedContact;

            if (contact != null)
            {
                _contact = contact;
                _pendingMentions.Clear();
                MentionButton.Visibility = GroupDirectory.IsGroup(contact.Id) ? Visibility.Visible : Visibility.Collapsed;
                _contactTyping = false;
                _typingSent = false;
                _markReadPending = false;

                // The avatar and the initials come from the contact: the page does
                // not rebuild them.
                DataContext = contact;
                _messageSelectionMode = false;
                _selectedMessages.Clear();

                // The state of the bar's buttons before the bar is on screen: a button
                // whose `IsEnabled` moves while the bar is showing is one the phone keeps
                // drawing grey, and a grey call button is a call nobody places. A group is
                // not called from here: `CallSignaling` builds an offer to a single address,
                // and a button that offered a group call the app cannot make would be a
                // promise it breaks.
                _callHeaderButton.IsEnabled = !GroupDirectory.IsGroup(contact.Id);
                ApplicationBar = _chatAppBar;

                ContactNameText.Text = (string.IsNullOrEmpty(contact.Name)
                    ? DataService.DisplayNameForJid(contact.Id)
                    : contact.Name).ToUpperInvariant();

                // No presence: WhatsApp does not expose it through the server we
                // use, and saying "online" or "last seen at HH:mm" was a lie. What
                // is left is the only true extra thing we have: the chat number,
                // when the name is not already the number.
                string number = DisplayNumber(contact.Id);
                bool hasNumber = !string.IsNullOrEmpty(number) && number != contact.Name;
                // With no presence to tell, the line under the name is the reference's
                // own affordance: the header opens the contact info.
                OnlineStatusText.Text = hasNumber
                    ? number
                    : Loc.Get("ChatPage_TapForContactInfo", "Tap for contact info");
                OnlineStatusText.Visibility = Visibility.Visible;

                // The comma between the name and the line under it only has a place when
                // that line says something: "MAMMA," with nothing after is a stranded mark.
                HeaderComma.Visibility = string.IsNullOrEmpty(OnlineStatusText.Text)
                    ? Visibility.Collapsed : Visibility.Visible;

                // Load messages: first the ones on the phone, so the conversation
                // shows right away, then the real history. The list is bound after
                // that copy is in, and not here: inserting into a collection already
                // observed by the message list during navigation answered E_UNEXPECTED
                // and left the conversation empty.
                _messages = DataService.Instance.GetMessages(contact.Id);
                MarkRead();
                // The chat is the active one before the list is bound: the bind
                // waits for the history burst and asks this field whether the page
                // is still the one in front, so the field must answer for this chat
                // before that wait starts. The canonical id, because every message
                // that arrives is keyed on that one (`DataService.ChatIdFor`): a page
                // opened from a row spelled the other way would never be "the chat
                // on screen" and its messages would be counted while it is open.
                DataService.Instance.ActiveChatId = DataService.Instance.ChatIdFor(contact.Id);

                // The position of the conversation, watched from here on: the arrow
                // over it is shown while the newest message is off screen, and the
                // message left below is told as read when the reader reaches it. The
                // callback is called once right here, before the list is bound, so the
                // arrow starts in the right state instead of waiting for a scroll.
                _view.WatchPosition(OnViewPositionChanged);

                // The next phone log then reads this line and, if the process still
                // dies after a chat opens, the site it reached is the last thing
                // before App/unhandled: the crash report has to name itself.
                Diag.OkNow("opened chat " + contact.Id + ", managed memory "
                    + (GC.GetTotalMemory(false) / (1024L * 1024L)) + " MB");

                // Whether a burst is still on its way decides how the list binds: at
                // once when there is none to wait for, and only when it closes when
                // there is. WhatsApp pushes the history once per login, so a
                // conversation opened before it lands waits for it here, and one
                // opened after binds from the copy already on the phone.
                bool historyRequested = !DataService.Instance.HistoryComplete
                    && DataService.Instance.MarkHistoryRequested(contact.Id);
#pragma warning disable 4014
                Guarded.RunGuardedAsync("ChatPage/cached messages",
                    BindAfterCacheAsync(contact.Id, historyRequested));
#pragma warning restore 4014

                // There is nothing to ask for: the history is pushed once per login
                // and `DataService` puts it in the collection this page binds. This
                // line is the one that tells "the burst is still coming" apart from
                // "this account has nothing older", which look the same on screen.
                Diag.Ok(historyRequested
                    ? "waiting for the history burst of " + contact.Id
                    : "no burst expected for " + contact.Id + " (history complete)");

                // A message that arrives now, for this chat: the row is already in the
                // collection, and this is what scrolls to it and marks it read.
                DataService.Instance.MessageArrived += OnMessageArrived;

                // And for what WhatsApp says about the person of this chat, which
                // is not a message: the three dots of "writing".
                DataService.Instance.TypingChanged += OnTypingChanged;

                // A voice note whose play button was tapped: its bytes arrive later,
                // and the note plays then (see OnAudioArrived).
                DataService.Instance.AudioArrived += OnAudioArrived;

                // The burst of old messages that closes for this chat. The list is
                // bound before the burst of a chat that asked for it late, and the
                // burst is what puts the newest messages in.
                DataService.Instance.HistoryCompleted += OnHistoryCompleted;

                // An image shared from outside may have arrived while this page
                // did not exist (process restarted): it is picked up here, and from
                // here on also on arrival.
                AttachmentInbox.Ready += OnAttachmentReady;
                ShowPendingAttachment();
            }
        }

        /// <summary>
        /// Paints the wallpaper chosen on the settings page. Plain white is the
        /// brush replaced by a solid one: an ImageBrush with no source draws nothing,
        /// and the page behind it would be whatever the frame paints.
        /// </summary>
        private void ApplyTheme()
        {
            ImageSource image = ThemeService.ImageFor(ThemeService.Current);
            if (image == null)
            {
                Background = new SolidColorBrush(Colors.Black);
                return;
            }

            ChatWallpaper.ImageSource = image;
            Background = ChatWallpaper;
        }

        private bool _openedFromTile;

        /// <summary>
        /// A tile is a door straight into its chat: the way back leads to the chats,
        /// not out of the app, and the tile's route leaves the journal so coming back
        /// cannot replay it into a reopen.
        /// </summary>
        protected override void OnBackKeyPress(CancelEventArgs e)
        {
            if (_openedFromTile)
            {
                e.Cancel = true;
                try
                {
                    NavigationService.Navigate(new Uri("/Pages/HomePage.xaml", UriKind.Relative));
                    NavigationService.RemoveBackEntry();
                }
                catch (Exception ex)
                {
                    Diag.Failed("ChatPage/back-to-chats", ex);
                }
                return;
            }

            if (AttachmentPickerOverlay.Visibility == Visibility.Visible)
            {
                AttachmentPickerOverlay.Visibility = Visibility.Collapsed;
                e.Cancel = true;
            }

            base.OnBackKeyPress(e);
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            base.OnNavigatedFrom(e);

            AttachmentPickerOverlay.Visibility = Visibility.Collapsed;

            // The menu is the platform's own, but it is still ours to open: leaving with
            // it up would float it over the next screen, with its items still wired to the
            // chat that is gone. The prompt is a Popup of ours and floats the same way.
            CloseActionMenu();
            if (_promptPopup != null) _promptPopup.IsOpen = false;

            _left = true;

            DataService.Instance.MessageArrived -= OnMessageArrived;
            DataService.Instance.TypingChanged -= OnTypingChanged;
            DataService.Instance.AudioArrived -= OnAudioArrived;
            DataService.Instance.HistoryCompleted -= OnHistoryCompleted;
            _playWhenReady = null;
            AttachmentInbox.Ready -= OnAttachmentReady;

            // Leaving while writing: the contact must not keep seeing the dots,
            // and the timer that refreshes them has no reason to run any more.
            StopTyping();
            HideTyping();

            // The snapshot of the conversation: leaving is what writes it, not
            // every message, otherwise it would write a file in bursts.
            if (_contact != null && _messages != null)
            {
#pragma warning disable 4014
                // The canonical id: the snapshot and the rewrite name the tail after it, and
                // a save under the row's own id left a second, diverging file for the same
                // chat that the two readers then disagreed about.
                MessageCache.SaveAsync(DataService.Instance.ChatIdFor(_contact.Id), _messages);
#pragma warning restore 4014
            }

            DataService.Instance.ActiveChatId = null;
            // The viewer belongs to the tree this page is leaving: a cached one
            // would be scrolled through after the next navigation.
            // The page is leaving: the mirror of the conversation is not the next page's,
            // and a handler left on `_messages` would fill a list nobody shows.
            if (_messages != null) _messages.CollectionChanged -= OnMessagesChanged;
            _shown = null;
            _shownFrom = 0;

            _view.Reset();
            HideFullScreen();
            StopVideo();
            StopVoice();
            // A recording left running would keep the microphone for a page that
            // is gone, and the file it writes would be sent from another chat.
            CancelRecording();
        }

        /// <summary>
        /// Calls the person in this chat from the app bar, as the official client does: the
        /// offer goes out and the call page comes to the front. A call placed from a
        /// conversation with no call screen over it is a press that seems to do nothing.
        /// </summary>
        private void CallHeaderButton_Click(object sender, EventArgs e)
        {
            if (_contact == null || string.IsNullOrEmpty(_contact.Id)) return;

            // The press and its failure used to be the same silence: a call that never
            // started left no line anywhere. This one separates them.
            Diag.Ok("calls: the call button is pressed for " + _contact.Id);

            if (GroupDirectory.IsGroup(_contact.Id))
            {
                Diag.Ok("calls: a group is not called from the chat header");
                return;
            }

            Guarded.RunGuardedAsync("ChatPage/call", StartCallAndOpenAsync(_contact.Id));
        }

        /// <summary>
        /// Starts the call, then opens its screen. Navigating first put the call page over a
        /// call that did not exist yet.
        /// </summary>
        private async Task StartCallAndOpenAsync(string jid)
        {
            await DataService.Instance.StartCallAsync(jid, false);

            CallSession call = DataService.Instance.Call;
            if (call != null && call.Occupied)
                NavigationService.Navigate(new Uri("/Pages/CallPage.xaml", UriKind.Relative));
        }

        /// Readable number of a JID (e.g. +393401234567 for people). Empty for
        /// groups, for a LID, and for everything that is not a number.
        ///
        /// A LID is the case that used to go wrong here: its user part is a long run of
        /// digits, so the digits test below accepted it and the header printed
        /// `+258212345678901` - a phone number that belongs to nobody. A LID whose number
        /// is known never reaches this point; one whose number is not has no number to show.
        /// </summary>
        private static string DisplayNumber(string jid)
        {
            if (string.IsNullOrEmpty(jid)) return "";
            if (jid.EndsWith("@g.us")) return "";
            if (WhatsappApp.Protocol.WABinary.JidUtils.IsLid(jid)) return "";

            string user = jid.Split('@')[0];
            if (user.Length < 8) return "";
            for (int i = 0; i < user.Length; i++)
            {
                if (!char.IsDigit(user[i])) return "";
            }
            return "+" + user;
        }

        /// <summary>
        /// Brings the newest message into view. The queue, the viewer and the
        /// fallback all live in ConversationView: here the page only says which
        /// message, or that the bottom is what it wants.
        /// </summary>
        private void ScrollToMessage(ChatMessage message)
        {
            _view.ScrollTo(message);
        }

        /// <summary>Whether the conversation is showing its newest row.</summary>
        private bool AtBottom()
        {
            return _view.AtBottom();
        }

        /// <summary>
        /// Whether this id names the conversation this page holds. The comparison is
        /// canonical on both sides: a message is keyed as `ChatIdFor` spells it and a
        /// row can be opened under the other spelling (`@lid`, a device suffix), so the
        /// raw comparison never matched and the scroll, the read mark and the history
        /// end were dropped in silence while the chat was on screen.
        /// </summary>
        private bool IsThisChat(string chatId)
        {
            if (_contact == null) return false;
            if (chatId == _contact.Id) return true;

            string mine = DataService.Instance.ChatIdFor(_contact.Id);
            string theirs = DataService.Instance.ChatIdFor(chatId);
            return !string.IsNullOrEmpty(mine) && !string.IsNullOrEmpty(theirs) && mine == theirs;
        }

        private void OnMessageArrived(object sender, ChatMessage message)
        {
            // DataService has already inserted the message into the same collection:
            // here we only scroll, otherwise the bubble would show up twice.
            if (message == null || !IsThisChat(message.ChatId)) return;

            // History is not news. It is the burst this page is waiting for, and
            // it enters the collection without the page touching the view: the
            // bind comes after the burst, on purpose. Acting on it anyway did a
            // walk of the list's visual tree, a queued scroll and a `read` frame
            // for every row of a list that was not bound yet - the phone's run of
            // 2026-10-08 died inside that burst with no line after the first row.
            if (message.IsHistory) return;

            // A message is the end of "someone is writing": WhatsApp does not always
            // send the `paused` when the message follows at once, and the dots would
            // stay on screen for a conversation that is no longer being written.
            HideTyping();
            if (_messageSelectionMode) RefreshSelectedMessages();

            // The conversation is brought to the newest bubble only when the reader
            // is already at the bottom. Following every message dragged the screen
            // away from whoever was reading something older, and it also marked as
            // read a message that had never been shown: below here the message is
            // left where it is, and the server is told it has been read when the
            // reader really reaches it.
            if (AtBottom())
            {
                ScrollToMessage(message);
                MarkRead();
                return;
            }

            // This handler lives only while this page is the one in front (it is
            // attached in OnNavigatedTo and detached in OnNavigatedFrom), so a
            // message that arrives here is a message the user is one scroll away
            // from. The number on the row stays until then.
            _markReadPending = true;
        }

        // ─── Someone is writing ───────────────────────────────────────────────

        /// <summary>
        /// WhatsApp says that the person of a chat is writing, or has stopped. It
        /// arrives as a `typing` node off the native client; this page is the only
        /// one that can show it, and only for its own chat.
        /// </summary>
        private void OnTypingChanged(object sender, ChatMessage message)
        {
            if (message == null || _contact == null) return;
            if (!IsThisChat(message.ChatId)) return;

            bool typing = message.State == "composing";
            // The same state arrives again and again while the words keep coming:
            // restarting the animation on each one would make the dots stutter.
            if (typing == _contactTyping) return;

            if (typing) ShowTyping();
            else HideTyping();
        }

        private void ShowTyping()
        {
            _contactTyping = true;
            TypingBar.Visibility = Visibility.Visible;

            if (_typingStoryboard == null) _typingStoryboard = Resources["TypingDots"] as Storyboard;
            if (_typingStoryboard != null) _typingStoryboard.Begin();
        }

        /// <summary>
        /// Takes the dots away, animation included: a storyboard that repeats
        /// forever and is only hidden keeps working in the background.
        /// </summary>
        private void HideTyping()
        {
            _contactTyping = false;
            TypingBar.Visibility = Visibility.Collapsed;
            if (_typingStoryboard != null) _typingStoryboard.Stop();
        }

        // ─── Reading the conversation ─────────────────────────────────────────

        /// <summary>
        /// The newest message is off screen, or it is back on it. One subscription
        /// and two jobs: WhatsApp's arrow is shown only while there is something
        /// below to come back to, and a message left below is told to the server
        /// when the reader gets to it (the work WatchBottom did on its own).
        /// </summary>
        private void OnViewPositionChanged(bool atBottom)
        {
            RecentMessagesButton.Visibility = atBottom ? Visibility.Collapsed : Visibility.Visible;
            if (atBottom) MarkReadWhenAtBottom();
        }

        /// <summary>The arrow was tapped: back to the newest message.</summary>
        private void RecentMessagesButton_Click(object sender, RoutedEventArgs e)
        {
            Diag.Ok("jump to the newest message");
            _view.ScrollToBottom();
        }

        /// <summary>
        /// The burst of old messages has closed for this chat. Its rows went in
        /// below whatever the list was showing, and nothing else moves the view: a
        /// chat that was bound before its burst was requested - opened while the
        /// socket was down, or opened a second time in the same session - stayed at
        /// its oldest row, which is the chat that opens on "those of an earlier
        /// time". OnHistoryCompleted is the answer to that, and to the comment in
        /// ConversationView.QueueScroll that promised it.
        /// </summary>
        private void OnHistoryCompleted(object sender, string chatId)
        {
            if (!IsThisChat(chatId)) return;
            if (DataService.Instance.ActiveChatId != DataService.Instance.ChatIdFor(_contact.Id)) return;

            Diag.Ok("burst closed, moved to the newest for " + chatId);
            _view.ScrollToBottom();
        }

        /// <summary>The reader has reached the bottom: the message left below is read.</summary>
        private void MarkReadWhenAtBottom()
        {
            if (!_markReadPending) return;

            _markReadPending = false;
            MarkRead();
        }

        // ─── Our own typing ──────────────────────────────────────────────────

        /// <summary>
        /// Our own typing state, sent while there is something in the box.
        ///
        /// WhatsApp refreshes "composing" while the words keep coming and takes it
        /// back when the writer stops; one repeating timer does both. Emptying the
        /// box counts as stopping, and so does sending: that path sets Text to ""
        /// in code, which lands here like any other change.
        /// </summary>
        private void MessageTextBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (MessagePlaceholderText != null)
            {
                MessagePlaceholderText.Visibility = string.IsNullOrEmpty(MessageTextBox.Text)
                    ? Visibility.Visible : Visibility.Collapsed;
            }
            // The mic sits right of the box while it is empty and swaps to the
            // send arrow the moment there is text: the XAP's RightButton does
            // the same, and both glyphs live in the same column.
            if (_recording != null && !_recording.IsRecording)
            {
                bool hasText = !string.IsNullOrEmpty(MessageTextBox.Text);
                RecordButton.Visibility = hasText ? Visibility.Collapsed : Visibility.Visible;
                SendButton.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;
            }
            string text = (MessageTextBox.Text ?? "").Trim();
            if (text.Length == 0) { StopTyping(); return; }

            _lastKeystroke = DateTime.Now;
            if (_typingTimer == null)
            {
                _typingTimer = new DispatcherTimer
                {
                    Interval = TimeSpan.FromSeconds(TypingRefreshSeconds)
                };
                _typingTimer.Tick += OnTypingTimerTick;
            }
            _typingTimer.Start();

            if (_typingSent || !NativeConnection.Instance.IsConnected) return;
            _typingSent = true;
            SendTyping("composing");
        }

        /// <summary>
        /// A whole interval without a keystroke: the writer stopped with the words
        /// still in the box, and the contact must stop seeing the dots. While the
        /// words keep coming the state is refreshed instead.
        /// </summary>
        private void OnTypingTimerTick(object sender, EventArgs e)
        {
            if ((DateTime.Now - _lastKeystroke).TotalSeconds >= TypingRefreshSeconds)
            {
                StopTyping();
                return;
            }
            SendTyping("composing");
        }

        /// <summary>Takes our own typing indicator back from the contact.</summary>
        private void StopTyping()
        {
            if (_typingTimer != null) _typingTimer.Stop();
            if (!_typingSent) return;

            _typingSent = false;
            SendTyping("paused");
        }

        /// <summary>
        /// One frame, with the chat in `Text` and the state in `State`. Without a
        /// connection there is nowhere to say it; the next keystroke will.
        /// </summary>
        private void SendTyping(string state)
        {
            if (_contact == null || !NativeConnection.Instance.IsConnected) return;
#pragma warning disable 4014
            Guarded.RunGuardedAsync("ChatPage/typing",
                NativeConnection.Instance.SendTypingAsync(_contact.Id, state != "paused"));
#pragma warning restore 4014
        }

        /// <summary>
        /// A media of this conversation that does not have the bytes yet: it is a
        /// history row (or a video this phone never fetched), and it can be
        /// requested again from WhatsApp. The type says whether it was an image, a
        /// video, an audio or a document; they can all be requested.
        /// </summary>
        private static bool Downloadable(ChatMessage message)
        {
            if (message == null) return false;

            // Only what the server knows by id can be requested: a message written
            // here carries a local id, and asking the server for it would be a
            // request without an answer.
            // A history row is the exception even when it is outgoing: its id is
            // the server's, so a voice note the person sent from another device
            // (their own bubble, no bytes on this phone) can be fetched on the tap
            // instead of doing nothing.
            if (!message.IsIncoming && !message.IsHistory) return false;

            if (IsFileBacked(message.MediaType))
                return string.IsNullOrEmpty(message.MediaFilePath);

            if (string.Equals(message.MediaType, "image", StringComparison.OrdinalIgnoreCase))
                return string.IsNullOrEmpty(message.MediaData);

            return false;
        }

        /// <summary>The types that arrive as a file: a video, an audio, a document.</summary>
        private static bool IsFileBacked(string mediaType)
        {
            return string.Equals(mediaType, "video", StringComparison.OrdinalIgnoreCase)
                || string.Equals(mediaType, "audio", StringComparison.OrdinalIgnoreCase)
                || string.Equals(mediaType, "document", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Fills the conversation with the copy on the phone, then binds the list
        /// and scrolls to the newest bubble. It must be awaited on the UI thread:
        /// the collection is the one bound to the list.
        ///
        /// When a history burst is on its way, the list waits for it: binding now
        /// would re-lay out the list on every one of its frames, and the burst is
        /// one node per message. The wait is bounded, so a sync that never closes
        /// its burst does not leave the chat empty.
        /// </summary>
        private async System.Threading.Tasks.Task BindAfterCacheAsync(string chatId, bool historyRequested)
        {
            using (LoadingActivity.Begin("chat opening"))
            {
                await DataService.Instance.LoadCachedMessagesAsync(chatId);

            // The reader may have left while the burst was coming, and the list
            // must be bound even then: leaving it unbound is an empty conversation
            // the next time this instance is shown. Only the scroll is skipped when
            // the page is no longer the one in front, because a list that is not in
            // the tree has no position to move to.
            // The row opens this page under its own spelling while `ActiveChatId`
            // is stored under the canonical one, so the two are folded before they
            // are compared: the raw comparison read a chat opened under `@lid` as
            // "the reader left" and skipped the scroll to the newest message and the
            // older-rows pager in silence - a conversation that opened at its top and
            // never followed an arriving message (`AtBottom` is false up there).
            bool isActiveChat = DataService.Instance.ActiveChatId == DataService.Instance.ChatIdFor(chatId);
            if (!isActiveChat) Diag.Ok("conversation bind skipped for " + chatId);

            ShowNewestPage();
            _view.Bind(_shown);

            // What the bind cost, next to how many rows it took. The row count on
            // its own cannot tell a burst that never arrived from a list that was
            // laid out to death: this line is the one that names memory when the
            // count is high and the budget of the phone is close.
            // On disk at once: this is the line that has to survive the crash it
            // measures, and the memory it names is what tells a fail-fast of the
            // runtime from the phone terminating the app on its budget.
            Diag.OkNow("bound " + _shown.Count + " of " + _messages.Count + " rows, managed memory "
                + (GC.GetTotalMemory(false) / (1024L * 1024L)) + " MB");

            if (isActiveChat)
            {
                if (_shown.Count > 0) _view.ScrollTo(_shown[_shown.Count - 1]);

                // Older rows come in when the reader reaches the top, one page at a time.
                _view.WatchNearTop(ShowOlderPage);
            }

            // The history burst, now that the conversation is already on screen. It fills
            // the list as it lands (`OnMessagesChanged`); the wait is only to say, in the log,
            // that this account has nothing older in this chat. Waiting for it *before*
            // binding left the whole conversation empty whenever the burst never closed.
                if (historyRequested)
                {
                    await WaitForHistoryAsync(chatId);
                    if (_messages.Count == 0) Diag.Ok("history arrived empty for " + chatId);
                }
            }
        }

        /// <summary>
        /// The newest page of the conversation, in `_shown`, ready for the list.
        ///
        /// The page size is the phone's (`MemoryProfile.MessagePageSize`): 30 rows on a
        /// 512 MB device, 100 elsewhere. The collection is created once and then refilled,
        /// because the list watches this instance.
        /// </summary>
        private void ShowNewestPage()
        {
            int page = MemoryProfile.Instance.MessagePageSize;

            if (_shown == null)
            {
                _shown = new ObservableCollection<ChatMessage>();
                _messages.CollectionChanged += OnMessagesChanged;
            }

            _shown.Clear();
            _shownFrom = _messages.Count > page ? _messages.Count - page : 0;

            for (int i = _shownFrom; i < _messages.Count; i++) _shown.Add(_messages[i]);
        }

        /// <summary>
        /// One older page in front of the rows already shown, with the row that was first
        /// left where it is: the view scrolls back to it, so the reader's place does not move
        /// when the page above appears.
        /// </summary>
        private void ShowOlderPage()
        {
            if (_shown == null || _shownFrom <= 0) return;

            int page = MemoryProfile.Instance.MessagePageSize;
            int from = _shownFrom - page;
            if (from < 0) from = 0;

            ChatMessage anchor = _shown.Count > 0 ? _shown[0] : null;

            for (int i = _shownFrom - 1; i >= from; i--) _shown.Insert(0, _messages[i]);
            _shownFrom = from;

            if (anchor != null) _view.ScrollTo(anchor);

            Diag.Ok("conversation page: " + _shown.Count + " of " + _messages.Count + " row(s)");
        }

        /// <summary>
        /// `_messages` changed: a new message goes on screen, an older one stays where it is
        /// until paging reaches it, and a removal is taken off the list as well.
        /// </summary>
        private void OnMessagesChanged(object sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            if (_shown == null) return;

            if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
            {
                ShowNewestPage();
                return;
            }

            if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Remove)
            {
                if (e.OldItems == null) return;

                for (int i = 0; i < e.OldItems.Count; i++)
                {
                    var gone = e.OldItems[i] as ChatMessage;
                    if (gone == null) continue;

                    // A row the page does not show was in front of it - a revoke that
                    // landed on another device, the front trim at the ceiling - and the
                    // window start steps down with the row. The decrement is not gated
                    // on the removal: that short-circuited exactly for these rows and
                    // the next page up spliced a row the page already held.
                    bool wasShown = _shown.Remove(gone);
                    if (!wasShown && _shownFrom > 0) _shownFrom--;
                }

                return;
            }

            if (e.Action != System.Collections.Specialized.NotifyCollectionChangedAction.Add) return;
            if (e.NewItems == null || e.NewItems.Count == 0) return;

            // Every new row lands before the first visible one - entirely above the
            // page, or a batch straddling its start - so the window start takes them
            // all and nothing is drawn: the anchor is the same row as before, one
            // place further down the conversation.
            if (e.NewStartingIndex >= 0 && e.NewStartingIndex < _shownFrom)
            {
                _shownFrom += e.NewItems.Count;
                return;
            }

            for (int i = 0; i < e.NewItems.Count; i++)
            {
                var arrived = e.NewItems[i] as ChatMessage;
                if (arrived == null) continue;
                if (_shown.Contains(arrived)) continue;

                // Where the service inserted it in the conversation, not at the tail:
                // a row can arrive with an older timestamp than the newest bubble (an
                // echo from another device, a re-delivery, a history row), and drawing
                // it last made it the newest message of the chat.
                int at = e.NewStartingIndex >= 0 ? e.NewStartingIndex + i - _shownFrom : _shown.Count;
                if (at < 0) at = 0;
                if (at > _shown.Count) at = _shown.Count;
                _shown.Insert(at, arrived);
            }
        }

        /// <summary>
        /// How long the list waits for the end of a history burst before binding
        /// anyway. The burst is a run of frames pushed after a login, and the sync
        /// that closes it was measured at about 15 s from the connection on
        /// 2026-10-07, so a shorter wait binds the list first and lets the whole burst
        /// insert into a list that is already watching the collection - which is the
        /// failure ConversationView.Bind exists to prevent. Twenty seconds covers that
        /// with room to spare, and the wait is still bounded, so a burst that never
        /// closes does not leave the chat empty.
        /// </summary>
        private const int HistoryWaitMaxMilliseconds = 20000;

        /// <summary>
        /// Waits for this chat's burst to close, at most
        /// HistoryWaitMaxMilliseconds. It returns on the frame or on the timeout,
        /// whichever comes first, and it always takes its handler off again.
        /// </summary>
        private async System.Threading.Tasks.Task WaitForHistoryAsync(string chatId)
        {
            var completion = new System.Threading.Tasks.TaskCompletionSource<bool>();
            EventHandler<string> onDone = (sender, id) =>
            {
                // Folded before compared: the burst closes under the canonical id and
                // the page can ask under the other spelling of the same chat.
                if (DataService.Instance.ChatIdFor(id) == DataService.Instance.ChatIdFor(chatId))
                    completion.TrySetResult(true);
            };

            DataService.Instance.HistoryCompleted += onDone;
            bool came;
            try
            {
                await System.Threading.Tasks.Task.WhenAny(
                    completion.Task,
                    System.Threading.Tasks.Task.Delay(HistoryWaitMaxMilliseconds));
                came = completion.Task.IsCompleted;
            }
            finally
            {
                DataService.Instance.HistoryCompleted -= onDone;
            }

            // The burst that never came: the page used to end its wait in silence and the
            // chat stayed empty. This account can ask its own devices for exactly this
            // chat's history (`HISTORY_SYNC_ON_DEMAND`), and the answer lands as the
            // on-demand chunk the reader already accepts.
            if (!came) await DataService.Instance.RequestChatHistoryAsync(chatId);
        }

        private void RequestMedia(ChatMessage message)
        {
            if (message == null) return;

            // The spinner starts now: the file is fetched from WhatsApp, decrypted and
            // written before the bubble can draw it, and without this the tap seems to
            // have done nothing.
            message.IsMediaLoading = true;
            // A tap on the play button of a note with no bytes yet: the bytes come
            // later, and this is what makes the note play then instead of staying
            // silent until a second tap. Only a note: arming this for a photo left the
            // field pointing at a message that will never be played, and the next note
            // was then judged against an id nobody asked for.
            if (message.Type == MessageType.Audio) _playWhenReady = message;
            DataService.Instance.RequestMedia(message);
        }

        /// <summary>
        /// The bubble decodes at 320 px: enlarging it full screen leaves it blurry.
        /// Here it is decoded at the screen size, and it is released on close: these
        /// are the heaviest pixels this page holds, and they must not outlive the
        /// view.
        /// </summary>
        private const int ViewerDecodePixels = 720;

        private async void Media_Tapped(object sender, System.Windows.Input.GestureEventArgs e)
        {
            var element = sender as FrameworkElement;
            var message = element == null ? null : element.DataContext as ChatMessage;
            if (message == null) return;
            e.Handled = true;

            // A video has the bytes on disk and opens in the player; an image has
            // the bytes in memory and opens full screen. Without bytes: it is
            // requested from the server, and it will open on the next tap.
            if (message.IsVideo)
            {
                if (!string.IsNullOrEmpty(message.MediaFilePath))
                {
                    PlayVideo(message);
                    return;
                }

                if (Downloadable(message)) RequestMedia(message);
                return;
            }

            // A voice note does not arrive here: its bubble has its own play
            // button, and the border no longer raises this tap.

            if (message.IsDocument)
            {
                if (!string.IsNullOrEmpty(message.MediaFilePath))
                {
                    await OpenDocumentAsync(message);
                    return;
                }

                if (Downloadable(message)) RequestMedia(message);
                return;
            }

            if (!string.IsNullOrEmpty(message.MediaData))
            {
                await ShowFullScreenAsync(message);
                return;
            }

            if (Downloadable(message)) RequestMedia(message);
        }

        private async System.Threading.Tasks.Task ShowFullScreenAsync(ChatMessage message)
        {
            if (message == null) return;

            try
            {
                var bitmap = await message.LoadBitmapAsync(ViewerDecodePixels);
                if (bitmap == null) return;
                ImageViewerImage.Source = bitmap;
                ImageViewer.Visibility = Visibility.Visible;
            }
            catch (Exception ex)
            {
                Diag.Failed("ChatPage.ShowFullScreenAsync", ex);
                HideFullScreen();
            }
        }

        private void ImageViewer_Tapped(object sender, System.Windows.Input.GestureEventArgs e)
        {
            HideFullScreen();
            e.Handled = true;
        }

        /// <summary>The title opens contact details; the picture opens at full size.</summary>
        private void ContactHeader_Tapped(object sender, System.Windows.Input.GestureEventArgs e)
        {
            if (_contact == null) return;
            e.Handled = true;
            OpenContactInfo();
        }

        /// <summary>The contact or group page, from the header and from the overflow menu.</summary>
        private void OpenContactInfo()
        {
            if (_contact == null) return;
            PhoneApplicationService.Current.State["WhatsappApp.NavigationParameter"] = _contact;
            NavigationService.Navigate(new Uri("/Pages/ContactInfoPage.xaml", UriKind.Relative));
        }

        private void HideFullScreen()
        {
            ImageViewer.Visibility = Visibility.Collapsed;
            ImageViewerImage.Source = null;
        }

        /// <summary>
        /// Opens the received video in the full-screen player. The source is the
        /// local file (ms-appdata): the player opens it on its own and there is no
        /// stream to keep open for the life of the page. A voice note does not
        /// come here any more: it plays in its own bubble.
        /// </summary>
        private DispatcherTimer _videoTimer;
        private bool _videoPaused;
        private bool _videoSeekUpdating;

        private void PlayVideo(ChatMessage message)
        {
            if (message == null || string.IsNullOrEmpty(message.MediaFilePath)) return;

            try
            {
                StopVideo();
                VideoPlayer.Source = new Uri("ms-appdata:///local/" + message.MediaFilePath);
                VideoViewer.Visibility = Visibility.Visible;
                VideoTransportPanel.Visibility = Visibility.Visible;
                VideoPlaybackButton.IsEnabled = false;
                VideoSeekSlider.Value = 0;
                VideoSeekSlider.IsEnabled = false;
                _videoPaused = false;
                VideoPlayIcon.Visibility = Visibility.Collapsed;
                VideoPauseIcon.Visibility = Visibility.Visible;
                VideoPlayer.Play();
            }
            catch (Exception ex)
            {
                Diag.Failed("ChatPage.PlayVideo", ex);
                ShowVideoError();
            }
        }

        private void VideoPlayer_MediaOpened(object sender, RoutedEventArgs e)
        {
            if (_left || VideoViewer.Visibility != Visibility.Visible
                || VideoTransportPanel.Visibility != Visibility.Visible) return;

            try
            {
                double duration = VideoPlayer.NaturalDuration.HasTimeSpan
                    ? VideoPlayer.NaturalDuration.TimeSpan.TotalSeconds
                    : 0;
                VideoSeekSlider.Maximum = duration > 0 ? duration : 1;
                VideoSeekSlider.IsEnabled = duration > 0;
                VideoPlaybackButton.IsEnabled = true;
                if (duration > 0) StartVideoTimer();
            }
            catch (Exception ex)
            {
                Diag.Failed("ChatPage.VideoPlayerOpened", ex);
            }
        }

        private void VideoPlayer_MediaEnded(object sender, RoutedEventArgs e)
        {
            StopVideoTimer();
            _videoPaused = true;
            _videoSeekUpdating = true;
            try
            {
                VideoSeekSlider.Value = VideoSeekSlider.Maximum;
            }
            finally
            {
                _videoSeekUpdating = false;
            }
            VideoPlayIcon.Visibility = Visibility.Visible;
            VideoPauseIcon.Visibility = Visibility.Collapsed;
        }

        private void VideoPlaybackButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_videoPaused)
                {
                    if (VideoSeekSlider.IsEnabled && VideoSeekSlider.Value >= VideoSeekSlider.Maximum)
                        VideoPlayer.Position = TimeSpan.Zero;
                    VideoPlayer.Play();
                    _videoPaused = false;
                    VideoPlayIcon.Visibility = Visibility.Collapsed;
                    VideoPauseIcon.Visibility = Visibility.Visible;
                    StartVideoTimer();
                }
                else
                {
                    VideoPlayer.Pause();
                    _videoPaused = true;
                    VideoPlayIcon.Visibility = Visibility.Visible;
                    VideoPauseIcon.Visibility = Visibility.Collapsed;
                    StopVideoTimer();
                }
            }
            catch (Exception ex)
            {
                Diag.Failed("ChatPage.VideoPlaybackButton", ex);
            }
        }

        private void VideoSeekSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_videoSeekUpdating || VideoSeekSlider == null || !VideoSeekSlider.IsEnabled) return;

            try
            {
                VideoPlayer.Position = TimeSpan.FromSeconds(e.NewValue);
            }
            catch (Exception ex)
            {
                Diag.Failed("ChatPage.VideoSeek", ex);
            }
        }

        private void StartVideoTimer()
        {
            if (_videoTimer == null)
            {
                _videoTimer = new DispatcherTimer();
                _videoTimer.Interval = TimeSpan.FromMilliseconds(250);
                _videoTimer.Tick += VideoTimer_Tick;
            }
            _videoTimer.Start();
        }

        private void StopVideoTimer()
        {
            if (_videoTimer != null) _videoTimer.Stop();
        }

        private void VideoTimer_Tick(object sender, EventArgs e)
        {
            try
            {
                _videoSeekUpdating = true;
                VideoSeekSlider.Value = VideoPlayer.Position.TotalSeconds;
            }
            catch (Exception ex)
            {
                Diag.Failed("ChatPage.VideoPosition", ex);
            }
            finally
            {
                _videoSeekUpdating = false;
            }
        }

        // The voice note whose file is loaded in VoicePlayer, whether it is
        // playing or paused, and the name of that file. One player for the page:
        // starting another one rewinds the first.
        private ChatMessage _voiceMessage;
        private string _voiceLoadedFile;
        private DispatcherTimer _playbackTimer;

        // The voice note whose bytes were asked for by a tap on its play button:
        // it plays as soon as they arrive. Null when nobody is waiting.
        private ChatMessage _playWhenReady;

        // A play was asked for on a file the element is still opening. Play() while
        // it is opening does nothing and raises nothing, so the ask is kept and made
        // again on MediaOpened: that silence is the voice note that "does not play".
        private bool _playOnOpen;

        /// <summary>
        /// The play/pause glyph of one bubble. A second tap on the same voice note
        /// pauses it and keeps the position; tapping another one rewinds the first.
        /// With no bytes yet it is the same tap that asks for them, which is what
        /// the old bar did before it could be played.
        ///
        /// Two buttons and not one: the incoming bubble and the outgoing one each
        /// draw their own, and a name lives once in a namescope. Two buttons called
        /// PlayAudioButton in this page single DataTemplate made the template throw
        /// XamlParseException when its first row was realized, so the chat closed
        /// instead of opening. check-actions.js wants a button named X wired to
        /// X_Click, which is why each name has its own handler and both come here.
        /// </summary>
        private void IncomingPlayAudioButton_Click(object sender, RoutedEventArgs e)
        {
            OnPlayAudioClicked(sender);
        }

        private void OutgoingPlayAudioButton_Click(object sender, RoutedEventArgs e)
        {
            OnPlayAudioClicked(sender);
        }

        /// <summary>
        /// A voice note just landed on disk. If the tap that asked for it was a tap
        /// on its play button, the note plays now: the tap used to download only, so
        /// the bar stayed silent and the note seemed not to play at all.
        /// </summary>
        private void OnAudioArrived(object sender, ChatMessage message)
        {
            if (message == null || _playWhenReady == null) return;
            // The id and not the object: the row whose bytes arrived is the one the
            // list holds now, and a reload of the conversation can have replaced the
            // instance the tap was made on with another one carrying the same id.
            if (message.Id != _playWhenReady.Id)
            {
                Diag.Ok("audio arrived: " + message.Id + " was not asked for");
                return;
            }

            _playWhenReady = null;
            Diag.Ok("audio arrived: " + message.Id + " playing it");
            // The same path as a tap on a note that is already here: one player,
            // one bar playing, and the failure line if the phone refuses the file.
            ToggleVoice(message);
        }

        private void OnPlayAudioClicked(object sender)
        {
            var element = sender as FrameworkElement;
            var message = element == null ? null : element.DataContext as ChatMessage;
            if (message == null) return;

            if (string.IsNullOrEmpty(message.MediaFilePath))
            {
                // Without this the log of a tap that heard nothing cannot tell a
                // note the app refused to ask for from one whose bytes never came.
                Diag.Ok("voice tap: " + message.Id + ", no bytes here yet");
                if (Downloadable(message)) RequestMedia(message);
                return;
            }

            ToggleVoice(message);
        }

        private void ToggleVoice(ChatMessage message)
        {
            if (message == null) return;

            // The same one, playing: this tap is a pause. The position stays, and
            // the next tap resumes from there.
            if (message.IsPlaying)
            {
                PauseVoice(message);
                return;
            }

            // A different one was playing or paused: it goes back to its start, so
            // that two bars cannot both look active.
            if (_voiceMessage != null && _voiceMessage != message) ResetVoice(_voiceMessage);

            try
            {
                bool anotherMessage = _voiceMessage != message;
                // The name alone is not enough: a replaced file keeps the same name,
                // so the player would go on holding the previous recording.
                if (anotherMessage || _voiceLoadedFile != message.MediaFilePath)
                {
                    _playOnOpen = true;
                    VoicePlayer.Source = new Uri("ms-appdata:///local/" + message.MediaFilePath);
                    _voiceLoadedFile = message.MediaFilePath;

                    // Only a source that was just opened starts at the beginning. The tap
                    // that resumes a paused note goes on from where it stopped, which is
                    // what PauseVoice promises; seeking here restarted it instead.
                    VoicePlayer.Position = TimeSpan.Zero;
                }
                message.AudioFailed = false;
                _voiceMessage = message;
                VoicePlayer.Play();
                message.IsPlaying = true;
                StartPlaybackTimer();
                // The line that tells a note the phone refused (the MediaFailed one)
                // from a play that was never asked for. The two used to look alike.
                Diag.Ok("voice play: " + message.Id + " from " + message.MediaFilePath);
            }
            catch (Exception ex)
            {
                Diag.Failed("ChatPage.ToggleVoice", ex);
                ResetVoice(message);
                message.AudioFailed = true;
            }
        }

        private void PauseVoice(ChatMessage message)
        {
            // A pause asked for while the file is still opening stays a pause.
            _playOnOpen = false;
            try
            {
                VoicePlayer.Pause();
            }
            catch (Exception ex)
            {
                Diag.Failed("ChatPage.PauseVoice", ex);
            }

            message.IsPlaying = false;
            StopPlaybackTimer();
        }

        /// <summary>Back to the start, with nothing to show.</summary>
        private void ResetVoice(ChatMessage message)
        {
            if (message == null) return;
            message.IsPlaying = false;
            message.PlaybackProgress = 0;
            message.PlaybackTimeText = "";
        }

        /// <summary>Closes the player: it is called when the page is left.</summary>
        private void StopVoice()
        {
            _playOnOpen = false;
            try
            {
                VoicePlayer.Stop();
                VoicePlayer.Source = null;
            }
            catch (Exception ex)
            {
                Diag.Failed("ChatPage.StopVoice", ex);
            }

            ResetVoice(_voiceMessage);
            _voiceMessage = null;
            _voiceLoadedFile = null;
            StopPlaybackTimer();
        }

        /// <summary>
        /// The element has the file: only from here does Play() do anything. A play
        /// asked for while it was opening is made now, and the duration goes in the
        /// log, because a duration that never arrives is what a silent bar looks
        /// like from the inside.
        /// </summary>
        private void VoicePlayer_MediaOpened(object sender, RoutedEventArgs e)
        {
            double total = 0;
            try
            {
                if (VoicePlayer.NaturalDuration.HasTimeSpan)
                    total = VoicePlayer.NaturalDuration.TimeSpan.TotalSeconds;
            }
            catch (Exception ex)
            {
                Diag.Failed("ChatPage/MediaOpened duration", ex);
            }

            Diag.Ok("voice opened: " + (total > 0 ? total + "s" : "no duration"));

            if (!_playOnOpen) return;
            _playOnOpen = false;
            try
            {
                VoicePlayer.Play();
                if (_voiceMessage != null) _voiceMessage.IsPlaying = true;
            }
            catch (Exception ex)
            {
                Diag.Failed("ChatPage/MediaOpened play", ex);
            }
        }

        private void VoicePlayer_MediaEnded(object sender, RoutedEventArgs e)
        {
            var message = _voiceMessage;
            if (message != null)
            {
                message.PlaybackProgress = 1;
                message.IsPlaying = false;
                message.PlaybackTimeText = "";
            }
            StopPlaybackTimer();
        }

        /// <summary>
        /// The phone refused the file. On WP8.1 the event carries only the message,
        /// not the exception, so it is logged as one: an unplayable voice note and
        /// a silent one used to look the same.
        /// </summary>
        private void VoicePlayer_MediaFailed(object sender, ExceptionRoutedEventArgs e)
        {
            string reason = e != null && e.ErrorException != null
                ? e.ErrorException.Message
                : "media failed";
            Diag.Failed("ChatPage/VoicePlayer", new InvalidOperationException(reason));

            var message = _voiceMessage;
            if (message != null)
            {
                message.IsPlaying = false;
                message.AudioFailed = true;
            }
            StopPlaybackTimer();
        }

        private void StartPlaybackTimer()
        {
            if (_playbackTimer == null)
            {
                _playbackTimer = new DispatcherTimer();
                _playbackTimer.Interval = TimeSpan.FromMilliseconds(250);
                _playbackTimer.Tick += PlaybackTimer_Tick;
            }
            _playbackTimer.Start();
        }

        private void StopPlaybackTimer()
        {
            if (_playbackTimer != null) _playbackTimer.Stop();
        }

        /// <summary>
        /// Four times a second, the position of the one voice note that can be
        /// playing. It is read here and not bound to the MediaElement because
        /// MediaElement.Position is not a dependency property: there is no binding
        /// to hang it on.
        /// </summary>
        private void PlaybackTimer_Tick(object sender, EventArgs e)
        {
            var message = _voiceMessage;
            if (message == null)
            {
                StopPlaybackTimer();
                return;
            }

            double total = 0;
            try
            {
                if (VoicePlayer.NaturalDuration.HasTimeSpan)
                    total = VoicePlayer.NaturalDuration.TimeSpan.TotalSeconds;
            }
            catch (Exception ex)
            {
                Diag.Failed("ChatPage/NaturalDuration", ex);
            }

            double position = 0;
            try
            {
                position = VoicePlayer.Position.TotalSeconds;
            }
            catch (Exception ex)
            {
                Diag.Failed("ChatPage/Position", ex);
            }

            message.PlaybackProgress = total > 0 ? Math.Min(1.0, position / total) : 0;
            message.PlaybackTimeText = total > 0 ? FormatClock(position) + " / " + FormatClock(total) : "";
        }

        private static string FormatClock(double seconds)
        {
            if (seconds < 0) seconds = 0;
            int total = (int)Math.Round(seconds);
            return (total / 60) + ":" + (total % 60).ToString("00", CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// Opens a received document with the app the phone uses for that type of
        /// file. If there is none, or the file is no longer there, it says so
        /// instead of doing nothing.
        /// </summary>
        private async System.Threading.Tasks.Task OpenDocumentAsync(ChatMessage message)
        {
            if (message == null || string.IsNullOrEmpty(message.MediaFilePath)) return;

            // C# 5 does not allow awaiting inside a catch: the failure is noted and
            // awaited afterwards, outside the block.
            bool failed = false;
            try
            {
                StorageFile file = await ApplicationData.Current.LocalFolder.GetFileAsync(message.MediaFilePath);
                bool opened = await Launcher.LaunchFileAsync(file);
                failed = !opened;
            }
            catch (Exception ex)
            {
                Diag.Failed("ChatPage.OpenDocumentAsync", ex);
                failed = true;
            }

            if (failed) await ShowDocumentErrorAsync();
        }

        private System.Threading.Tasks.Task ShowDocumentErrorAsync()
        {
            MessageBox.Show(Loc.Get("ChatPage_DocumentError",
                "There is no app on this phone that can open this file."));
            return System.Threading.Tasks.Task.FromResult(0);
        }

        private void VideoCloseButton_Click(object sender, RoutedEventArgs e)
        {
            StopVideo();
        }

        private void VideoPlayer_MediaFailed(object sender, ExceptionRoutedEventArgs e)
        {
            // A video the phone cannot decode. It used to just close the screen, so
            // a failure and an empty tap looked the same; now the sentence stays.
            string reason = e != null && e.ErrorException != null
                ? e.ErrorException.Message
                : "media failed";
            Diag.Failed("ChatPage/VideoPlayer", new InvalidOperationException(reason));
            ShowVideoError();
        }

        private void ShowVideoError()
        {
            try
            {
                VideoPlayer.Stop();
            }
            catch (Exception ex)
            {
                Diag.Failed("ChatPage.ShowVideoError", ex);
            }
            StopVideoTimer();
            VideoTransportPanel.Visibility = Visibility.Collapsed;
            VideoPlaybackButton.IsEnabled = false;
            VideoSeekSlider.IsEnabled = false;
            VideoErrorText.Text = Loc.Get("ChatPage_VideoError", "This video cannot be played.");
            VideoErrorText.Visibility = Visibility.Visible;
        }

        /// <summary>Closes the player. Safe to call even with nothing playing.</summary>
        private void StopVideo()
        {
            StopVideoTimer();
            _videoPaused = true;
            VideoTransportPanel.Visibility = Visibility.Collapsed;
            VideoPlaybackButton.IsEnabled = false;
            VideoSeekSlider.IsEnabled = false;
            _videoSeekUpdating = true;
            VideoSeekSlider.Value = 0;
            _videoSeekUpdating = false;
            VideoPlayIcon.Visibility = Visibility.Visible;
            VideoPauseIcon.Visibility = Visibility.Collapsed;

            try
            {
                VideoPlayer.Stop();
                VideoPlayer.Source = null;
            }
            catch (Exception ex)
            {
                Diag.Failed("ChatPage.StopVideo", ex);
            }

            VideoErrorText.Visibility = Visibility.Collapsed;
            VideoViewer.Visibility = Visibility.Collapsed;
        }

        /// <summary>
        /// This conversation has been shown: the number is cleared here and on the
        /// server. DataService owns both halves now: it clears the row and sends the
        /// `read` receipt, or queues it when the socket is not usable. The other side
        /// counts every incoming message, even the ones the user is watching, so
        /// without telling it the number would come back at the next list update -
        /// and on a socket the OS already closed the receipt was lost silently.
        /// </summary>
        private void MarkRead()
        {
            DataService.Instance.ClearUnread(_contact.Id);
        }

        private async void SendMessage()
        {
            // The lane is decided before the recording is stopped: a tap on Send while
            // recording ends the note, and that note uploads in the attachment lane. A text
            // and an upload therefore never wait for each other - a minute of video on a
            // wireless connection used to hold every message typed meanwhile - and a tap
            // this refuses is named in `diag.log` instead of vanishing.
            bool attachment = _recording.IsRecording || _selectedLocalFileName != null;

            if (!BeginSend(attachment)) return;

            try
            {
                await SendMessageCoreAsync();
            }
            finally
            {
                EndSend(attachment);
            }
        }

        private async System.Threading.Tasks.Task SendMessageCoreAsync()
        {
            // A voice note is being recorded: Send is the end of it. The file goes
            // through the same slot the stop button fills, and the send continues
            // below, so one tap both stops and sends (the official input bar does
            // exactly this: while recording, the send button is the stop button).
            if (_recording.IsRecording)
            {
                await StopRecordingAsync();
                if (string.IsNullOrEmpty(_selectedLocalFileName))
                {
                    Diag.Ok("send: the recording stopped with no file, so nothing goes");
                    return;
                }
            }

            // The face a keyboard would have made, when it did not make it: the composer
            // has the `Chat` scope, and a keyboard without the emoji key - or with its own
            // conversion off - leaves `:)` a colon and a bracket. It is done here, on the
            // way out, and not as the text is typed: what is sent is the face, and the box
            // still holds what was typed until the send clears it.
            string text = EmojiText.Emoticons((MessageTextBox.Text ?? "").Trim());

            // If we have a selected image or video, send it as an attachment
            if (_selectedLocalFileName != null)
            {
                await SendAttachmentAsync(text);
                await SendRemainingAttachmentsAsync();
                return;
            }

            // Text-only message. An empty composer is a tap with nothing behind it, and
            // the log says so rather than leaving a tap and no message.
            if (string.IsNullOrEmpty(text))
            {
                Diag.Ok("send: nothing to send");
                return;
            }

            var message = new ChatMessage
            {
                Id = Guid.NewGuid().ToString("N"),
                Text = text,
                SenderId = NativeConnection.Instance.Jid ?? "me",
                SenderName = Loc.Get("ChatPage_Me", "Me"),
                // The chat's one spelling, not the row's: a message written while the
                // list still had the address's other form went into a conversation
                // nothing opened, and the group showed only what the others wrote
                // (`ChatListMerge`).
                ChatId = DataService.Instance.ChatIdFor(_contact.Id),
                Timestamp = DateTime.Now,
                Type = MessageType.Text,
                IsIncoming = false,
                Status = MessageStatus.Sending
            };

            AddAndSendMessage(message);
        }

        /// <summary>
        /// An attachment is read whole from the file copied into the app folder (see
        /// AttachmentInbox), encrypted and uploaded by `NativeConnection.SendMediaAsync`:
        /// one POST carries the file to WhatsApp's own media host, and the message that
        /// follows names where it is. The chunk protocol that used to be here belonged to
        /// the adapter and left with it.
        ///
        /// Whole and in memory, and not streamed: the ciphertext carries its own ten-byte
        /// signature at the end, so a sender that streamed the file could not compute the
        /// MAC before the last block either (`MediaUpload.Body`).
        /// </summary>
        /// <summary>
        /// Sends whatever else came with the file the composer showed: several files from the
        /// picker are several messages, in the order they were picked.
        /// </summary>
        private async System.Threading.Tasks.Task SendRemainingAttachmentsAsync()
        {
            while (!_left)
            {
                AttachmentInbox.PendingAttachment next = AttachmentInbox.TakeNext();
                if (next == null) break;

                SelectAttachment(next);
                await SendAttachmentAsync("");
            }
        }

        /// <summary>Points the composer's selection at one waiting file.</summary>
        private void SelectAttachment(AttachmentInbox.PendingAttachment item)
        {
            _selectedLocalFileName = item.LocalFileName;
            _selectedMediaFileName = item.FileName;
            _selectedMediaMimeType = item.MimeType;
            _selectedIsVoiceNote = item.IsVoiceNote;
            _selectedSeconds = item.Seconds;
        }

        private async System.Threading.Tasks.Task SendAttachmentAsync(string caption)
        {
            string localFileName = _selectedLocalFileName;
            if (string.IsNullOrEmpty(localFileName))
            {
                Diag.Ok("send: an attachment was asked for and there is no file to read");
                return;
            }

            string fileName = _selectedMediaFileName;
            string mimeType = _selectedMediaMimeType ?? "image/jpeg";
            string kind = AttachmentInbox.KindName(mimeType, fileName);

            // A document is not an image: MessageType.Text keeps the empty image
            // box of the bubble from being drawn on top of the card, and
            // MediaType "document" is what makes IsDocument true.
            MessageType type = kind == "video" ? MessageType.Video
                : (kind == "image" ? MessageType.Image
                : (kind == "audio" ? MessageType.Audio : MessageType.Text));

            var message = new ChatMessage
            {
                Id = Guid.NewGuid().ToString("N"),
                Text = caption ?? "",
                SenderId = NativeConnection.Instance.Jid ?? "me",
                SenderName = Loc.Get("ChatPage_Me", "Me"),
                ChatId = DataService.Instance.ChatIdFor(_contact.Id),
                Timestamp = DateTime.Now,
                Type = type,
                IsIncoming = false,
                Status = MessageStatus.Sending,
                // The bytes are on disk: here there is only where to find them.
                MediaFilePath = localFileName,
                MediaMimeType = mimeType,
                MediaFileName = fileName,
                MediaType = kind,
                // What it is and how long it lasts, carried by the bubble: the retry sends
                // this same message, and the waiting slot is empty by then.
                MediaIsVoiceNote = _selectedIsVoiceNote,
                MediaDurationSeconds = (int)_selectedSeconds
            };

            // Local decoding: the sender sees their own image.
            if (message.Type == MessageType.Image) await message.LoadMediaImageAsync();
            // The sender sees their own video cover, when the phone can make one.
            if (message.Type == MessageType.Video) await message.LoadVideoThumbnailAsync();

            DataService.Instance.AddMessage(_contact.Id, message);
            MessageTextBox.Text = "";
            ScrollToMessage(message);
            ClearSelectedImage();

            if (!NativeConnection.Instance.IsConnected)
            {
                Diag.Failed("ChatPage/send attachment", new WhatsappApp.Protocol.ProtocolException(
                    "the socket is not open, so " + message.Id + " did not leave"));
                message.Status = MessageStatus.Failed;
                return;
            }

            message.Status = MessageStatus.Sending;
            Diag.Ok("send: " + kind + " " + fileName + " to " + message.ChatId);

            // The video is made smaller here, after the bubble is on screen: the
            // bubble says "sending" while the conversion runs, and what is uploaded
            // below is the smaller file. On a phone that cannot convert it, the
            // original is sent.
            if (kind == "video")
            {
                string smaller = await VideoCompressor.SmallerAsync(localFileName);
                if (!string.IsNullOrEmpty(smaller) && smaller != localFileName)
                {
                    localFileName = smaller;
                    fileName = smaller;
                    mimeType = "video/mp4";
                    message.MediaFilePath = smaller;
                    message.MediaFileName = smaller;
                    message.MediaMimeType = mimeType;
                }
            }

            try
            {
                await UploadAndSendAsync(message, localFileName, fileName, mimeType, kind, caption);
            }
            catch (WhatsappApp.Protocol.ProtocolException refused)
            {
                // A refused upload is the bubble's failure and it is named: the sentence
                // says which check refused it, which is the difference between a file too
                // big and a socket that is not there.
                Diag.Failed("ChatPage/send attachment", refused);
                message.Status = MessageStatus.Failed;
            }
            catch (Exception ex)
            {
                Diag.Failed("ChatPage.SendAttachmentAsync", ex);
                message.Status = MessageStatus.Failed;
            }
        }

        /// <summary>
        /// The file read, encrypted, uploaded, and sent as the bubble's message: the half of
        /// the attachment path the first send and a retry have in common.
        ///
        /// A retry has to be the same message, with the same bubble and
        /// the same file, and two copies of these lines drift - the retry would keep an
        /// address the first send has stopped using, which is exactly what happened with the
        /// canonical chat id. What is *not* here is the video conversion: that belongs to the
        /// moment the bubble appears, and doing it again on a retry would re-encode a file
        /// that was already made smaller.
        /// </summary>
        private async System.Threading.Tasks.Task UploadAndSendAsync(ChatMessage message, string localFileName,
            string fileName, string mimeType, string kind, string caption)
        {
            byte[] file = await ReadWholeFileAsync(localFileName);
            Diag.Ok("send attachment: " + kind + " " + fileName + " "
                + (file == null ? 0 : file.Length) + " bytes");

            // A file with nothing in it would be a message with no media at the other end,
            // and the bubble would keep its checkmark forever.
            if (file == null || file.Length == 0)
                throw new WhatsappApp.Protocol.ProtocolException(fileName + " is 0 bytes");

            message.MediaSizeBytes = file.Length;

            // A recorded note is `ptt` and a picked track is `audio`: the flag travels with
            // the bubble (`MediaIsVoiceNote`), because `kind == "audio"` answered yes for both
            // and every track a person picked reached the other end as a voice note.
            bool voiceNote = message.MediaIsVoiceNote;
            uint seconds = message.MediaDurationSeconds > 0 ? (uint)message.MediaDurationSeconds : 0;

            // A photo carries its own size and a small copy of itself, because the phone at
            // the other end lays the bubble out from both (`height` 6, `width` 7 and
            // `jpegThumbnail` 13 in an `ImageMessage`). Without them the photo of
            // was taken by the server and drawn by nobody.
            //
            // Both are best effort: a picture this phone cannot measure is still a picture,
            // and the send is not the place to fail over its decoration.
            int width = 0;
            int height = 0;
            byte[] thumbnail = null;

            if (kind == "image")
            {
                try
                {
                    PhotoMeasure.Sides sides = await PhotoMeasure.OfAsync(file);
                    if (sides != null)
                    {
                        width = sides.Width;
                        height = sides.Height;
                    }

                    thumbnail = await PhotoMeasure.ThumbnailAsync(file, PhotoMeasure.ThumbnailSide);
                }
                catch (Exception ex)
                {
                    Diag.Failed("ChatPage/photo size", ex);
                }
            }

            // The same address the text path writes to, and not the row's own spelling:
            // a contact filed under a `@lid`, or under the `@c.us` an older build wrote,
            // asked the server for the devices of an address it does not route, and the
            // attachment was refused before a stanza existed.
            string id = await NativeConnection.Instance.SendMediaAsync(
                DataService.Instance.ChatIdFor(_contact.Id), file, kind,
                mimeType, fileName, caption ?? "", seconds, voiceNote,
                width, height, thumbnail);

            // The wire id becomes the bubble's: a receipt names the message by it, and
            // a bubble with a random id of its own never sees its ticks turn blue.
            message.Id = id;

            // Written is not sent. The circle stays until the server's ack for this id
            // arrives, or the wait below turns it into a failure.
            WaitForAck(message);
        }

        /// <summary>
        /// The attachment, whole, as bytes.
        /// </summary>
        private static async System.Threading.Tasks.Task<byte[]> ReadWholeFileAsync(string localFileName)
        {
            StorageFile file = await ApplicationData.Current.LocalFolder.GetFileAsync(localFileName);
            Windows.Storage.Streams.IBuffer buffer = await FileIO.ReadBufferAsync(file);
            var bytes = new byte[buffer.Length];

            using (var reader = DataReader.FromBuffer(buffer))
            {
                reader.ReadBytes(bytes);
            }

            return bytes;
        }

        /// <summary>
        /// The @ button is for groups only. It asks the group for its members and lets the
        /// user pick one; the name goes into the text and the JID goes with the send, so
        /// WhatsApp shows it as a mention.
        /// </summary>
        private async void MentionButton_Click(object sender, RoutedEventArgs e)
        {
            if (_contact == null || !GroupDirectory.IsGroup(_contact.Id)) return;

            try
            {
                IList<string> members = await NativeConnection.Instance.GroupMembersAsync(_contact.Id);
                if (members == null || members.Count == 0) return;

                var actions = new List<PopupAction>();
                for (int i = 0; i < members.Count; i++)
                {
                    string jid = members[i];
                    string name = NameCache.Book.NameFor(jid);
                    if (string.IsNullOrEmpty(name)) name = DisplayNumber(jid);
                    if (string.IsNullOrEmpty(name)) continue;

                    string capturedJid = jid;
                    PopupAction action = new PopupAction();
                    action.Text = name;
                    action.Tag = capturedJid;
                    action.Click = MentionItem_Click;
                    actions.Add(action);
                }

                ShowActionPopup(MentionButton, actions);
            }
            catch (Exception ex)
            {
                Diag.Failed("ChatPage.MentionButton_Click", ex);
            }
        }

        private void MentionItem_Click(object sender, RoutedEventArgs e)
        {
            Button button = sender as Button;
            PopupAction action = button == null ? null : button.Tag as PopupAction;
            if (action == null) return;

            InsertMention(action.Tag as string);
        }

        private void InsertMention(string jid)
        {
            if (string.IsNullOrEmpty(jid)) return;

            _pendingMentions.Add(jid);
            string number = JidUtils.Normalize(jid);
            int at = number.IndexOf('@');
            if (at > 0) number = number.Substring(0, at);

            MessageTextBox.Text = (MessageTextBox.Text ?? "") + "@" + number + " ";
            MessageTextBox.SelectionStart = MessageTextBox.Text.Length;
        }

        /// <summary>
        /// The menu, at the platform's own: the `ContextMenu` of the Windows Phone Toolkit
        /// is the menu the rest of the phone opens on a hold - the same shape, the same
        /// dismissal, the same zoom. The popup that stood in for it was drawn by hand, looked
        /// like nothing else on the phone and answered to none of its gestures.
        ///
        /// The headers are written lowercase because that is how the platform writes its own
        /// menu items.
        /// </summary>
        private void ShowActionPopup(FrameworkElement anchor, IList<PopupAction> actions)
        {
            if (anchor == null || actions == null || actions.Count == 0) return;

            CloseActionMenu();

            var menu = new Microsoft.Phone.Controls.ContextMenu();
            // The official client's hold menus run without the zoom effect
            // (`<toolkit:ContextMenu IsZoomEnabled="False">`); ours match it, and a menu
            // that closes forgets itself so no later gesture reopens a stale one.
            menu.IsZoomEnabled = false;
            menu.Closed += delegate { if (_actionMenu == menu) _actionMenu = null; };
            for (int i = 0; i < actions.Count; i++)
            {
                var item = new Microsoft.Phone.Controls.MenuItem();
                item.Header = actions[i].Text;
                item.Tag = actions[i];
                item.Click += PopupAction_Click;
                menu.Items.Add(item);
            }

            Microsoft.Phone.Controls.ContextMenuService.SetContextMenu(anchor, menu);
            _actionMenu = menu;
            menu.IsOpen = true;
        }

        private void CloseActionMenu()
        {
            if (_actionMenu == null) return;
            _actionMenu.IsOpen = false;
            _actionMenu = null;
        }

        private void PopupAction_Click(object sender, RoutedEventArgs e)
        {
            var item = sender as Microsoft.Phone.Controls.MenuItem;
            PopupAction action = item == null ? null : item.Tag as PopupAction;
            if (action == null) return;

            CloseActionMenu();
            if (action.Click != null) action.Click(sender, e);
            else if (action.Invoke != null) action.Invoke();
        }

        private System.Threading.Tasks.Task<bool> ShowPromptAsync(string title, string body,
            string acceptText, string cancelText)
        {
            var completion = new System.Threading.Tasks.TaskCompletionSource<bool>();
            double width = ActualWidth;
            double height = ActualHeight;

            Grid overlay = new Grid();
            overlay.Width = width;
            overlay.Height = height;
            overlay.Background = new SolidColorBrush(Color.FromArgb(0xB0, 0, 0, 0));

            StackPanel content = new StackPanel();
            TextBlock heading = new TextBlock();
            heading.Text = title;
            heading.Foreground = new SolidColorBrush(Colors.White);
            heading.FontSize = 24;
            heading.FontWeight = FontWeights.SemiBold;
            heading.TextWrapping = TextWrapping.Wrap;
            content.Children.Add(heading);

            TextBlock message = new TextBlock();
            message.Text = body;
            message.Margin = new Thickness(0, 12, 0, 20);
            message.Foreground = new SolidColorBrush(Color.FromArgb(0xFF, 0xD8, 0xE2, 0xE2));
            message.FontSize = 16;
            message.TextWrapping = TextWrapping.Wrap;
            content.Children.Add(message);

            StackPanel buttons = new StackPanel();
            buttons.Orientation = System.Windows.Controls.Orientation.Horizontal;
            buttons.HorizontalAlignment = HorizontalAlignment.Right;
            if (!string.IsNullOrEmpty(cancelText))
            {
                Button cancel = new Button();
                cancel.Content = cancelText;
                cancel.Width = 104;
                cancel.Height = 48;
                cancel.MinWidth = 0;
                cancel.MinHeight = 0;
                cancel.Margin = new Thickness(0, 0, 8, 0);
                cancel.Click += delegate(object sender, RoutedEventArgs e)
                {
                    if (_promptPopup != null) _promptPopup.IsOpen = false;
                    completion.TrySetResult(false);
                };
                buttons.Children.Add(cancel);
            }

            Button accept = new Button();
            accept.Content = acceptText;
            accept.Width = 104;
            accept.Height = 48;
            accept.MinWidth = 0;
            accept.MinHeight = 0;
            accept.Background = new SolidColorBrush(Color.FromArgb(0xFF, 0x07, 0x5E, 0x54));
            accept.Foreground = new SolidColorBrush(Colors.White);
            accept.Click += delegate(object sender, RoutedEventArgs e)
            {
                if (_promptPopup != null) _promptPopup.IsOpen = false;
                completion.TrySetResult(true);
            };
            buttons.Children.Add(accept);
            content.Children.Add(buttons);

            Border card = new Border();
            card.Width = Math.Min(360.0, width - 32.0);
            card.Padding = new Thickness(20);
            card.Background = new SolidColorBrush(Color.FromArgb(0xFF, 0x10, 0x1C, 0x20));
            card.BorderBrush = new SolidColorBrush(Color.FromArgb(0xFF, 0x25, 0xD3, 0x66));
            card.BorderThickness = new Thickness(1);
            card.HorizontalAlignment = HorizontalAlignment.Center;
            card.VerticalAlignment = VerticalAlignment.Center;
            card.Child = content;
            overlay.Children.Add(card);

            _promptPopup = new Popup();
            _promptPopup.Child = overlay;
            _promptPopup.IsOpen = true;
            return completion.Task;
        }

        private async System.Threading.Tasks.Task ShowNoticeAsync(string title, string body, string buttonText)
        {
            await ShowPromptAsync(title, body, buttonText, null);
        }

        private async void AddAndSendMessage(ChatMessage message)
        {
            // A reply carries the message it answers: the quote goes on the row and
            // travels inside the words' context info (`SendWordsAsync`). The bar closes
            // with the send - the next words answer nothing again.
            if (_replyTo != null && string.IsNullOrEmpty(message.QuoteId))
            {
                message.QuoteId = _replyTo.Id;
                message.QuoteText = _replyTo.ShownText;
                message.QuoteParticipant = _replyTo.IsIncoming
                    ? (string.IsNullOrEmpty(_replyTo.SenderId) ? _replyTo.ChatId : _replyTo.SenderId)
                    : NativeConnection.Instance.Jid;
                message.QuoteAuthor = QuotedAuthorName(_replyTo);
                CancelReply();
            }

            // DataService is the only insertion point: _messages is the same
            // ObservableCollection observed by the conversation list.
            DataService.Instance.AddMessage(_contact.Id, message);
            MessageTextBox.Text = "";

            // Auto-scroll
            ScrollToMessage(message);

            // The status is decided now, not when the page was opened: a message
            // written with the socket down stayed "sent" forever without ever
            // leaving. Now it shows as failed and can be rewritten.
            if (!NativeConnection.Instance.IsConnected)
            {
                Diag.Failed("ChatPage/send", new WhatsappApp.Protocol.ProtocolException(
                    "the socket is not open, so " + message.Id + " did not leave"));
                message.Status = MessageStatus.Failed;
                return;
            }

            message.Status = MessageStatus.Sending;
            Diag.Ok("send: text " + message.Id + " to " + message.ChatId);

            // The send is on the phone's own protocol now. A failure is named and the bubble
            // says so: a message that did not leave must not read as sent.
            try
            {
                // The wire id becomes the bubble's: a receipt names the message by it.
                // Mentions picked from the @ menu go with the text they were written into.
                List<string> mentions = _pendingMentions.Count > 0 ? new List<string>(_pendingMentions) : null;
                _pendingMentions.Clear();
                message.Id = await SendWordsAsync(message, mentions);

                // Written is not sent: the tick is the server's answer, and it has not
                // arrived yet. See WaitForAck for what happens when it never does.
                WaitForAck(message);
            }
            catch (WhatsappApp.Protocol.ProtocolException failed)
            {
                Diag.Failed("ChatPage/send", failed);
                message.Status = MessageStatus.Failed;
            }
            catch (Exception ex)
            {
                // A send can fail with something that is not a refusal of the protocol - a
                // socket the OS closed between the check and the write, a session store that
                // could not be read - and this handler is `async void`: an exception that
                // leaves it is the app closing with the bubble stuck on its circle. The
                // attachment path right above has always caught both.
                Diag.Failed("ChatPage/send", ex);
                message.Status = MessageStatus.Failed;
            }
        }

        /// <summary>
        /// A long press on a bubble: what can be done with that one message.
        ///
        /// Why a menu and not a button on the row: a conversation is mostly bubbles, and a
        /// button on every one of them is furniture. The actions belong to the message the
        /// finger is on, and only the ones it can actually do are listed - a bubble with no
        /// words has nothing to copy - because an entry that does nothing teaches the wrong
        /// thing.
        /// </summary>
        private void Bubble_Holding(object sender, System.Windows.Input.GestureEventArgs e)
        {
            var element = sender as FrameworkElement;
            var message = element == null ? null : element.DataContext as ChatMessage;
            if (message == null) return;

            e.Handled = true;
            if (_messageSelectionMode)
            {
                ToggleSelectedMessage(message);
                return;
            }
            ShowMessageMenu(element, message);
        }

        /// <summary>How far the finger can pull a bubble before it holds still.</summary>
        private const double ReplySwipeLimit = 120;

        /// <summary>How far the finger goes before a lift answers the message.</summary>
        private const double ReplySwipeThreshold = 72;

        /// <summary>The message being answered, and the bar over the keyboard that names it.</summary>
        private ChatMessage _replyTo;

        /// <summary>
        /// A finger on a bubble: the row follows it to the right, the way a modern client
        /// answers a message. No further than the limit - a drag past it holds the row still
        /// instead of pulling it off the screen - and a vertical drag is still a scroll,
        /// because only the row's own transform is touched.
        /// </summary>
        private void Bubble_ManipulationDelta(object sender, System.Windows.Input.ManipulationDeltaEventArgs e)
        {
            var row = sender as FrameworkElement;
            if (row == null) return;

            double travel = e.CumulativeManipulation.Translation.X;
            if (travel < 0) travel = 0;
            if (travel > ReplySwipeLimit) travel = ReplySwipeLimit;

            var move = row.RenderTransform as TranslateTransform;
            if (move == null)
            {
                move = new TranslateTransform();
                row.RenderTransform = move;
            }
            move.X = travel;
        }

        /// <summary>
        /// The finger is up: past the threshold this opens the reply, and anywhere else the
        /// row just goes back where it was. The travel is cleared either way - the row is
        /// reused for the next message and would otherwise carry the drag with it.
        /// </summary>
        private void Bubble_ManipulationCompleted(object sender, System.Windows.Input.ManipulationCompletedEventArgs e)
        {
            // The Toolkit dismisses a menu when a manipulation completes while its opening
            // is still animating, and that completion is the release of the long-press
            // that opened the menu. While a hold menu is open the release is marked
            // handled, so the menu stays on the screen the user just asked for.
            if (_actionMenu != null && _actionMenu.IsOpen)
            {
                e.Handled = true;
                Diag.Ok("ChatPage/menu kept on release");
                return;
            }

            var row = sender as FrameworkElement;
            if (row == null) return;

            var move = row.RenderTransform as TranslateTransform;
            double travel = move == null ? 0 : move.X;
            if (move != null) move.X = 0;

            if (travel < ReplySwipeThreshold) return;

            var message = row.DataContext as ChatMessage;
            if (message != null) StartReply(message);
        }

        /// <summary>
        /// Answering one message: the bar over the keyboard names it, and the next words go
        /// out with the quote inside them. The bar closes with its cross or with the send.
        /// </summary>
        private void StartReply(ChatMessage message)
        {
            if (message == null) return;

            _replyTo = message;
            ReplyAuthorText.Text = QuotedAuthorName(message);
            ReplyBodyText.Text = string.IsNullOrEmpty(message.ShownText) ? "" : message.ShownText;
            ReplyBar.Visibility = Visibility.Visible;
        }

        private void CancelReply()
        {
            _replyTo = null;
            ReplyBar.Visibility = Visibility.Collapsed;
        }

        private void ReplyClose_Tapped(object sender, RoutedEventArgs e)
        {
            CancelReply();
        }

        /// <summary>
        /// The emoji answering one message: it goes on the bubble at once, before the wire has
        /// said anything - the person watching this screen chose it and sees it - and then it
        /// goes out as a reaction of its own. A message the wire has no id for yet answers
        /// nothing, so there is no reaction to send and none to draw.
        /// </summary>
        private async System.Threading.Tasks.Task ReactAsync(ChatMessage message, string emoji)
        {
            if (message == null || string.IsNullOrEmpty(message.Id)) return;

            message.Reaction = emoji;

            try
            {
                await NativeConnection.Instance.SendReactionAsync(message.ChatId, message.Id,
                    !message.IsIncoming, emoji);
                Diag.Ok("send: reaction " + emoji + " on " + message.Id);
            }
            catch (Exception ex)
            {
                Diag.Failed("ChatPage/react", ex);
            }
        }

        /// <summary>
        /// The words of one row on their way out: a plain text, or a reply carrying the
        /// message it answers - the same words either way, and the quote is inside them
        /// (`Message.TextReply`) rather than a second message.
        /// </summary>
        private async System.Threading.Tasks.Task<string> SendWordsAsync(ChatMessage message,
            System.Collections.Generic.IList<string> mentions)
        {
            if (!string.IsNullOrEmpty(message.QuoteId))
            {
                return await NativeConnection.Instance.SendReplyAsync(message.ChatId, message.Text,
                    message.QuoteId, message.QuoteParticipant, message.QuoteText);
            }

            return await NativeConnection.Instance.SendTextAsync(message.ChatId, message.Text, mentions);
        }

        /// <summary>
        /// Who wrote the message a quote names: the sender's name in a group, the contact's
        /// own name in a chat of two, and this phone's own name for a row it wrote.
        /// </summary>
        private static string QuotedAuthorName(ChatMessage message)
        {
            string who = message.IsIncoming
                ? (string.IsNullOrEmpty(message.SenderId) ? message.ChatId : message.SenderId)
                : NativeConnection.Instance.Jid;
            string name = DataService.DisplayNameForJid(who);
            return string.IsNullOrEmpty(name) ? Loc.Get("ChatPage_You", "You") : name;
        }

        private void ShowMessageMenu(FrameworkElement bubble, ChatMessage message)
        {
            var actions = new List<PopupAction>();

            // The six a modern client answers with, in the order its row shows them. The
            // emoji are what the row says: they are the same in every language, so there is
            // nothing to look up and nothing to translate.
            string[] reactions =
            {
                "\U0001F44D", "\u2764\ufe0f", "\U0001F602", "\U0001F62E", "\U0001F622", "\U0001F64F"
            };
            for (int i = 0; i < reactions.Length; i++)
            {
                string emoji = reactions[i];
                PopupAction react = new PopupAction();
                react.Text = emoji;
                react.Invoke = delegate
                {
                    Guarded.RunGuardedAsync("ChatPage/react", ReactAsync(message, emoji));
                };
                actions.Add(react);
            }

            PopupAction reply = new PopupAction();
            reply.Text = Loc.Get("ChatPage_Reply", "reply");
            reply.Invoke = delegate { StartReply(message); };
            actions.Add(reply);

            // Copy is not offered because the phone platform exposes no clipboard API.
            if (CanRevokeForEveryone(message))
            {
                PopupAction everyone = new PopupAction();
                everyone.Text = Loc.Get("ChatPage_DeleteEveryone", "delete for everyone");
                everyone.Invoke = delegate
                {
                    Guarded.RunGuardedAsync("ChatPage/revoke", ConfirmRevokeAsync(message));
                };
                actions.Add(everyone);
            }

            PopupAction delete = new PopupAction();
            delete.Text = Loc.Get("ChatPage_DeleteHere", "delete here");
            delete.Invoke = delegate
            {
                Guarded.RunGuardedAsync("ChatPage/delete here", ConfirmDeleteHereAsync(message));
            };
            actions.Add(delete);

            ShowActionPopup(bubble, actions);
        }

        /// <summary>
        /// How long WhatsApp lets a sender take a message back: two days. The shorter of the
        /// numbers the reference names, because a revoke the server refuses has already cost
        /// the bubble here - the message would be gone on this phone and still there on the
        /// other one, which is the worst of the two failures.
        /// </summary>
        private const int RevokeHours = 48;

        /// <summary>
        /// Whether "delete for everyone" applies: a message this phone sent, still on the
        /// wire, and young enough for the server to accept the revoke. A failed send has
        /// nothing on the other side to take back, and a message with no id was never sent.
        /// </summary>
        private static bool CanRevokeForEveryone(ChatMessage message)
        {
            if (message == null || message.IsIncoming) return false;
            if (string.IsNullOrEmpty(message.Id)) return false;
            if (message.Status == MessageStatus.Sending || message.Status == MessageStatus.Failed) return false;

            return (DateTime.Now - message.Timestamp).TotalHours < RevokeHours;
        }

        /// <summary>
        /// Taking a message back from everybody: asked first, then the revoke goes out as a
        /// message of its own (see `NativeConnection.RevokeAsync`), and only when the server
        /// has it does the bubble go. A revoke that failed leaves the message where it was,
        /// because nothing was taken back anywhere.
        /// </summary>
        private async System.Threading.Tasks.Task ConfirmRevokeAsync(ChatMessage message)
        {
            bool confirmed = await ShowPromptAsync(
                Loc.Get("ChatPage_DeleteEveryoneTitle", "Delete for everyone?"),
                Loc.Get("ChatPage_DeleteEveryoneBody",
                    "It disappears for everybody in this chat, on every device they use."),
                Loc.Get("ChatPage_DeleteConfirm", "Delete"),
                Loc.Get("ChatPage_Cancel", "Cancel"));
            if (!confirmed) return;

            string chatId = DataService.Instance.ChatIdFor(_contact.Id);

            // C# 5 refuses an await inside a catch, so the failure is carried out of it and
            // answered after: the same shape `NativeConnection.ReadMessageAsync` uses.
            bool failed = false;
            try
            {
                await NativeConnection.Instance.RevokeAsync(chatId, message.Id);
            }
            catch (Exception ex)
            {
                Diag.Failed("ChatPage/revoke", ex);
                failed = true;
            }

            if (failed)
            {
                await ExplainRevokeFailureAsync();
                return;
            }

            // Gone here too: WhatsApp removes the message from every device that reads the
            // revoke, this one included, and a bubble kept "just in case" would be the only
            // copy left anywhere.
            DataService.Instance.RemoveMessage(chatId, message.Id);
            Diag.Ok("message revoked for everybody: " + message.Id);
        }

        private System.Threading.Tasks.Task ExplainRevokeFailureAsync()
        {
            return ShowNoticeAsync(
                Loc.Get("ChatPage_RevokeFailedTitle", "Delete for everyone"),
                Loc.Get("ChatPage_DeleteEveryoneFailed",
                    "WhatsApp did not take the message back. The message is still here; try again when the phone is connected."),
                Loc.Get("Common_Ok", "OK"));
        }

        /// <summary>
        /// Deleting a message here is asked first, and the question says what it means: the
        /// bubble goes from this phone, the other side keeps its copy.
        /// </summary>
        private async System.Threading.Tasks.Task ConfirmDeleteHereAsync(ChatMessage message)
        {
            bool confirmed = await ShowPromptAsync(
                Loc.Get("ChatPage_DeleteHereTitle", "Delete this message?"),
                Loc.Get("ChatPage_DeleteHereBody",
                    "It disappears from this phone. The other person keeps their copy."),
                Loc.Get("ChatPage_DeleteConfirm", "Delete"),
                Loc.Get("ChatPage_Cancel", "Cancel"));
            if (!confirmed) return;

            DataService.Instance.RemoveMessage(DataService.Instance.ChatIdFor(_contact.Id), message.Id);
            Diag.Ok("message deleted here: " + message.Id);
        }

        /// <summary>
        /// The line under a failed bubble was tapped: send the same message again.
        ///
        /// Why the same bubble and not a new one: a retry is one message the phone failed to
        /// hand over, not a second copy of it. The id it carries on the wire is replaced by
        /// the new one, so a receipt finds this bubble and not a ghost, and nothing is added
        /// to the list.
        /// </summary>
        private void RetryMessageButton_Click(object sender, RoutedEventArgs e)
        {
            var element = sender as FrameworkElement;
            var message = element == null ? null : element.DataContext as ChatMessage;
            if (message == null || !message.CanRetry) return;

#pragma warning disable 4014
            Guarded.RunGuardedAsync("ChatPage/retry", RetryAsync(message));
#pragma warning restore 4014
        }

        /// <summary>
        /// The send, tried again: the text through the text path, the media through the same
        /// upload the first attempt used (see `UploadAndSendAsync`).
        ///
        /// A socket that is down is not a retry: the bubble stays failed and the log says
        /// why, because a message written offline must not look like one on its way.
        /// </summary>
        private async System.Threading.Tasks.Task RetryAsync(ChatMessage message)
        {
            if (!NativeConnection.Instance.IsConnected)
            {
                Diag.Failed("ChatPage/retry", new WhatsappApp.Protocol.ProtocolException(
                    "the socket is down, so " + message.Id + " waits"));
                return;
            }

            message.Status = MessageStatus.Sending;

            try
            {
                // A document is not IsMedia: its Type is Text and only the media type says
                // what it is. Retried as text it would send the file name as the message.
                if (message.IsMedia || message.IsDocument)
                {
                    string kind = string.IsNullOrEmpty(message.MediaType) ? "image" : message.MediaType;
                    string fileName = string.IsNullOrEmpty(message.MediaFileName)
                        ? message.MediaFilePath
                        : message.MediaFileName;
                    string mimeType = string.IsNullOrEmpty(message.MediaMimeType)
                        ? "image/jpeg"
                        : message.MediaMimeType;

                    await UploadAndSendAsync(message, message.MediaFilePath, fileName, mimeType, kind, message.Text);
                }
                else
                {
                    message.Id = await SendWordsAsync(message, null);
                    WaitForAck(message);
                }
            }
            catch (WhatsappApp.Protocol.ProtocolException refused)
            {
                Diag.Failed("ChatPage/retry", refused);
                message.Status = MessageStatus.Failed;
            }
            catch (Exception ex)
            {
                Diag.Failed("ChatPage/retry", ex);
                message.Status = MessageStatus.Failed;
            }
        }

        /// <summary>
        /// How long a message waits for the server's ack before the bubble says it did not
        /// go. Twenty seconds is `NativeConnection.AnswerSeconds`: a query and a message wait
        /// the same time for the same server, and a message declared failed while the phone
        /// was merely slow is a second copy sent by hand.
        /// </summary>
        private const int AckSeconds = 20;

        /// <summary>
        /// The bubble keeps its circle until the server answers, and says "failed" when it
        /// does not.
        ///
        /// What this replaces: the page used to write `MessageStatus.Sent` the moment the
        /// bytes were handed to the socket. That is a statement about this phone, not about
        /// WhatsApp - a connection that dies mid-write, or a stanza the server refuses,
        /// leaves a tick on a message nobody ever received, which is what the operator saw on
        /// 2026-10-22. The ack now comes off the wire (`NativeConnection.AnnounceAck`) and
        /// `DataService` writes Sent for it; this is the other half, so that a message with no
        /// answer stops pretending instead of waiting forever.
        /// </summary>
        private static async System.Threading.Tasks.Task WaitForAckAsync(ChatMessage message)
        {
            await System.Threading.Tasks.Task.Delay(TimeSpan.FromSeconds(AckSeconds));

            // Answered meanwhile - Sent, Delivered, Read - or failed on the way out.
            if (message.Status != MessageStatus.Sending) return;

            Diag.Failed("ChatPage/send-no-ack", new WhatsappApp.Protocol.ProtocolException(
                "the server did not acknowledge " + message.Id + " within " + AckSeconds + " s"));

            message.Status = MessageStatus.Failed;
        }

        /// <summary>Sends the wait above on its way and keeps its failure named.</summary>
        private static void WaitForAck(ChatMessage message)
        {
#pragma warning disable 4014
            Guarded.RunGuardedAsync("ChatPage/wait for ack", WaitForAckAsync(message));
#pragma warning restore 4014
        }

        /// <summary>The smiley opens the keyboard: its Chat scope is what puts the
        /// emoji key beside the space bar.</summary>
        private void SmileyButton_Click(object sender, EventArgs e)
        {
            MessageTextBox.Focus();
        }

        private void ContactInfoAppBarMenuItem_Click(object sender, EventArgs e)
        {
            OpenContactInfo();
        }

        private void SelectMessagesAppBarMenuItem_Click(object sender, EventArgs e)
        {
            _messageSelectionMode = true;
            _selectedMessages.Clear();
            ApplicationBar = _selectedMessagesAppBar;
            UpdateSelectionActions();
        }

        private void ForwardMessagesAppBarButton_Click(object sender, EventArgs e)
        {
            Diag.Ok("chat selection: forwarding is unavailable in this version");
        }

        private void CopyMessagesAppBarButton_Click(object sender, EventArgs e)
        {
            Diag.Ok("chat selection: copying is unavailable on this platform");
        }

        private void DeleteMessagesAppBarButton_Click(object sender, EventArgs e)
        {
            Diag.Ok("chat selection: deletion is not available until message selection can be confirmed");
        }

        private void ToggleSelectedMessage(ChatMessage message)
        {
            if (_selectedMessages.Contains(message)) _selectedMessages.Remove(message);
            else _selectedMessages.Add(message);
            if (_selectedMessages.Count == 0)
            {
                _messageSelectionMode = false;
                ApplicationBar = _chatAppBar;
                return;
            }
            UpdateSelectionActions();
        }

        private void RefreshSelectedMessages()
        {
            for (int i = _selectedMessages.Count - 1; i >= 0; i--)
            {
                if (!_messages.Contains(_selectedMessages[i])) _selectedMessages.RemoveAt(i);
            }
            if (_selectedMessages.Count == 0)
            {
                _messageSelectionMode = false;
                ApplicationBar = _chatAppBar;
                return;
            }
            UpdateSelectionActions();
        }

        private void UpdateSelectionActions()
        {
            bool any = _selectedMessages.Count > 0;
            _forwardButton.IsEnabled = any && _selectedMessages.Count <= 10;
            _copyButton.IsEnabled = any && AllSelectedMessagesAreText();
            _deleteButton.IsEnabled = any;
        }

        private bool AllSelectedMessagesAreText()
        {
            for (int i = 0; i < _selectedMessages.Count; i++)
            {
                ChatMessage message = _selectedMessages[i];
                if (message == null || message.Type != MessageType.Text || !message.ShowsText) return false;
            }
            return true;
        }

        private void SendButton_Click(object sender, EventArgs e)
        {
            SendMessage();
        }

        /// <summary>
        /// The keyboard's return, in the two events the platform delivers it with.
        ///
        /// Why both: a hardware keyboard raises `KeyDown`, while on WP8.1 the keyboard on
        /// the screen hands the return key to the `TextBox` first and the page only hears
        /// `KeyUp` - a handler on `KeyDown` alone is a composer that sends on a phone with
        /// a cable and not on the one in a hand, which is the report.
        /// `AcceptsReturn="False"` closes the other half: a return must not put a newline
        /// in a message the bubble draws as one line.
        /// </summary>
        private void MessageTextBox_KeyDown(object sender, KeyEventArgs e)
        {
            SendOnReturn(e);
        }

        /// <summary>The same key, from the event the on-screen keyboard delivers.</summary>
        private void MessageTextBox_KeyUp(object sender, KeyEventArgs e)
        {
            SendOnReturn(e);
        }

        /// <summary>
        /// One return, one send, whichever event carried it. It is named in `diag.log`:
        /// "the key never reached the page" and "the key reached the page and the send
        /// refused" are two different failures, and on the phone they used to look the
        /// same - a return that did nothing at all.
        /// </summary>
        private void SendOnReturn(KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;

            e.Handled = true;

            // A hardware keyboard raises `KeyDown` and then `KeyUp` for one press; the
            // second one is the same keystroke, not a second message.
            if ((DateTime.Now - _lastReturnAt).TotalMilliseconds < ReturnRepeatMilliseconds) return;
            _lastReturnAt = DateTime.Now;

            Diag.Ok("send: the keyboard's return arrived");
            SendMessage();
        }

        /// <summary>
        /// The microphone button. It starts a recording; the stop button ends it.
        /// Two buttons instead of one that changes glyph: the page has no
        /// bindable property to hang a second Path on (its DataContext is the
        /// message list), and toggling Visibility from code is what the rest of
        /// this page already does.
        /// </summary>
        private void RecordButton_Click(object sender, RoutedEventArgs e)
        {
            // `IsBusy`, not `IsRecording`: the second tap of a double tap arrives while
            // the microphone is still opening, and `StartAsync` refuses that one - which
            // used to be drawn as "could not start the recording" over a start that was
            // going to succeed.
            if (_recording.IsBusy) return;
#pragma warning disable 4014
            Guarded.RunGuardedAsync("ChatPage/StartRecording", StartRecordingAsync());
#pragma warning restore 4014
        }

        /// <summary>
        /// The page's half of the start: it asks the session, and either shows the
        /// sentence or the bar. The single-flight rule and the call-site catch
        /// live in RecordingSession.
        /// </summary>
        private async System.Threading.Tasks.Task StartRecordingAsync()
        {
            if (!await _recording.StartAsync())
            {
                // A page that is gone shows nothing: this false is the cancel that
                // leaving asked for, not the microphone's refusal.
                if (!_left) await ShowRecordErrorAsync();
                return;
            }

            if (_left)
            {
                await _recording.CancelAsync();
                return;
            }

            RecordTimerText.Text = "0:00";
            RecordingBar.Visibility = Visibility.Visible;
            RecordButton.Visibility = Visibility.Collapsed;
            SendButton.Visibility = Visibility.Collapsed;
            StopRecordButton.Visibility = Visibility.Visible;
            StartRecordTimer();
        }

        /// <summary>
        /// The sentence of a recording that did not start. It is guarded: a
        /// dialog that cannot be shown is logged, not thrown into a Task
        /// nobody observes.
        /// </summary>
        private System.Threading.Tasks.Task ShowRecordErrorAsync()
        {
            try
            {
                MessageBox.Show(Loc.Get("ChatPage_RecordError", "Could not start the recording. " +
                    "Check that this app may use the microphone."));
            }
            catch (Exception ex)
            {
                Diag.Failed("ChatPage/RecordError", ex);
            }

            return System.Threading.Tasks.Task.FromResult(0);
        }

        private void StopRecordButton_Click(object sender, RoutedEventArgs e)
        {
            if (!_recording.IsRecording) return;

            // Guarded, like every other call this page fires without awaiting: the end of a
            // recording touches the file system, and an unobserved failure there left the
            // recording bar on screen with the microphone still taken.
#pragma warning disable 4014
            Guarded.RunGuardedAsync("ChatPage/StopRecording", StopRecordingAsync());
#pragma warning restore 4014
        }

        /// <summary>
        /// Ends the recording and puts the file in the waiting slot, the same one
        /// the picker uses: the preview bar shows it, and Send streams it out
        /// through SendAttachmentAsync like every other attachment.
        /// </summary>
        private async System.Threading.Tasks.Task StopRecordingAsync()
        {
            // The guard is here and not in the two callers: this is also awaited from the
            // middle of a send, and a capture that fails to close threw out of an `async void`
            // handler - the whole app, with the bubble it had just created.
            string fileName;
            try
            {
                fileName = await _recording.StopAsync();
            }
            catch (Exception ex)
            {
                Diag.Failed("ChatPage.StopRecordingAsync", ex);
                EndRecordingState();
                return;
            }

            EndRecordingState();

            if (string.IsNullOrEmpty(fileName)) return;

            // The capture ended after the chat was left: the file is not put in the
            // waiting slot, because the next chat would show it as its attachment.
            if (_left) return;

            try
            {
                // A note becomes the Ogg/Opus WhatsApp plays, so it arrives as a voice
                // note and not as a file with a player that refuses it. When this phone
                // cannot encode, the recording goes out as the audio file it is - which
                // plays, because it is an audio message and not a `ptt`.
                VoiceNoteEncoder.Encoded encoded = await VoiceNoteEncoder.FromWavAsync(fileName);
                if (encoded != null)
                {
                    AttachmentInbox.PutExisting(encoded.FileName, encoded.FileName,
                        "audio/ogg", null, true, encoded.Seconds);
                }
                else
                {
                    StorageFile file = await ApplicationData.Current.LocalFolder.GetFileAsync(fileName);
                    await AttachmentInbox.PutAsync(file, null, true);
                }

                // The slot is taken here and not only by the Ready handler: Send
                // keeps going in the same tap that stopped the recording, and the
                // handler may not have run yet when it looks for the file.
                ShowPendingAttachment();
            }
            catch (Exception ex)
            {
                Diag.Failed("ChatPage.StopRecordingAsync/slot", ex);
            }
        }

        /// <summary>
        /// The recording is thrown away: the page is being left. No file is
        /// deposited, so nothing can be sent by mistake from another chat.
        /// </summary>
        private void CancelRecording()
        {
            bool wasRecording = _recording.IsRecording;
            if (wasRecording) EndRecordingState();

            // Always asked: a start that has not answered yet is forgotten here
            // too, and the capture it may create is cancelled if there is one.
#pragma warning disable 4014
            Guarded.RunGuardedAsync("ChatPage.CancelRecording", _recording.CancelAsync());
#pragma warning restore 4014
        }

        /// <summary>The buttons and the bar go back to their resting state.</summary>
        private void EndRecordingState()
        {
            StopRecordTimer();
            RecordingBar.Visibility = Visibility.Collapsed;
            bool hasText = !string.IsNullOrEmpty(MessageTextBox.Text);
            RecordButton.Visibility = hasText ? Visibility.Collapsed : Visibility.Visible;
            SendButton.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;
            StopRecordButton.Visibility = Visibility.Collapsed;
        }

        private void StartRecordTimer()
        {
            if (_recordTimer == null)
            {
                _recordTimer = new DispatcherTimer();
                _recordTimer.Interval = TimeSpan.FromMilliseconds(500);
                _recordTimer.Tick += RecordTimer_Tick;
            }
            _recordTimer.Start();
        }

        private void StopRecordTimer()
        {
            if (_recordTimer != null) _recordTimer.Stop();
        }

        private void RecordTimer_Tick(object sender, EventArgs e)
        {
            RecordTimerText.Text = FormatClock((DateTime.Now - _recording.StartedAt).TotalSeconds);
        }

        private void AttachButton_Click(object sender, EventArgs e)
        {
            SizeAttachmentTiles();
            AttachmentPickerOverlay.Visibility = Visibility.Visible;
        }

        /// <summary>
        /// Squares the picker tiles to the screen the way the XAP panel does:
        /// (min(w, h) - 48 * zoom - 2 * gap) / 3 with a 12 px gap. The tiles carry
        /// no fixed size in the markup because the answer depends on the scale
        /// factor of the screen the phone happens to have.
        /// </summary>
        private void SizeAttachmentTiles()
        {
            double zoom = Application.Current.Host.Content.ScaleFactor / 100.0;
            double side = (Math.Min(ActualWidth, ActualHeight) - 48 * zoom - 24) / 3;
            if (side <= 0) return;

            Button[] tiles =
            {
                AttachmentPhotoButton, AttachmentAlbumsButton, AttachmentVideoButton,
                AttachmentContactButton, AttachmentAudioButton, AttachmentLocationButton
            };

            // The mark is 54 px on the panel's own 128 px tile. A tile the formula
            // makes smaller keeps that ratio: the mark stays inside its band and
            // above the label instead of running into it.
            double mark = Math.Round(side * 54 / 128);
            for (int i = 0; i < tiles.Length; i++)
            {
                tiles[i].Width = side;
                tiles[i].Height = side;

                // The button is square but its content is not: without the stretch the
                // tile's three proportional rows collapse to the height of the mark and
                // the label is drawn over it. The XAP panel stretches the tile the same
                // way.
                tiles[i].HorizontalContentAlignment = HorizontalAlignment.Stretch;
                tiles[i].VerticalContentAlignment = VerticalAlignment.Stretch;

                Grid inner = tiles[i].Content as Grid;
                if (inner == null) continue;
                for (int j = 0; j < inner.Children.Count; j++)
                {
                    Image image = inner.Children[j] as Image;
                    if (image == null) continue;
                    image.Width = mark;
                    image.Height = mark;
                }
            }
        }

        private void AttachmentPickerDismissButton_Click(object sender, RoutedEventArgs e)
        {
            AttachmentPickerOverlay.Visibility = Visibility.Collapsed;
        }

        private void AttachmentAlbumsButton_Click(object sender, RoutedEventArgs e)
        {
            // The reference grid has six tiles and no generic file tile, so this
            // tile opens the unfiltered picker and every file type stays
            // reachable; Photo, Video and Audio remain as quick filters.
            AttachmentPickerOverlay.Visibility = Visibility.Collapsed;
            RememberChatForPicker();
            try
            {
                ImagePickerService.RequestFile();
            }
            catch (Exception ex)
            {
                Diag.Failed("ChatPage/pick files", ex);
                AttachmentPickerOverlay.Visibility = Visibility.Visible;
            }
        }

        private void AttachmentPhotoButton_Click(object sender, RoutedEventArgs e)
        {
            RequestFilteredFiles(new[] { ".jpg", ".jpeg", ".png", ".gif", ".bmp" });
        }

        /// <summary>
        /// A FileOpenPicker continuation can bring the app back cold: the chat that
        /// opened the picker is remembered so the return lands here and not on the
        /// chat list.
        /// </summary>
        private void RememberChatForPicker()
        {
            if (_contact == null) return;
            SessionService.SetPickerReturn(_contact.Id, _contact.Name);
        }

        private void AttachmentVideoButton_Click(object sender, RoutedEventArgs e)
        {
            RequestFilteredFiles(new[] { ".mp4", ".mov", ".3gp", ".avi", ".mkv", ".webm" });
        }

        private void AttachmentAudioButton_Click(object sender, RoutedEventArgs e)
        {
            RequestFilteredFiles(new[] { ".m4a", ".mp3", ".aac", ".wav", ".amr", ".ogg", ".opus" });
        }

        private void AttachmentContactButton_Click(object sender, RoutedEventArgs e)
        {
            Diag.Ok("attachment: contact sharing is not available on this client");
            AttachmentPickerOverlay.Visibility = Visibility.Collapsed;
        }

        private void AttachmentLocationButton_Click(object sender, RoutedEventArgs e)
        {
            // The protocol has no location message yet, so the tile reports the
            // state instead of pretending to send one.
            Diag.Ok("attachment: location sharing is not available on this client");
            AttachmentPickerOverlay.Visibility = Visibility.Collapsed;
        }

        private void RequestFilteredFiles(IList<string> extensions)
        {
            AttachmentPickerOverlay.Visibility = Visibility.Collapsed;
            RememberChatForPicker();
            try
            {
                FileOpenPicker picker = new FileOpenPicker();
                picker.ViewMode = PickerViewMode.Thumbnail;
                picker.SuggestedStartLocation = PickerLocationId.PicturesLibrary;
                for (int i = 0; i < extensions.Count; i++)
                    picker.FileTypeFilter.Add(extensions[i]);

#pragma warning disable 618
                picker.PickMultipleFilesAndContinue();
#pragma warning restore 618
            }
            catch (Exception ex)
            {
                Diag.Failed("ChatPage/pick filtered files", ex);
                AttachmentPickerOverlay.Visibility = Visibility.Visible;
            }
        }

        /// <summary>
        /// An attachment arrived while this chat was open: it is the normal case,
        /// because the picker opens from here and the app comes back here.
        /// </summary>
        private void OnAttachmentReady()
        {
            ShowPendingAttachment();
        }

        /// <summary>
        /// Shows the waiting attachments: the held one (the composer's selection) is the
        /// first tile and the rest of the queue follows it. Called both when navigating
        /// here and on arrival: after the picker the page is still the one in front and
        /// OnNavigatedTo is not called again.
        /// </summary>
        private void ShowPendingAttachment()
        {
            // The head of the queue becomes the held one only when nothing is held yet: a
            // second pick while one is shown stacks the rest behind it rather than swapping
            // the bar under the person.
            if (string.IsNullOrEmpty(_selectedLocalFileName) && AttachmentInbox.HasAttachment)
            {
                AttachmentInbox.PendingAttachment picked = AttachmentInbox.TakeNext();
                if (picked != null)
                {
                    SelectAttachment(picked);
                    if (!string.IsNullOrEmpty(picked.Note) && string.IsNullOrEmpty(MessageTextBox.Text))
                    {
                        MessageTextBox.Text = picked.Note;
                    }
                }
            }

            RefreshAttachmentStrip();
        }

        /// <summary>
        /// Redraws the strip from the held attachment and the queue behind it, and says how
        /// many are waiting. Several picked files are several tiles: "3 photos and a video"
        /// has to be legible before any of it is sent.
        /// </summary>
        private void RefreshAttachmentStrip()
        {
            var items = new List<AttachmentInbox.PendingAttachment>();
            if (!string.IsNullOrEmpty(_selectedLocalFileName))
            {
                items.Add(new AttachmentInbox.PendingAttachment
                {
                    LocalFileName = _selectedLocalFileName,
                    FileName = _selectedMediaFileName,
                    MimeType = _selectedMediaMimeType,
                    IsVoiceNote = _selectedIsVoiceNote,
                    Seconds = _selectedSeconds
                });
            }
            items.AddRange(AttachmentInbox.Snapshot());

            PendingItems.Children.Clear();
            if (items.Count == 0)
            {
                ImagePreviewBar.Visibility = Visibility.Collapsed;
                return;
            }

            for (int i = 0; i < items.Count; i++) PendingItems.Children.Add(BuildAttachmentTile(items[i]));

            PreviewLabel.Text = items.Count > 1
                ? string.Format(Loc.Get("ChatPage_AttachmentsSelected", "{0} selected"), items.Count)
                : Loc.Get("ChatPage_AttachmentOne", "1 selected");
            ImagePreviewBar.Visibility = Visibility.Visible;
        }

        /// <summary>How wide a tile thumbnail is decoded: the tile is 48 px, so 96 covers it at 2x.</summary>
        private const int TileDecodePixels = 96;

        /// <summary>
        /// One tile: a thumbnail for a photo, a type badge for anything else, and a remove
        /// that takes just this one out of the batch.
        /// </summary>
        private System.Windows.UIElement BuildAttachmentTile(AttachmentInbox.PendingAttachment item)
        {
            string kind = AttachmentInbox.KindName(item.MimeType, item.FileName);
            bool image = kind == "image";

            var tile = new Grid { Width = 56, Height = 56, Margin = new Thickness(0, 0, 6, 0) };

            var box = new Border
            {
                Width = 48,
                Height = 48,
                Background = new SolidColorBrush(Color.FromArgb(0xFF, 0x37, 0x47, 0x4F))
            };

            if (image)
            {
                var picture = new Image { Stretch = Stretch.UniformToFill };
                box.Child = picture;
#pragma warning disable 4014
                LoadTileThumbnail(picture, item.LocalFileName);
#pragma warning restore 4014
            }
            else
            {
                // A video, a voice note and a document are not decoded here: the badge says
                // what is going out. The photo is the one kind with a face.
                box.Child = new TextBlock
                {
                    Text = BadgeFor(item.FileName, item.MimeType),
                    Foreground = new SolidColorBrush(Colors.White),
                    FontSize = 9,
                    FontWeight = FontWeights.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.WordEllipsis
                };
            }
            tile.Children.Add(box);

            var remove = new Button
            {
                Width = 18,
                Height = 18,
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                Padding = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Tag = item.LocalFileName
            };
            AutomationProperties.SetName(remove, Loc.Get("ChatPage_RemoveAttachment", "Remove attachment"));
            remove.Click += RemoveAttachmentButton_Click;
            remove.Content = new TextBlock
            {
                Text = "\u00D7",
                Foreground = new SolidColorBrush(Colors.White),
                FontSize = 14,
                FontWeight = FontWeights.Bold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            tile.Children.Add(remove);

            return tile;
        }

        /// <summary>The badge a non-photo tile shows: the file's extension, or its kind word.</summary>
        private static string BadgeFor(string fileName, string mimeType)
        {
            string name = fileName ?? "";
            int dot = name.LastIndexOf('.');
            if (dot >= 0 && dot < name.Length - 1) return name.Substring(dot + 1).ToUpperInvariant();

            string kind = AttachmentInbox.KindName(mimeType, fileName);
            return kind == "video" ? "VID" : (kind == "audio" ? "AUD" : (kind == "document" ? "DOC" : "FILE"));
        }

        /// <summary>A tile's thumbnail: the photo the sender is about to send.</summary>
        private async System.Threading.Tasks.Task LoadTileThumbnail(Image picture, string localFileName)
        {
            try
            {
                picture.Source = await ImageHelper.FromFileAsync(localFileName, TileDecodePixels);
            }
            catch (Exception ex)
            {
                Diag.Failed("ChatPage.LoadTileThumbnail", ex);
            }
        }

        /// <summary>Removes one attachment: the held one, or any one waiting behind it.</summary>
        private void RemoveAttachmentButton_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            string name = button == null ? null : button.Tag as string;
            if (string.IsNullOrEmpty(name)) return;

            if (name == _selectedLocalFileName)
            {
                // The held one goes; the next waiting file takes its place as the head.
                ClearSelectedImage();
                if (string.IsNullOrEmpty(_selectedLocalFileName) && AttachmentInbox.HasAttachment)
                {
                    AttachmentInbox.PendingAttachment next = AttachmentInbox.TakeNext();
                    if (next != null) SelectAttachment(next);
                }
            }
            else
            {
                AttachmentInbox.Remove(name);
            }

            RefreshAttachmentStrip();
        }

        /// <summary>
        /// Clears the whole batch: what the composer shows and everything still waiting.
        /// </summary>
        private void ClearImageButton_Click(object sender, RoutedEventArgs e)
        {
            // Cancelling the bar cancels the rest of the pick too: files nobody showed
            // would go out with the next attachment, or in another chat.
            AttachmentInbox.Clear();
            ClearSelectedImage();
        }

        private void ClearSelectedImage()
        {
            _selectedLocalFileName = null;
            _selectedMediaFileName = null;
            _selectedMediaMimeType = null;
            _selectedIsVoiceNote = false;
            _selectedSeconds = 0;
            PendingItems.Children.Clear();
            PreviewLabel.Text = "";
            ImagePreviewBar.Visibility = Visibility.Collapsed;
        }
    }

    public sealed class LocalizedMessageTextConverter : System.Windows.Data.IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            string key = parameter as string;
            return string.IsNullOrEmpty(key) ? "" : Loc.Get(key, "Try again");
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            return null;
        }
    }
}
