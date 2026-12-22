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
- **22 Dec (v0.1.0-dev.11, live):** the automatic clean-up and `move_proposal` check the Gmail id before they move, and the sync reads a folder again when the server gave it new numbers (DECISIONS 36).

- **22 Dec (v0.1.0-dev.12, live):** a mail leaves exactly once or the person is told and keeps it (DECISIONS 38, migration 014).
- **22 Dec (branch `read-page`, not merged):** a tap on a mail in any list opens its conversation (`/mail/{account}/{id}`): every mail open, newest first by arrival, archived ones too, files as downloads, reply/forward by the mail's id, mails shown are marked read. HTML mails are in base's `LockedFrame`, "Bilder laden" for one mail. A security review's findings are closed (DECISIONS 39). Open: the inbox list still sorts by the Date line (a mail dated far ahead stands on top), and so does the pick of the ten newest inside a trash or draft conversation; a forward takes no files along (the compose page says so). Not looked at in a browser; the search by mail id has not run against a real server with ids (Gmail or Stalwart).
- **22 Dec (branch `join-organize-tools`, not merged into `dev`):** the hotfix `fix/move-right-mail`, F2 (`f2-organize`) and the missing AI tools (`tool-gaps`) in one. Lists: archive, move, trash, restore, delete for good, read and star with Undo (DECISIONS 34). Every action of a person except typing the app password is an AI tool (DECISIONS 35). Every move, flag and delete names the mail by its Gmail id, half a success is told as one (DECISIONS 36). Migrations 013 to 015. Not looked at in a browser, not run against a real server with a UIDVALIDITY change; the hotfix is meant to ship on its own first.
- **22 Dec (branch `organize-safe`, from `join-organize-tools`, not merged):** a review's faults in organizing mail are closed (DECISIONS 34, 36): archive finds All Mail on the server, the clean-up never moves back what the person brought into the inbox, the list tools and `propose_move` take mail ids instead of UIDs, a lost answer is found again with its Undo, Gmail's labels come back with an Undo, gone rows are counted, Gmail's trash is only the `\Trash` folder. Migration 014 changed (not live). Not run against real Gmail: the label calls and moves into All Mail; not looked at in a browser.

- **22 Dec (branch `inbox-idle`, from `join-organize-tools`, not merged):** new mail in the inbox at once, one IDLE watcher per account beside the slow round (DECISIONS 37). Not run against the real Gmail; the home server runs without it.

## Next steps, in this order

1. **R6:** Mail runs (v0.1.0-dev.2, Embeddable for the JulOS window). The owner connects his accounts himself. On 14 Dec he chose (in the coordinator's chat) to connect the AI now, accepting that mail texts stay in AI chats until the AI app honours `_meta.transient`; the AI chief connects it. Check that the AI finds a mail by a plain question.
2. C follow-ups: `drop_proposal` as `Undo` of the propose tools.
3. F2 on the reading page; then the features of PLAN section 8.

4. **The activity ring in base** (the owner's wish, 15 Dec: avatar top right with a progress ring in every app). The base chief wants Mail's chat to build it in base on its own branch from base's dev (C-14), after base dev.25/26 land: `Activity.Report(person, key, label, done?, total?)` / `Clear`, in memory, dropped after 2 min, pushed over `/api/live`; the avatar gets the ring (determinate or spinning), a tap opens the person menu with "Running now"; decision 470 holds (the ⋮ stays); labels are text keys plus numbers. The base chief shows the owner a picture before merging. Then Mail's sync reports to it.

## Notes

- Mockups reworked on `wip-mockups-rework` (WIP): the phone picture of compose is not right yet. The owner looks at the design when he has time.
- Sync: a folder the server refuses (IMAP NO) waits 1 h, doubling, up to 1 day (decision 21); NonExistent folders are not listed.
- Open owner questions: none. Running deploys: Mail 0.1.0-dev.5 on the home server (15 Dec). No keys or access are set up for Mail.
