# State

As of 30 Dec 2026.

## What runs

- Newest dev version: v0.1.0-dev.34. No stable release yet.
- Several Gmail accounts and mailboxes at any other IMAP/SMTP server (on `feat/other-mailboxes`, not yet in `dev`), sync, conversations, writing and sending, address suggestions, coupons, AI tools, unsubscribing and "Aufräumen" (clean up with rules and undo).

## Kept texts (DECISIONS 74)

- Table `mail_text` holds the sealed texts. Its content is fetched again from the mailbox, so a dump may leave it out (`pg_dump --exclude-table-data=mail_text`). The key is base's `secret.key` in the data folder, not in the database.
- Size measured with 30,000 made-up mails of 33 kB text and HTML each: 975 MB raw, 405 MB packed, 441 MB table with indexes, so about 15 MB per 1,000 mails; random words pack worse than real mail. Filling at 300 MB a day and mailbox.
- Not seen yet: old mails deleted for good in another program stay in Mail's copy beyond the newest 200 of a folder, and their texts with them.

## Open

- Try a mailbox at another server on real mail (Netcup): nothing was run against a real provider, only GreenMail, Dovecot and fakes.
- Improve "Aufräumen" on real mail.
- Load pictures privately.
- Row actions on hover and right click, sign-in codes and search suggestions (decisions 71 to 73) are on `feat/list-hand`, not in `dev`.
- From `docs/PLAN.md` section 8, not built: a signature, attachments to Files, documents to Paper, push for important mails, calendar invitations.
- Errors of Gmail that are passed over should each leave a warning line (`Logic/Organize/Organizer.cs`, `Data/Mailbox/MailKitServer.cs`).
- Long files to split: `Data/Mailbox/MailKitServer.cs` (sending out), `Logic/Organize/Organizer.cs` (move and take back), `Pages/Tidy/TidyMailsPage.cs` (the dialogs).
- Owner question: may the app ever delete mail for good (DECISIONS 41)?

## Known faults and gaps

- A folder the server refuses waits 1 h, doubling up to 1 day.
