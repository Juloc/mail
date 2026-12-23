-- Rows for the walkthrough (tools/walkthrough.sh): run once in its throwaway database, after the test account exists.
-- Made-up data only (SEC-06). Every list and table is walked with rows in it, one title long enough to wrap on a phone, and notes on some.
-- Mail has no tables of its own yet; made-up mail goes here with step S2.

-- Three more people for the people pages: one active, one blocked, one invited who has no link any more (a link is a secret nobody can write into a file). Made-up names, no password and no key that anybody could use.
insert into users (id, name, password_hash, totp_secret, totp_confirmed, roles, state) values
  ('00000000-0000-7000-8000-0000000000a1', 'ines', '', '', true, array['member'], 'active'),
  ('00000000-0000-7000-8000-0000000000a2', 'noor', '', '', true, array['viewer'], 'blocked'),
  ('00000000-0000-7000-8000-0000000000a3', 'omar', '', '', false, array['member'], 'invited');

-- Two connected apps for the list of connected apps (CONTRACT-03; the page exists only when the start app runs with --connect-demo): one live, one taken back. Made-up names and addresses; the key hashes are filler no key hashes to.
insert into connected_apps (id, origin, name, return_uri, scopes, key_hash, linked_at, revoked_at) values
  ('00000000-0000-7000-8000-0000000000c1', 'https://calendar.example', 'Calendar', 'https://calendar.example/connect/return', array['demo.read'], 'seed-filler-hash-not-a-key-1', now() - interval '3 days', null),
  ('00000000-0000-7000-8000-0000000000c2', 'https://notes.example', 'Notes', 'https://notes.example/connect/return', array['demo.read'], null, now() - interval '9 days', now() - interval '2 days');

-- What this app is connected to (CONTRACT-03, the asking half; the page /settings/connect): the hub (with the sign-in client and the AI connection its connect made) and another app. Made-up names and addresses; no key (the hub's key is the hub's setting).
insert into app_connections (id, origin, kind, name, base_url, key_sealed, scopes, app_id, signin_issuer, ai_base, linked_at) values
  ('00000000-0000-7000-8000-0000000000d1', 'https://hub.example', 'hub', 'hub.example', 'https://hub.example', null, array['ai', 'signin'], 'app-seed-1', 'https://hub.example', 'https://ai.example', now() - interval '2 days'),
  ('00000000-0000-7000-8000-0000000000d2', 'https://notes.example', 'app', 'notes.example', 'https://notes.example', null, array['notes.read'], 'app-seed-2', null, null, now() - interval '5 hours');

-- Four access tokens for the page of the tokens (1.3): a live one with all rights that was used, a live read-only one made by the administrator for another person, one that has ended, one that was taken back. Made-up names; the hashes are filler no token hashes to.
insert into access_tokens (id, user_id, name, hash, read_only, created_at, created_by, expires_at, last_used_at, revoked_at)
select t.id::uuid, coalesce(t.person_id, u.id), t.name, 'seed-filler-hash-not-a-token-' || t.n, t.read_only, now() - interval '20 days', u.id, now() + t.ends, t.used, t.revoked
from (values
  (1, '00000000-0000-7000-8000-0000000000e1', null::uuid, 'Claude on the laptop, with a name long enough to wrap on a phone', false, interval '70 days', now() - interval '3 hours', null::timestamptz),
  (2, '00000000-0000-7000-8000-0000000000e2', '00000000-0000-7000-8000-0000000000a1'::uuid, 'Reading list sync', true, interval '160 days', null::timestamptz, null::timestamptz),
  (3, '00000000-0000-7000-8000-0000000000e3', null::uuid, 'Old script', false, interval '-2 days', now() - interval '12 days', null::timestamptz),
  (4, '00000000-0000-7000-8000-0000000000e4', null::uuid, 'Test token', true, interval '30 days', null::timestamptz, now() - interval '1 day')
) as t(n, id, person_id, name, read_only, ends, used, revoked)
cross join (select id from users order by created_at limit 1) as u;

-- What an AI may do without asking, and what it did (1.3, TOOL-03): the first person freed one tool and set another to "do it and tell me"; the history holds five calls of the tool door (a read, a freed write, a write that was done and told and can be undone,
-- one that was undone, and a delete that had to ask). Made-up names and ids; the ids name no entry.
insert into freed_tools (user_id, tool, mode, freed_at)
select u.id, t.tool, t.mode, now() - interval '2 days' from (select id from users order by created_at limit 1) u,
  (values ('create_item', 'free'), ('set_item_done', 'do_and_tell')) as t(tool, mode);
insert into account_audit (at, user_name, event, detail, ip)
select now() - t.ago, u.name, t.event, t.detail, '192.0.2.10'
from (select name from users order by created_at limit 1) u,
(values
  (interval '5 hours', 'tool.call', 'via=token client=Claude_on_the_laptop tool=read_items result=ok'),
  (interval '4 hours', 'tool.call', 'via=token client=Claude_on_the_laptop tool=create_item result=ok mode=freed id=00000000-0000-7000-8000-0000000000f1'),
  (interval '3 hours', 'tool.call', 'via=token client=Claude_on_the_laptop tool=set_item_done result=ok mode=do_and_tell id=00000000-0000-7000-8000-0000000000f2'),
  (interval '2 hours', 'tool.call', 'via=token client=Claude_on_the_laptop tool=set_item_done result=ok mode=do_and_tell id=00000000-0000-7000-8000-0000000000f3'),
  (interval '90 minutes', 'tool.undo', 'of=0 tool=set_item_done'),
  (interval '1 hour', 'tool.call', 'via=token client=Claude_on_the_laptop tool=delete_item result=approval_needed')
) as t(ago, event, detail);
update account_audit set detail = 'of=' || (select id from account_audit where event = 'tool.call' and detail like '%0000000000f3%') || ' tool=set_item_done' where event = 'tool.undo' and detail = 'of=0 tool=set_item_done';

-- Notifications of the first person (SHELL-05, decision 399): three apps, one read, a warning and a danger one, a link and one without, one long body, so the page, the centre and the sheet are walked with a list in it. Made-up text.
insert into notifications (user_id, app, kind, title, body, link, level, created_at, read_at)
select u.id, t.app, t.kind, t.title, t.body, t.link, t.level, now() - t.ago, t.read_at
from (select id from users order by created_at limit 1) as u, (values
  ('mail', 'item.done', 'One entry ticked off', 'Well done.', '/', 'ok', interval '5 minutes', null::timestamptz),
  ('mail', 'backup.late', 'The backup is late', 'It has not run since yesterday evening; a long line so the row has to wrap on a phone and still reads well.', '/settings', 'warn', interval '3 hours', null),
  ('calendar', 'sync.failed', 'The calendar could not be read', 'The address answered with an error.', 'https://calendar.example/status', 'danger', interval '1 day', null),
  ('notes', 'note.shared', 'A note was shared with you', '', null, 'info', interval '2 days', now() - interval '1 day')
) as t(app, kind, title, body, link, level, ago, read_at);


-- Two connected mailboxes for the Postfächer list in the settings (R3): one checked, one never. Made-up addresses; the sealed password is filler that no key opens.
insert into mail_account (id, owner_id, name, address, imap_host, imap_port, smtp_host, smtp_port, secret, checked_at, cleanup)
select t.id::uuid, u.id, t.name, t.address, 'imap.gmail.com', 993, 'smtp.gmail.com', 465, decode('00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff', 'hex'), t.checked, t.cleanup
from (values
  ('00000000-0000-7000-8000-0000000000f1', 'Privat', 'anna.beispiel@example.com', now() - interval '2 hours', 'review'),
  ('00000000-0000-7000-8000-0000000000f2', 'Arbeit mit einem sehr langen Namen, der auf dem Handy umbricht', 'arbeit@example.com', null::timestamptz, 'off')
) as t(id, name, address, checked, cleanup)
cross join (select id from users order by created_at limit 1) as u;

-- The cached folders and mail headers of the two mailboxes (R4), so the inbox, the places and the account chips are walked with rows in them. Made-up senders and subjects; a long subject and sender show the wrapping on a phone.
insert into mail_sync (owner_id, account_id, folder_id, last_uid, synced_at, name, role, unread, low_uid, complete)
select u.id, t.account::uuid, t.folder, 100, now() - interval '1 minute', t.name, t.role, t.unread, 1, true
from (values
  ('00000000-0000-7000-8000-0000000000f1', 'INBOX', 'Inbox', 'inbox', 3),
  ('00000000-0000-7000-8000-0000000000f1', '[Gmail]/Sent Mail', 'Sent Mail', 'sent', 0),
  ('00000000-0000-7000-8000-0000000000f1', '[Gmail]/Drafts', 'Drafts', 'drafts', 0),
  ('00000000-0000-7000-8000-0000000000f1', 'Rechnungen', 'Rechnungen', 'label', 1),
  ('00000000-0000-7000-8000-0000000000f2', 'INBOX', 'Inbox', 'inbox', 1)
) as t(account, folder, name, role, unread)
cross join (select id from users order by created_at limit 1) as u;

insert into mail_header (owner_id, account_id, folder_id, uid, thread_id, from_text, subject, date, snippet, seen, starred, has_attachments, size)
select u.id, t.account::uuid, t.folder, t.uid, 't' || t.uid, t.sender, t.subject, now() - t.ago::interval, t.snippet, t.seen, t.starred, t.att, 4096
from (values
  ('00000000-0000-7000-8000-0000000000f1', 'INBOX', 101, 'Lena Muster <lena@example.com>', 'Treffen am Donnerstag', '12 minutes', 'Passt dir 15 Uhr? Ich bringe die Unterlagen mit.', false, false, false),
  ('00000000-0000-7000-8000-0000000000f1', 'INBOX', 100, 'Stadtwerke Beispielstadt <rechnung@example.com>', 'Ihre Jahresabrechnung 2026 für den Zähler 0815 liegt jetzt im Kundenportal bereit', '3 hours', 'Sehr geehrte Kundin, Ihre Abrechnung ist da. Den Betrag buchen wir am 28. ab.', false, true, true),
  ('00000000-0000-7000-8000-0000000000f1', 'INBOX', 99, 'Paketdienst <noreply@example.com>', 'Ihr Paket kommt morgen', '1 day', 'Zustellung zwischen 9 und 13 Uhr.', true, false, false),
  ('00000000-0000-7000-8000-0000000000f1', 'INBOX', 98, 'Max Beispiel <max@example.com>', 'Fotos vom Wochenende', '2 days', 'Hier sind die Bilder, die du wolltest.', false, false, true),
  ('00000000-0000-7000-8000-0000000000f1', 'INBOX', 97, 'Verein Beispiel e.V. <info@example.com>', 'Einladung zur Mitgliederversammlung', '9 days', 'Liebe Mitglieder, wir laden herzlich ein.', true, false, false),
  ('00000000-0000-7000-8000-0000000000f1', '[Gmail]/Sent Mail', 50, 'Anna Beispiel <anna.beispiel@example.com>', 'Re: Treffen am Donnerstag', '5 minutes', 'Ja, 15 Uhr passt gut.', true, false, false),
  ('00000000-0000-7000-8000-0000000000f1', 'Rechnungen', 10, 'Versicherung Beispiel <post@example.com>', 'Beitragsrechnung', '20 days', 'Ihre Beitragsrechnung für das neue Jahr.', false, false, true),
  ('00000000-0000-7000-8000-0000000000f2', 'INBOX', 200, 'Team Beispiel <team@example.com>', 'Wochenplan', '6 hours', 'Der Plan für die nächste Woche hängt an.', false, false, true)
) as t(account, folder, uid, sender, subject, ago, snippet, seen, starred, att)
cross join (select id from users order by created_at limit 1) as u;

-- The AI's tidying (S2): two proposals for the label "Rechnungen" and one mail moved by itself, so /tidy/labels is walked with rows in both lists. Made-up heads; the mails are those of the inbox above.
insert into mail_tidy (id, owner_id, account_id, uid, gmail_id, target_id, from_text, subject, mail_date, state, made, decided)
select t.id::uuid, u.id, '00000000-0000-7000-8000-0000000000f1'::uuid, t.uid, 'g' || t.uid, 'Rechnungen', t.sender, t.subject, now() - t.ago::interval, t.state, now() - interval '1 hour', t.decided
from (values
  ('00000000-0000-7000-8000-0000000000b1', 100, 'Stadtwerke Beispielstadt <rechnung@example.com>', 'Ihre Jahresabrechnung 2026 für den Zähler 0815 liegt jetzt im Kundenportal bereit', '3 hours', 'proposed', null::timestamptz),
  ('00000000-0000-7000-8000-0000000000b2', 99, 'Paketdienst <noreply@example.com>', 'Ihr Paket kommt morgen', '1 day', 'proposed', null),
  ('00000000-0000-7000-8000-0000000000b3', 97, 'Verein Beispiel e.V. <info@example.com>', 'Einladung zur Mitgliederversammlung', '9 days', 'moved', now() - interval '2 hours')
) as t(id, uid, sender, subject, ago, state, decided)
cross join (select id from users order by created_at limit 1) as u;

-- The coupon list (S3): the Tab "Werbung" is the source of the first mailbox, and /coupons is walked with rows: one coupon that expires in 2 days, one a month away with a long shop name, one without a date and without a code, and two points rows of one shop (only the newest shows). Made-up shops and codes.
update mail_account set coupon_promos = true where id = '00000000-0000-7000-8000-0000000000f1';
insert into mail_coupon (id, owner_id, account_id, gmail_id, folder_id, uid, subject, kind, shop, code, value, expires, balance, found)
select t.id::uuid, u.id, '00000000-0000-7000-8000-0000000000f1'::uuid, 'gc' || t.n, 'INBOX', 200, t.subject, t.kind, t.shop, t.code, t.value, case when t.days is null then null else current_date + t.days end, t.balance, now() - t.ago::interval
from (values
  ('00000000-0000-7000-8000-0000000000c3', 1, 'Nur noch zwei Tage: 10 % auf alles', 'coupon', 'Beispiel Shop', 'FRUEHLING10', '10 %', 2, '', '1 hour'),
  ('00000000-0000-7000-8000-0000000000c4', 2, 'Dein Gutschein für den Wochenendeinkauf bei Beispiel Gartencenter am Stadtrand', 'coupon', 'Beispiel Gartencenter am Stadtrand', 'GARTEN-2026-WOCHENENDE', '20 €', 30, '', '2 days'),
  ('00000000-0000-7000-8000-0000000000c5', 3, 'Willkommen zurück', 'coupon', 'Muster Buchhandlung', '', '5 % in der Filiale', null::int, '', '3 days'),
  ('00000000-0000-7000-8000-0000000000c6', 4, 'Dein Punktestand im Mai', 'points', 'Beispiel Bonusclub', '', '', null, '1.120 Punkte', '5 days'),
  ('00000000-0000-7000-8000-0000000000c7', 5, 'Dein Punktestand im Juni', 'points', 'Beispiel Bonusclub', '', '', null, '1.340 Punkte', '1 day')
) as t(id, n, subject, kind, shop, code, value, days, balance, ago)
cross join (select id from users order by created_at limit 1) as u;

-- The outbox (DECISIONS 38): one mail that failed, with a file, and one that waits after a failed try, so the hint on the lists, the reopened mail and the question before it is discarded are walked. The waiting one is due tomorrow, so no worker touches it.
insert into mail_outbox (id, owner_id, account_id, payload, files, due_at, state, reason, attempts, first_try, told_at, message_id)
select t.id::uuid, u.id, '00000000-0000-7000-8000-0000000000f1'::uuid,
       jsonb_build_object('To', jsonb_build_array('bert@example.com'), 'Cc', jsonb_build_array(), 'Bcc', jsonb_build_array(), 'Subject', t.subject, 'Text', t.text, 'InReplyTo', null, 'Files', t.files::jsonb, 'MessageId', null),
       t.data, now() + interval '1 day', t.state, t.reason, t.attempts, now() - interval '1 hour', case when t.state = 'failed' then now() end, t.id || '@outbox.invalid'
from (values
  ('00000000-0000-7000-8000-0000000000a9', 'Einladung zum Sommerfest mit einem langen Betreff, der auf dem Handy umbricht', 'Hallo Bert, wir feiern am Samstag.', '[{"Name":"einladung-sommerfest-mit-langem-dateinamen.pdf","ContentType":"application/pdf","Data":""}]', array[decode('255044462d312e34', 'hex')], 'failed', 'address', 1),
  ('00000000-0000-7000-8000-0000000000aa', 'Rückfrage', 'Passt dir Dienstag?', '[]', '{}'::bytea[], 'waiting', 'unreachable', 2)
) as t(id, subject, text, files, data, state, reason, attempts)
cross join (select id from users order by created_at limit 1) as u;
