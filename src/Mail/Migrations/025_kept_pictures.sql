-- Pictures of new inbox mails, fetched when the mail arrives and kept sealed on disk (decision 62). Only addresses' hashes, sizes and random file names stand here, nothing of the mail.
-- One row per picture that was asked for; file '' : it gave none, and is not asked for again while the row lasts.
create table mail_picture (
    owner_id uuid not null,
    account_id uuid not null references mail_account (id) on delete cascade,
    gmail_id text not null,
    address_hash bytea not null,
    file text not null default '',
    size bigint not null default 0,
    type text not null default '',
    fetched_at timestamptz not null,
    expires_at timestamptz not null,
    primary key (account_id, gmail_id, address_hash)
);
create index mail_picture_owner on mail_picture (owner_id, fetched_at);
create index mail_picture_expires on mail_picture (expires_at);

-- the new mails that wait for their pictures
create table mail_picture_job (
    owner_id uuid not null,
    account_id uuid not null references mail_account (id) on delete cascade,
    gmail_id text not null,
    due_at timestamptz not null,
    tries int not null default 0,
    primary key (account_id, gmail_id)
);

-- only mail that arrives after this is ever fetched ahead
create table mail_picture_since (at timestamptz not null);
insert into mail_picture_since (at) values (now());

-- the files whose row is gone (also by the cascade of a removed mailbox or person), until they are deleted
create table mail_picture_gone (file text primary key);

create function mail_picture_file_gone() returns trigger language plpgsql as $$
begin
    insert into mail_picture_gone (file) select file from old_rows where file <> '' on conflict do nothing;
    return null;
end $$;
create trigger mail_picture_deleted after delete on mail_picture referencing old table as old_rows for each statement execute function mail_picture_file_gone();

-- a mail that shows up in the trash or in spam, wherever it was moved from, takes its pictures along at once
create function mail_picture_binned() returns trigger language plpgsql as $$
begin
    delete from mail_picture p using new_rows n, mail_sync s
        where s.account_id = n.account_id and s.folder_id = n.folder_id and s.role in ('trash', 'junk') and p.account_id = n.account_id and p.gmail_id = n.gmail_id;
    delete from mail_picture_job j using new_rows n, mail_sync s
        where s.account_id = n.account_id and s.folder_id = n.folder_id and s.role in ('trash', 'junk') and j.account_id = n.account_id and j.gmail_id = n.gmail_id;
    return null;
end $$;
create trigger mail_header_binned after insert on mail_header referencing new table as new_rows for each statement execute function mail_picture_binned();
