# Changelog

Versions follow SemVer. The version stands in `Directory.Build.props`.

## 0.1.0

- Groundwork for tidying old mail (no page yet): Mail can find old newsletters, offers, parcels, paid bills, codes, appointments, review requests and network notices, and never proposes mail from people, starred or recent mail or open bills.
- Tidying itself (no page yet): the chosen mail is moved in one go and the whole run can be taken back for 30 days; "from now on" rules move new mail by themselves; a sender can be unsubscribed. Nothing is deleted for good.
- Every mail list goes on by itself and says "Page x of y", with a jump to a page and 25, 50 or 100 mails per page; coming back from a mail lands on the same row.
- The accounts stand in the menu, each with its inbox, sent mail, drafts, trash and its own folders; on a phone they are the place "Accounts". The page "Folders" is gone.
- Writing is a window over the app: shrink it, make it large, change the page, the text stays. Replies keep their conversation, forwarding takes the files along, recipients are written with their names, "Discard" asks first.
- Opening a mail and searching are quick: connections are kept ready, and a search pages through all hits (the newest 1,000).
- Lists sort by their headers. Sent mail and drafts show whom they are to. A wide list has archive, star and trash as icons in the row.
- Archived, trashed, moved and restored mail stands in its new folder at once, with Undo; what cannot be done is said in words.
- Unread and starred follow Gmail for every mail, also when it was read in another app.
- Every AI tool says what it does: what can be taken back runs without a question; sending, deleting for good and the mailbox's options ask.
- Made from base 2.0.0 with `new-app.sh`.
