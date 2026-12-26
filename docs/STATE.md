# State

Hand-over page. Keep it short (about 5 KB); history goes to `docs/history/`.

## Where it stands (22 Dec)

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
- **22 Dec (branch `next-idle-organize`, from `read-page`, not merged into `dev`):** everything after the reading page in one. The conversation page `/mail/{account}/{id}` (DECISIONS 39); the inbox watcher beside the slow round (37); organizing mail by Gmail id on the lists, the reading page and as AI tools (34 to 36, 40); deleting for good switched off (41); lists sort by arrival (42). Migrations 015 (organize), 016 (option undo), 017 (arrival); 013 and 014 are live and unchanged. Open: a forward takes no files along; a move out of All Mail or the trash, reading and storing Gmail's labels, IDLE and the search by mail id have not run against the real Gmail; not looked at in a browser.
- **22 Dec (branch `wide-view`):** list beside the opened mail from 1280 px (DECISIONS 46). Not looked at in a browser.
- **22 Dec (branch `inbox-table`, from `next-idle-organize`):** the lists use base's FilterBar and the approved columns (DECISIONS 44). Not looked at in a browser; the live part swaps the table, and base's FilterBar.js does not watch the new bar, so after new mail came the bar applies by its button until a reload (to base).

- **23 Dec (branch `fast-gmail`, not merged):** ready connections, opening in few questions, memory for texts, marking after the page, a search over all accounts at once with the copy (DECISIONS 47). Measured against the test server only (`Speed/SpeedTests`), not against the real Gmail; not looked at in a browser.

- **23 Dec (branch `round-14`, from `fast-gmail`, not merged):** kept connections per account, sorting by the headers, the account tag, the colour, lighter list pages, the writing window, the tools' `GoesOut` (DECISIONS 48 to 53). Looked at with made-up mail at 375, 1440 and 2560. Not done: a phone shows no headers (base), so no sorting there; the column widths jumping back was not reproduced; the window's first cursor stands in "Von", not in the text. Not run against the real Gmail.

- **23 Dec (branch `round-14`):** the writing window as approved, replies threaded by header, the quote line in the person's language, the account tag fits its column (DECISIONS 55, 56; 52 is replaced by base's `Badge.Fit`). `base/` is an interim copy of base `feat/window-fit`: sync again at the tag.

- **23 Dec (branch `menu-b`, from `round-14`):** menu B and round 15 (DECISIONS 57, 58). `base/` is an interim copy of base `feat/row-menu` (with `feat/window-fit`): sync again at the next tag. Open: the long search of the comparison (point 11) was not reproduced.

- **23 Dec (branch `menu-b`):** page numbers on every mail list and endless scrolling (DECISIONS 59). `Components/MailRows.js` is not looked at in a browser; to base: page numbers for `Table` and `SplitList`, and a live part that keeps a numbered list's rows.

- **24 Dec (0.1.0-dev.20):** list page and reading page share one column as the accepted draft (DECISIONS 62). base v2.0.1-dev.99.

- **25 Dec (0.1.0-dev.22):** base v2.0.1-dev.123 (back means back, decision 1061). What a step on mails answers goes `PageResult.Onward`: the page knows the next mail, and base would lead back to the one that just left.
- **24 Dec (0.1.0-dev.21):** one row per conversation (DECISIONS 63), migration 026 (an index only). Not run against the real Gmail; going back to dev.20 on a filled database not tried.

- **26 Dec (0.1.0-dev.23, branch `tidy-3`, not merged):** "Aufräumen" (DECISIONS 64, 65) with search, unread and order over a group's mails, the first mail written by the server, the lists' field "Sortieren", the line that says why the AI cannot work. Tests of Tidy, Inbox, Places, Tools and the page budgets green; `base/tools/check.sh`, the walkthrough, a browser (375 px and wide), the real Gmail and a real hub not run.

## Next steps, in this order

1. **R6:** Mail runs (v0.1.0-dev.2, Embeddable for the JulOS window). The owner connects his accounts himself. On 14 Dec he chose (in the coordinator's chat) to connect the AI now, accepting that mail texts stay in AI chats until the AI app honours `_meta.transient`; the AI chief connects it. Check that the AI finds a mail by a plain question.
2. Look at the reading page's actions at 375 and 1440 px, then merge `next-idle-organize` into `dev` (the chief's call).
3. The features of PLAN section 8. To base: a way to leave a `[Tool]` out (`HiddenTools`, DECISIONS 41).

4. **The activity ring in base** (the owner's wish, 15 Dec: avatar top right with a progress ring in every app). The base chief wants Mail's chat to build it in base on its own branch from base's dev (C-14), after base dev.25/26 land: `Activity.Report(person, key, label, done?, total?)` / `Clear`, in memory, dropped after 2 min, pushed over `/api/live`; the avatar gets the ring (determinate or spinning), a tap opens the person menu with "Running now"; decision 470 holds (the ⋮ stays); labels are text keys plus numbers. The base chief shows the owner a picture before merging. Then Mail's sync reports to it.

## Notes

- Mockups reworked on `wip-mockups-rework` (WIP): the phone picture of compose is not right yet. The owner looks at the design when he has time.
- Sync: a folder the server refuses (IMAP NO) waits 1 h, doubling, up to 1 day (decision 21); NonExistent folders are not listed.
- Open owner question: does the first live version delete mail for good (DECISIONS 41)? Running deploys: Mail 0.1.0-dev.5 on the home server (15 Dec). No keys or access are set up for Mail.
- **24 Dec (branch `next-18`):** base v2.0.1-dev.94; the interim copy of the picture parts is gone, `OutsidePictures` and `LockedFrame` come from base. The lists filter with base's `FilterBar` only.
