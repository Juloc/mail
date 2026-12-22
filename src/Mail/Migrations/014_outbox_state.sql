-- The outbox says what happened to a mail (DECISIONS 38). A row is waiting, sending (claimed, committed before the call) or failed; due_at is the next try.
-- message_id is made once when the mail is queued and is the same in every try. unsure: 0 the server never got it; 1 the connection broke while it was handed over,
-- so Sent is looked through before anything else; 2 it was looked for once and not found. resent: how often it went again after two such looks (once at most). reason is a code of outbox.reason.* of the last failed try.
-- told_at: the person got the one notice about a failed mail.
alter table mail_outbox drop constraint mail_outbox_state_check;
alter table mail_outbox add constraint mail_outbox_state_check check (state in ('waiting', 'sending', 'failed'));
alter table mail_outbox
    add column reason text,
    add column message_id text,
    add column attempts int not null default 0,
    add column unsure smallint not null default 0,
    add column resent smallint not null default 0,
    add column first_try timestamptz,
    add column started timestamptz,
    add column told_at timestamptz;
-- the default and the old column error stay, so the version before this one (0.1.0-dev.11) still runs on this table when the app has to go back
update mail_outbox set message_id = replace(gen_random_uuid()::text, '-', '') || '@outbox.invalid';
alter table mail_outbox alter column message_id set default replace(gen_random_uuid()::text, '-', '') || '@outbox.invalid';
alter table mail_outbox alter column message_id set not null;
-- a row that failed before this step: the old code gave up at the first fault of any kind, also after the server may have taken the mail
update mail_outbox set reason = case when error = 'not_connected' then 'unreachable' else 'unsure' end where state = 'failed';
-- a row that was due while the old version stopped may have left already (it had no Message-ID to look for): the person decides, it is never sent again by itself
update mail_outbox set state = 'failed', reason = 'unsure' where state = 'waiting' and due_at <= now();
