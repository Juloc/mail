-- Aufräumen, step 2 (DECISIONS 65): a run that moves what a person chose (or what a rule found), kept for 30 days so the whole run can be taken back.
create table mail_clean_run (
    id        uuid primary key,
    owner_id  uuid not null references users (id) on delete cascade,
    rule_id   uuid,                  -- null: the person pressed "Aufräumen"; else the rule's run of one day (the rule may be gone, the run stays)
    day       date,
    state     text not null check (state in ('running', 'done', 'stopped', 'failed')),
    undo      text check (undo in ('running', 'done', 'failed')),
    created   timestamptz not null,
    updated   timestamptz not null,
    finished  timestamptz
);
create index mail_clean_run_owner on mail_clean_run (owner_id, created desc);
create unique index mail_clean_run_day on mail_clean_run (owner_id, rule_id, day) where rule_id is not null and undo is null;

-- Every mail of a run, fixed when it starts: where it goes, and once moved from where it came and the labels it had. A mail is in a run once.
create table mail_clean_item (
    run_id       uuid not null references mail_clean_run (id) on delete cascade,
    owner_id     uuid not null references users (id) on delete cascade,
    account_id   uuid not null references mail_account (id) on delete cascade,
    gmail_id     text not null,
    grp          text not null default '',      -- '': a rule for a sender
    sender       text not null,
    target       text not null check (target in ('archive', 'trash', 'folder')),
    folder       text not null default '',
    from_folder  text not null default '',
    to_folder    text not null default '',
    labels       text[] not null default '{}',
    state        text not null default 'waiting' check (state in ('waiting', 'moved', 'kept', 'gone', 'failed', 'restored', 'lost')),
    reason       text not null default '',
    primary key (run_id, account_id, gmail_id)
);
create index mail_clean_item_waiting on mail_clean_item (run_id, account_id, target, folder) where state = 'waiting';
create index mail_clean_item_mail on mail_clean_item (owner_id, account_id, gmail_id);
