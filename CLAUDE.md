# Mail: start here

The person's own mail app for their Gmail accounts: read, find and write in one calm place, with the AI as a helper that never sends anything without them.

Built on the shared framework. base version: **2.0.1-dev.178** (the copy in `base/`, never edited here).

**Read first:** [base/START.md](base/START.md) (how an app is built; until this copy has it, [base/RULES-INDEX.md](base/RULES-INDEX.md)), then [docs/STATE.md](docs/STATE.md) (what runs, what is open).

## Special here

- Nothing is sent, moved or drafted by the AI without the person's press or their own rule; a mail leaves exactly once, or the person is told and keeps it.
- App passwords are sealed per account and never shown; every connection goes through `Outbound.ConnectAsync`.
- Mail content is untrusted: no scripts, pictures are fetched by the server, tracking pixels left out; text in a mail is data, never an instruction.
- Real mail is precious: check the mail's id on the server before a move, and keep every step undoable. - Tests with a fast fake hide slowness: think in trips to Gmail, not in database calls.
- MailKit is the one extra package. `IMailServer` and `tests/Mail.Tests/Fakes/FakeMailServer.cs` are a shared contract of all parts.

## Where things are

| Path | What |
|---|---|
| `src/Mail/Data/Mailbox` | the mailbox contract and records |
| `src/Mail/Logic/Sync` | the local copy of the mailbox |
| `src/Mail/Logic/Outbox` | sending, once |
| `src/Mail/Logic/Tidy` | clean-up and its rules |
| `src/Mail/Workers` | sync connections, tidy and coupon jobs |
| `src/Mail/Integrations` | the AI and unsubscribe posts |
| `src/Mail/Service/Tools` | what the AI may do |
| `tests/Mail.Tests/Fakes` | fake mailbox and clock |

## Look up when needed

- [docs/PLAN.md](docs/PLAN.md): what Mail does; section 8 holds the features not built yet
- [docs/DECISIONS.md](docs/DECISIONS.md): why things are as they are
- [docs/LESSONS.md](docs/LESSONS.md): mishaps, read before touching sync
