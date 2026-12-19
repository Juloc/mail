# Lessons

What went wrong in this app, so it happens once (DOC-06). Three lines each: what happened, why, what prevents it now. Read this and `base/LESSONS.md` before work. Nothing private (SEC-06).
- **The real mailbox factory replaced the tests' fakes after a merge** (13 Dec): MailHost registered it after the test hook, so nine tests failed. *Prevents it:* the app registers replaceable services with `TryAdd`.
- **The store entry never reached the repository** (14 Dec): `.gitignore` ignored every `install.json`, and the commit was not compared with `git status` before. *Prevents it:* `!store/install.json` in `.gitignore`; look at `git show --stat` after a commit of new files.
- **The first image push was refused** (14 Dec): ghcr answered `denied` for the manifest of a brand-new package; a rerun of the failed job went through. *Prevents it:* on a first publish, rerun once before looking for access settings.
- **dev was red for 15 minutes** (19 Dec): a page fix went straight onto dev, and a test still looked for a text the fix removed. *Prevents it:* before a page change goes to dev, grep the tests for the texts and keys it removes, or send it through a branch and `check-gh.sh`.
- **A cross-app action was built twice** (19 Dec): Mail got its own "task from a mail" door to To-Do, while the central AI could already do it with `mail_read_mail` and `todo_add_item`; it was removed again. *Prevents it:* before building an action that spans two apps, check whether the central AI can already do it with both apps' tools (C-14).
