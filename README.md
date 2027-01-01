<p align="center"><img src="docs/pictures/head.webp" alt="Mail: all your mailboxes in one quiet inbox, on your own server"></p>

<p align="center">
  <a href="https://github.com/Juloc/mail/releases"><img src="https://img.shields.io/github/v/release/Juloc/mail?include_prereleases&display_name=release&label=release&color=e85d63" alt="Newest release"></a>
  <img src="https://img.shields.io/badge/.NET-10-512bd4?logo=dotnet&logoColor=white" alt=".NET 10">
  <img src="https://img.shields.io/badge/PostgreSQL-18-4169e1?logo=postgresql&logoColor=white" alt="PostgreSQL 18">
  <img src="https://img.shields.io/badge/Docker-ready-2496ed?logo=docker&logoColor=white" alt="Runs in Docker">
  <a href="https://github.com/Juloc/JulOS"><img src="https://img.shields.io/badge/part_of-JulOS-8b6fe0" alt="Part of JulOS"></a>
</p>

<p align="center">
  <a href="#install-it">Install</a> ·
  <a href="https://github.com/Juloc/mail/releases">What is new</a> ·
  <a href="https://github.com/Juloc/JulOS">JulOS</a> ·
  <a href="https://github.com/Juloc/mail/issues">Something is wrong?</a>
</p>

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

## At home in JulOS

<a href="https://github.com/Juloc/JulOS"><img src="docs/pictures/julos.webp" alt="Part of JulOS: your own desk in the browser, one sign-in for all your apps"></a>

Mail opens in a window on your JulOS desk, next to your calendar, your files and everything else. You sign in once. It also runs fine on its own.

## Install it

Open the store in [JulOS](https://github.com/Juloc/JulOS), choose Mail and press Install. Then add your mailbox under Settings, Mailboxes. Gmail, Netcup and any other provider with IMAP will do.

Without JulOS, all you need is Docker and one file:

```bash
curl -O https://raw.githubusercontent.com/Juloc/mail/main/docker-compose.yml
docker compose up -d
docker compose logs app
```

Open `http://localhost:8080` and type in the setup code from the last command.

To update, run `docker compose pull` and then `docker compose up -d` again.
