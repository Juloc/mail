-- A folder the mail server refuses (IMAP NO to open or search) is not asked again every minute: the sync remembers when and how often, and waits (1 h, doubling, at most 1 day).
-- A successful round clears both.
alter table mail_sync add column refused_at timestamptz;
alter table mail_sync add column refusals int not null default 0;
