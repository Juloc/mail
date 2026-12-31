<img src="docs/pictures/icon.svg" width="88" alt="">

# Mail

All your mailboxes in one inbox. It runs on your own server, and it stays quiet.

![The inbox on a computer, with a conversation open beside it](docs/pictures/inbox.webp)

## Read it like a conversation

Everything that belongs together stands on one page, the newest answer on top. You see at once who said what.

<img src="docs/pictures/conversation-phone.webp" width="49%" alt="A conversation on a phone"> <img src="docs/pictures/inbox-phone-dark.webp" width="49%" alt="The inbox on a phone in the dark">

## Get rid of years of newsletters

Mail sorts old mail into piles: newsletters, parcels, sign-in codes. Look at a pile, press once, and it is gone. Changed your mind? For 30 days it all comes back.

![Old mail in piles, ready to be cleared out](docs/pictures/tidy.webp)

## Use the voucher before it runs out

That 10 % code from last month is still in there somewhere. With an AI connected, Mail finds it and reminds you in time.

![Vouchers found in the mailbox, the next to expire on top](docs/pictures/vouchers.webp)

## Let your AI write, you send

Ask your AI what came in today, or let it write an answer. Nothing leaves your mailbox before you press send.

## Install it

Open the store in [JulOS](https://github.com/Juloc/JulOS), choose Mail and press Install. Then add your mailbox under Settings, Mailboxes. Gmail, Netcup and any other provider with IMAP will do.

Without JulOS it needs Docker:

```bash
git clone https://github.com/Juloc/mail.git
cd mail
docker compose up -d --build
docker compose logs app
```

Open `http://localhost:8080` and type in the setup code from the last command.

[What is new](CHANGELOG.md) · [Something is wrong?](https://github.com/Juloc/mail/issues)
