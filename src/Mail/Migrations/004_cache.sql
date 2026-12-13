-- The cache of mail headers per person, filled by the sync (slice D). Only the head and a snippet of 200 characters: never the text of a mail (DECISIONS 5).
-- A person's rows go with the person (AUTH-12).
create table mail_sync (
  owner_id   uuid not null references users (id) on delete cascade,
  folder_id  text not null,
  -- the highest UID fetched so far: a round asks only for newer ones
  last_uid   bigint not null default 0,
  synced_at  timestamptz,
  -- what the folders page and the places need to know about the folder (from the server's folder list)
  name       text not null default '',
  role       text not null default 'label',
  unread     integer not null default 0,
  primary key (owner_id, folder_id)
);

create table mail_header (
  owner_id         uuid not null references users (id) on delete cascade,
  folder_id        text not null,
  uid              bigint not null,
  gmail_id         text not null default '',
  thread_id        text not null default '',
  from_text        text not null default '',
  subject          text not null default '',
  date             timestamptz not null,
  snippet          text not null default '',
  seen             boolean not null default false,
  starred          boolean not null default false,
  has_attachments  boolean not null default false,
  size             bigint not null default 0,
  primary key (owner_id, folder_id, uid)
);
-- the list reads one person's mail newest first, by cursor (LIST-01)
create index mail_header_list_idx on mail_header (owner_id, date desc, folder_id desc, uid desc);
