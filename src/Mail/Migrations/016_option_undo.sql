-- The AI's set_mailbox_options keeps the values it replaced, so its Undo (one Guid, the id the answer names) can put them back.
-- A row is used once (the undo deletes it) and goes with the mailbox or the person. It holds no secret: only the shown name and the AI's settings.
create table mail_option_undo (
  id            uuid primary key,
  owner_id      uuid not null references users (id) on delete cascade,
  account_id    uuid not null references mail_account (id) on delete cascade,
  name          text not null,
  cleanup       text not null,
  coupon_folder text not null,
  coupon_promos boolean not null,
  made          timestamptz not null default now()
);
create index mail_option_undo_owner on mail_option_undo (owner_id, account_id);
