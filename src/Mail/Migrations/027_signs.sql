-- Aufräumen (DECISIONS 66): what a mail's own words say against (or for) a group, as a set of bits (MailSigns); null: not looked at yet, and then the mail is in no group.
alter table mail_header add column signs smallint;
create index mail_header_unsigned on mail_header (owner_id) where signs is null;

-- The groups found with the wider rules are looked for again: only what Mail worked out itself, never a person's "no", a target, a rule or a run.
delete from mail_sort where (judged_by = 'rule' and grp = 'newsletters') or (judged_by = 'ai' and grp in ('newsletters', 'offers', 'parcels', 'codes'));
delete from mail_look;
