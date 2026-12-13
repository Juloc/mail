-- An entry may have a day it is due (the timeline shows entries by it). Null means "no date"; the entries before this script have none.
alter table sk_items add column due date;
-- the month view reads one person's entries between two days along this index
create index sk_items_due_idx on sk_items (user_id, due) where due is not null;
