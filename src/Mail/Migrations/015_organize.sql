-- F2: organizing mail from the lists. A row of the list gets a stable id (made from its account, folder and Gmail id, so a row menu and a selection name the MAIL with one id: a folder that got
-- new numbers never turns a row's id into another mail; a mail without a Gmail id, which is never changed, takes its UID), and an Undo is a row that remembers what to put back (DATA-01: every row names its owner).
alter table mail_header add column row_id uuid generated always as (md5(account_id::text || '|' || folder_id || '|' || case when gmail_id <> '' then 'id:' || gmail_id else 'uid:' || uid::text end)::uuid) stored;
create index mail_header_row_idx on mail_header (owner_id, row_id);

-- one Undo: a move (the gmail ids find the mails again in the target folder) or a flag change (the values before, one per gmail id).
-- labels: the Gmail labels each moved mail had before, {"gmail id": ["Familie", "\\Inbox"]}; the Undo gives the missing ones back.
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
    labels      jsonb not null default '{}',
    created     timestamptz not null
);
create index mail_undo_owner_idx on mail_undo (owner_id, created);

-- the same for a move of the clean-up, for its Undo
alter table mail_tidy add column labels text[] not null default '{}';

-- Mails the clean-up never judges (DECISIONS 36): the app brought them into the inbox (the person's own step, or the AI's with their press), or the clean-up had decided about them before the inbox got new numbers.
-- By Gmail id: the number of a mail that comes back is a new one.
create table mail_tidy_leave (
    owner_id    uuid not null references users (id) on delete cascade,
    account_id  uuid not null references mail_account (id) on delete cascade,
    gmail_id    text not null,
    primary key (account_id, gmail_id)
);

-- A move that was asked for and not yet written down: stored before the server is asked and deleted with the Undo, so it survives a lost answer or a failed write and a later try knows the move was its own, and which labels the mail had.
-- step: the move proposal or clean-up proposal it belongs to; all zeros for a step on the lists. Kept for one day.
create table mail_move_try (
    owner_id    uuid not null references users (id) on delete cascade,
    account_id  uuid not null references mail_account (id) on delete cascade,
    step        uuid not null,
    from_id     text not null,
    to_id       text not null,
    gmail_id    text not null,
    labels      text[] not null default '{}',
    made        timestamptz not null default now(),
    primary key (account_id, step, from_id, to_id, gmail_id)
);
