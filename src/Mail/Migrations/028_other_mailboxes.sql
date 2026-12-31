-- A mailbox at any mail server with IMAP and SMTP, beside Gmail (DECISIONS 67). Additive: every row that exists is a Gmail account and stays exactly as it is
-- (kind gmail, encrypted from the first byte on both ways, signed in with the address, no folder chosen by hand).
alter table mail_account add column kind text not null default 'gmail' check (kind in ('gmail', 'other'));
-- how the connection is encrypted: from the first byte (tls) or by STARTTLS, which the server must then offer
alter table mail_account add column imap_security text not null default 'tls' check (imap_security in ('tls', 'starttls'));
alter table mail_account add column smtp_security text not null default 'tls' check (smtp_security in ('tls', 'starttls'));
-- the name for the sign-in; empty: the address
alter table mail_account add column user_name text not null default '';
-- the folders the person chose where the server marks and names none; empty: found by itself
alter table mail_account add column drafts_folder text not null default '';
alter table mail_account add column sent_folder text not null default '';
alter table mail_account add column trash_folder text not null default '';
alter table mail_account add column archive_folder text not null default '';
