# Roadmap delle funzioni

Stato vivo delle funzioni di **WhatsApp for Windows Phone 8.1**. Questo file si
legge prima di ogni lavoro e si aggiorna alla fine di ogni iterazione: è la
memoria che tiene il progetto in avanti senza tornare indietro.

## Come si usa

- **Prima di ogni cambiamento**: leggere la voce qui sotto, capire lo stato
  attuale e cosa è già provato.
- **Dopo ogni cambiamento**: aggiornare la voce, e solo dopo committare. Una
  correzione che non aggiorna questo file non è finita.
- **Nessuna regressione**: una funzione marcata ✅ non deve più tornare 🐛. Se
  una correzione ne rompe un'altra, si vede qui e si sistema prima di chiudere.
- **Ogni bugfix = regressione + implementazione + questo file.** La regressione
  (`tools/test/…`, `ProtocolTests/…`) è ciò che impedisce al bug di tornare.

## Legenda

| Segno | Significato |
|-------|-------------|
| ✅ | Funziona, verificato con test o prova |
| 🐛 | Bug aperto o riprodotto |
| 🚧 | In corso / da verificare sul telefono |
| ⬜ | Non ancora fatto / non verificato |
| ⚠️ | Limite di WP8.1, non risolvibile nel codice |

---

## 1. Account e accoppiamento

| Funzione | Stato | Note |
|----------|-------|------|
| QR pairing (companion) | ✅ | `PairingSession`, `PairingQr` |
| Credenziali salvate | ✅ | `Credentials`, `NativeCredentialStorage` |
| Primo avvio senza account → pagina pair | ✅ | `StartDecision` |
| Reconnect al resume | ✅ | chiede il backlog prima della presence |

## 2. Lista chat (HomePage)

| Funzione | Stato | Note |
|----------|-------|------|
| Righe con avatar, nome, anteprima, data | ✅ | `Contact`, `HomePage` |
| Ordine per attività, pinned in alto | ✅ | `PlaceContact`, `SortContacts` |
| Anteprima = messaggio più recente | ✅ | `latest` per timestamp, ultimo in parità |
| Anteprima dalla conversazione (non dal row) | ✅ | `ApplyChat` → `RefreshPreview`, commit `4eb417c`+ |
| Nuovi messaggi aggiornano la riga | 🚧 | da verificare sul telefono |
| Chat archiviate nascoste | ✅ | `ChatPreferences.Archived`, flag protobuf campo 16 |
| Duplicati piegati al caricamento | ✅ | `FoldDuplicateChats` dopo `RestoreRowsFromTheirTailsAsync` |
| Nome: push name vs numero risolto | ✅ | `StatusName.Choose`, numero completo vince |
| Unread count e badge | ✅ | `NativeConnection.UnreadFor`, `PublishBadge` |
| Ricerca chat | ⬜ | non implementata |

## 3. Conversazione (ChatPage)

| Funzione | Stato | Note |
|----------|-------|------|
| Bolle in/out, timestamp, stato | ✅ | `ConversationView`, `ChatMessage` |
| Invio testo | ✅ | `DirectSend`, `OutgoingMessage` |
| Input bar 4 colonne (send/mic/attach/emoji) | ✅ | design XAP, commit `b4fcd1f` |
| Media "visualizza una volta" come media normali + badge | ✅ | `IsViewOnce`, commit `1e70eee` |
| Perdita dati media su messaggio duplicato in history | ✅ | `MergeHistoryMessage` |
| Reazioni | ✅ | `reply-and-reaction.test.js` |
| Risposta/quote | ✅ | `Quote*` su `ChatMessage` |
| Risposta a un messaggio (reply) | ✅ | |
| Media inviati/ricevuti | 🚧 | immagini non caricate segnalate in passato |
| Vocali (voice note) | ✅ | `VoiceNoteEncoder`, `VoiceNoteDecoder` |
| Emoji separate nei nomi | ✅ | ogni cuore = `❤️` singolo, un glifo |

## 4. Nomi e contatti

| Funzione | Stato | Note |
|----------|-------|------|
| Nome salvato in rubrica vince | ✅ | `NameFor`, `SavedNameFor` |
| Push name dal protocollo | ✅ | `notify`, `StatusName` |
| Numero mascherato (`∙`) → numero completo | ✅ | `StatusName.Choose` |
| LID → JID canonico | ✅ | `JidUtils`, `NameBook.Canonical` |
| Gruppi: soggetto e partecipanti | ✅ | `group-subject-names.test.js` |

## 5. Chiamate VoIP

| Funzione | Stato | Note |
|----------|-------|------|
| Segnalazione (offer/answer/enc) | ✅ | `CallKeyExchange`, tipi `enc` allineati APK |
| Attributi stanza (`session_type`,`mediatype`,`duration`) | ✅ | commit `5b8c19a` |
| Audio in/out (Opus, SRTP, DTLS) | 🚧 | `CallOpus`, `Srtp`, `Dtls*` |
| Log chiamate | ✅ | `CallLogStore` |
| Video | ⬜ | non implementato |

## 6. Notifiche e push

| Funzione | Stato | Note |
|----------|-------|------|
| Toast su messaggio | ✅ | `NotificationService.ShowMessage` |
| Tile con chi ha scritto e conteggio | ✅ | `PublishPinnedTiles` |
| Lock screen | ✅ | `lock-screen-notification.test.js` |
| Push in background | 🐛 | `background: the phone is not letting this app work in the background` |
| **Manifest WNS vs codice MPNS** | 🐛 | `WMAppManifest` dice WNS, `PushChannel` usa MPNS. Correzione proposta, **in attesa di approvazione** |

## 7. Tile e aspetto

| Funzione | Stato | Note |
|----------|-------|------|
| Tile trasparente (mostra colore/foto start) | ✅ | commit `24352a3` |
| Icone/asset brand | ✅ | `tools/make-brand-assets.js` |
| Parità design con XAP (input bar) | ✅ | commit `b4fcd1f` |
| Parità design XAP (altre pagine/controlli) | 🚧 | `ChatItemControl`, `HomePage`, `ContactInfoTabView`, `TabHeaderControl`, `EmojiKeyboard` |

## 8. Sync e stato

| Funzione | Stato | Note |
|----------|-------|------|
| History sync (protobuf) | ✅ | `HistorySync`, `NativeChats` |
| App-state sync (archive/pin/mute) | 🚧 | sorgente autorevole per `archived` |
| Backlog al resume | ✅ | `AskForBacklogAsync`, commit `7723801` |
| Cache su disco (chats, nomi, messaggi) | ✅ | `ChatCache`, `MessageCache`, `NameCache` |
| Persistenza messaggi inviati | ✅ | `outgoing-message-persistence.test.js` |

## 9. Localizzazione

| Funzione | Stato | Note |
|----------|-------|------|
| resw en-US / it-IT | ✅ | `Strings/`, `check-resw.js` |
| Translation kit | ✅ | `tools/translation-kit.js` |
| Traduzioni (pt, …) | ⬜ | `traduzioni/` |

---

## Bug aperti ora

Ultima consegna: **1.3.12.92** (XAP ARM Release + `Aggiorna-WhatsApp.cmd` sul desktop).
I tre fix sotto sono nel build; da verificare sul telefono.

1. **Anteprime non aggiornate** — la riga mostra un messaggio vecchio. Causa
   radice: la preview veniva copiata dal row nativo (che indietreggia sui messaggi
   live). **Corretto**: `ApplyChat` rileva la preview dalla conversazione
   (`RefreshPreview`), commit di questa iterazione. Da verificare sul telefono.
2. **Nuovi messaggi non si popolano** — legato al punto 1 (stessa causa: la riga
   non si aggiorna col messaggio nuovo). Da verificare sul telefono.
3. **Emoji separate** — `Marty❤️🔥` mostrava cuore e fuoco come due glifi.
   **Corretto**: ogni cuore = `❤️` singolo (un glifo). WP8.1 non sa disegnare
   `❤️‍🔥` (sequenza ZWJ) come un glifo: lo spezza sempre in due.

## Limite noto di WP8.1

- **Sequenze ZWJ (emoji composte)**: il font di WP8.1 è anteriore alle legature
  ZWJ. `❤️‍🔥`, `👨‍👩‍👧` ecc. non sono mai un glifo solo. La scelta è: un glifo
  singolo (es. `❤️`) oppure più glifi affiancati. Nessuna opzione le unisce.

## Come si consegna (ricorda)

- Versione +1 in `Package.appxmanifest`, `WMAppManifest.xml`, `AssemblyInfo.cs`.
- Build → XAP sul desktop + `Aggiorna-WhatsApp.cmd`. **Mai installare
  dall'agente**: solo la persona applica il build.
- Log del telefono (`ISETool ts`, sola lettura) prima di dare il lavoro per finito.