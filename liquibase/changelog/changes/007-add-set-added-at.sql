--liquibase formatted sql

--changeset legolist:007-add-set-added-at
-- Nullable on purpose: sets added before this column existed have no recorded date.
ALTER TABLE lego_sets ADD COLUMN added_at TIMESTAMPTZ;
--rollback ALTER TABLE lego_sets DROP COLUMN added_at;
