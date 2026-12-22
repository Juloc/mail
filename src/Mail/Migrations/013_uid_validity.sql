-- The number under which the server's UIDs of a folder are valid (IMAP UIDVALIDITY). When it changes, every remembered UID of the folder may name another mail, so the sync forgets the folder and reads it again
-- (DECISIONS 36). Null: not known yet (the next round writes it down).
alter table mail_sync add column uid_validity bigint;
