-- Aufräumen, step 1 (DECISIONS 64): Mail finds groups of old mail that could be tidied. Not the hourly sorting into labels of 010_tidy.
-- On the cached heads: the sender's address (from from_text), the subject pattern, the word about a bill (0 none, 1 money open, 2 paid) and the List-Unsubscribe mark.
-- pattern and bill are filled by a look-through (null: not yet looked at), unsub by one IMAP search per folder. A mail whose head changes is looked at anew.
alter table mail_header add column sender text not null generated always as (lower(coalesce(substring(from_text from '<([^<>]*)>[^<>]*$'), btrim(from_text)))) stored;
alter table mail_header add column pattern text;
alter table mail_header add column bill smallint;
alter table mail_header add column unsub boolean;
create index mail_header_unlooked on mail_header (owner_id) where pattern is null;

-- One row per sort (sender and subject pattern of an account) that was judged: its group, or 'none', by a rule or by the AI.
create table mail_sort (
    owner_id    uuid not null references users (id) on delete cascade,
    account_id  uuid not null references mail_account (id) on delete cascade,
    sender      text not null,
    pattern     text not null,
    grp         text not null check (grp in ('newsletters', 'offers', 'parcels', 'bills', 'codes', 'appointments', 'reviews', 'networks', 'none')),
    judged_by   text not null check (judged_by in ('rule', 'ai')),
    made        timestamptz not null,
    primary key (owner_id, account_id, sender, pattern)
);

-- The person's "no": one mail (account and lasting id), or every mail of a sender, in one group. It is never proposed again.
create table mail_sort_no (
    id          uuid primary key,
    owner_id    uuid not null references users (id) on delete cascade,
    grp         text not null,
    sender      text not null default '',
    account_id  uuid references mail_account (id) on delete cascade,
    gmail_id    text not null default '',
    made        timestamptz not null,
    check ((sender <> '' and account_id is null and gmail_id = '') or (sender = '' and account_id is not null and gmail_id <> ''))
);
create unique index mail_sort_no_sender on mail_sort_no (owner_id, grp, sender) where sender <> '';
create unique index mail_sort_no_mail on mail_sort_no (owner_id, grp, account_id, gmail_id) where gmail_id <> '';

-- Where the mails of a group go, when the person changed it (else the default of the group).
create table mail_group_target (
    owner_id  uuid not null references users (id) on delete cascade,
    grp       text not null,
    target    text not null check (target in ('archive', 'trash', 'folder')),
    folder    text not null default '',
    primary key (owner_id, grp)
);

-- The one look-through of a person: the newest run and how far it is. run_id tells a job whether it is still the current one.
create table mail_look (
    owner_id   uuid primary key references users (id) on delete cascade,
    run_id     uuid not null,
    state      text not null check (state in ('running', 'done', 'stopped', 'failed')),
    step       text not null default 'reading',
    done       integer not null default 0,
    total      integer not null default 0,
    calls      integer not null default 0,
    left_over  integer not null default 0,
    error      text,
    started    timestamptz not null,
    updated    timestamptz not null,
    finished   timestamptz
);

-- Every AI call of a look-through, for the cap a day.
create table mail_look_call (
    id        bigint generated always as identity primary key,
    owner_id  uuid not null references users (id) on delete cascade,
    made      timestamptz not null
);
create index mail_look_call_owner on mail_look_call (owner_id, made desc);
