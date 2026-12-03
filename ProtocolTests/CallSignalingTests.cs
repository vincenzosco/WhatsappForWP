using System;
using System.Collections.Generic;
using System.Globalization;
using WhatsappApp.Protocol;
using WhatsappApp.Protocol.Client;
using WhatsappApp.Protocol.WABinary;

namespace ProtocolTests
{
    /// <summary>
    /// The call node, both ways: built the way the app builds it and read the way the read
    /// loop reads it.
    ///
    /// What is pinned here is the contract the feature stands on: one node with one verb
    /// child, the id in every node of the same call, and a `Read` that answers null instead
    /// of throwing on anything that is not a call. The media is deliberately absent - see
    /// `docs/superpowers/specs/2026-11-02-voice-and-video-calls-design.md` - so nothing here
    /// asserts a negotiation that does not exist yet.
    /// </summary>
    public static class CallSignalingTests
    {
        private const string Peer = "15551230000@s.whatsapp.net";
        private const string CallId = "CALLAAAA0001";

        [Test]
        public static void AnOfferIsACallNodeWithOneOfferChild()
        {
            BinaryNode offer = CallSignaling.Offer(CallId, Peer, false);

            Assert.AreEqual("call", offer.Tag);
            Assert.AreEqual(Peer, offer.Attrs["to"]);
            Assert.AreEqual(CallId, offer.Attrs["id"]);

            IList<BinaryNode> children = offer.Children();
            Assert.IsTrue(children != null && children.Count == 1, "one child, the verb");
            Assert.AreEqual("offer", children[0].Tag);
        }

        [Test]
        public static void AnEmptyWireProfileLeavesTheOfferAsItWas()
        {
            BinaryNode without = CallSignaling.Offer(CallId, Peer, "me@lid", null,
                OneAudio(), NoVideo(), new List<CallKeyPayload>(), NoCandidate());
            BinaryNode empty = CallSignaling.Offer(CallId, Peer, "me@lid", null,
                OneAudio(), NoVideo(), new List<CallKeyPayload>(), NoCandidate(), new CallWireProfile());

            Assert.AreEqual(CallSignaling.Dump(without), CallSignaling.Dump(empty));
        }

        [Test]
        public static void AWireProfileWritesOnlyWhatTheProtocolCanSay()
        {
            var profile = new CallWireProfile();
            profile.Joinable = true;

            BinaryNode offer = CallSignaling.Offer(CallId, Peer, "me@lid", null,
                OneAudio(), NoVideo(), new List<CallKeyPayload>(), NoCandidate(), profile);
            BinaryNode verb = offer.Children()[0];

            Assert.AreEqual("offer", verb.Tag);
            Assert.AreEqual("true", verb.Attrs["joinable"]);

            // `caller_pn` and `caller_country_code` are not written: they are in no source of
            // the protocol, so the far end cannot know what they mean.
            Assert.IsTrue(verb.Attrs["caller_pn"] == null, "the invented attribute is gone");
            Assert.IsTrue(verb.Attrs["caller_country_code"] == null, "and so is its country");
        }

        [Test]
        public static void AWireProfileReadsTheFieldsOfACapturedOffer()
        {
            var metadata = new BinaryNode("metadata");
            metadata.Content = new byte[] { 1, 2, 3 };

            var verb = new BinaryNode("offer");
            verb.Attrs.Add("call-creator", "231790946025638@lid");
            verb.Attrs.Add("call-id", CallId);
            verb.Attrs.Add("joinable", "false");
            verb.Content = new List<BinaryNode> { metadata };

            var call = new BinaryNode("call");
            call.Attrs.Add("from", "231790946025638@lid");
            call.Content = new List<BinaryNode> { verb };

            CallWireProfile profile = CallWireProfile.FromCallNode(call);

            Assert.IsTrue(profile != null, "the fields of a captured offer are read back");
            Assert.AreEqual("false", profile.Joinable.Value ? "true" : "false");
            Assert.IsTrue(profile.Metadata != null, "metadata comes back whole");
        }

        /// <summary>
        /// The children a captured offer carries come back in the parser's own order: the name
        /// table of `stanzas::offer` registers `audio`, then `voip_settings`, `relay`,
        /// `group_info`, `av_upgrade`, `link_info` - and that is the order they are written in.
        /// </summary>
        [Test]
        public static void TheProfileChildrenKeepTheParserOrder()
        {
            var profile = new CallWireProfile
            {
                VoipSettings = new BinaryNode("voip_settings"),
                Relay = new BinaryNode("relay"),
                GroupInfo = new BinaryNode("group_info"),
                AvUpgrade = new BinaryNode("av_upgrade"),
                LinkInfo = new BinaryNode("link_info")
            };

            BinaryNode offer = CallSignaling.Offer(CallId, Peer, "me@lid", null,
                OneAudio(), NoVideo(), new List<CallKeyPayload>(), NoCandidate(), profile)
                .Children()[0];

            IList<BinaryNode> children = offer.Children();

            var tags = new List<string>();
            for (int i = 0; i < children.Count; i++) tags.Add(children[i].Tag);
            string order = string.Join(",", tags.ToArray());

            Assert.AreEqual("audio", children[0].Tag, "the media first, as it was");
            Assert.IsTrue(order.EndsWith("voip_settings,relay,group_info,av_upgrade,link_info"),
                "then the five names of the table, in the table's order: " + order);
        }

        /// <summary>
        /// The offer's own fields, as this account can state them without a capture: just
        /// `joinable=false`, because a call one person places to one person cannot be joined.
        /// The caller is not invented - `call-creator` is the caller, and the APK has no second
        /// spelling of it.
        /// </summary>
        [Test]
        public static void TheAccountFillsTheOffersOwnFields()
        {
            CallWireProfile profile = CallWireProfile.ForAccount();

            Assert.IsTrue(profile.Joinable.HasValue && !profile.Joinable.Value,
                "a one-to-one call cannot be joined");

            string line = profile.ToStore();
            Assert.AreEqual("joinable=false", line, "the line the setting keeps");

            CallWireProfile back = CallWireProfile.FromStore(line);
            Assert.AreEqual(profile.Joinable, back.Joinable, "and it reads back the same");
        }

        /// <summary>The account never invents a caller: `call-creator` is the caller, and there
        /// is no second spelling of it in the protocol to make up.</summary>
        [Test]
        public static void AnAccountWithNoNumberGetsNoFields()
        {
            CallWireProfile profile = CallWireProfile.ForAccount();
            Assert.IsTrue(profile.ToStore() == "joinable=false",
                "nothing but the flag this client can honestly state");
            Assert.IsTrue(CallWireProfile.FromStore(null) == null, "and an empty setting says nothing");
        }

        [Test]
        public static void VoipSettingsAndMetadataAreWrittenFromTheirFields()
        {
            var profile = new CallWireProfile();
            profile.VoipSettingsType = "1";
            profile.UncompressedVoipSettings = true;
            profile.MetadataVersion = "2";
            profile.PeerAbtestBucket = "7";

            BinaryNode offer = CallSignaling.Offer(CallId, Peer, "me@lid", null,
                OneAudio(), NoVideo(), new List<CallKeyPayload>(), NoCandidate(), profile);
            BinaryNode verb = offer.Children()[0];

            BinaryNode settings = verb.Child("voip_settings");
            BinaryNode metadata = verb.Child("metadata");

            Assert.IsTrue(settings != null, "a voip_settings node is written when its type is known");
            Assert.AreEqual("1", settings.Attrs["type"]);
            Assert.AreEqual("true", settings.Attrs["uncompressed"]);
            Assert.IsTrue(metadata != null, "and metadata from its fields");
            Assert.AreEqual("2", metadata.Attrs["ver"]);
            Assert.AreEqual("7", metadata.Attrs["peer_abtest_bucket"]);
        }

        private static IList<CallAudio> OneAudio()
        {
            var audio = new List<CallAudio>();
            audio.Add(new CallAudio { Codec = "opus", Rate = CallSignaling.DefaultAudioRate });
            return audio;
        }

        private static IList<CallVideoDescription> NoVideo()
        {
            return new List<CallVideoDescription>();
        }

        private static IList<CallCandidate> NoCandidate()
        {
            return new List<CallCandidate>();
        }

        [Test]
        public static void AnOfferNamesItsMediaAsChildren()
        {
            BinaryNode voice = CallSignaling.Offer(CallId, Peer, false);
            BinaryNode video = CallSignaling.Offer(CallId, Peer, true);

            Assert.IsTrue(voice.Children()[0].Child("audio") != null, "a call always has audio");
            Assert.IsTrue(voice.Children()[0].Child("video") == null, "and video only when it is a video call");
            Assert.IsTrue(video.Children()[0].Child("video") != null, "a video offer says so");
        }

        [Test]
        public static void TheFourAnswersAreTheSameNodeWithAnotherVerb()
        {
            BinaryNode preAccept = CallSignaling.PreAccept(CallId, Peer);
            BinaryNode accept = CallSignaling.Accept(CallId, Peer);
            BinaryNode reject = CallSignaling.Reject(CallId, Peer, "busy");
            BinaryNode terminate = CallSignaling.Terminate(CallId, Peer, "timeout");

            Assert.AreEqual("preaccept", preAccept.Children()[0].Tag);
            Assert.AreEqual("accept", accept.Children()[0].Tag);
            Assert.AreEqual("reject", reject.Children()[0].Tag);
            Assert.AreEqual("terminate", terminate.Children()[0].Tag);

            Assert.AreEqual("busy", reject.Children()[0].Attrs["reason"], "a refusal says why");
            Assert.AreEqual("timeout", terminate.Children()[0].Attrs["reason"], "and so does an end");
        }

        [Test]
        public static void ARejectionWithNoReasonCarriesNoAttribute()
        {
            BinaryNode reject = CallSignaling.Reject(CallId, Peer, null);

            Assert.IsTrue(reject.Children()[0].Attrs["reason"] == null,
                "an empty reason is absent, not an empty attribute");
        }

        [Test]
        public static void TheCallCreatorIsRetainedFromTheVerb()
        {
            const string Creator = "151790946025638@lid";
            var verb = new BinaryNode("accept");
            verb.Attrs.Add("call-id", CallId);
            verb.Attrs.Add("call-creator", Creator);
            var call = new BinaryNode("call");
            call.Attrs.Add("from", Peer);
            call.Attrs.Add("id", CallId);
            call.Content = new List<BinaryNode> { verb };

            Assert.AreEqual(Creator, CallSignaling.Read(call).CallCreator);
        }

        [Test]
        public static void EveryActiveCallVerbCanCarryItsCreator()
        {
            const string Creator = "151790946025638@lid";
            var nodes = new List<BinaryNode>
            {
                CallSignaling.PreAccept(CallId, Peer, Creator),
                CallSignaling.Accept(CallId, Peer, Creator),
                CallSignaling.Reject(CallId, Peer, Creator, "busy"),
                CallSignaling.Terminate(CallId, Peer, Creator, "accepted"),
                CallSignaling.Video(CallId, Peer, Creator, 1, 0),
                CallSignaling.Notify(CallId, Peer, Creator, 2),
                CallSignaling.Interruption(CallId, Peer, Creator, true),
                CallSignaling.Mute(CallId, Peer, Creator, true),
                CallSignaling.Transport(CallId, Peer, Creator, NoCandidate())
            };

            for (int i = 0; i < nodes.Count; i++)
            {
                Assert.AreEqual(Creator, nodes[i].Children()[0].Attrs["call-creator"],
                    nodes[i].Children()[0].Tag + " carries the creator this call was opened with");
            }
        }

        [Test]
        public static void ReadingAnOfferGivesTheCallItIsAbout()
        {
            CallSignal signal = CallSignaling.Read(CallSignaling.Offer(CallId, Peer, true));

            Assert.AreEqual(CallKind.Offer, signal.Kind);
            Assert.AreEqual(CallId, signal.CallId);
            Assert.AreEqual(Peer, signal.To);
            Assert.IsTrue(signal.IsVideo, "the video child is what makes it a video call");
            Assert.IsTrue(signal.Rings, "an offer is the one verb that rings");
        }

        [Test]
        public static void ReadingAVideoOfferByItsAttributeWorksToo()
        {
            // A sender that describes the media with an attribute instead of a child: the
            // parser reads both, because the exact shape of an offer is the part of this
            // protocol this client knows least about.
            var offer = new BinaryNode("offer");
            offer.Attrs.Add("media", "video");

            var node = new BinaryNode("call");
            node.Attrs.Add("id", CallId);
            node.Attrs.Add("to", Peer);
            node.Content = new List<BinaryNode> { offer };

            CallSignal signal = CallSignaling.Read(node);

            Assert.AreEqual(CallKind.Offer, signal.Kind);
            Assert.IsTrue(signal.IsVideo);
        }

        [Test]
        public static void TheEndOfACallNamesItsReason()
        {
            CallSignal signal = CallSignaling.Read(CallSignaling.Terminate(CallId, Peer, "timeout"));

            Assert.AreEqual(CallKind.Terminate, signal.Kind);
            Assert.AreEqual("timeout", signal.Reason);
            Assert.IsFalse(signal.Rings, "the end of a call does not ring");
        }

        [Test]
        public static void AVerticalThisClientHasNoAnswerForIsUnknownAndNotACall()
        {
            var node = new BinaryNode("call");
            node.Attrs.Add("id", CallId);
            node.Content = new List<BinaryNode> { new BinaryNode("transport") };

            Assert.AreEqual(CallKind.Transport, CallSignaling.Read(node).Kind,
                "a vertical that is named in the reference is named here");

            node.Children()[0].Tag = "rekey";
            Assert.AreEqual(CallKind.Unknown, CallSignaling.Read(node).Kind,
                "one that is not is Unknown, so the log can name it");
        }

        [Test]
        public static void ANonCallNodeIsNullAndNotAnException()
        {
            Assert.IsTrue(CallSignaling.Read(null) == null, "no node, no call");
            Assert.IsTrue(CallSignaling.Read(new BinaryNode("message")) == null,
                "a message is not a call, whatever its children say");
        }

        [Test]
        public static void ACallNodeWithNoVerbIsStillReadAsItsId()
        {
            var node = new BinaryNode("call");
            node.Attrs.Add("id", CallId);
            node.Attrs.Add("from", Peer);

            CallSignal signal = CallSignaling.Read(node);

            Assert.AreEqual(CallKind.Unknown, signal.Kind);
            Assert.AreEqual(CallId, signal.CallId, "the id is what an answer would need");
            Assert.AreEqual(Peer, signal.From);
        }

        [Test]
        public static void ACallIdInThePayloadIsRead()
        {
            // The shape the official client's own log describes: "no call-id in the payload
            // of incoming <call> node". An offer whose id is on the verb, not on the node.
            var offer = new BinaryNode("offer");
            offer.Attrs.Add("call-id", CallId);
            offer.Content = new List<BinaryNode> { new BinaryNode("audio") };

            var node = new BinaryNode("call");
            node.Attrs.Add("from", Peer);
            node.Content = new List<BinaryNode> { offer };

            CallSignal signal = CallSignaling.Read(node);

            Assert.AreEqual(CallId, signal.CallId, "the id is what an answer would need");
            Assert.AreEqual(CallKind.Offer, signal.Kind);
            Assert.AreEqual(Peer, signal.From);
            Assert.IsTrue(signal.Rings, "and an offer with its id is a call that rings");
        }

        [Test]
        public static void ACallIdOnTheNodeAsCallIdIsReadToo()
        {
            var node = new BinaryNode("call");
            node.Attrs.Add("call-id", CallId);
            node.Attrs.Add("to", Peer);
            node.Content = new List<BinaryNode> { new BinaryNode("terminate") };

            CallSignal signal = CallSignaling.Read(node);

            Assert.AreEqual(CallId, signal.CallId);
            Assert.AreEqual(CallKind.Terminate, signal.Kind);
        }

        [Test]
        public static void AnEmptyIdFallsThroughToTheSpellingThatHasOne()
        {
            var offer = new BinaryNode("offer");
            offer.Attrs.Add("call-id", CallId);

            var node = new BinaryNode("call");
            node.Attrs.Add("id", "");
            node.Content = new List<BinaryNode> { offer };

            Assert.AreEqual(CallId, CallSignaling.Read(node).CallId, "an empty attribute is not an id");
        }

        [Test]
        public static void TheNodesOwnIdWinsOverThePayload()
        {
            var offer = new BinaryNode("offer");
            offer.Attrs.Add("call-id", "SOMEONEELSES");

            var node = new BinaryNode("call");
            node.Attrs.Add("id", CallId);
            node.Content = new List<BinaryNode> { offer };

            Assert.AreEqual(CallId, CallSignaling.Read(node).CallId,
                "two ids in one node is a node to read by the outer one");
        }

        [Test]
        public static void BuildingACallWithNoIdOrNoPeerIsRefused()
        {
            Assert.Throws<ProtocolException>(delegate { CallSignaling.Offer(null, Peer, false); });
            Assert.Throws<ProtocolException>(delegate { CallSignaling.Offer(CallId, null, false); });
            Assert.Throws<ProtocolException>(delegate { CallSignaling.Accept(CallId, null); });
            Assert.Throws<ProtocolException>(delegate { CallSignaling.Terminate(null, Peer, "timeout"); });
        }

        [Test]
        public static void TheRejectTheClientAlreadySendsIsThisOne()
        {
            // `Calls.Reject` is the node that was shipped before the rest of the family
            // existed, and the two must not drift: it is built by this file now.
            BinaryNode old = Calls.Reject(CallId, Peer);
            BinaryNode now = CallSignaling.Reject(CallId, Peer, null);

            Assert.AreEqual("call", old.Tag);
            Assert.AreEqual(CallId, old.Attrs["id"]);
            Assert.AreEqual(Peer, old.Attrs["to"]);
            Assert.AreEqual(now.Children()[0].Tag, old.Children()[0].Tag, "the same verb");
            Assert.AreEqual(1, old.Children().Count, "and nothing else in it");
        }

        /// <summary>
        /// The offer the official client sends, byte for byte in shape: media, then the
        /// encrypted key, then the candidates. This is the node a call needs to be answerable -
        /// without `enc` the other phone cannot decrypt the media, and without `te` it cannot
        /// reach this one.
        /// </summary>
        [Test]
        public static void AnOfferCarriesItsKeyItsCandidatesAndItsMedia()
        {
            var audio = new List<CallAudio> { new CallAudio { Codec = "opus", Rate = 16000 } };
            var video = new List<CallVideoDescription>
            {
                new CallVideoDescription
                {
                    Codec = "h.264", ScreenWidth = 480, ScreenHeight = 800, Orientation = 0
                }
            };
            var key = new CallKeyPayload { Type = "msg", Version = 2, Ciphertext = new byte[] { 1, 2, 3 } };
            var candidates = new List<CallCandidate>
            {
                new CallCandidate { Priority = 0, Data = new byte[] { 9, 8 } }
            };

            BinaryNode offer = CallSignaling.Offer(CallId, Peer, audio, video, key, candidates).Children()[0];

            Assert.AreEqual(CallId, offer.Attrs["call-id"], "the verb says which call it is about");
            Assert.AreEqual("opus", offer.Child("audio").Attrs["enc"]);
            Assert.AreEqual("16000", offer.Child("audio").Attrs["rate"]);
            Assert.AreEqual("h.264", offer.Child("video").Attrs["enc"]);
            Assert.AreEqual("480", offer.Child("video").Attrs["screen_width"]);

            BinaryNode enc = offer.Child("enc");
            Assert.AreEqual("msg", enc.Attrs["type"], "the ciphertext type is the Signal one");
            Assert.AreEqual("2", enc.Attrs["v"], "the call-key version the server expects");
            Assert.IsTrue(enc.Bytes() != null && enc.Bytes().Length == 3, "the ciphertext is the content");

            BinaryNode te = offer.Child("destination").Child("te");
            Assert.AreEqual("0", te.Attrs["priority"], "a candidate has its priority");
            Assert.IsTrue(te.Bytes() != null && te.Bytes().Length == 2, "and its bytes");
        }

        /// <summary>
        /// The `enc` attributes the APK writes (`F3f.A09`): `session_type` for post-quantum
        /// sessions, `mediatype` for the media the key opens, and `duration` for how long it
        /// runs. A key that carries none of them is the classic offer; a key that carries them
        /// is the one the current client sends.
        /// </summary>
        [Test]
        public static void AnEncNodeCarriesTheSessionTypeAndMediaTypeTheApkWrites()
        {
            var audio = new List<CallAudio> { new CallAudio { Codec = "opus", Rate = 16000 } };
            var key = new CallKeyPayload
            {
                Type = "msg",
                Version = 2,
                Ciphertext = new byte[] { 1, 2, 3 },
                SessionType = "pq",
                MediaType = "audio",
                Duration = 30
            };

            BinaryNode offer = CallSignaling.Offer(CallId, Peer, audio, null,
                new List<CallKeyPayload> { key }, null).Children()[0];

            BinaryNode enc = offer.Child("enc");
            Assert.AreEqual("pq", enc.Attrs["session_type"],
                "the APK writes session_type=pq for post-quantum sessions");
            Assert.AreEqual("audio", enc.Attrs["mediatype"],
                "the media the key opens");
            Assert.AreEqual("30", enc.Attrs["duration"],
                "how long the media runs");
        }

        /// <summary>
        /// The `enc` types the APK maps (`F3f.A06`): `otsk`, `msg`, `pkmsg`, `skmsg`,
        /// `frskmsg`, `msmsg`. The client names each one rather than guessing at the wire.
        /// </summary>
        [Test]
        public static void TheEncTypesMatchTheApkMapping()
        {
            Assert.AreEqual("otsk", CallKeyExchange.OneTimeSymmetricKeyType);
            Assert.AreEqual("msg", CallKeyExchange.EstablishedType);
            Assert.AreEqual("pkmsg", CallKeyExchange.PreKeyType);
            Assert.AreEqual("skmsg", CallKeyExchange.SenderKeyType);
            Assert.AreEqual("frskmsg", CallKeyExchange.FastRetrySenderKeyType);
            Assert.AreEqual("msmsg", CallKeyExchange.MessageSecretType);
        }

        /// <summary>
        /// The offer the server routes: `call-creator` on the verb, and the children in the
        /// order the reconstructions pin - narrow audio, wide audio, net, capability,
        /// destination with its candidates, the keys, then `encopt`. A mis-ordered offer is
        /// refused outright (error 439), and a missing `call-creator` is not a call the server
        /// can attribute: both were true of the offer that made no phone ring.
        /// </summary>
        [Test]
        public static void AnOfferNamesItsCreatorAndTheChildrenInTheOrderTheServerReads()
        {
            const string Caller = "39389@s.whatsapp.net";

            var audio = new List<CallAudio>
            {
                new CallAudio { Codec = "opus", Rate = 8000 },
                new CallAudio { Codec = "opus", Rate = 16000 }
            };
            var keys = new List<CallKeyPayload>
            {
                new CallKeyPayload { Type = "msg", Version = 2, Ciphertext = new byte[] { 1 } }
            };
            var candidates = new List<CallCandidate>
            {
                new CallCandidate { Priority = 0, Data = new byte[] { 9 } }
            };

            BinaryNode offer = CallSignaling.Offer(CallId, Peer, Caller, audio, null, keys, candidates)
                .Children()[0];

            Assert.AreEqual(Caller, offer.Attrs["call-creator"], "the call says who created it");

            IList<BinaryNode> children = offer.Children();
            Assert.AreEqual(7, children.Count, "two audio, net, capability, destination, enc, encopt");

            Assert.AreEqual("audio", children[0].Tag);
            Assert.AreEqual("8000", children[0].Attrs["rate"], "the narrow stream comes first");
            Assert.AreEqual("16000", children[1].Attrs["rate"], "then the wide one");
            Assert.AreEqual("net", children[2].Tag);
            Assert.AreEqual("3", children[2].Attrs["medium"], "the medium the offer names");
            Assert.AreEqual("capability", children[3].Tag);
            Assert.AreEqual("1", children[3].Attrs["ver"]);
            Assert.AreEqual(7, children[3].Bytes().Length, "the blob both reconstructions agree on");
            Assert.AreEqual("destination", children[4].Tag, "the candidates live inside it");
            Assert.IsTrue(children[4].Child("te") != null, "and one is an endpoint");
            Assert.AreEqual("enc", children[5].Tag, "the key comes after the way back");
            Assert.AreEqual("encopt", children[6].Tag, "and the key schedule is last");
            Assert.AreEqual("2", children[6].Attrs["keygen"], "the v2 schedule");
        }

        /// <summary>
        /// An offer that opens a session says who it is, and says it after the keys.
        ///
        /// The rule is the message path's, and the offer was the one place it was missing: a
        /// recipient that has to verify a pre-key session is entitled to ignore the key when
        /// nothing proves the device that sent it - two offers, five
        /// pre-key keys each, and not one ack from the server.
        /// </summary>
        [Test]
        public static void AnOfferThatOpensASessionCarriesTheDeviceIdentityLast()
        {
            var keys = new List<CallKeyPayload>
            {
                new CallKeyPayload { Type = "pkmsg", Version = 2, Ciphertext = new byte[] { 1 } }
            };
            var identity = new byte[] { 7, 7, 9 };
            var audio = new List<CallAudio>
            {
                new CallAudio { Codec = "opus", Rate = 8000 },
                new CallAudio { Codec = "opus", Rate = 16000 }
            };
            var candidates = new List<CallCandidate>
            {
                new CallCandidate { Priority = 0, Data = new byte[] { 9 } }
            };

            BinaryNode offer = CallSignaling.Offer(CallId, Peer, "39389@s.whatsapp.net", identity,
                audio, null, keys, candidates).Children()[0];

            IList<BinaryNode> children = offer.Children();
            BinaryNode last = children[children.Count - 1];

            Assert.AreEqual(8, children.Count, "the seven of the offer and the identity");
            Assert.AreEqual("device-identity", last.Tag, "the identity a pre-key offer needs comes last");
            Assert.AreEqual(3, last.Bytes().Length, "and it is this account's signed identity");
            Assert.AreEqual((byte)7, last.Bytes()[0], "the first byte of it");
            Assert.AreEqual("encopt", children[6].Tag, "the key schedule stays before it");
        }

        /// <summary>
        /// An offer whose every key rides an established session carries no identity: there is
        /// nothing to verify, and a node the reference does not write is a node the server has
        /// no reason to have to read.
        /// </summary>
        [Test]
        public static void AnOfferWithSessionKeysOnlyCarriesNoIdentity()
        {
            var keys = new List<CallKeyPayload>
            {
                new CallKeyPayload { Type = "msg", Version = 2, Ciphertext = new byte[] { 1 } }
            };

            BinaryNode offer = CallSignaling.Offer(CallId, Peer, "39389@s.whatsapp.net",
                new byte[] { 7, 7, 9 }, new List<CallAudio>(), null, keys,
                new List<CallCandidate>()).Children()[0];

            IList<BinaryNode> children = offer.Children();
            Assert.AreEqual("encopt", children[children.Count - 1].Tag, "no identity to prove");
        }

        /// <summary>
        /// The call node names the callee and the stanza id, and the caller travels inside the
        /// verb. That is what both decompiled senders write: `WriteVoipNode` adds `to` and a
        /// generated `id` and nothing else, and the Android sender hands its writer the jid
        /// and the stanza id. The five a captured node carries beside them - `from`, `version`,
        /// `platform`, `offline`, `t` - are the server's delivery stamps: the run of this app
        /// that wrote all five got no ack and no answer of any kind.
        /// </summary>
        [Test]
        public static void TheCallNodeNamesTheCallerAndTheCallee()
        {
            BinaryNode call = CallSignaling.Offer(CallId, Peer, "39389@s.whatsapp.net:4",
                new List<CallAudio>(), null, new List<CallKeyPayload>(), null);

            Assert.AreEqual(Peer, call.Attrs["to"], "the node says where it goes");
            Assert.AreEqual(CallId, call.Attrs["id"], "and carries the id a receipt answers");

            BinaryNode offer = call.Children()[0];
            Assert.AreEqual("39389@s.whatsapp.net:4", offer.Attrs["call-creator"],
                "the caller is named inside the verb, where the other phone reads it");

            Assert.IsTrue(!call.Attrs.Contains("from"),
                "the sender does not write the server's stamps");
            Assert.IsTrue(!call.Attrs.Contains("version"), "nor what it is");
            Assert.IsTrue(!call.Attrs.Contains("platform"), "nor what it runs on");
            Assert.IsTrue(!call.Attrs.Contains("offline"), "nor whether the copy was offline");
        }

        /// <summary>
        /// The line the log prints about an offer: tags and attribute names, never a key.
        /// </summary>
        /// <summary>
        /// An offer the server kept while the app was closed says how old it is, and a call that
        /// waited minutes is not a call to answer.
        ///
        /// The log: the same offer, `offline="1"`, thirteen minutes old, put
        /// on the screen at every start.
        /// </summary>
        [Test]
        public static void AnOfferThatWaitedInTheQueueIsNotACallToAnswer()
        {
            CallSignal signal = CallSignaling.Read(OfflineOffer("1", CallSignaling.UnixTime() - 780));

            Assert.IsTrue(signal.Offline, "the copy says it was kept");
            Assert.IsTrue(signal.AgeSeconds >= 779, "and how long it waited");
            Assert.IsTrue(CallSignaling.IsStale(signal), "thirteen minutes is not a call to answer");
        }

        /// <summary>A call that is happening is never stale, whatever its stamp says.</summary>
        [Test]
        public static void ACallThatIsLiveIsNeverStale()
        {
            CallSignal signal = CallSignaling.Read(OfflineOffer("0", CallSignaling.UnixTime() - 3600));

            Assert.IsTrue(!CallSignaling.IsStale(signal), "a live node is answered");
        }

        /// <summary>And neither is a copy the server handed over at once.</summary>
        [Test]
        public static void AnOfferFromASecondAgoIsNotStale()
        {
            CallSignal signal = CallSignaling.Read(OfflineOffer("1", CallSignaling.UnixTime()));

            Assert.IsTrue(!CallSignaling.IsStale(signal), "a call still ringing is answered");
        }

        /// <summary>
        /// The ack of a call: its own id back, to the JID it came from, with `call` as the
        /// class - the shape the message path already uses, which is how a stanza leaves the
        /// offline queue.
        /// </summary>
        [Test]
        public static void TheAckOfACallNamesTheStanzaAndItsClass()
        {
            BinaryNode call = new BinaryNode("call");
            call.Attrs.Add("from", Peer);
            call.Attrs.Add("id", CallId);

            BinaryNode ack = IncomingMessage.Ack(call);

            Assert.AreEqual("ack", ack.Tag);
            Assert.AreEqual(CallId, ack.Attrs["id"], "the server's own id back");
            Assert.AreEqual(Peer, ack.Attrs["to"], "to the JID it came from");
            Assert.AreEqual("call", ack.Attrs["class"], "with the tag as the class");
        }

        /// <summary>An offer node stamped as the log shows it, for the three tests above.</summary>
        private static BinaryNode OfflineOffer(string offline, long timestamp)
        {
            var call = new BinaryNode("call");
            call.Attrs.Add("from", Peer);
            call.Attrs.Add("to", "15550001111@s.whatsapp.net");
            call.Attrs.Add("id", CallId);
            call.Attrs.Add("offline", offline);
            call.Attrs.Add("t", timestamp.ToString(CultureInfo.InvariantCulture));

            var offer = new BinaryNode("offer");
            offer.Attrs.Add("call-id", CallId);
            offer.Attrs.Add("call-creator", Peer);
            call.Content = new List<BinaryNode> { offer };

            return call;
        }

        /// <summary>
        /// The dump: every field named with its value, and the key counted but never written.
        ///
        /// It is how a call that does not ring gets explained - the real offer of 4 November
        /// carries `device_class`, `joinable`, `metadata`, `rte`, `voip_settings` and this client
        /// carries none of them - without a key ever reaching the log file.
        /// </summary>
        [Test]
        public static void TheDumpOfAnOfferSaysEveryFieldAndWithholdsTheKey()
        {
            var offer = new BinaryNode("offer");
            offer.Attrs.Add("call-id", CallId);
            offer.Attrs.Add("device_class", "5513196007865");
            offer.Attrs.Add("joinable", "0");

            var audio = new BinaryNode("audio");
            audio.Attrs.Add("codec", "opus");
            audio.Attrs.Add("rate", "16000");

            var enc = new BinaryNode("enc");
            enc.Attrs.Add("v", "2");
            enc.Attrs.Add("type", "pkmsg");
            enc.Content = new byte[] { 0xAB, 0xCD, 0xEF };

            offer.Content = new List<BinaryNode> { audio, enc };

            string dump = CallSignaling.Dump(offer);

            Assert.IsTrue(dump.IndexOf("device_class=5513196007865") >= 0,
                "every attribute value is written: " + dump);
            Assert.IsTrue(dump.IndexOf("codec=opus") >= 0, "and every child's: " + dump);
            Assert.IsTrue(dump.IndexOf("enc[v=2, type=pkmsg]") >= 0, "the key keeps its shape: " + dump);
            Assert.IsTrue(dump.IndexOf("withheld, 3 byte(s)") >= 0, "and is counted, not written: " + dump);
            Assert.IsTrue(dump.IndexOf("ABCDEF") < 0, "the ciphertext never reaches the log: " + dump);
        }

        [Test]
        public static void TheShapeOfAnOfferIsDescribedWithoutItsKeys()
        {
            var keys = new List<CallKeyPayload>
            {
                new CallKeyPayload { Type = "pkmsg", Version = 2, Ciphertext = new byte[] { 4, 2 } }
            };

            BinaryNode call = CallSignaling.Offer(CallId, Peer, "39389@s.whatsapp.net",
                new byte[] { 7 }, new List<CallAudio>(), null, keys, new List<CallCandidate>());

            string shape = CallSignaling.Describe(call);

            Assert.IsTrue(shape.StartsWith("call[to,id]", StringComparison.Ordinal),
                "the node and its attributes, the two a sender writes");
            Assert.IsTrue(shape.Contains("offer[call-id,call-creator] with "), "the verb and its attributes");
            Assert.IsTrue(shape.Contains("device-identity"), "and the identity is in the shape");
            Assert.IsTrue(!shape.Contains("4,2"), "and the ciphertext is not");
        }

        /// <summary>Everything an offer carried comes back out of `Read`, not just its verb.</summary>
        [Test]
        public static void ReadingAnOfferGivesBackEverythingItCarried()
        {
            var audio = new List<CallAudio>
            {
                new CallAudio { Codec = "opus", Rate = 48000 },
                new CallAudio { Codec = "opus", Rate = 16000 }
            };
            var video = new List<CallVideoDescription>
            {
                new CallVideoDescription { Codec = "vp8", ScreenWidth = 720, ScreenHeight = 1280, Orientation = 1 }
            };
            var key = new CallKeyPayload { Type = "pkmsg", Version = 2, RetryCount = 1, Ciphertext = new byte[] { 7 } };
            var candidates = new List<CallCandidate>
            {
                new CallCandidate { Priority = 1, Data = new byte[] { 4, 5, 6 } }
            };

            CallSignal signal = CallSignaling.Read(
                CallSignaling.Offer(CallId, Peer, audio, video, key, candidates));

            Assert.AreEqual(CallKind.Offer, signal.Kind);
            Assert.IsTrue(signal.IsVideo, "a video description is what makes it a video call");
            Assert.AreEqual(2, signal.Audio.Count, "both streams are read");
            Assert.AreEqual(48000, signal.Audio[0].Rate);
            Assert.AreEqual("vp8", signal.Video[0].Codec);
            Assert.AreEqual(720, signal.Video[0].ScreenWidth);
            Assert.AreEqual("pkmsg", signal.Key.Type);
            Assert.AreEqual(1u, signal.Key.RetryCount, "a retry is part of the key");
            Assert.AreEqual(1, signal.Key.Ciphertext.Length);
            Assert.AreEqual(1, signal.Candidates.Count);
            Assert.AreEqual(3, signal.Candidates[0].Data.Length);
        }

        /// <summary>
        /// The refusal of a call whose key this phone could not decrypt: the reason, the retry
        /// count and the registration id the other side rebuilds its session from.
        /// </summary>
        [Test]
        public static void ARejectForAnUndecryptableKeyCarriesTheRegistrationId()
        {
            BinaryNode node = CallSignaling.RejectUndecryptable(CallId, Peer, 2, 0x01020304u);
            BinaryNode reject = node.Children()[0];

            Assert.AreEqual("enc", reject.Attrs["reason"]);
            Assert.AreEqual("2", reject.Attrs["count"]);

            BinaryNode registration = reject.Child("registration");
            Assert.IsTrue(registration != null, "the registration id is a child, not an attribute");

            CallSignal signal = CallSignaling.Read(node);
            Assert.AreEqual(CallKind.Reject, signal.Kind);
            Assert.AreEqual(0x01020304u, signal.RegistrationId, "four bytes, big-endian, as the official writes them");
            Assert.IsTrue(signal.HasRegistration);
        }

        /// <summary>The end of a call that connected: how long it lasted, and the video's state.</summary>
        [Test]
        public static void ATerminateCarriesTheDurationAndTheVideoState()
        {
            CallSignal signal = CallSignaling.Read(
                CallSignaling.Terminate(CallId, Peer, "accepted", 75, 2));

            Assert.AreEqual(CallKind.Terminate, signal.Kind);
            Assert.AreEqual("accepted", signal.Reason);
            Assert.AreEqual(75, signal.DurationSeconds);
            Assert.AreEqual(2, signal.VideoState, "`videostate` is the video's state at the end");
        }

        /// <summary>
        /// Relay latency carries one packed endpoint per action and encodes the measured RTT
        /// with the fixed protocol offset.
        /// </summary>
        [Test]
        public static void RelayLatencyCarriesOneEncodedAddressAndCreator()
        {
            const string Creator = "151790946025638@lid";
            byte[] address = new byte[] { 157, 240, 1, 2, 13, 150 };
            var sample = new CallRelayLatency
            {
                Latency = 45,
                RelayName = "gru1c02",
                Data = address
            };
            var destinations = new List<string> { "15551230000:2@s.whatsapp.net" };

            BinaryNode node = CallSignaling.RelayLatency(CallId, Creator, Peer, sample, destinations);
            BinaryNode action = node.Children()[0];
            BinaryNode te = action.Child("te");
            CallSignal measured = CallSignaling.Read(node);

            Assert.AreEqual("call", node.Tag);
            Assert.AreEqual(Peer, node.Attrs["to"]);
            Assert.IsTrue(node.Attrs["id"] == null, "latency reports have no stanza id");
            Assert.AreEqual("relaylatency", action.Tag);
            Assert.AreEqual(CallId, action.Attrs["call-id"]);
            Assert.AreEqual(Creator, action.Attrs["call-creator"]);
            Assert.AreEqual("33554477", te.Attrs["latency"], "0x02000000 + 45 ms");
            Assert.AreEqual("gru1c02", te.Attrs["relay_name"]);
            Assert.ByteArraysEqual(address, te.Bytes());
            Assert.AreEqual("15551230000:2@s.whatsapp.net",
                action.Child("destination").Child("to").Attrs["jid"]);
            Assert.AreEqual(CallKind.RelayLatency, measured.Kind);
            Assert.AreEqual(Creator, measured.CallCreator);
            Assert.AreEqual(45, measured.RelayLatency[0].Latency, "the reader removes the fixed offset");
            Assert.AreEqual("gru1c02", measured.RelayLatency[0].RelayName);
            Assert.ByteArraysEqual(address, measured.RelayLatency[0].Data);

            CallSignal elected = CallSignaling.Read(
                CallSignaling.RelayElection(CallId, Peer, 38, new byte[] { 3, 4 }));

            Assert.AreEqual(CallKind.RelayElection, elected.Kind);
            Assert.AreEqual(1, elected.RelayLatency.Count);
            Assert.AreEqual(38, elected.RelayLatency[0].Latency);
            Assert.AreEqual(2, elected.RelayLatency[0].Data.Length, "the legacy election token is content");
        }

        /// <summary>Video on, off and turned is a verb of its own, with a number for each fact.</summary>
        [Test]
        public static void AVideoStateChangeIsItsOwnVerb()
        {
            CallSignal signal = CallSignaling.Read(CallSignaling.Video(CallId, Peer, 1, 3));

            Assert.AreEqual(CallKind.Video, signal.Kind, "the verb is `video`, not a description inside an offer");
            Assert.AreEqual(1, signal.VideoState);
            Assert.AreEqual(3, signal.Orientation);
        }

        /// <summary>The three small verbs: battery, hold, mute.</summary>
        [Test]
        public static void BatteryHoldAndMuteAreRead()
        {
            CallSignal notify = CallSignaling.Read(CallSignaling.Notify(CallId, Peer, 2));
            Assert.AreEqual(CallKind.Notify, notify.Kind);
            Assert.AreEqual(2, notify.BatteryState);

            CallSignal held = CallSignaling.Read(CallSignaling.Interruption(CallId, Peer, true));
            Assert.AreEqual(CallKind.Interruption, held.Kind);
            Assert.AreEqual("begin", held.State);

            CallSignal resumed = CallSignaling.Read(CallSignaling.Interruption(CallId, Peer, false));
            Assert.AreEqual("end", resumed.State);

            CallSignal muted = CallSignaling.Read(CallSignaling.Mute(CallId, Peer, true));
            Assert.AreEqual(CallKind.Mute, muted.Kind);
            Assert.AreEqual("begin", muted.State);
        }

        /// <summary>The family the connection sends is `Calls`', and it is `CallSignaling`'s.</summary>
        [Test]
        public static void TheCallFamilyIsBuiltByOneAuthor()
        {
            var candidates = new List<CallCandidate> { new CallCandidate { Priority = 0, Data = new byte[] { 1 } } };

            BinaryNode viaCalls = Calls.Transport(CallId, Peer, candidates);
            BinaryNode direct = CallSignaling.Transport(CallId, Peer, candidates);

            Assert.AreEqual(direct.Children()[0].Tag, viaCalls.Children()[0].Tag);
            Assert.AreEqual(direct.Children()[0].Attrs["call-id"], viaCalls.Children()[0].Attrs["call-id"]);
            Assert.AreEqual(direct.Children()[0].Children().Count, viaCalls.Children()[0].Children().Count);
        }

        /// <summary>
        /// A relay block carries indexed token tables and packed endpoints; the endpoint bytes
        /// are not a textual host and the token indices are not positions in child order.
        /// </summary>
        [Test]
        public static void ARelayBlockResolvesPackedEndpointsAndIndexedTokens()
        {
            var relay = new BinaryNode("relay");
            relay.Attrs.Add("uuid", "relay-uuid");
            relay.Attrs.Add("self_pid", "4");
            relay.Attrs.Add("peer_pid", "8");

            var key = new BinaryNode("key");
            key.Content = Convert.ToBase64String(Sequence(16, 1));
            var hopByHop = new BinaryNode("hbh_key");
            string encodedHopByHop = Convert.ToBase64String(Sequence(30, 40));
            hopByHop.Content = Convert.ToBase64String(
                System.Text.Encoding.UTF8.GetBytes(encodedHopByHop));
            var tagLength = new BinaryNode("warp_mi_tag_len");
            tagLength.Content = "4";
            var tokenTwo = new BinaryNode("token");
            tokenTwo.Attrs.Add("id", "2");
            tokenTwo.Content = new byte[] { 9, 8, 7 };
            var authTokenThree = new BinaryNode("auth_token");
            authTokenThree.Attrs.Add("id", "3");
            authTokenThree.Content = new byte[] { 6, 5, 4, 3 };

            var ipv4 = new BinaryNode("te2");
            ipv4.Attrs.Add("relay_id", "17");
            ipv4.Attrs.Add("relay_name", "gru1c02");
            ipv4.Attrs.Add("token_id", "2");
            ipv4.Attrs.Add("auth_token_id", "3");
            ipv4.Attrs.Add("protocol", "0");
            ipv4.Attrs.Add("c2r_rtt", "12");
            ipv4.Content = new byte[] { 157, 240, 1, 2, 13, 150 };

            var ipv6 = new BinaryNode("te2");
            ipv6.Attrs.Add("relay_id", "18");
            ipv6.Attrs.Add("relay_name", "gru1c03");
            ipv6.Attrs.Add("token_id", "0");
            ipv6.Attrs.Add("auth_token_id", "0");
            ipv6.Attrs.Add("is_fna", "1");
            var ipv6Bytes = new byte[18];
            ipv6Bytes[0] = 0x20;
            ipv6Bytes[1] = 0x01;
            ipv6Bytes[2] = 0x0d;
            ipv6Bytes[3] = 0xb8;
            ipv6Bytes[16] = 0x0d;
            ipv6Bytes[17] = 0x97;
            ipv6.Content = ipv6Bytes;

            relay.Content = new List<BinaryNode>
            {
                key, hopByHop, tagLength, tokenTwo, authTokenThree, ipv4, ipv6
            };

            var accept = new BinaryNode("accept");
            accept.Attrs.Add("call-id", CallId);
            accept.Content = new List<BinaryNode> { relay };

            var call = new BinaryNode("call");
            call.Attrs.Add("from", Peer);
            call.Attrs.Add("id", CallId);
            call.Content = new List<BinaryNode> { accept };

            CallSignal signal = CallSignaling.Read(call);

            Assert.IsTrue(signal.Rte == null, "the answer carried no `rte`");
            Assert.IsTrue(signal.Relays != null && signal.Relays.Count == 2, "one endpoint per `te2`");
            Assert.AreEqual("relay-uuid", signal.Relays[0].Block.Uuid);
            Assert.AreEqual("gru1c02", signal.Relays[0].RelayName);
            Assert.AreEqual(17, signal.Relays[0].RelayId);
            Assert.AreEqual(12, signal.Relays[0].ClientToRelayRttMilliseconds);
            Assert.AreEqual("157.240.1.2", signal.Relays[0].Host);
            Assert.AreEqual(3478, signal.Relays[0].Port);
            Assert.ByteArraysEqual(Sequence(16, 1), signal.Relays[0].Block.RelayKey);
            Assert.AreEqual(Convert.ToBase64String(Sequence(16, 1)), signal.Relays[0].Block.RelayKeyText);
            Assert.ByteArraysEqual(Sequence(30, 40), signal.Relays[0].Block.HopByHopKey);
            Assert.AreEqual(4, signal.Relays[0].Block.WarpMiTagLength);
            Assert.ByteArraysEqual(new byte[] { 9, 8, 7 }, signal.Relays[0].Token);
            Assert.ByteArraysEqual(new byte[] { 6, 5, 4, 3 }, signal.Relays[0].AuthToken);
            Assert.AreEqual("2001:db8:0:0:0:0:0:0", signal.Relays[1].Address.Text);
            Assert.AreEqual(3479, signal.Relays[1].Port);
            Assert.IsTrue(signal.Relays[1].IsFallbackOnly, "FNA endpoints are inbound-only");
            Assert.IsTrue(signal.Relays[1].Token == null, "an unresolved table index is not token zero");
        }

        [Test]
        public static void MalformedRelayEndpointsAndDuplicateTokenIdsAreNotResolved()
        {
            var relay = new BinaryNode("relay");
            relay.Content = new List<BinaryNode>
            {
                IndexedBytes("token", "0", new byte[] { 0 }),
                IndexedBytes("token", "1", new byte[] { 1 }),
                IndexedBytes("token", "1", new byte[] { 2 }),
                IndexedBytes("auth_token", "0", new byte[] { 3 }),
                Endpoint(new byte[] { 1, 2, 3, 4, 13, 149 }, "0", "0"),
                Endpoint(new byte[] { 1, 2, 3, 4, 13, 150 }, "1", "0"),
                Endpoint(new byte[] { 1, 2, 3, 4, 13 }, "0", "0"),
                EndpointWithoutTokenId(new byte[] { 1, 2, 3, 4, 13, 151 }, "0"),
                Endpoint(new byte[] { 1, 2, 3, 4, 13, 152 }, "2", "2"),
                Endpoint(new byte[] { 1, 2, 3, 4, 13, 153 }, "9", "9"),
                Endpoint(new byte[] { 1, 2, 3, 4, 13, 154 }, "invalid", "invalid")
            };

            var offer = new BinaryNode("offer");
            offer.Attrs.Add("call-id", CallId);
            offer.Content = new List<BinaryNode> { relay };
            var call = new BinaryNode("call");
            call.Attrs.Add("id", CallId);
            call.Content = new List<BinaryNode> { offer };

            CallSignal signal = CallSignaling.Read(call);

            Assert.IsTrue(signal.Relays != null && signal.Relays.Count == 6,
                "only endpoints with a packed length of six or eighteen bytes are retained");
            Assert.AreEqual((byte)0, signal.Relays[0].Token[0],
                "a valid zero token index resolves to the first table entry");
            Assert.AreEqual((byte)3, signal.Relays[0].AuthToken[0]);
            Assert.IsTrue(signal.Relays[1].Token == null,
                "a duplicate token index is invalid, not silently overwritten");
            Assert.AreEqual((byte)0, signal.Relays[2].Token[0],
                "a missing token_id uses the protocol default index zero");
            Assert.IsTrue(signal.Relays[3].Token == null,
                "an unpopulated table index must not select another token");
            Assert.IsTrue(signal.Relays[4].Token == null,
                "an out-of-range endpoint token index must not select another token");
            Assert.IsTrue(signal.Relays[5].Token == null && signal.Relays[5].AuthToken == null,
                "malformed token indices must not fall back to table index zero");
        }

        private static BinaryNode IndexedBytes(string tag, string id, byte[] bytes)
        {
            var node = new BinaryNode(tag);
            node.Attrs.Add("id", id);
            node.Content = bytes;
            return node;
        }

        private static BinaryNode Endpoint(byte[] bytes, string tokenId, string authTokenId)
        {
            var node = new BinaryNode("te2");
            node.Attrs.Add("token_id", tokenId);
            node.Attrs.Add("auth_token_id", authTokenId);
            node.Content = bytes;
            return node;
        }

        private static BinaryNode EndpointWithoutTokenId(byte[] bytes, string authTokenId)
        {
            var node = new BinaryNode("te2");
            node.Attrs.Add("auth_token_id", authTokenId);
            node.Content = bytes;
            return node;
        }

        private static byte[] Sequence(int count, int start)
        {
            var bytes = new byte[count];
            for (int i = 0; i < bytes.Length; i++) bytes[i] = (byte)(start + i);
            return bytes;
        }

        /// <summary>A node with no relay and no `rte` reads as none instead of inventing one.</summary>
        [Test]
        public static void AnAnswerWithNoRelaysReadsAsNone()
        {
            CallSignal signal = CallSignaling.Read(CallSignaling.Offer(CallId, Peer, false));

            Assert.IsTrue(signal.Relays == null, "an offer names no relay");
            Assert.IsTrue(signal.Rte == null, "and no `rte` either");
        }

        /// <summary>
        /// The election is the lowest measured latency, and the first of equals: the rule both
        /// ends have to agree on, which is why it is here and not in the app.
        /// </summary>
        [Test]
        public static void TheElectionTakesTheLowestLatency()
        {
            var relays = new List<CallRelayLatency>
            {
                new CallRelayLatency { Latency = 61, Data = new byte[] { 1 } },
                new CallRelayLatency { Latency = 42, Data = new byte[] { 2 } },
                new CallRelayLatency { Latency = 42, Data = new byte[] { 3 } }
            };

            Assert.AreEqual(1, CallSignaling.Election(relays), "42 ms beats 61, and the first 42 wins");
            Assert.AreEqual(-1, CallSignaling.Election(new List<CallRelayLatency>()), "nothing to elect");
            Assert.AreEqual(-1, CallSignaling.Election(null));
        }
    }
}
