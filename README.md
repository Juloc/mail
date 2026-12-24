# Mail

Your own mail app: read, find and write your mail in one calm place, with your AI as a helper that never sends anything without you.

![Inbox](docs/mockups/shots/inbox-1440-light.png)

## What it does

- **Your mailbox, on your own server.** Connect your Gmail with an app password; it is stored encrypted and never shown again.
- **A quiet inbox.** Unread, starred and with attachments at one tap; search across your whole mailbox.
- **Conversations, not single mails.** A reply sits under the mail it answers.
- **Safe reading.** Mails cannot run scripts. Pictures show by themselves, fetched by your own server so the sender never meets your device; tracking pixels are left out, and a suspicious mail keeps its pictures back until you ask. A picture with a personal address can still tell the sender that the mail was opened.
- **Pictures of new mail wait on your server.** For a new inbox mail of a confirmed sender they are fetched a few minutes after it arrives, so opening it later tells the sender nothing; they are kept encrypted for 14 days (backups of your server may hold them longer).
- **Undo.** Archive, move and even send can be taken back for a few seconds.
- **Your AI helps, you decide.** It sums up your new mail and writes replies; each send, move and draft waits for your press.

![Thread on a phone](docs/mockups/shots/thread-375-dark.png)

## Install

Mail is installed from the store of JulOS (the Docker-App store): open the store, choose Mail, press Install. Then open Mail, go to Settings › Connections › Mailbox, make an app password at Google (Google account › Security › App passwords) and type it in.

## More

- [How it works and what is kept](docs/PLAN.md)
