-- The unread numbers of the menu and the lists are counted in the copy itself (round 15): the unread rows alone, so counting them stays cheap.
create index mail_header_unread on mail_header (owner_id, account_id, folder_id) where not seen;
