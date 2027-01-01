-- The texts of mails on the server, sealed (DECISIONS 71). Content that can be fetched again from the mailbox: a dump may leave it out.
-- sealed null: the mail was too big or broken, or is not there; it is not asked for again.
create table mail_text (
  owner_id uuid not null,
  account_id uuid not null references mail_account (id) on delete cascade,
  gmail_id text not null,
  sealed bytea,
  size int not null default 0,
  stored_at timestamptz not null default now(),
  primary key (account_id, gmail_id));
alter table mail_text alter column sealed set storage external;          -- sealed bytes do not pack any further
create index mail_text_owner on mail_text (owner_id);
create index mail_header_mail on mail_header (owner_id, account_id, gmail_id);

alter table mail_account add column keep_texts boolean not null default true;
-- how much was taken today, and the pause after the mailbox refused
alter table mail_account add column texts_day date;
alter table mail_account add column texts_bytes bigint not null default 0;
alter table mail_account add column texts_paused_until timestamptz;
alter table mail_account add column texts_pauses int not null default 0;
