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

**Slice C (tool door, branch `s5-tools`), built, quick check below.** Ten tools, all `Main`: reads `list_folders`, `list_mail`, `search_mail`, `read_mail` (markSeen false, no attachment bytes); proposals `propose_send`, `propose_draft`, `propose_move` (a row of `mail_proposal`, migration 003; answer id and hash); runs `send_proposal`, `draft_proposal`, `move_proposal` (`Danger.Dangerous`, each with a `[NoTool]` preview service that shows the whole mail or every mail of the group). Hash: `sha256:` + hex of the canonical payload (decision 12). Code: `src/Mail/Service/Tools/`, `src/Mail/Logic/ProposalStore.cs`; texts in `Texts/tools.en.txt` and the block "slice C" of `de.txt` and `en.txt`; tests in `tests/Mail.Tests/Tools/`. The mailbox is asked for through `IMailServerFactory` at call time, so `MailHost.cs` is untouched; slice A registers the real factory, with `TryAddSingleton` so a test's fake stays. Limits: no tool drops a proposal yet; a group move over several folders is not atomic. Waits for the owner's answer on the second factor of an approved Dangerous tool (SLICES, open points).
