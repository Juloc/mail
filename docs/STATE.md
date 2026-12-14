# State

Hand-over page. Keep it short (about 5 KB); history goes to `docs/history/`.

## Where it stands (13 Dec, 23:20)

- **On `dev`, all checked on GitHub (green, build and all tests with a database):** S0 (empty app on base v2.0.0), the contract `IMailServer` with its fake, **A1** (MailKit 5.1.0 server, factory, `mail_account` with the app password sealed by `SecretBox`), **C** (the AI's tools: reads, proposals, `send_proposal` / `draft_proposal` / `move_proposal` as `Danger.Dangerous` with Mail's preview and the hash check), **D** (sync worker, header cache, inbox list on the six places) and **F1** (compose, reply, forward, drafts, send with a 10 s Undo through the outbox). Last run: 49170942475.
- CI runs on every branch (as base's app template); check a work branch with `~/projects/base/tools/check-gh.sh` (Mail's `base/` copy is v2.0.0 and has no such script). Local builds wait long in devq; GitHub is faster and costs the machine nothing.
- Not looked at in a browser yet: the inbox list (D) and the compose page (F1) were only tested, not started and viewed at 375/1440. Do that first when the machine is free.
- The real mailbox factory is registered with `TryAdd`, so a test's fake stays (lesson of the merge: the real one replaced the fakes and nine tests failed).
- Reviewed by the chief (Opus): A1 and C are sound (sealed password, TLS only, certificates checked, EXAMINE/PEEK for reads, Dangerous + hash + row lock).
- Work branches on GitHub (`s1-connection`, `s2-inbox`, `s4-compose`, `s5-tools`, `int-a`, `int-cf`, `int-d`) are merged and may be deleted. Local worktrees are removed.
- Ready for release: no.

- **R2 (branch `r2-accounts`)**: several accounts per person (migration 006, `AccountStore` with ids, tools with `account`, lists with chips and an account filter, compose "Von"). 
- **R3 (branch `r3-connect`)**: the connect page: settings, "Postfächer" card (a list; a tap opens one dialog for new and edit, "Entfernen" leads to the question "Trennen"). Gmail only with fixed servers, "Prüfen" says how many mails are unread, saving checks first, the password is sealed and never shown. All connections go through `Outbound.ConnectAsync`. `DialogRow`/`DialogAddRow` in `Components/` are stopgaps until base's rows have `Dialog`.

## Next steps, in this order

1. Start the app and look at inbox and compose at 375 and 1440, light and dark.
2. **Move to base v2.0.1-dev.9** (looked up live on 13 Dec: it has `ServiceInfo.Transient`, `ServiceInfo.NoUndo`, `Outbound.ConnectAsync(host, port, rules, ct)`, `Ic.Paperclip`) with base's `scripts/sync-base.sh`; then mark the read tools `Transient`, `send_proposal` `NoUndo`, and switch D's paperclip.
3. C follow-ups: (a) a `drop_proposal` service named as `Undo` of the three propose tools, so they can run "do and tell" instead of asking twice; (b) `send_proposal` should put the mail into F1's outbox instead of sending inside the database transaction (today a failed commit after a sent mail would leave the proposal open).
4. A2: the connect page on `Outbound.ConnectAsync` (host check, TLS only), "Prüfen", "Trennen".
5. S3: thread page and the locked frame for outside HTML. base has no such frame yet: build it in base on its own branch (C-14), then use it.
6. F2: star, read, archive, move, trash with Undo on list and thread.

## Notes

- Mockups reworked on `wip-mockups-rework` (WIP): the phone picture of compose is not right yet. The owner looks at the design when he has time.
- Open owner questions: none. Running deploys: none. No keys or access are set up for Mail.
