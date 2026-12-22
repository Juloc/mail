-- The time the server took a mail in (IMAP INTERNALDATE). The lists and conversations sort by it, so a mail whose Date header says 2030 does not stay on top for good. Null until the sync knows it (it fills old rows
-- a batch a round, asking for this time alone); until then the Date header counts.
alter table mail_header add column arrived timestamptz;

drop index mail_header_list_idx;
create index mail_header_list_idx on mail_header (owner_id, (coalesce(arrived, date)) desc, account_id desc, folder_id desc, uid desc);
create index mail_header_unarrived_idx on mail_header (account_id, folder_id, uid desc) where arrived is null;
