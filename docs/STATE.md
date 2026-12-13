# State

Hand-over page. Keep it short (about 5 KB); history goes to `docs/history/`.

**Step S0 (empty app) built on branch `s0-app`, from base template v2.0.0.** Plan: `docs/PLAN.md` section 6.

- The app starts and shows the six places (Posteingang, Entwuerfe, Gesendet, Ordner, Markiert, Papierkorb) as base's empty pages, and the settings page (base's areas and the AI switch).
- PC: all six in the side menu, settings at its foot. Phone: pill with four places and "Mehr" (Markiert, Papierkorb), settings behind the person menu.
- Permissions: `mail.read`, `mail.write` (roles member, viewer). No tables yet (migration `001_mail.sql` is a stub).
- No own look yet: only base's parts. The mockups in `docs/mockups/` were reworked on 13 December; the owner looks at the design when he has time, building goes on.
- Slice A1 (branch `s1-connection`): `MailKitServer` (IMAP 993 TLS, SMTP 465 TLS or 587 StartTls, MailKit 5.1.0), `MailServerFactory` (opens a person's mailbox from `mail_account`; the app password is sealed with SecretBox and opened only inside the factory) and `AccountStore` (migration `002_account.sql`), registered in `MailHost.cs` in the block "slice A". Certificates are always checked; only test code passes `MailServerOptions` to accept GreenMail's self-signed one. Tests in `tests/Mail.Tests/Mailbox/` (the GreenMail ones skip without Docker). Not yet: connect page and services, host check (A2, waits for base).
- Not there yet: mailbox connection page, sync, thread, compose, tools for the AI (steps S1 to S5).
- Check: `base/tools/check.sh` (through `devq`). Quick check: build and tests green; file rule SVC-01 is red until the first slice brings `Data/` and `Service/`.
- Ready for release: no. Waits for base's host check and locked frame (no stopgaps), and slices S1 to S6.

## Where it stands (13 Dec, evening; stopped until midnight on the coordinator's order)

- On `dev`: S0 (empty app on base v2.0.0), the shared contract `IMailServer` with its fake, the exact plan `docs/SLICES.md`.
- Four slice branches, pushed, built by Sonnet, **none checked yet** (their quick checks were withdrawn from devq unrun): `s1-connection` (A1: MailKit server, factory, sealed account store; 4 commits), `s5-tools` (C: tools and proposals; 4), `s2-inbox` (D: sync and inbox list; 6), `s4-compose` (F1: compose, drafts, send with Undo; 7). Worktrees in `.worktrees/` (ignored).
- Next: one quick check per branch through devq, a review of A1 and C (keys, approvals), merge A1, C, D, F1 into dev, then the move to base v2.0.1-dev.4 (Transient, NoUndo, `Outbound.ConnectAsync`, no extra passkey) and A2 (connect page).
- Mockups reworked (no bell, no texts under elements, Outlook blue, a group approval card) on branch `wip-mockups-rework` (WIP): the phone picture of compose is not right yet (the recipient chip sits above its line at 375 px). Take pictures with `docs/mockups/shots.sh` through devq.
- All five branches are unchecked work (WIP): never merge one without its quick check and a look at its diff.
- Open owner questions: none. Running deploys: none.
- Only on the old PC: nothing needed (the worktrees' check logs only). No keys or access were set up for Mail.
- Ready for release: no.
