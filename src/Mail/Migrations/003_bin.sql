-- The bin (decision 484): deleting an entry moves it here for 30 days (deleted_at is when); the toast's Undo takes it back, the housekeeping removes what is older. Every read says "deleted_at is null".
alter table sk_items add column deleted_at timestamptz;
create index sk_items_bin_idx on sk_items (deleted_at) where deleted_at is not null;
