-- Slice F: mail waiting to leave. A row lives only until it is sent or undone, then it is deleted (DATA-01: every row names its owner).
-- payload is the OutgoingMail as json without the file contents; files holds the contents in the same order as payload's Files.
create table mail_outbox (
    id uuid primary key,
    owner_id uuid not null,
    payload jsonb not null,
    files bytea[] not null default '{}',
    due_at timestamptz not null,
    state text not null default 'waiting' check (state in ('waiting', 'failed')),
    error text
);
create index mail_outbox_owner on mail_outbox (owner_id);
create index mail_outbox_due on mail_outbox (due_at) where state = 'waiting';
