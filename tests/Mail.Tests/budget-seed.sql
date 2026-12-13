-- Rows for the page budget test (PageBudgetTests): run once before the pages are asked, with the id of the test person as $1.
-- Slice D: 10 000 made-up mail headers in the inbox and some in the other places (SEC-06: made-up names only).
-- One statement (a data-changing WITH), because a statement with a parameter is prepared and a prepared statement takes one command only.
with folders as (insert into mail_sync (owner_id, folder_id, last_uid, name, role, unread) values
  ($1, 'INBOX', 10000, 'Inbox', 'inbox', 5000), ($1, 'Drafts', 0, 'Drafts', 'drafts', 0), ($1, 'Sent', 0, 'Sent', 'sent', 0), ($1, 'Trash', 0, 'Trash', 'trash', 0), ($1, 'Family', 0, 'Family', 'label', 0) returning 1)
insert into mail_header (owner_id, folder_id, uid, gmail_id, thread_id, from_text, subject, date, snippet, seen, starred, has_attachments, size)
select $1, 'INBOX', n, 'g' || n, 't' || n, 'Sender ' || n || ' <sender' || n || '@example.com>', 'Subject number ' || n, now() - make_interval(mins => n), 'A made-up snippet of mail number ' || n, n % 2 = 0, n % 7 = 0, n % 5 = 0, 1000
from generate_series(1, 10000) as n;
