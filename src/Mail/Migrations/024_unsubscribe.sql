-- What was unsubscribed when and how (DECISIONS 61), so the page can say so. Only what Mail did itself: a one-click request or a mail; a link it only shows is not kept.
create table mail_unsubscribe (
    owner_id  uuid not null references users (id) on delete cascade,
    sender    text not null,
    how       text not null check (how in ('oneclick', 'mail')),
    at        timestamptz not null,
    primary key (owner_id, sender)
);
