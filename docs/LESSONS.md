# Lessons

What went wrong in this app, so it happens once (DOC-06). Three lines each: what happened, why, what prevents it now. Read this and `base/LESSONS.md` before work. Nothing private (SEC-06).
- **The real mailbox factory replaced the tests' fakes after a merge** (13 Dec): MailHost registered it after the test hook, so nine tests failed. *Prevents it:* the app registers replaceable services with `TryAdd`.
