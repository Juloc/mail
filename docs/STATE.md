# State

As of 30 Dec 2026.

## What runs

- Newest dev version: v0.1.0-dev.34. No stable release yet.
- Several Gmail accounts and mailboxes at any other IMAP/SMTP server (on `feat/other-mailboxes`, not yet in `dev`), sync, conversations, writing and sending, address suggestions, coupons, AI tools, unsubscribing and "Aufräumen" (clean up with rules and undo).

## Open

- Try a mailbox at another server on real mail (Netcup): nothing was run against a real provider, only GreenMail, Dovecot and fakes.
- Owner question: at another server nobody confirms a sender, so pictures from outside come on a press there (DECISIONS 68). Should they come by themselves as with Gmail?
- Improve "Aufräumen" on real mail.
- Load pictures privately.
- From `docs/PLAN.md` section 8, not built: a signature, attachments to Files, documents to Paper, push for important mails, calendar invitations.
- Errors of Gmail that are passed over should each leave a warning line (`Logic/Organize/Organizer.cs`, `Data/Mailbox/MailKitServer.cs`).
- Long files to split: `Data/Mailbox/MailKitServer.cs` (sending out), `Logic/Organize/Organizer.cs` (move and take back), `Pages/Tidy/TidyMailsPage.cs` (the dialogs).
- Owner question: may the app ever delete mail for good (DECISIONS 41)?

## Known faults and gaps

- A folder the server refuses waits 1 h, doubling up to 1 day.
