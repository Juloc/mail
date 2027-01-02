# Changelog

Versions follow SemVer. The version stands in `Directory.Build.props`.

## Unreleased

- The sender's full address stands in every opened mail, one press shows everybody on it, and every mail is checked for scams
- A sender whose address uses foreign letters that look like normal ones is pointed out
- An opened mail shows the sender's full address; one press shows everybody on it with their addresses, and whether the sender is proven
- Mails without pictures get the same check for scams as mails with pictures
- A new mailbox fills again: one mail with a cut emoji no longer stops its whole folder
- A mail is as high as it is: only the page scrolls, no box of its own (Chrome and Edge 154 and later)
- A wide mail fits the phone: nothing is cut off and nothing has to be scrolled sideways
- Codes to copy, keys on each mail, a right click, a search that suggests, and the texts of your mails kept sealed so that they open at once
- No more warning about genuine mails of senders you have known for a while
- A mail opens at once: its head and first words stand there, the rest comes by itself
- A page says that the next one is loading, in a window and as an installed app; the notice above a mail stands straight; the page beside a mail stays in place
- Pictures in mails load by themselves; only spam and forged senders hold them back
- Its page in the store has pictures, a description and what it does
- Any mailbox can be connected beside Gmail: name, address, password and the two servers, which Mail looks up by itself where it can
- A mailbox at Netcup or any other server with IMAP and SMTP can be added beside Gmail, in the settings; read, search, write, archive, delete and tidy up work there too
- At such a mailbox, a mail whose sending is uncertain no longer sends you to look in "Sent", where it would not stand: it says the recipient may already have it
- At such a mailbox, a mail that lies twice in a folder is archived, moved, deleted, starred and marked read in both copies; before, one stayed on the server unseen
- The question before deleting for good and the numbers of "Aufräumen" count every copy, and say so when a mail lies there twice; if more has come in meanwhile, you are asked again instead
- "Look up servers" now replaces the servers already standing in the fields, so a password does not go to the old provider; the dialog of such a mailbox is wider on a computer, with the password right under the address
- The icon of the app is the family's picture everywhere, and the bar over its window has the page's colour (base 2.0.1-dev.192)
- "Install as an app" stands in the settings under Appearance (base 2.0.1-dev.193)
- Whoever loses access loses it here at once: devices, keys, links and what runs in the background
- A person whose access ends has no mailbox read any more; mail that waited to be sent stays unsent

## 0.1.0-dev.35 (pre-release)

- Several accounts on one computer: switch between them from the desk; every app shows only the person at the desk

## 0.1.0-dev.34 (pre-release)

- A page no longer fails now and then right after somebody clicked on; the newest shared parts

## 0.1.0-dev.33 (pre-release)

- A turned phone keeps the phone view, ways out of an app stay inside the desk, an open page notices a new version

## 0.1.0-dev.32 (pre-release)

- Language, light or dark, colour, density and time zone come from JulOS; each may still be set here

## 0.1.0-dev.31 (pre-release)

- In JulOS on a phone a reload brings back this page, pulling down reloads only this app; a search in a list starts with Enter or the magnifier

## 0.1.0-dev.30 (pre-release)

- The text of a new mail starts six lines high and grows as you write; a search in a list starts with Enter or the magnifier

## 0.1.0-dev.29 (pre-release)

- New framework: calmer pages that no longer move while they load, and the next page can be used at once

## 0.1.0-dev.28 (pre-release)

- Every page has one list of actions at every width, no press changes a page by script, dialogs are windows over the page, phone messages arrive at once

## 0.1.0-dev.27 (pre-release)

- Pages no longer move while they load on a slow connection, and no page goes through a service worker any more; notifications stay.

## 0.1.0-dev.26 (pre-release)

- The app keeps its bar of places inside JulOS on a phone; wide windows on a computer.

## 0.1.0-dev.25

- "Aufräumen" proposes less and more surely: orders, contracts, meter readings, accounts, security and confirmations are never among newsletters or offers, a parcel only when it came, a code only when it is one. Offers and appointments count as old after 60 days. Press "Look through" once after the update.
- In "Aufräumen" the heading and its keys stand on one line, a tile says how many mails there are beyond those it shows, and the floating bar covers no row any more.

## 0.1.0-dev.24

- "Allow in JulOS" works when Mail is connected by JulOS's store: it asked for a right Mail does not use, so nothing happened. Afterwards the AI page says "Allowed" and that your own switch is there.
- When JulOS cannot be asked, the page says why.

## 0.1.0-dev.23

- "Aufräumen" finds old newsletters, expired offers, delivered parcels, paid bills, codes, past appointments, review requests and network notices, shows exactly which mails, and moves them in one go. Mail from people, starred mail, the last 14 days and open bills are never proposed. A whole run can be taken back for 30 days, nothing is deleted for good.
- Over the mails of a group you can search, show only unread ones and choose the order; the opened mail stands beside the list right away and stays unread.
- The mail lists have "Sort": newest, oldest, sender (sent: recipient) or subject.
- When the AI cannot work, "Aufräumen" says why and keeps finding newsletters, old codes and network notices.
- A kept mail or sender has "Clean up after all"; a run with a mail the mailbox refuses ends and can still be taken back completely.
- "From now on always" makes a rule for a sender, several or a whole group; a sender can be unsubscribed.

## 0.1.0-dev.22

- Back, Cancel, Discard and Save lead to where you were, with the list's filter and scroll place; on a computer an arrow stands before the heading.
- Archiving, trashing or moving an opened mail opens the next one; "Undo" opens the mail again.
- Dates can be typed, long choices have a search, and the app started from a phone's home screen does not ask to sign in again.
- The window of a mailbox keeps its keys apart on a phone; "Check" stands beside the app password.
- "Restore" and "Sent" have the signs of what they do.

## 0.1.0-dev.21

- A conversation is one row in the lists ("Lena Muster · 4"); unread numbers count conversations. Drafts, starred and searches show single mails.
- Archive, trash, move, read and star on such a row take all its mails there; the answer says how many, and "Undo" brings all of them back.
- In an opened conversation, the three dots at a mail move only this mail to the trash.

## 0.1.0-dev.20

- The list and the opened mail share one left column: name, search, filters and rows stand at the same place when a mail is opened.
- Rows have two lines (who and when, subject and first words) and stand under "Today", "Yesterday", "This week" and "Older" where the list stands alone.
- The reading pane stands right, below or not at all, as you choose next to "Filter" on a wide screen; the choice is yours on every device.
- Swipe a row to the right to archive it (in the trash: bring it back), to the left to put it in the trash, with "Undo". Hold a row, or click it with Ctrl or Shift, to choose several.
- The keys of an opened mail stand under its newest mail, as signs where there is no room for words; "Previous" and "Next" are there without a reading pane, and on screens too narrow for one.
- Without a reading pane the choice of where it stands is beside the subject of a mail.
- On a phone the search and the filters of a list open with the search key of the top bar.
- Files of a mail have a download sign.
- Recipients of an opened mail are written by name (the full address as a tooltip).
- On a phone the inbox has tabs for the mailboxes.
- The table with its columns, its sorting headers and the menu of a row are gone. Addresses that name an order still work.

## 0.1.0

- The filters of a mail list show what is chosen by name ("Unread, Starred", "+3") behind their sign, in one line; on a phone they stand behind "Filter".
- Mails with large pictures of their own no longer run the app out of memory on slow lines, and a slow reader gets a minute to start before being cut off.
- A mail that hides a link behind a drawing is judged suspicious.
- Pictures in mails show by themselves: Mail's server fetches them, so the sender never meets your device, and tracking pixels are left out. A mail that looks suspicious keeps them back and says so, with "Show pictures". Pictures come only when the app has its public address set, at most 6 MB a mail.
- A mail being written that was left open on another device is only a small bar; on a phone the window covers the screen only where it was opened.
- After archiving, trashing or moving an opened mail the next one of the list opens; "Undo" brings it back and opens it.
- A mail or folder that is gone leads to the list with a sentence, not to an empty error page.
- On a phone the subject of an opened mail stands once, big above the mail.
- Every mail list goes on by itself and says "Page x of y", with a jump to a page and 25, 50 or 100 mails per page; coming back from a mail lands on the same row.
- The accounts stand in the menu, each with its inbox, sent mail, drafts, trash and its own folders; on a phone they are the place "Accounts". The page "Folders" is gone.
- Writing is a window over the app: shrink it, make it large, change the page, the text stays. Replies keep their conversation, forwarding takes the files along, recipients are written with their names, "Discard" asks first.
- Opening a mail and searching are quick: connections are kept ready, and a search pages through all hits (the newest 1,000).
- Lists sort by their headers. Sent mail and drafts show whom they are to. A wide list has archive, star and trash as icons in the row.
- Archived, trashed, moved and restored mail stands in its new folder at once, with Undo; what cannot be done is said in words.
- Unread and starred follow Gmail for every mail, also when it was read in another app.
- Every AI tool says what it does: what can be taken back runs without a question; sending, deleting for good and the mailbox's options ask.
- Connecting a mailbox shows the two steps at Google (2-Step Verification, then the app password) and what it means when Google says the setting is not available.
- The mailboxes are an area of the settings again ("Mailboxes": connect, and per mailbox change and disconnect in its menu; connecting says whose it becomes), with a key beside "Accounts" in the menu and on the phone's page of accounts. The menu no longer moves sideways when an account is open.
- Made from base 2.0.0 with `new-app.sh`.
