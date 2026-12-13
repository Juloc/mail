# State

Hand-over page. Keep it short (about 5 KB); history goes to `docs/history/`.

**Step S0 (empty app) built on branch `s0-app`, from base template v2.0.0.** Plan: `docs/PLAN.md` section 6.

- The app starts and shows the six places (Posteingang, Entwuerfe, Gesendet, Ordner, Markiert, Papierkorb) as base's empty pages, and the settings page (base's areas and the AI switch).
- PC: all six in the side menu, settings at its foot. Phone: pill with four places and "Mehr" (Markiert, Papierkorb), settings behind the person menu.
- Permissions: `mail.read`, `mail.write` (roles member, viewer). No tables yet (migration `001_mail.sql` is a stub).
- No own look yet: only base's parts. The mockups in `docs/mockups/` were reworked on 13 December; the owner looks at the design when he has time, building goes on.
- Not there yet: mailbox connection, MailKit, sync, thread, compose, tools for the AI (steps S1 to S5).
- Check: `base/tools/check.sh` (through `devq`). Quick check: build and tests green; file rule SVC-01 is red until the first slice brings `Data/` and `Service/`.
- Ready for release: no. Waits for base's host check and locked frame (no stopgaps), and slices S1 to S6.

**Slice F1 (compose, branch `s4-compose`):** `/compose` (new, `?reply=UID&folder=ID[&all=1]`, `?forward=UID&folder=ID`), send with 10 s Undo through `mail_outbox` and `OutboxWorker`, draft to the mailbox. Needs slice A's `IMailServerFactory` in the container (the app starts without it; the worker then idles, draft and reply answer "no mailbox"). Not built: auto-save on leaving, sender name, threading header (the contract has no message id), attachments of a forwarded mail. Attachments need script (base has no multipart form).
