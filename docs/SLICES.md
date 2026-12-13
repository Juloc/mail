# Slices: the exact build plan

The chief (Opus) plans each slice here before a Sonnet builder starts it (the owner's order of 13 December: plan exactly, so the builders build fast). No stopgaps and no copies of base parts: what base lacks goes to the base chief, and the slice waits for base's tag (the owner's rule of 13 December). One builder per slice, one branch each, no two slices on the same files. Every slice branches off `dev` after S0 is merged. Builds and tests only through `devq` with `nice -n 10`.

Base: v2.0.0 (960cb71). Data: PostgreSQL through `c.Tx` / `c.Sql` inside services, numbered SQL files in `src/Mail/Migrations/`. Tests: xUnit v3 with the template's `AppKit`.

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

## Later slices (need the owner's yes on the reworked mockups first)

- D · Sync and inbox list (S2): a `BackgroundService` per connected person, cache table of headers, the inbox page.
- E · Thread page (S3 page) with the frame endpoint from B.
- F · Compose, reply, forward, 10 s send with Undo, archive/move/trash/star with Undo (S4).
- G · Store entry, README, release (S6).

## Open points for base (send to the base chief together, C-26)

- `Transient` on tool answers is not in v2.0.0: the AI keeps treating every Mail tool as transient until it lands.
- Checked in base v2.0.0 (`ToolGate.Decide`): an approved Dangerous tool still needs a fresh second factor (passkey) each time; a Routine tool can be covered by a chat's yes. The owner's rules are "each one after my press" and "the button is the confirmation, no repeated prompts": these clash. Question to the owner (with the mockup pictures); slice C waits for that one point and builds the rest.
