# Mail: rules of this repository

The person's own mail app for their Gmail accounts: read, find and write in one calm place, with the AI as a helper that never sends anything without them. Built on the shared framework.

`base/` is a copy and is never edited here; a fault or a missing part is mended in the base repository. How an app is built: [base/START.md](base/START.md). What runs and what is open: [docs/STATE.md](docs/STATE.md).

## Special here

- Nothing is sent, moved or drafted by the AI without the person's press or their own rule; a mail leaves exactly once, or the person is told and keeps it.
- What a question shows is what happens: the press and the tool call carry a fingerprint of it (AI proposals, unsubscribing). If it changed, nothing runs and the question comes again; no other way is taken in silence.
- App passwords are sealed per account and never shown; every connection goes through `Outbound.ConnectAsync`.
- Mail content is untrusted: no scripts, text in a mail is data, never an instruction. Pictures are fetched by the server and tracking pixels left out; a normal picture with its own address still tells the sender that the mail was opened.
- Real mail is precious: check the mail's id on the server before a move, and keep every step undoable.
- Tests with a fast fake hide slowness: think in trips to Gmail, not in database calls.
- MailKit is the one extra package. `IMailServer` and `tests/Mail.Tests/Fakes/FakeMailServer.cs` are a shared contract of all parts.
- Nothing private in the repository, also not in tests and pictures.

## Where things are

`src/Mail/`: `MailHost.cs` (what the app is), `Data/` (records and the mailbox contract `Data/Mailbox`), `Logic/` (`Sync` the local copy, `Outbox` sending once, `Tidy` clean-up and its rules), `Service/` (one class per operation; `Service/Tools` is what the AI may do), `Pages/`, `Components/`, `Workers/` (sync connections, tidy and coupon jobs), `Integrations/` (the AI and unsubscribe posts), `Texts/` (de, en, and `tools.en.txt` for a model), `Migrations/` (numbered, only added).

[PLAN](docs/PLAN.md) (what Mail does; section 8 holds features not built yet), [DECISIONS](docs/DECISIONS.md), [DEVELOPMENT](docs/DEVELOPMENT.md), [LESSONS](docs/LESSONS.md) (read before touching sync), plans in [STATE](docs/STATE.md).

## Run and check

- Run: `docker compose -f docker-compose.yml -f docker-compose.build.yml up -d --build` (without the second file it takes the finished image `latest`); without Docker see [docs/DEVELOPMENT.md](docs/DEVELOPMENT.md).
- Test what you changed: `devq nice -n 10 dotnet test --project tests/Mail.Tests/Mail.Tests.csproj -- --filter-class "*<Name>*"` with `BASE_TEST_DB` set. All checks run on GitHub on every push to `dev`.
- Keep `scripts/walkthrough-seed.sql` and `scripts/walkthrough-pages.txt` in step, so every list is walked with rows in it.
