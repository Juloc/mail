-- The Message-IDs of the conversation a mail in the writing window answers in (In-Reply-To stays in in_reply_to).
alter table mail_writing add column refs text not null default '';
-- The recipient as the mail answered named them ("Name <address>"), for the bar of the shrunk window.
alter table mail_writing add column to_name text not null default '';
