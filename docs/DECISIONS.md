# Decisions

One sentence each, with its reason.

1. **Mail is its own app, and the AI uses it through tools** (12 Dec 2026, the owner in the coordinator's chat): he reads mail himself in Mail, and the AI gets full access the same way it uses To-Do and Calendar.
2. **The AI app's mail plan is taken over unchanged in what the owner chose** (12 Dec): Gmail by IMAP/SMTP with an app password he types himself, kept with base's `SecretBox`; read and sum up freely; every draft, move and send only after his press on its card (per mail at first; since 13 Dec a card may hold a group, see 9); MailKit is the one package (his yes of 12 Dec in the AI chat).
3. **Draft, move and send are `Danger.Dangerous` tools** (12 Dec): base's tool door then never lets them be freed or covered by a chat's yes, which is exactly his rule "each one after my press".
4. **The AI's proposals live in Mail, not in the AI app** (12 Dec): so the card can show the whole mail without the AI server keeping mail text (his rule), and a changed text is caught by its hash.
5. **Mail keeps headers and a 200-character snippet, not the full text** (12 Dec, confirmed by the owner on 13 Dec): the less of a mailbox lies on the server, the less can leak, and Gmail's own search covers the text.
6. **Sending waits ten seconds with Undo** (12 Dec): pattern P4 says a step that can be undone needs no question, and a sent mail can only be undone before it leaves.
7. **HTML mail is shown in a locked frame with outside pictures blocked** (12 Dec): mail is the most common way in for scripts and tracking; a frame without scripts and own origin needs no sanitizer package.
8. **The AI never changes flags** (12 Dec): marking read or starred is his own sign of what he has seen; reading through the AI uses `EXAMINE` and leaves mails unread.
9. **One approval card may hold a group of mails** (13 Dec, the owner): sorting many mails one by one is too many presses; the preview lists every mail, so he still sees exactly what one press does.
10. **The PC layout of the inbox is a setting: own page (default) or side by side** (13 Dec, the owner): people read mail differently, and the default stays the same as in every other app.
11. **Building waits for base v2.0.0** (13 Dec, the owner): the app starts on the released base instead of a moving test version.
12. **A proposal's hash is `sha256:` and 64 hex digits of the canonical JSON of its payload, worked out again at every run** (slice C, 13 Dec): the tool door removes every bare long hex run from an answer as a suspected secret, so the prefix keeps the hash readable for the AI, and working it out again from the stored payload catches a row changed behind the card.
13. **A proposal is small enough for a card to show it whole: a mail at most 4000 characters and 20 recipients, a move at most 40 mails** (slice C, 13 Dec): the preview must stay under 8000 characters and show everything one press does, so a longer text or a larger group is proposed in several steps.
14. **Mail is the only app that reads the mailbox; documents go to Paper's inbox** (14 Dec, the owner: "ist das nicht eher queue in paper der aus mail alle bekommt"): two apps reading one mailbox would build the same part twice (C-14), and Paper is the archive where every document is confirmed anyway.
15. **A document the AI recognises goes to Paper by itself; any other attachment by "An Paper"** (14 Dec, the owner's choice): Paper's inbox is already the confirmation step, so an extra press in Mail would ask twice.
16. **More features chosen** (14 Dec, the owner): signature, address suggestions, unsubscribe, send later, attachments to Files, push for important mails, invitations, and the AI's follow-up, plain-word search and important/rest. Not chosen: answers in his style (PLAN section 8).
