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
