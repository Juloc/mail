# State

Hand-over page. Keep it short (about 5 KB); history goes to `docs/history/`.

## Where it stands (13 Dec, 23:xx)

- **On `dev`:** S0 (empty app on base v2.0.0, six places, settings), the contract `IMailServer` with its fake, the exact plan `docs/SLICES.md`, and since tonight **C** (the AI's tools: reads, proposals, `send_proposal` / `draft_proposal` / `move_proposal` as `Danger.Dangerous` with Mail's preview and the hash check) and **F1** (compose, reply, forward, drafts, send with a 10 s Undo through the outbox). Checked on GitHub (run 49164411109, green; build and all tests).
- CI now runs on every branch (as base's app template), so `base/tools/check-gh.sh` works for work branches. Use the base repository's copy: `~/projects/base/tools/check-gh.sh` (Mail's `base/` copy is v2.0.0 and has none).
- **A1** (`s1-connection`: MailKit server, factory, sealed account store) and **D** (`s2-inbox`: sync worker, cache, inbox list) never compiled: A1 used MailKit 4 calls (`ImapCapabilities.GMailExt1`, `HasFlag`) that MailKit 5.1.0 does not have, plus two nullable errors; D used `Ic.Paperclip` (not in base v2.0.0) and returned a list where a `Result` is expected. Sonnet builders fixed them tonight: see the lines below for their state.
- Review by the chief (Opus) tonight: A1 is sound (password sealed with `SecretBox` bound to the owner, TLS only, certificates always checked, reads with EXAMINE and BODY.PEEK, no secret in logs). C is sound (Dangerous, hash, row lock against a second run).
- Ready for release: no.

## Next steps, in this order

1. Merge A1 and D into `dev` once each is green on GitHub (they touch different files; D works against the fake).
2. **Move to base v2.0.1-dev.9** (looked up live on 13 Dec: it has `ServiceInfo.Transient`, `ServiceInfo.NoUndo`, `Outbound.ConnectAsync(host, port, rules, ct)`, `Ic.Paperclip`) with base's `scripts/sync-base.sh`; then mark the read tools `Transient`, `send_proposal` `NoUndo`, and switch D's paperclip.
3. C follow-ups: (a) a `drop_proposal` service named as `Undo` of the three propose tools, so they can run "do and tell" instead of asking twice; (b) `send_proposal` should put the mail into F1's outbox instead of sending inside the database transaction (today a failed commit after a sent mail would leave the proposal open).
4. A2: the connect page on `Outbound.ConnectAsync` (host check, TLS only), "Prüfen", "Trennen".
5. S3: thread page and the locked frame for outside HTML. base has no such frame yet: build it in base on its own branch (C-14), then use it.
6. F2: star, read, archive, move, trash with Undo on list and thread.

## Notes

- Merged work branches `s4-compose`, `s5-tools`, `int-cf` can be removed (cleanup skill).
- Mockups reworked on `wip-mockups-rework` (WIP): the phone picture of compose is not right yet. The owner looks at the design when he has time.
- Open owner questions: none. Running deploys: none. No keys or access are set up for Mail.
