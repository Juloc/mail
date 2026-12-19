-- S3: the AI makes a coupon list ("Gutscheine") from offer mails (DECISIONS 27). Both sources are off by default: nothing is read and no AI call is made.
-- coupon_folder: the folder id of one of the account's labels ('' = none); coupon_promos: also Gmail's tab "Werbung" (category:promotions).
alter table mail_account add column coupon_folder text not null default '';
alter table mail_account add column coupon_promos boolean not null default false;
-- The watermarks, like tidy_from_uid: the newest UID the cache had in the chosen label when it was first seen (mark_folder says which folder it is for), and the moment the tab was switched on.
-- The AI never reads what was there before the switch-on. Null while the source is off.
alter table mail_account add column coupon_from_uid bigint;
alter table mail_account add column coupon_mark_folder text not null default '';
alter table mail_account add column coupon_since timestamptz;

-- One row per coupon or points balance the AI found. The code is only ever one that stood verbatim in the mail's text. folder/uid say where to open the mail.
create table mail_coupon (
  id           uuid primary key,
  owner_id     uuid not null references users (id) on delete cascade,
  account_id   uuid not null references mail_account (id) on delete cascade,
  gmail_id     text not null default '',
  folder_id    text not null default '',
  uid          bigint not null default 0,
  subject      text not null default '',
  kind         text not null check (kind in ('coupon', 'points')),
  shop         text not null default '',
  code         text not null default '',
  value        text not null default '',
  expires      date,
  balance      text not null default '',
  found        timestamptz not null default now(),
  state        text not null default 'open' check (state in ('open', 'used', 'hidden')),
  notified_at  timestamptz
);
-- a repeat round adds nothing twice: one row per mail and code (or, without a code, per shop and kind)
create unique index mail_coupon_once on mail_coupon (owner_id, account_id, gmail_id, kind, (case when code <> '' then 'c:' || code else 's:' || lower(shop) end));
create index mail_coupon_owner on mail_coupon (owner_id, state, expires);

-- The mails the coupon worker has looked at, so an hourly round never asks about the same mail twice.
create table mail_coupon_seen (
  owner_id    uuid not null references users (id) on delete cascade,
  account_id  uuid not null references mail_account (id) on delete cascade,
  gmail_id    text not null,
  seen_at     timestamptz not null default now(),
  primary key (account_id, gmail_id)
);

-- Every AI call of the coupon worker, to keep to Mail's own daily budget (4 a day per person) in the database, across restarts.
create table mail_coupon_call (
  id        bigint generated always as identity primary key,
  owner_id  uuid not null references users (id) on delete cascade,
  made      timestamptz not null default now()
);
create index mail_coupon_call_owner on mail_coupon_call (owner_id, made desc);
