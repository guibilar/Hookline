-- The claim and the cleanup use "completed_at is null" in place of "pending".
alter table deliveries add constraint ck_deliveries_completed check ((status = 'pending') = (completed_at is null));
