# Mail: plan

Mail is the family's mail app on base. The owner reads and writes his mail here himself, and his AI gets full access to it through Mail's tools, the same way it uses To-Do and Calendar (the owner's decision of 12 December 2026: "lieber eigene App und AI hat voll Zugriff"). It takes over the AI app's mail plan (`ai` repository, `docs/MAIL-PLAN.md`, commit 1113cf0) and keeps every choice he made there.

Building starts after the main apps' releases of 12/13 December. Open questions to the owner: at the end.

## 1 · What it does

- **The person's own mailboxes.** Each person connects their mailboxes; nobody else sees them, administrators included. Gmail by IMAP and SMTP with an app password the person makes at Google and types in themself, and any other server with IMAP and SMTP (Netcup) with its two server names and the mailbox password, encrypted only (DECISIONS 67, 68).
- **Inbox (P1).** On a PC an explorer table: sender, subject with the first words, account, date, a star and a paper clip for attachments; unread mail is written strong. A row's ⋮ holds its actions. One filter bar (base's FilterBar): search, Zustand (Ungelesen, Markiert, Mit Anhang; every ticked one narrows), Konto (only with several accounts; several widen), Datum (from and to, by the arrival). All of it stands in the address. The wide columns are Von, Betreff with the first words (one line), Konto, Datum, Zeichen and ⋮; a phone row has the sender, then subject and first words on one line, then date, account and marks. Ticked rows turn the pill into the actions: Archivieren (inbox only), Verschieben, Gelesen, Ungelesen, Markieren, Markierung entfernen, Papierkorb; in the trash Wiederherstellen (and Endgültig löschen when that is switched on). The newest by arrival at the server stands on top (the Date line while the arrival is not known yet).
- **Thread (P2).** A tap on a mail in any list opens its conversation on its own page (`/mail/{account}/{id}`, the mail's lasting id) with the way back to the same list top left. Every mail is open, the newest on top (DECISIONS 32), each with sender, recipients, date, text and its files; only quoted text is folded ("Zitierten Text zeigen"). Archived mails (only in "All mail") belong to the conversation too. The newest ten mails, the older ones by "Frühere Mails zeigen". Order, "newest" and those ten go by the time the server took a mail in (IMAP INTERNALDATE), not by its Date line; the page shows the Date line when it is within a day of the arrival, else the arrival (the lists show the Date line and sort by the arrival). Opening marks the unread mails shown as read, only once the page's data is complete (a fault before that marks nothing). A mail counts as written by the person ("(du)", and a reply goes to whom it went) only when it lies in the sent folder of the account (Gmail: the label "\Sent" or that folder), never because of its From line. A reply goes to the Reply-To when that is not the sender, and the compose page says so ("Antwort geht an … statt an …"); Allen antworten leaves the person's own address of the account out. Actions: Antworten (main), Allen antworten, Weiterleiten, and behind the dots (wide: as base's ActionBar puts them) Archivieren (only when a shown mail lies in the inbox), Verschieben, In den Papierkorb, Markieren or Markierung entfernen, Als ungelesen markieren; for a mail of the trash Wiederherstellen and, when switched on, Endgültig löschen (one question). They take every mail shown, by its id, and lead back to the list with "Rückgängig"; a star stays on the page ("unread" goes to the list, else the page would mark it read again). Later "Original anzeigen" and "Mit der KI besprechen". A file is downloaded from the mailbox through the app, nothing is kept. Of one mail at most 30 pictures and 2 MB of them are read; a mail of more than 500 MIME parts or nested deeper than 30 counts as too big to show. Not built yet: the PC setting for list and mail side by side (DECISIONS 10).
- **Showing a mail safely.** Plain text is shown as text; only `http` and `https` addresses in it become links (new tab, `noopener noreferrer`). A mail with a text part and simple HTML (no table, no picture, no style block) is shown as that text. Any other HTML mail is shown in base's locked frame: no scripts, no forms, no own origin, a strict content policy; pictures from outside are fetched by the server and put into the frame as `data:` (DECISIONS 61); only a mail in spam, one Gmail calls forged (`dmarc=fail`) or one whose check ran out of time keeps them back (DECISIONS 69; other suspicious mails get a warning) until "Bilder anzeigen", which holds for that one mail only: the page's address carries the mail's id.
- **Compose (P3, long form, own page).** An, Betreff, text; Cc/Bcc and the sender name under "Mehr"; attachments by upload. "Senden" in the action pill. Sending waits ten seconds with "Gesendet · Rückgängig" (P4: a step that can be undone needs no question); then SMTP sends it and it can no longer be taken back. Reply and forward open the same page filled in. A forward does not carry the files of the mail yet; the page says so above the form. A draft is saved to Gmail's "Entwürfe" on leaving the page.
- **Places.** Since 23 Dec (DECISIONS 54): Alle Posteingänge, Markiert, the accounts with their folders, the tools; phone: Posteingang, Markiert, Konten, the tools. "Ordner" lists all Gmail labels and "Alle Nachrichten". Settings behind ⋮ on a phone, in the menu's foot on a PC (P6).
- **"+ Neue Mail"** at the right of the page head on a PC, the round button above the pill on a phone.
- **Undo (P4).** Archive, move, trash, star, read/unread happen at once with "Rückgängig" for about eight seconds. "Endgültig löschen" (only in the trash) is one dialog with that button. Nothing is deleted for good by Mail except on that press, and it is switched off for now (one switch, DECISIONS 41): no action and no tool until the owner decides about the first live version.
- **Mit der KI besprechen.** Opens the AI app in a window (D3) with this thread named; the AI reads it through the tools below.

## 2 · Tools for the AI and the approval rule

All through base's tool door (`POST /api/mcp/v1`, TOOL-01 to TOOL-06), always as the one person and only on that person's mailbox. Names are the services in snake case.

**Reads (run freely, the owner's choice: read and sum up freely, morning and on request):**

| Tool | What it gives |
|---|---|
| `list_mail` | mails of a folder or since a cursor: id, thread, sender, subject, date, snippet, flags; returns a new cursor ("seen up to") so the morning overview shows only new mail |
| `read_mail` | one mail as plain text (HTML turned into text), its attachments by name and size |
| `read_thread` | a conversation as plain text, oldest first |
| `search_mail` | Gmail's search (`X-GM-RAW`) plus the cached headers; returns ids and snippets |
| `list_folders` | folders/labels with counts |

Reading through the AI never marks a mail as read (the mailbox is opened read-only, `EXAMINE`, for these).

**Writes:**

| Tool | Danger | What it does |
|---|---|---|
| `propose_mail` / `propose_reply` | routine, do and tell, Undo = drop | stores a proposal in Mail (to, subject, text, the thread it answers). Nothing reaches Gmail. |
| `drop_proposal` | routine | removes the AI's own proposal |
| `send_proposal(id, hash)` | **dangerous** | sends that proposal by SMTP |
| `save_proposal_as_draft(id, hash)` | **dangerous** | puts it into Gmail's "Entwürfe" |
| `move_mail(ids, folder)` | **dangerous** | moves mails into a folder, the archive or the trash |

**The approval rule (the owner's, unchanged).** Every draft, move and send runs only after his press on that card. In base's terms the three are `Danger.Dangerous`: such a tool can never be freed, is not covered by a chat's yes, and runs only with the hub's statement that he approved exactly these values (TOOL-03, fingerprint). The card in the AI chat shows Mail's own preview (`ServiceInfo.Preview`): the whole mail with recipients for a send, the mails and the target for a move. The `hash` is the hash of the proposal's text: if the text changed after the card was shown, Mail refuses and the AI must ask again. One press runs one card; nothing runs on its own. A card may hold a group of mails (the owner's answer of 13 December): its preview lists every mail of the group with the target, and one press runs exactly that group.

**Not a tool, ever:** the app password and the connection (secret, step-up; TOOL-04), "Endgültig löschen", changing flags (the AI does not mark read, star or unread), and anything in the settings.

**What the AI keeps and does (in the AI app):** the morning overview and the answers in the chat, the cards, and the suggestion cards "Aufgabe in To-Do anlegen" / "Termin in Kalender eintragen" that call those apps' tools through JulOS on his press. Mail itself never calls To-Do or Calendar.

## 3 · Security of the app password

- Typed by the person on Mail's page Einstellungen › Verbindungen › "Postfach" (P6: outside accounts are a folding section of the one connections page). A chat never types it (C-07).
- Stored only encrypted with base's `SecretBox`, bound to the person; never shown again, never in a log, the history, an answer or a tool (TOOL-04: the service is `Secret` and needs the step-up of AUTH-15; the "Speichern" button is that press, decision 465).
- "Prüfen" opens the mailbox read-only and says how many mails are unread, or in words what went wrong (wrong password, IMAP off, no network). It never echoes the password.
- Used only inside the sync worker, in memory, for the connection; TLS always (IMAP 993, SMTP 465), the certificate is always checked; a server address is checked like base's other outside addresses (no internal addresses).
- "Trennen" deletes the stored password and every cached row of that mailbox (P4 dialog: "Postfach trennen? Die Kopie der Kopfzeilen wird gelöscht. Deine Mails bei Google bleiben.").
- An app password can be revoked at Google at any time; Mail then shows "Anmeldung abgelehnt" and stops syncing until a new one is typed.

## 4 · Sync

- MailKit (the owner's yes of 12 December, MIT) for IMAP, SMTP and the mail format. No other package.
- **The inbox at once, the rest in a slow round** (DECISIONS 37). Per mailbox one watcher with a connection of its own waits on the inbox (IMAP IDLE): new mail and a read or star set elsewhere are in the app within seconds. A slow round goes through every account one after another every 60 seconds (with 54 folders one pass took about 7 minutes) and leaves out the inbox of an account whose watcher works. Changes are found by UIDs, the flags of the newest 200 cached mails per folder and `UIDVALIDITY`; Gmail's ids are `X-GM-MSGID` and `X-GM-THRID`. `CONDSTORE` is not used; `X-GM-LABELS` is read before a move, so an Undo can put the labels back.
- Each mail's arrival at the server (`INTERNALDATE`) is kept beside its Date line and sorts the lists and conversations (DECISIONS 42). Rows cached before are filled 500 a round per folder, asking for that time alone.
- First sync: the newest 500 headers of each folder first, then 500 more a round until the oldest mail (DECISIONS 20).
- Writes (the person's, the AI's, the clean-up's, opening a mail) go one way (`Organizer`): to IMAP at once, each mail found by its id right before, and into the cache only after the server said yes; on an error the answer says why. A round and a write never work on the same folder at the same time (DECISIONS 40).
- The list beside an opened mail follows the same live stream as the lists (part `/mail/beside`); it reads the copy, a search from memory (DECISIONS 46).
- Connections are limited (Gmail allows 15 per account): at most two stay open per account (the watcher, the slow round); an action of the person and the hourly AI rounds open their own for a short time.

## 5 · What is kept where (said plainly)

**Kept by Mail, on the home server, in Mail's database:**
- for each mail: sender and recipients, subject, date, folder/labels, flags, size, attachment names, Gmail's ids, and a **snippet of about 200 characters** of the text (for the list and the search);
- the proposals the AI wrote (whole text) until they are sent or dropped, at most 30 days;
- the connection: address, server, the encrypted app password.

**Not kept by Mail:** the full text of a mail and its attachments. They are read from Gmail when a mail is opened and kept only in memory for that request; the one exception is the HTML of a mail that goes into the locked frame, which stays in memory for at most five minutes (DECISIONS 39), and the rows of a person's last search (never a text), at most ten minutes (DECISIONS 46). Nothing of it is written to disk or to a log. A search in the text goes to Gmail.

**Kept by the AI app (agreed with the AI chief, 12 December):** no mail text. Answers of Mail's read tools go to the AI provider for that one run and are not written into the chat; the arguments of such a call are dropped too. The chat keeps only the tool's name, its state and a line such as "3 Mails gelesen"; a later turn reads the mail again. This is a flag on the tool answer set by the source app (`Transient`, asked of base; health will need it too); until base has it, the AI treats every tool of the app "mail" as transient, as a stopgap naming base. The AI keeps its own words: the morning overview (it names senders and subjects) for 7 days, deletable at once; and the cards with his answers (ids, no text).

**At the AI provider:** what the overview or a question needs, only when it runs, and only at a provider he has marked as trusted in the AI app, never as a fallback to another one (the AI app's part); the overview names the provider.

## 6 · Build steps

| Step | What | Done when |
|---|---|---|
| S0 | Repository from base's app template, `dev` branch, empty app with the six places, settings, icons | app starts on localhost; pages at 375/1440 light/dark looked at |
| S1 | Connection: page, `SecretBox`, step-up, "Prüfen", "Trennen"; MailKit | test against a local IMAP/SMTP test server (GreenMail or Dovecot in a probe container) with made-up mail; nothing secret in logs (test) |
| S2 | Sync worker and cache; inbox list, filters, search | new mail appears without reload; 5000 made-up mails sync at low priority; list pages (LIST-01) |
| S3 | Thread page, locked HTML frame, attachments on demand | a mail with scripts, forms and outside pictures shows none of them (test); pictures are fetched by the server, a spam or forged mail's only on the press (test) |
| S4 | Compose, reply, forward, draft, send with 10 s Undo; archive/move/trash/star with Undo | the test server receives exactly one mail; Undo within 10 s sends nothing |
| S5 | Tool door: the reads, proposals, the three dangerous writes with previews and hash | a dangerous tool without an approved statement is refused (test); a changed proposal is refused (test); the AI app's card shows the preview |
| S6 | Store entry in the Docker-App store, README with made-up screenshots, release | the owner installs it on the home server and types his app password himself |

Each step: one Sonnet builder, its own branch, the check script, review-light for S1 and S5 (keys, approvals).

### What base gives (the base chief's answers, 12 December)

No stopgaps (the owner's rule of 13 December): what base owns, Mail waits for and uses from base's tag; the slices that need it start after it is tagged.

| Need | Base's answer | Mail until then |
|---|---|---|
| Icons reply, reply-all, forward, send, paperclip, draft | base adds them | the pages that need them wait |
| Locked frame for outside HTML | base owns it, with a review | the thread page (S3) waits |
| A write with no undo by nature (send) | new mark, only with `Danger.Dangerous`; recorded, shown without Undo; TOOL-06 changes | `send_proposal` is Dangerous; the mark is added when base has it |
| Tool answers the AI must not keep | `ServiceInfo.Transient`, carried in the answer | the AI treats all of Mail's tools as transient |
| Preview as long as a whole mail | never in the history (TOOL-05); length still to be answered | keep previews under 8 000 characters |
| Undo toast, 30-day bin | base dev.71 | — |
| 10 s send delay | Mail builds it | — |
| Long IMAP connection | a plain hosted service | — |
| Outside host:port check (TLS, no internal addresses) | base builds it when Mail starts | the connection (S1) waits |
| Approval card | one kit part for AI, JulOS and Mail, from `mockups/approval.html` | mockup look |

## 7 · The owner's answers (13 December)

1. Search in the text: Gmail searches; Mail keeps no full text.
2. Many mails to sort: one card per group of mails, one press for the group.
3. On a PC: the layout is a setting ("verschiedene Layouts einstellbar"); own page is the default, side by side the other choice.
4. Building starts after base v2.0.0 is released.

## 8 · More features (the owner's choices of 14 December)

Compared with Gmail, Outlook, Apple Mail, Spark, Superhuman and the AI helpers Gemini in Gmail, Copilot in Outlook and Shortwave. Everything below waits for the core (sections 1 to 6).

- **Basics:** a signature (one text in the settings, under every mail); address suggestions while typing "An" (from the cached senders and recipients); "Abbestellen" with one press on newsletters (the `List-Unsubscribe` header, one-click by RFC 8058 where offered, else the link opens); send later (a time on the outbox row, which already waits).
- **Documents go to Paper, not to Mail's own store.** Mail is the only app that reads the mailbox; Paper no longer fetches mail accounts itself. When the AI recognises a document in a new mail (an invoice, a contract, a statement), Mail puts its PDF into Paper's inbox by itself (Paper's capability `paper.documents`, "add a document"); there he confirms it with one press, as every new document. Any other attachment goes to Paper with "An Paper". Receipts takes invoices from Paper, not from Mail.
- **Attachments to Files:** "In Files speichern" on any attachment (pictures and everything that is not a document).
- **Push for important mails:** a phone notice only for mails the AI marks as important (base's notify part).
- **Invitations:** a calendar invitation in a mail (`text/calendar`) gets "Zusagen" / "Absagen"; the answer goes out by mail and the date goes into Calendar on the same press.
- **AI (in the AI app, through Mail's tools):** follow-up ("no answer since 3 days" for mails he sent, from the cache); search in plain words (the AI turns "die Stromrechnung vom letzten Jahr" into Gmail's search); important / rest (the AI marks what matters; newsletters and ads move back). The mark is Mail's own (no change in the mailbox), so it is a routine write with Undo.
- **Left out:** several accounts and other providers (later), formatted text when writing, own filter rules (the AI sorts), PGP or S/MIME, read receipts and tracking, templates and mass mail, answers "in his style" (not chosen), and the AI never sends on its own.

## 9 · Stage R: read and search all his Gmail accounts, the AI searches through the tools (the owner, 14 December)

The owner's wish: read all his mail accounts and let the AI search everything through the tool door (MCP) and help him find data and mails. His answers: **only Gmail, possibly several accounts**; **a test version on the home server** as soon as reading and searching work (a dev version through the Docker-App store, no release). Writing, compose and the approval cards stay as built; this stage makes reading and searching usable first.

| Step | What | Done when |
|---|---|---|
| R1 | Mail moves to base's newest dev tag (looked up live: v2.0.1-dev.13) with base's `scripts/sync-base.sh`; the paperclip icon; read tools `Transient`, `send_proposal` `NoUndo` | GitHub check green |
| R2 | **Several Gmail accounts per person:** an account has its own id and a name; the header cache, the sync state and the folders belong to an account; the lists show all accounts together with the account as a small chip, a filter per account; the tools take an optional `account` and search all accounts when none is given | GitHub check green; tests with two fake accounts |
| R3 | The connect page (A2): Einstellungen › Verbindungen › Postfächer: add a Gmail account (address, app password typed by him, sealed), "Prüfen", rename, "Trennen"; the outside address check of base (`Outbound.ConnectAsync`) | GitHub check green; looked at 375/1440 light/dark |
| R4 | Look at inbox, compose and settings in the browser with made-up mail (local GreenMail) | pictures looked at |
| R5 | `store/install.json`, the release workflow (image `ghcr.io/juloc/mail` on a version tag), a dev tag `v0.1.0-dev.1`, Mail in the store's sources (with the Docker-App chief) | the image is public; the store lists Mail |
| R6 | Install on the home server through the store; the AI app reaches Mail's tool door through JulOS like To-Do and Calendar (with the AI and JulOS chiefs) | he types his app passwords himself; the AI finds a mail of his by a plain question |

The search: Gmail searches itself (X-GM-RAW, the owner's choice of 13 December), across every connected account; the AI turns a plain question into that search and reads the hits (Transient: no mail text stays on the AI server).

**R6 in detail (the AI chief, 14 December; Juloc/ai docs/MCP.md, "Sources").** Mail needs only base's connect flow with the right `tools` and its tool door `POST /api/mcp/v1`. The owner once: in the AI app `/settings/connect` → "Another app" → Mail → `tools`, confirm in Mail; then in JulOS allow Mail for his agent "Chat". The AI names the tools `mail_<tool>`. **Before he connects:** the AI app must honour `_meta.transient` (keep only name, state and a short line, drop the result after the turn); today it keeps every tool answer up to 8 KB in its chat history, which would break his rule "no mail text on the AI server". The AI chief builds that on base v2.0.1-dev.13 or later.
