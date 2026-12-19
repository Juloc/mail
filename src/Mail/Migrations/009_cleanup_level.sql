-- How far the AI may tidy a mailbox (DECISIONS 11 of the KI-Mail slices): auto = moves into the person's existing labels without asking, review = proposes and the person confirms, off = never moves anything. Off is the safe default.
alter table mail_account add column cleanup text not null default 'off' check (cleanup in ('auto', 'review', 'off'));
