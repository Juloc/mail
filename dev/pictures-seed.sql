-- The made-up mailbox of Alex, for the pictures of the README and of the store (dev/screenshots.sh). Every person, shop and address is invented (example.com).
-- English or German by the setting pictures.lang ('en' or 'de'), set by dev/pictures.cs before this runs. Dates are relative to now. The texts of the mails
-- (table picture_mail) are what the stand-in mailbox of dev/pictures.cs answers with; the app's own tables hold the heads only, as they do for real mail.

create function pg_temp.t(en text, de text) returns text language sql as $$ select case when current_setting('pictures.lang') = 'de' then de else en end $$;

insert into users (id, name, password_hash, totp_secret, totp_confirmed, roles, state)
values ('00000000-0000-7000-8000-0000000000f1', 'Alex', '!x', '', true, array['member'], 'active');

insert into mail_account (id, owner_id, name, address, imap_host, imap_port, smtp_host, smtp_port, secret, checked_at, coupon_promos)
select a.id::uuid, '00000000-0000-7000-8000-0000000000f1', a.name, a.address, 'imap.example.com', 993, 'smtp.example.com', 465, decode('00', 'hex'), now(), a.promos
from (values
  ('00000000-0000-7000-8000-00000000aa01', pg_temp.t('Private', 'Privat'), 'alex@example.com', true),
  ('00000000-0000-7000-8000-00000000aa02', pg_temp.t('Work', 'Arbeit'), 'alex.work@example.com', false)
) as a(id, name, address, promos);

insert into mail_sync (owner_id, account_id, folder_id, last_uid, synced_at, name, role, unread, low_uid, complete)
select a.owner_id, a.id, f.id, 100000, now(), f.name, f.role, 0, 1, true
from mail_account a cross join (values
  ('INBOX', 'Inbox', 'inbox'), ('[Gmail]/Sent Mail', 'Sent Mail', 'sent'), ('[Gmail]/Drafts', 'Drafts', 'drafts'), ('[Gmail]/Trash', 'Trash', 'trash')
) as f(id, name, role)
union all
select a.owner_id, a.id, f.name, 100000, now(), f.name, 'label', 0, 1, true
from mail_account a cross join lateral (values
  (pg_temp.t('Family', 'Familie')), (pg_temp.t('Holidays', 'Urlaub')), (pg_temp.t('Invoices', 'Rechnungen'))
) as f(name)
where a.address = 'alex@example.com';

create table picture_mail (gmail_id text primary key, body text not null, html boolean not null default false, files text[] not null default '{}', to_text text not null);

-- ---- the mails that are read ----
-- "now" is this evening, seven o'clock, so the times in a picture look like a normal day whenever the pictures are made
create function pg_temp.evening() returns timestamptz language sql as $$ select (date_trunc('day', now() at time zone 'Europe/Berlin') + interval '19 hours') at time zone 'Europe/Berlin' $$;

create temp table m (
  key text, account int, thread text, folder text, ago interval, sender text, sender_de text, addr text,
  subject text, subject_de text, body text, body_de text, seen boolean, starred boolean, files text[], html boolean);

insert into m values
-- the camping weekend: Tom's list and four replies
('camp1', 1, 'camp', 'INBOX', '2 days 3 hours', 'Tom Berger', 'Tom Berger', 'tom@example.com', 'Camping weekend', 'Zelt-Wochenende',
 E'Here is the list so far:\n\n- big tent (me)\n- gas stove (you)\n- sleeping bags (everyone)\n- marshmallows (very important)\n- that one lantern that works\n\nWhat did I forget?',
 E'Hier die Liste bis jetzt:\n\n- großes Zelt (ich)\n- Gaskocher (du)\n- Schlafsäcke (jeder)\n- Marshmallows (sehr wichtig)\n- die eine Laterne, die geht\n\nWas fehlt?', true, false, '{}', false),
('camp2', 1, 'camp', '[Gmail]/Sent Mail', '1 day 20 hours', 'Alex', 'Alex', 'alex@example.com', 'Re: Camping weekend', 'Re: Zelt-Wochenende',
 E'Coffee. You forgot coffee.\nI can bring the stove and the big pot.',
 E'Kaffee. Du hast Kaffee vergessen.\nIch bringe den Kocher und den großen Topf mit.', true, false, '{}', false),
('camp3', 1, 'camp', 'INBOX', '22 hours', 'Tom Berger', 'Tom Berger', 'tom@example.com', 'Re: Camping weekend', 'Re: Zelt-Wochenende',
 E'Coffee, obviously. I was testing you.\nMia wants to come too. Do we have a fourth chair?',
 E'Natürlich Kaffee. Das war ein Test.\nMia will auch mit. Haben wir einen vierten Stuhl?', true, false, '{}', false),
('camp4', 1, 'camp', '[Gmail]/Sent Mail', '5 hours', 'Alex', 'Alex', 'alex@example.com', 'Re: Camping weekend', 'Re: Zelt-Wochenende',
 E'There is a folding stool in the shed. It only tips over sometimes.',
 E'Im Schuppen steht ein Klapphocker. Er kippt nur manchmal um.', true, false, '{}', false),
('camp5', 1, 'camp', 'INBOX', '38 minutes', 'Tom Berger', 'Tom Berger', 'tom@example.com', 'Re: Camping weekend', 'Re: Zelt-Wochenende',
 E'Perfect, Mia gets the stool.\nWe leave Saturday at nine. I will be there at half past, as usual.',
 E'Perfekt, Mia bekommt den Hocker.\nSamstag um neun geht es los. Ich bin dann um halb zehn da, wie immer.', true, false, '{}', false),
-- the rest of the inbox
('signin', 1, 'signin', 'INBOX', '3 minutes', 'Example Bank', 'Beispielbank', 'no-reply@example.com', 'Your sign-in code', 'Dein Anmeldecode',
 E'Your sign-in code is 482913. It is valid for ten minutes. If you did not ask for it, ignore this mail.',
 E'Dein Anmeldecode lautet 482913. Er gilt zehn Minuten. Wenn du ihn nicht angefordert hast, ignoriere diese Mail.', false, false, '{}', false),
('rose', 1, 'rose', 'INBOX', '12 minutes', 'Grandma Rose', 'Oma Rosi', 'rose@example.com', 'Sunday lunch?', 'Sonntag Mittagessen?',
 E'I''m making the good potatoes.\nBring the dog.\n\nLove, Grandma',
 E'Ich mache die guten Kartoffeln.\nBring den Hund mit.\n\nKuss, Oma', false, true, '{}', false),
('school', 1, 'school', 'INBOX', '1 hour 10 minutes', 'Little Oak School', 'Grundschule Kleine Eiche', 'office@example.com', 'Class trip on Friday', 'Klassenausflug am Freitag',
 E'Dear parents, on Friday we are going to the forest. Please pack sturdy shoes, a rain jacket and a snack. We are back at two.',
 E'Liebe Eltern, am Freitag geht es in den Wald. Bitte feste Schuhe, Regenjacke und eine Brotdose einpacken. Um zwei sind wir zurück.', false, false, '{}', false),
('bike', 1, 'bike', 'INBOX', '2 hours 40 minutes', 'Bike Corner', 'Radstube', 'workshop@example.com', 'Your bike is ready', 'Dein Rad ist fertig',
 E'Hi Alex, new brake pads, chain oiled, and the squeak is gone. Pick it up any time until six.',
 E'Hallo Alex, neue Bremsbeläge, Kette geölt, und das Quietschen ist weg. Abholen geht bis achtzehn Uhr.', false, false, '{}', false),
('lake', 1, 'lake', 'INBOX', '4 hours', 'Mia Winter', 'Mia Winter', 'mia@example.com', 'Photos from the lake', 'Fotos vom See',
 E'Look how calm it was! The last one is my favourite, even with my thumb almost in it.',
 E'Schau, wie ruhig es war! Das letzte ist mein Liebling, auch wenn fast mein Daumen drauf ist.', true, false, '{lake-1.jpg,lake-2.jpg,lake-3.jpg}', true),
('table', 1, 'table', 'INBOX', '6 hours', 'Olive Garden Table', 'Gasthaus Olive', 'hello@example.com', 'Table for four, Saturday 7 pm', 'Tisch für vier, Samstag 19 Uhr',
 E'Your table is booked: four people, Saturday at 7 pm, by the window. See you then!',
 E'Dein Tisch ist reserviert: vier Personen, Samstag um 19 Uhr, am Fenster. Bis dann!', true, false, '{}', false),
('parcel', 1, 'parcel', 'INBOX', '9 hours', 'Parcel Express', 'Paketblitz', 'news@example.com', 'Your parcel arrives tomorrow', 'Dein Paket kommt morgen',
 E'Delivery tomorrow between 10 am and 1 pm. No need to hide from the courier.',
 E'Zustellung morgen zwischen 10 und 13 Uhr. Du musst dich nicht vor dem Boten verstecken.', true, false, '{}', false),
('dentist', 1, 'dentist', 'INBOX', '1 day 1 hour', 'Dr. Sommer, dentist', 'Zahnarztpraxis Sommer', 'practice@example.com', 'Your check-up next week', 'Kontrolltermin nächste Woche',
 E'We look forward to seeing you on Tuesday at 8:30. Please bring your insurance card.',
 E'Wir freuen uns auf Dienstag um 8:30 Uhr. Bitte bring deine Versichertenkarte mit.', true, true, '{}', false),
('energy', 1, 'energy', 'INBOX', '1 day 6 hours', 'City Energy', 'Stadtwerke', 'bill@example.com', 'Your yearly energy bill', 'Deine Jahresabrechnung Strom',
 E'Good news: you used less than last year. The bill is attached as a PDF.',
 E'Gute Nachricht: Du hast weniger verbraucht als letztes Jahr. Die Abrechnung hängt als PDF an.', true, false, '{bill.pdf}', false),
('books', 1, 'books', 'INBOX', '1 day 9 hours', 'Paper Lantern Books', 'Buchladen Leselampe', 'books@example.com', 'A voucher for your next story', 'Ein Gutschein für die nächste Geschichte',
 E'Thank you for being a reader. Here are 5 € off your next book.',
 E'Schön, dass du bei uns liest. Hier sind 5 € für dein nächstes Buch.', true, false, '{}', false),
('shoes', 1, 'shoes', 'INBOX', '2 days 1 hour', 'Happy Feet Shoes', 'Schuhhaus Flink', 'shop@example.com', 'Two more days: 15 % off', 'Nur noch zwei Tage: 15 % Rabatt',
 E'Your code TREAD15 is good for two more days.',
 E'Dein Code SCHRITT15 gilt noch zwei Tage.', true, false, '{}', false),
('garden', 1, 'garden', 'INBOX', '2 days 7 hours', 'The Green Patch', 'Das Grüne Beet', 'news@example.com', 'What to plant in a cold month', 'Was man in kalten Monaten pflanzt',
 E'Garlic! Put the cloves in now and thank yourself in summer.',
 E'Knoblauch! Jetzt die Zehen stecken und dir im Sommer selbst danken.', true, false, '{}', false),
('nora', 1, 'nora', 'INBOX', '3 days 2 hours', 'Nora Fuchs', 'Nora Fuchs', 'nora@example.com', 'Did you borrow my ladder?', 'Hast du meine Leiter?',
 E'Not angry, just curious. Also, the cat is on the roof again.',
 E'Nicht böse gemeint, nur neugierig. Außerdem sitzt die Katze wieder auf dem Dach.', true, false, '{}', false),
('library', 1, 'library', 'INBOX', '4 days', 'Town Library', 'Stadtbücherei', 'loans@example.com', 'Two books are due soon', 'Zwei Bücher sind bald fällig',
 E'You can renew them online or come and say hello.',
 E'Du kannst sie online verlängern oder einfach vorbeikommen.', true, false, '{}', false),
-- work
('lunch', 2, 'lunch', 'INBOX', '26 minutes', 'Sam Okafor', 'Sam Okafor', 'sam@example.com', 'Lunch at the noodle place?', 'Mittag beim Nudelladen?',
 E'Quarter past twelve. I will save you a seat.', E'Viertel nach zwölf. Ich halte dir einen Platz frei.', false, false, '{}', false),
('plan', 2, 'plan', 'INBOX', '3 hours 20 minutes', 'Priya Nair', 'Priya Nair', 'priya@example.com', 'Plan for next week', 'Plan für nächste Woche',
 E'I moved the review to Wednesday so Friday stays quiet.', E'Ich habe die Besprechung auf Mittwoch gelegt, damit der Freitag ruhig bleibt.', true, false, '{plan.pdf}', false),
('coffee', 2, 'coffee', 'INBOX', '1 day 4 hours', 'Office team', 'Büroteam', 'office-team@example.com', 'The coffee machine is back', 'Die Kaffeemaschine ist zurück',
 E'Please be gentle with it. It has been through a lot.', E'Bitte seid nett zu ihr. Sie hat viel durchgemacht.', true, false, '{}', false);

insert into mail_header (owner_id, account_id, folder_id, uid, gmail_id, thread_id, from_text, subject, date, arrived, snippet, seen, starred, has_attachments, size, to_text)
select '00000000-0000-7000-8000-0000000000f1', ('00000000-0000-7000-8000-00000000aa0' || account)::uuid, folder, row_number() over (), 'r' || key, 'th' || thread,
       pg_temp.t(sender, sender_de) || ' <' || addr || '>', pg_temp.t(subject, subject_de), pg_temp.evening() - ago, pg_temp.evening() - ago,
       left(replace(pg_temp.t(body, body_de), E'\n', ' '), 200), seen, starred, cardinality(files) > 0 and not html, 4096,
       case when folder like '%Sent%' then 'tom@example.com' else '' end
from m;

insert into picture_mail (gmail_id, body, html, files, to_text)
select 'r' || key, pg_temp.t(body, body_de), html, files, case when folder like '%Sent%' then 'Tom Berger <tom@example.com>' when account = 2 then 'alex.work@example.com' else 'alex@example.com' end
from m;

-- ---- years of old mail, for "tidy up": each group from a few senders, all older than two months ----
create temp table pile (grp text, n int, signs int, bill int, unsub boolean, sender text[], subjects text[], subjects_de text[]);
insert into pile values
('newsletters', 412, 0, 0, true, '{The Green Patch,Weekend Cook,City Events,Bird Club,Little Home Ideas}',
  '{Soup week,This weekend,Bird news,Tidy shelves,Seeds are in}', '{Suppe,Wochenende,Vogelpost,Ordnung!,Neue Samen}'),
('offers', 236, 0, 0, true, '{Happy Feet Shoes,Cosy Corner,Outdoor Barn,Paper Lantern Books,Garden Hall}',
  '{20 % off,Sock sale,Cheap tents,Today only,3 for 2}', '{20 % Rabatt,Socken-Sale,Zelte billig,Nur heute,3 für 2}'),
('parcels', 187, 4, 0, false, '{Parcel Express,Swift Post,Corner Parcels}',
  '{Delivered,At your door,It arrived}', '{Zugestellt,Liegt bereit,Ist da}'),
('codes', 143, 16, 0, false, '{Bike Corner,Town Library,Streambox,Ticket Booth}',
  '{Your code,Sign-in code,Login code}', '{Dein Code,Anmeldung,Login-Code}'),
('bills', 96, 0, 2, false, '{City Energy,Fast Fibre,Town Water}',
  '{Invoice paid,Your receipt,All paid}', '{Bezahlt,Quittung,Danke!}'),
('appointments', 37, 128, 0, false, '{Dr. Sommer,Salon Fern,Car Workshop}',
  '{Tuesday 9:30,At ten,Your visit}', '{Am Dienstag,Um zehn,Dein Termin}'),
('reviews', 58, 64, 0, false, '{Cosy Corner,Outdoor Barn,Ticket Booth}',
  '{How was it?,Rate us,Thoughts?}', '{Wie war es?,Bewerte uns,Sag mal?}'),
('networks', 121, 0, 0, false, '{Neighbour Hub,Club Circle}',
  '{New follower,3 new posts,Events nearby}', '{Neue Likes,3 Beiträge,Neue Termine}');

create temp table old as
select p.grp, i, p.signs, p.bill, p.unsub,
       p.sender[1 + (i % cardinality(p.sender))] as name,
       lower(replace(replace(p.sender[1 + (i % cardinality(p.sender))], ' ', '.'), '..', '.')) || '@example.com' as address,
       (case when current_setting('pictures.lang') = 'de' then p.subjects_de else p.subjects end)[1 + (i % cardinality(p.subjects))] as subject,
       now() - interval '70 days' - (i * interval '1 day' * 900 / p.n) - (length(p.grp) * interval '1 hour') as at
from pile p, generate_series(0, p.n - 1) as i;

insert into mail_header (owner_id, account_id, folder_id, uid, gmail_id, thread_id, from_text, subject, date, arrived, snippet, seen, starred, has_attachments, size, to_text, pattern, bill, unsub, signs)
select '00000000-0000-7000-8000-0000000000f1', '00000000-0000-7000-8000-00000000aa01', 'INBOX', 1000 + row_number() over (), 'o' || grp || i, '',
       name || ' <' || address || '>', subject, at, at, subject, true, false, false, 4096, '', grp, bill, unsub, signs
from old;

insert into mail_sort (owner_id, account_id, sender, pattern, grp, judged_by, made)
select distinct '00000000-0000-7000-8000-0000000000f1'::uuid, '00000000-0000-7000-8000-00000000aa01'::uuid, address, grp, grp, 'ai', now() from old;

-- the other mails were looked at and belong to no group
update mail_header set pattern = 'x', bill = 0, unsub = false, signs = 0 where pattern is null;
insert into mail_look (owner_id, run_id, state, step, started, updated, finished)
values ('00000000-0000-7000-8000-0000000000f1', gen_random_uuid(), 'done', 'ai', now() - interval '1 hour', now() - interval '1 hour', now() - interval '1 hour');

-- the folder for paid bills: the app's own suggestion is a German word
insert into mail_group_target (owner_id, grp, target, folder) values ('00000000-0000-7000-8000-0000000000f1', 'bills', 'folder', pg_temp.t('Invoices', 'Rechnungen'));

-- ---- vouchers found in the mail ----
insert into mail_coupon (id, owner_id, account_id, gmail_id, folder_id, uid, subject, kind, shop, code, value, expires, balance, found, notified_at)
select gen_random_uuid(), '00000000-0000-7000-8000-0000000000f1', '00000000-0000-7000-8000-00000000aa01', c.mail, 'INBOX', 0, c.shop, c.kind, pg_temp.t(c.shop, c.shop_de), pg_temp.t(c.code, c.code_de),
       pg_temp.t(c.value, c.value_de), case when c.days is null then null else current_date + c.days end, pg_temp.t(c.balance, c.balance_de), now() - interval '1 day', now()
from (values
  ('rshoes', 'coupon', 'Happy Feet Shoes', 'Schuhhaus Flink', 'TREAD15', 'SCHRITT15', '15 %', '15 %', 2, '', ''),
  ('rbooks', 'coupon', 'Paper Lantern Books', 'Buchladen Leselampe', 'READMORE', 'LESEN5', '5 €', '5 €', 12, '', ''),
  ('rgarden', 'coupon', 'The Green Patch', 'Das Grüne Beet', 'SEEDS-10', 'SAAT-10', '10 € off', '10 € Rabatt', 24, '', ''),
  ('rbike', 'coupon', 'Bike Corner', 'Radstube', 'RINGRING', 'KLINGEL', 'Free bell', 'Klingel gratis', 38, '', ''),
  ('rtable', 'coupon', 'Olive Garden Table', 'Gasthaus Olive', 'DESSERT', 'NACHTISCH', 'Free dessert', 'Dessert gratis', 57, '', ''),
  ('rnora', 'coupon', 'Cinema Little Star', 'Kino Sternchen', 'POPCORN2', 'POPCORN2', '2 for 1', '2 für 1', 80, '', ''),
  ('rbooks', 'points', 'Paper Lantern Books', 'Buchladen Leselampe', '', '', '', '', null, '340 points', '340 Punkte'),
  ('rparcel', 'points', 'Corner Bakery', 'Bäckerei Krume', '', '', '', '', null, '8 of 10 stamps', '8 von 10 Stempeln')
) as c(mail, kind, shop, shop_de, code, code_de, value, value_de, days, balance, balance_de);

-- ---- the answer Alex is writing (for the picture of the writing window; dev/pictures.cs opens it last) ----
create table picture_writing (to_text text, subject text, body text);
insert into picture_writing values (pg_temp.t('Grandma Rose <rose@example.com>', 'Oma Rosi <rose@example.com>'), pg_temp.t('Re: Sunday lunch?', 'Re: Sonntag Mittagessen?'),
  pg_temp.t(E'Dear Grandma,\n\nYes, please! We will be there at noon, and the dog is already excited about the potatoes. Can I bring a cake, or would that offend your pudding?',
            E'Liebe Oma,\n\nsehr gern! Wir sind um zwölf da, und der Hund freut sich schon auf die Kartoffeln. Soll ich einen Kuchen mitbringen, oder ist dein Pudding dann beleidigt?'));
