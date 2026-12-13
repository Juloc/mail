# Slices: the exact build plan

The chief (Opus) plans each slice here before a Sonnet builder starts it (the owner's order of 13 December: plan exactly, so the builders build fast). One builder per slice, one branch each, no two slices on the same files. Every slice branches off `dev` after S0 is merged. Builds and tests only through `devq` with `nice -n 10`.

Base: v2.0.0 (960cb71). Data: PostgreSQL through `c.Tx` / `c.Sql` inside services, numbered SQL files in `src/Mail/Migrations/`. Tests: xUnit v3 with the template's `AppKit`.

## Shared contract (the chief writes it on `dev` before A and C start)

`src/Mail/Mailbox/IMailServer.cs`, namespace `Mail.Mailbox`. One instance per request, made by `MailServerFactory.OpenAsync(MailAccount, string password, CancellationToken)`.

```csharp
public sealed record MailAccount(Guid OwnerId, string Address, string ImapHost, int ImapPort, string SmtpHost, int SmtpPort, DateTimeOffset? CheckedAt);
public sealed record MailFolder(string Id, string Name, string Role, int Unread);           // Role: inbox, drafts, sent, trash, all, starred, label
public sealed record MailHeader(string FolderId, uint Uid, string GmailId, string ThreadId, string From, string Subject,
    DateTimeOffset Date, string Snippet, bool Seen, bool Starred, bool HasAttachments, long Size);
public sealed record MailBody(MailHeader Header, IReadOnlyList<string> To, IReadOnlyList<string> Cc, string? Text, string? Html,
    IReadOnlyList<MailAttachment> Attachments);
public sealed record MailAttachment(string PartId, string Name, string ContentType, long Size);
public sealed record OutgoingMail(IReadOnlyList<string> To, IReadOnlyList<string> Cc, IReadOnlyList<string> Bcc,
    string Subject, string Text, string? InReplyTo, IReadOnlyList<(string Name, string ContentType, byte[] Data)> Files);

public interface IMailServer : IAsyncDisposable
{
    Task<IReadOnlyList<MailFolder>> FoldersAsync(CancellationToken ct);
    Task<IReadOnlyList<MailHeader>> HeadersAsync(string folderId, uint sinceUid, int max, CancellationToken ct);
    Task<IReadOnlyList<MailHeader>> SearchAsync(string gmailQuery, int max, CancellationToken ct);   // X-GM-RAW
    Task<MailBody> BodyAsync(string folderId, uint uid, bool markSeen, CancellationToken ct);        // the AI passes markSeen: false (EXAMINE)
    Task<Stream> AttachmentAsync(string folderId, uint uid, string partId, CancellationToken ct);
    Task MoveAsync(string folderId, IReadOnlyList<uint> uids, string targetFolderId, CancellationToken ct);
    Task SetFlagsAsync(string folderId, IReadOnlyList<uint> uids, bool? seen, bool? starred, CancellationToken ct);
    Task<uint> SaveDraftAsync(OutgoingMail mail, CancellationToken ct);
    Task SendAsync(OutgoingMail mail, CancellationToken ct);
}
```

A fake `FakeMailServer` (in-memory, made-up mails) lives in `tests/` and is used by every slice's tests except A's server tests.

## A · Connection (S1) — branch `s1-connection`, effort high (keys)

- Files: `src/Mail/Mailbox/MailKitServer.cs`, `MailServerFactory.cs`, `HostCheck.cs`, `src/Mail/Service/Connection/{ConnectMailbox,CheckMailbox,DisconnectMailbox,GetConnection}.cs`, `src/Mail/Migrations/001_mail.sql` (table `mail_account`: `owner_id uuid primary key`, `address`, `imap_host`, `imap_port`, `smtp_host`, `smtp_port`, `secret bytea`, `checked_at`), `src/Mail/Pages/Settings/ConnectionPage.cs` (base's standard form, no own CSS), texts, tests.
- The password is sealed with base's `SecretBox.Encrypt(password, ownerId)`; never logged, never returned. `ConnectMailbox` has `StepUp = "mail.connect"`; `DisconnectMailbox` deletes the row.
- `HostCheck` (stopgap, a comment names base, PLAN §6): dotted name, no IP literal, no localhost/.local/.internal/.lan, ports 993 (IMAP) and 465/587 (SMTP) only, every resolved address `PushEndpoint.IsPublic`. Test mode allows `localhost` only behind a test-only option.
- Package: MailKit (the owner's yes of 12 December), newest version looked up live.
- Tests: secret never in logs or responses; wrong password gives a clear error and stores nothing; HostCheck refuses 192.0.2.1, 10.0.0.1, `localhost`, port 143; MailKitServer against GreenMail in a probe container (`--label agent.chat=mail-s1`, removed afterwards): folders, headers, body, move, flags, draft, send.
- Done: tests green through the check script; the connection page at 375/1440 light/dark looked at by the chief.

## B · Safe display (S3 core) — branch `s3-display`, effort medium

- Files: `src/Mail/Display/MailFrame.cs`, `PlainText.cs`, tests. Pure logic, no page.
- `MailFrame.Build(string html, bool loadImages)` returns `(string Document, string Csp)`. The document is served by its own endpoint later with header `Content-Security-Policy: sandbox allow-popups allow-popups-to-escape-sandbox; default-src 'none'; style-src 'unsafe-inline'; img-src data: cid:` (plus `https:` only when `loadImages`); a `<base target="_blank">` and `rel="noopener noreferrer"` on every link; no sanitizer package (DECISIONS 7). The iframe gets `sandbox="allow-popups allow-popups-to-escape-sandbox"`.
- `PlainText.ToHtml(string text)`: escape everything, keep line breaks, make http(s) links with `rel="noopener noreferrer" target="_blank"`.
- Stopgap: a comment names base (base owns the locked frame, PLAN §6).
- Tests: scripts, `on*` attributes, forms, `<meta http-equiv>`, `javascript:` links cannot run (CSP and sandbox in the output); outside pictures blocked unless `loadImages`; plain text escapes `<script>`.

## C · Tool door and proposals (S5 core) — branch `s5-tools`, effort high (approvals)

- Files: `src/Mail/Service/Tools/*.cs`, `src/Mail/Migrations/002_proposals.sql` (table `mail_proposal`: `id uuid`, `owner_id`, `kind` send|draft|move, `payload jsonb`, `hash text`, `created`, `state` open|done|dropped), `Texts/tools.en.txt` entries, tests. Uses `IMailServer` only through the factory.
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
