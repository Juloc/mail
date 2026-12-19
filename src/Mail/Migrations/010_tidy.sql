-- S2: the AI sorts new inbox mail into the person's EXISTING labels (DECISIONS 26).
-- The watermark: the newest inbox UID the cache had when the level was first seen other than off; the AI never looks at mail up to it. Null while the level is off (or the inbox is not synced yet).
alter table mail_account add column tidy_from_uid bigint;

-- One row per inbox mail the AI decided about: a proposal, a move, an undone move, a dismissed proposal, or "kept" (not asked again).
-- The head of the mail is kept here too: once a mail has left the inbox the cache forgets it, and the list "Zuletzt automatisch verschoben" still names it. Only the head, never a text (DECISIONS 5).
create table mail_tidy (
  id          uuid primary key,
  owner_id    uuid not null references users (id) on delete cascade,
  account_id  uuid not null references mail_account (id) on delete cascade,
  uid         bigint not null,
  gmail_id    text not null default '',
  target_id   text not null default '',
  from_text   text not null default '',
  subject     text not null default '',
  mail_date   timestamptz,
  state       text not null check (state in ('proposed', 'moved', 'undone', 'dismissed', 'kept')),
  made        timestamptz not null default now(),
  decided     timestamptz,
  unique (account_id, uid)
);
create index mail_tidy_owner on mail_tidy (owner_id, state, made desc);

-- Every AI call the tidy worker made, to keep to Mail's own daily budget (8 a day per person) in the database, across restarts.
create table mail_tidy_call (
  id        bigint generated always as identity primary key,
  owner_id  uuid not null references users (id) on delete cascade,
  made      timestamptz not null default now()
);
create index mail_tidy_call_owner on mail_tidy_call (owner_id, made desc);
