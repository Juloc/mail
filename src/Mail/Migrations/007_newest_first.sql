-- The sync starts at the newest mail and then walks back: low_uid is the lowest UID cached, complete says the folder's oldest mail is cached.
-- Only minutes-old data exists, so the cache is emptied once and fills again newest first.
alter table mail_sync add column low_uid bigint;
alter table mail_sync add column complete boolean not null default false;
delete from mail_header;
delete from mail_sync;
