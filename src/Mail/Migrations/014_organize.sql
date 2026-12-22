-- F2: organizing mail from the lists. A row of the list gets a stable id (made from its account, folder and Gmail id, so a row menu and a selection name the MAIL with one id: a folder that got
-- new numbers never turns a row's id into another mail; a mail without a Gmail id, which is never changed, takes its UID), and an Undo is a row that remembers what to put back (DATA-01: every row names its owner).
alter table mail_header add column row_id uuid generated always as (md5(account_id::text || '|' || folder_id || '|' || case when gmail_id <> '' then 'id:' || gmail_id else 'uid:' || uid::text end)::uuid) stored;
create index mail_header_row_idx on mail_header (owner_id, row_id);

-- one Undo: a move (the gmail ids find the mails again in the target folder) or a flag change (the values before, one per gmail id)
create table mail_undo (
    id          uuid primary key,
    owner_id    uuid not null references users (id) on delete cascade,
    account_id  uuid not null references mail_account (id) on delete cascade,
    kind        text not null check (kind in ('move', 'flag')),
    folder_id   text not null,
    target_id   text,
    flag        text check (flag in ('seen', 'starred')),
    gmail_ids   text[] not null,
    before      boolean[] not null default '{}',
    created     timestamptz not null
);
create index mail_undo_owner_idx on mail_undo (owner_id, created);
