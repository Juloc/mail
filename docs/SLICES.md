# Slices: the exact build plan

The chief (Opus) plans each slice here before a Sonnet builder starts it (the owner's order of 13 December: plan exactly, so the builders build fast). No stopgaps and no copies of base parts: what base lacks goes to the base chief, and the slice waits for base's tag (the owner's rule of 13 December). One builder per slice, one branch each, no two slices on the same files. Every slice branches off `dev` after S0 is merged. Builds and tests only through `devq` with `nice -n 10`.

Base: v2.0.0 (960cb71). Data: PostgreSQL through `c.Tx` / `c.Sql` inside services, numbered SQL files in `src/Mail/Migrations/`. Tests: xUnit v3 with the template's `AppKit`.

- **22 Dec (branch `wide-view`):** on a wide screen (1280 px) the reading page is base's `SplitView`: the list from `from` at the left (`Pages/Reading/BesideList.cs`, live part `/mail/beside`, `Logic/Inbox/SearchStore.cs`), the mail at the right; archive is a key of the pill, move, unread, star and trash are behind the dots; marks column `Small`, the subject's phone line by base's `OneLine` (DECISIONS 46). Not looked at in a browser.

## Shared contract (on `dev` since 13 December)

- `src/Mail/Data/Mailbox/IMailServer.cs`: the records `MailFolder`, `MailHeader`, `MailBody`, `MailAttachment`, `OutgoingMail`, `OutgoingFile`, the interface `IMailServer` (folders, headers since a UID, Gmail search, body with `markSeen`, attachment, move, flags, draft, send) and `IMailServerFactory.OpenAsync(ownerId)` (null without a connected mailbox).
- `tests/Mail.Tests/Fakes/FakeMailServer.cs`: an in-memory mailbox and `FakeMailServerFactory`; every slice's tests use it, except A's tests of the real server.
- A slice that needs a change to the contract asks the chief; it never changes these two files itself.
- Migrations: A `002_account.sql`, C `003_proposals.sql`, D `004_cache.sql`. Texts and `MailHost.cs`: each slice adds its own lines in one block marked with its letter, so the merges stay simple.

## A · Connection (S1) — branch `s1-connection`, effort high (keys)

A1 now (server, factory, store); A2 (connect page and services) after base's host check is tagged.

- Files: `src/Mail/Mailbox/MailKitServer.cs`, `MailServerFactory.cs`, `src/Mail/Service/Connection/{ConnectMailbox,CheckMailbox,DisconnectMailbox,GetConnection}.cs`, `src/Mail/Migrations/002_account.sql` (table `mail_account`: `owner_id uuid primary key`, `address`, `imap_host`, `imap_port`, `smtp_host`, `smtp_port`, `secret bytea`, `checked_at`), `src/Mail/Pages/Settings/ConnectionPage.cs` (base's standard form, no own CSS), texts, tests.
- The password is sealed with base's `SecretBox.Encrypt(password, ownerId)`; never logged, never returned. `ConnectMailbox` has `StepUp = "mail.connect"`; `DisconnectMailbox` deletes the row.
- The host check (TLS ports only, no internal addresses) is base's part: A uses it from base's tag and starts only after base has tagged it (no stopgap, the owner's rule of 13 December).
- Package: MailKit (the owner's yes of 12 December), newest version looked up live.
- Tests: secret never in logs or responses; wrong password gives a clear error and stores nothing; HostCheck refuses 192.0.2.1, 10.0.0.1, `localhost`, port 143; MailKitServer against GreenMail in a probe container (`--label agent.chat=mail-s1`, removed afterwards): folders, headers, body, move, flags, draft, send.
- Done: tests green through the check script; the connection page at 375/1440 light/dark looked at by the chief.

## B · Safe display (S3 core)

Base owns the locked frame for outside HTML and the plain-text view (PLAN §6). No stopgap in Mail (the owner's rule of 13 December): the thread page uses base's part once it is tagged.

## C · Tool door and proposals (S5 core) — branch `s5-tools`, effort high (approvals)

- Files: `src/Mail/Service/Tools/*.cs`, `src/Mail/Migrations/003_proposals.sql` (table `mail_proposal`: `id uuid`, `owner_id`, `kind` send|draft|move, `payload jsonb`, `hash text`, `created`, `state` open|done|dropped), `Texts/tools.en.txt` entries, tests. Uses `IMailServer` only through the factory.
- Reads (`Op.Read`, `[Tool]`): `list_folders`, `list_mail`, `search_mail`, `read_mail` (markSeen false). Proposals (`Op.Write`, Routine): `propose_send`, `propose_draft`, `propose_move` (a move holds a group of mails: the owner's answer of 13 December). Runs (`Danger.Dangerous`, `Preview` = a `[NoTool]` read service that returns the whole mail or the list of mails and the target): `send_proposal`, `draft_proposal`, `move_proposal`, each taking `(id, hash)`; a changed hash is refused.
- The AI never changes flags: no tool sets seen or starred (DECISIONS 8).
- Tests: a Dangerous run without the approved statement is refused (through the tool door); a changed proposal is refused; a group move moves exactly the listed mails; read tools leave mails unseen (FakeMailServer).

## D · Sync and inbox list (S2) — branch `s2-inbox`, effort medium

- Files: `src/Mail/Migrations/004_cache.sql` (tables `mail_header`: `owner_id`, `folder_id`, `uid`, `gmail_id`, `thread_id`, `from_text`, `subject`, `date`, `snippet`, `seen`, `starred`, `has_attachments`, `size`, primary key `(owner_id, folder_id, uid)`; `mail_sync`: `owner_id`, `folder_id`, `last_uid`, `synced_at`), `src/Mail/Logic/Sync/SyncRound.cs` (one round for one person: folders, new headers since `last_uid`, at most 500 a round, and the flags of the newest 200 refreshed; removed mails dropped), `src/Mail/Logic/Sync/SyncWorker.cs` (a `BackgroundService`: every 60 s, `ConnectedOwnersAsync`, one person after another, low priority, errors logged without mail content), `src/Mail/Service/Inbox/ListMail.cs` (`Op.Read`, `mail.read`: folder role or folder id, filters: states unread/starred/attachments (all ticked ones apply), accounts and days of arrival (decision 44), 50 per page (LIST-01); with a search text it asks `SearchAsync`, Gmail's search, not the cache), `src/Mail/Service/Inbox/ListFolders.cs`, the pages: one list page class for the five places by role, and the folders page; look from `docs/mockups/inbox.html` and the `mb-*` rules of `docs/mockups/mail.css`, moved into `src/Mail/Assets/app.css`, with `--accent-color: #0078d4` there (the owner's colour).
- Only reads in this slice; star, archive, move, trash come with F.
- Keep logic, data and look apart (the owner's rule): pages call services, services call the cache and the factory, CSS only in `app.css`.
- New mail without reload: use base's live update if base has one (grep base's GUIDE-CONTENTS for live/stream); if base has none, the list page reloads on focus and the missing part goes to the chief (no own stopgap).
- Tests (FakeMailServer): a round adds new mails and updates flags; a second round fetches only newer UIDs; person B never sees person A's mails (list and search); search goes to the server; paging gives 50 and the next page.

## F1 · Compose, drafts and sending with Undo (S4, part 1) — branch `s4-compose`, effort medium

- Files: `src/Mail/Migrations/005_outbox.sql` (`mail_outbox`: `id uuid`, `owner_id`, `payload jsonb` (the OutgoingMail), `files bytea[]`, `due_at`, `state` waiting|failed, `error text`; a row lives only until it is sent or undone, then it is deleted), `src/Mail/Logic/Outbox/OutboxWorker.cs` (a `BackgroundService`: every 2 s it sends the due rows of each person through `IMailServerFactory`, deletes them after sending, marks a failure without logging content), `src/Mail/Service/Compose/{QueueSend,UndoSend,SaveDraft,ComposeModel}.cs` (QueueSend: due in 10 s, returns the id; UndoSend: deletes the person's own waiting row, refused once sent; SaveDraft: `SaveDraftAsync`; ComposeModel: empty, reply, reply-all or forward, filled from `BodyAsync(markSeen: false)` with the quoted text), `src/Mail/Pages/Compose/ComposePage.cs` (`/compose`, `?reply=`, `?all=1`, `?forward=`; uploads through base's form limits; after "Senden" back to the list with base's toast "Gesendet · Rückgängig" and its `HintAction` to the undo), texts in one block marked "slice F", CSS from `docs/mockups/compose.html` (`mc-*` rules of `mail.css`) in one block of `src/Mail/Assets/app.css` marked "slice F".
- The person's own actions are `[NoTool]`: the AI sends only through C's proposals.
- Address checks without a new package: no CR or LF in any header field, one `@`, at most 100 recipients.
- Tests (FakeMailServer): Undo within 10 s sends nothing; after the delay exactly one mail is sent and the row is gone; nobody can undo or see another person's outbox; a header with CR/LF is refused; reply fills recipient, `Re:` subject and the quote; a draft goes to `SaveDraftAsync`.

F2 (star, read, archive, move, trash, restore, delete for good, with Undo) **built** on the list pages and on the reading page (branch `next-idle-organize`, not merged into `dev`): services `ArchiveMail`, `MoveMail`, `TrashMail`, `RestoreMail`, `DeleteForever`, `SetRead`, `SetStar`, `UndoOrganize`, `ResolveRows` and `ResolveMails` in `src/Mail/Service/Organize/`, migration 015 (`mail_undo` and the list row's `row_id`), the selection in the page pill and the row menu on `MailTable`, the actions on `MailPage`, the posts `/mail/act` and `/mail/undo`. `Logic/Organize/Organizer.cs` is the one way anything moves, flags or deletes mail, by its Gmail id (DECISIONS 36, 40). Deleting for good is switched off (DECISIONS 41). **Not built:** a "Leeren" button for the trash.

## Mail in base's search (base/docs/PLAN-SEARCH.md; Mail comes last there)

- One kind `mail.message`, fed live: Gmail's search at the provider for words, the header cache for `query`.
- Fields: `from` (text, filter), `subject` (text), `date` (date, filter, sort), `folder` (enum, filter), `unread` (bool, filter), `starred` (bool, filter), `attachments` (bool, filter). No text field beyond the 200-character snippet as `line`.
- `transient`: yes (answers are never kept by the AI). `href`: the thread page. Permission `mail.read`; only the person's own mailbox.

## Later slices (the owner looks at the design when he has time; building goes on)

- E · Thread page (S3 page): built (`/mail/{account}/{id}`), with base's locked frame for HTML mail.
- G · Store entry, README, release (S6).
- After G, the features of PLAN section 8, in this order: signature and address suggestions; unsubscribe; send later; important mark and push; documents to Paper (needs Paper's `paper.documents` write) and attachments to Files; invitations; the AI's follow-up and plain-word search (tools for the AI app).

## What base gives, and when (the base chief, 13 December)

- v2.0.1-dev.2: `Transient` on tool answers and the mail icons. v2.0.1-dev.3: `ServiceInfo.NoUndo` (only with `Danger.Dangerous`). v2.0.1-dev.4: `Outbound.ConnectAsync(host, port, rules)`, the host check, and ToolGate without an extra passkey for an approved Dangerous tool (the owner's decision of 13 December: the button is the confirmation).
- The locked frame and the approval card come from the second base chief, without a date yet.
- Plan: after A1, C and D are merged, Mail moves to v2.0.1-dev.4 in one step; then C's tools get `Transient` (reads) and `NoUndo` (send), and A2 builds the connect page on `Outbound.ConnectAsync`.
