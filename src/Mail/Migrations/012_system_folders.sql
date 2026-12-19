-- Gmail's spam and "important" folders and its "[Gmail]" container were kept as labels, so the AI could sort mail into spam (DECISIONS 30).
-- The sync now gives spam and important their own roles and skips the container; the rows of the container go here (the next round writes the roles of the others).
delete from mail_header h using mail_sync s where s.owner_id = h.owner_id and s.account_id = h.account_id and s.folder_id = h.folder_id and s.name in ('[Gmail]', '[Google Mail]');
delete from mail_sync where name in ('[Gmail]', '[Google Mail]');
update mail_sync set role = 'junk' where role = 'label' and lower(name) in ('spam', 'junk', 'junk e-mail');
update mail_sync set role = 'important' where role = 'label' and lower(name) in ('important', 'wichtig');
