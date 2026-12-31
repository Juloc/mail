-- How often a mail of a run lies in the folder it is taken from: every copy moves, so the numbers of a run count every one (C-33).
alter table mail_clean_item add column copies int not null default 1;
