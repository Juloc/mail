-- The mailbox of a person (slice A, connection): where it is and the app password, sealed with the base's SecretBox (bound to owner_id), never in clear text.
-- One row per person; a person without a row has no mailbox connected.
create table mail_account (
    owner_id   uuid primary key,
    address    text not null,
    imap_host  text not null,
    imap_port  int not null,
    smtp_host  text not null,
    smtp_port  int not null,
    secret     bytea not null,
    checked_at timestamptz
);
