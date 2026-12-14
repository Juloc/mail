-- R2: several Gmail accounts per person. An account has its own id and a shown name; the app password is sealed bound to the account's id.
-- Nothing is deployed yet, so the cache is emptied here and fills again by the sync.
alter table mail_account drop constraint mail_account_pkey;
alter table mail_account add column id uuid not null default gen_random_uuid();
alter table mail_account add column name text not null default '';
alter table mail_account add primary key (id);
-- a person's accounts go with the person (AUTH-12)
alter table mail_account add constraint mail_account_owner_fk foreign key (owner_id) references users (id) on delete cascade;
create unique index mail_account_owner_address on mail_account (owner_id, lower(address));

-- the cache belongs to an account; owner_id stays in every row for the owner checks (DATA-03)
delete from mail_header;
delete from mail_sync;
drop index mail_header_list_idx;
alter table mail_header drop constraint mail_header_pkey;
alter table mail_sync drop constraint mail_sync_pkey;
alter table mail_sync add column account_id uuid not null references mail_account (id) on delete cascade;
alter table mail_header add column account_id uuid not null references mail_account (id) on delete cascade;
alter table mail_sync add primary key (account_id, folder_id);
alter table mail_header add primary key (account_id, folder_id, uid);
create index mail_header_list_idx on mail_header (owner_id, date desc, account_id desc, folder_id desc, uid desc);

-- mail waiting to leave and the AI's proposals name the account they go through (null only for a row of before)
alter table mail_outbox add column account_id uuid references mail_account (id) on delete cascade;
alter table mail_proposal add column account_id uuid references mail_account (id) on delete cascade;
