-- One row per conversation: the number of a row counts the mails of its thread in one account.
create index mail_header_thread on mail_header (owner_id, account_id, thread_id) where thread_id <> '';
