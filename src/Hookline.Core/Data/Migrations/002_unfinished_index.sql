-- The dashboard counts the waiting and dead deliveries of each endpoint. Successful ones are most of the table.
create index ix_deliveries_unfinished on deliveries (tenant_id, endpoint_id, status) where status <> 'succeeded';
