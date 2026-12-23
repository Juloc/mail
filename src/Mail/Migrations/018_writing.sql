-- The writing window (the owner's wish of 22 Dec): the one mail a person is writing right now, kept in Mail so it survives moving through the app; it goes into the mailbox's drafts when it is closed or set aside.
-- One row per person (one window at a time). draft_id: the lasting id of the mailbox's draft it was opened from (that one goes to the trash once it is saved again or sent). start_hash: what the window began with,
-- so an untouched window leaves nothing behind. meta holds the names and types of the files, files their contents in the same order.
create table mail_writing (
    owner_id uuid primary key references users (id) on delete cascade,
    id uuid not null,
    origin text not null default '',
    mode text not null default 'new',
    account_id uuid,
    to_text text not null default '',
    cc_text text not null default '',
    bcc_text text not null default '',
    subject text not null default '',
    body text not null default '',
    in_reply_to text,
    meta jsonb not null default '[]',
    files bytea[] not null default '{}',
    draft_id text not null default '',
    problem text,
    left_out int not null default 0,
    start_hash text not null default '',
    updated timestamptz not null default now()
);
-- whom a mail went to, one address line each, for the suggestions of the address field; null: not asked yet (sent mail cached before this)
alter table mail_header add column to_text text;
