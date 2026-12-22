# State

Hand-over page. Keep it short (about 5 KB); history goes to `docs/history/`.

## Where it stands (15 Dec)

- **On `dev`, green on GitHub (run 49374330585):** S0, A1, C, D, F1 (see `docs/history/` and DECISIONS) plus stage R of PLAN section 9:
  - **R1** base v2.0.1-dev.13 (now **dev.27**, branch `r4-look`); read tools `Transient`, `send_proposal` `NoUndo`, paperclip icon.
  - **R2** several Gmail accounts per person (migration 006, tools with `account`, chips and filter, compose "Von"); a reply goes out from the account of the mail answered (`replyTo`), else `mail.account_needed`.
  - **R3** Einstellungen › Postfächer: Gmail only, fixed servers, "Prüfen", saving checks first, password sealed per account, all connections through `Outbound.ConnectAsync`. `DialogRow`/`DialogAddRow` in `Components/` are stopgaps until base's rows have `Dialog`.
  - **R5** `store/install.json` and `release.yml`; dev tag **v0.1.0-dev.1** published, image `ghcr.io/juloc/mail:0.1.0-dev.1` public. Mail is in docker-app's `catalog/sources.json`; the catalog is published on the home server (14 Dec); Mail 0.1.0-dev.1 is installed from the store and runs on the home server (reach internet, signed in through JulOS); the owner adds his Gmail accounts himself.
- **R4 (15 Dec, branch `r4-look`):** looked at inbox and compose at 375 and 1440, light and dark, with made-up headers in the walkthrough seed. Fixed: a New mail action (head button wide, + in the top bar on a phone), sender shows the name only, rows with a clip stay one line, From has a fixed width, the compose text field is tall (base's `InputClass` misses textareas, decision 22), Send has the send icon. Walkthrough: 0 faults besides the clip cut by the ellipsis (report only).
- **Sync is live on the home server** (v0.1.0-dev.5): all folders complete or backfilling, no refusals, about 4570 headers on 15 Dec.
- Ready for release: no.

- **Sync (15 Dec, branch `sync-newest`):** newest 500 first, then backfill 500 a round per folder until complete (migration 007 empties the cache once); one failing folder no longer stops the round; failures log step, code and folder role. Not yet seen against the real Gmail.

- **19 Dec (v0.1.0-dev.7, not deployed yet):** a good "Prüfen" saves the mailbox at once; every failed post of the mailbox dialog and of compose shows the form again with what was typed (the password is typed anew, base's NoEcho). The AI's `list_folders` and `list_mail` read the cache; live Gmail calls stop after 10 s with `mail.slow`. Cause found on the server: every tool opened Gmail live and the AI app gave up after 15 s (Caddy 499), shown to it as "source cannot be reached".

- **19 Dec (branch `s0-sync-honest`):** the mailbox list shows "abgeglichen {date}" (newest `mail_sync.synced_at`) instead of only the last manual check; a sync round reconnects once after a folder killed the connection (`SyncRound.RunAsync` `reopen`), so the next folders still sync.

- **19 Dec (v0.1.0-dev.8, KI-Mail S1):** per mailbox the AI's cleaning up is `auto`, `review` or `off` (default; migration 009, settings field "Aufräumen durch die KI", decision 25); `propose_move` and `move_proposal` refuse at `off`, targets must be folders of the account in the cache; `list_folders` tells the level. The auto worker is S2, not built.

- **19 Dec (v0.1.0-dev.8, KI-Mail S2):** the `TidyWorker` (hourly, `TidyRound`) sorts new inbox mail into existing labels for mailboxes on `auto` (moves) or `review` (proposes), watermark per account, 8 AI calls a day, headers only (migration 010, decision 26); page `/tidy` "Aufräumen" with Verschieben, Verwerfen, Rückgängig. Not looked at in a browser yet.

- **19 Dec (v0.1.0-dev.8, KI-Mail S3):** the `CouponWorker` (hourly, `CouponRound`) reads new mail of a chosen label and, optionally, Gmail's tab "Werbung" and the AI lists coupons and points (code only if verbatim in the mail; 15 mails a round, 4 calls a day, 3000 characters; migration 011, decision 27); `CouponExpiry` drops expired ones and reminds once 3 days before; page `/coupons` "Gutscheine" with "Erledigt". "Mail öffnen" searches the list until the thread page exists. Not looked at in a browser yet.

- **19 Dec (KI-Mail S4, removed for dev.10):** `mail_make_task` and the Mail→To-Do door are gone again: the central AI makes a task with `mail_read_mail` and `todo_add_item` (DECISIONS 28).

- **19 Dec (dev, after dev.8): a save without a new address or password no longer asks Gmail (it looked hung); spam, "Wichtig" and "[Gmail]" are no labels any more (DECISIONS 30).**
- **19 Dec (v0.1.0-dev.8, KI-Mail S5):** `mail_digest` hands the AI a compact morning picture from the cache (new and unread inbox mail, tidy proposals, coupons expiring within 7 days; no Gmail call; decision 29).

- **22 Dec:** the store's stack sets `BASE_PROXY_TRUSTED: caddy` (DECISIONS 33). The owner chose the look from the plan mockups (DECISIONS 31, 32); build order: base `Column.PhoneOrder` → phone inbox; base locked frame → thread page; F2 with `set_read`/`set_star`; base file field and floating window → compose as a window; then the missing tools.
- **22 Dec (branch `fix/move-right-mail`, from the live v0.1.0-dev.10):** the automatic clean-up and `move_proposal` check the Gmail id before they move, and the sync reads a folder again when the server gave it new numbers (DECISIONS 36).

- **22 Dec (branch `f2-organize`, F2, not merged):** archive, move, trash, restore, delete for good, read and star from the lists (pill selection and row ⋮) with the toast's Undo, and the same as tools (`archive_mail`, `move_mail`, `trash_mail`, `restore_mail`, `delete_forever`, `set_read`, `set_star`, `undo_organize`; DECISIONS 34). Mails are found on the server by their id before anything changes them, Undo says how many it took back, `trash_mail` and `delete_forever` name the mails on the approval card, archive is for the inbox only. Not looked at in a browser yet, not yet run against a real server with a UIDVALIDITY change; the sync itself still ignores UIDVALIDITY; the thread page's actions wait for the base part.

- **22 Dec (branch `tool-gaps`, not merged):** every action of a person except typing the app password is an AI tool now (DECISIONS 35): `read_tidy`, `apply_tidy`, `undo_tidy`, `read_coupons`, `finish_coupon`, `reopen_coupon`, `undo_send`, `drop_proposal`, `undo_move_proposal`, `check_mailbox`, `set_mailbox_options`, `undo_mailbox_options`, `remove_mailbox`, `read_thread`; `draft_proposal` and `move_proposal` are routine (no move into the trash). Migration 014 (F2 has 013).

## Next steps, in this order

1. **R6:** Mail runs (v0.1.0-dev.2, Embeddable for the JulOS window). The owner connects his accounts himself. On 14 Dec he chose (in the coordinator's chat) to connect the AI now, accepting that mail texts stay in AI chats until the AI app honours `_meta.transient`; the AI chief connects it. Check that the AI finds a mail by a plain question.
2. C follow-ups: `drop_proposal` as `Undo` of the propose tools; `send_proposal` through the outbox instead of inside the transaction.
3. S3 thread page and the locked frame (in base first, C-14); F2 star/read/archive/move/trash; then the features of PLAN section 8.

4. **The activity ring in base** (the owner's wish, 15 Dec: avatar top right with a progress ring in every app). The base chief wants Mail's chat to build it in base on its own branch from base's dev (C-14), after base dev.25/26 land: `Activity.Report(person, key, label, done?, total?)` / `Clear`, in memory, dropped after 2 min, pushed over `/api/live`; the avatar gets the ring (determinate or spinning), a tap opens the person menu with "Running now"; decision 470 holds (the ⋮ stays); labels are text keys plus numbers. The base chief shows the owner a picture before merging. Then Mail's sync reports to it.

## Notes

- Mockups reworked on `wip-mockups-rework` (WIP): the phone picture of compose is not right yet. The owner looks at the design when he has time.
- Sync: a folder the server refuses (IMAP NO) waits 1 h, doubling, up to 1 day (decision 21); NonExistent folders are not listed.
- Open owner questions: none. Running deploys: Mail 0.1.0-dev.5 on the home server (15 Dec). No keys or access are set up for Mail.
