-- "Ab jetzt immer" (DECISIONS 65): a rule for one group, or for one or several senders. It moves mail that arrives from then on.
create table mail_rule (
    id        uuid primary key,
    owner_id  uuid not null references users (id) on delete cascade,
    grp       text,                              -- null: a rule for senders
    target    text not null check (target in ('archive', 'trash', 'folder')),
    folder    text not null default '',
    created   timestamptz not null,
    looked    timestamptz not null               -- when the person last saw the rule's new senders
);
create unique index mail_rule_group on mail_rule (owner_id, grp) where grp is not null;

-- own: the senders of a sender rule (a sender has one). Else a sender a group rule has met (first_seen) or that the person took out of it (excluded).
create table mail_rule_sender (
    rule_id     uuid not null references mail_rule (id) on delete cascade,
    owner_id    uuid not null references users (id) on delete cascade,
    sender      text not null,
    own         boolean not null,
    excluded    boolean not null default false,
    first_seen  timestamptz not null,
    primary key (rule_id, sender)
);
create unique index mail_rule_sender_own on mail_rule_sender (owner_id, sender) where own;
