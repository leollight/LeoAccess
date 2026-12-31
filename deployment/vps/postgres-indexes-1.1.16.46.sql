-- Idempotent, non-blocking indexes for the Phase 1 read-path fixes.
-- Run with psql (autocommit; CREATE INDEX CONCURRENTLY cannot run in a transaction):
--   sudo -u postgres psql -d leoaccess_prod -v ON_ERROR_STOP=1 -f postgres-indexes-1.1.16.46.sql
\set ON_ERROR_STOP on

CREATE EXTENSION IF NOT EXISTS pg_trgm;

CREATE INDEX CONCURRENTLY IF NOT EXISTS ix_devices_enrolled_via_token_id
    ON devices ("EnrolledViaTokenId");
CREATE INDEX CONCURRENTLY IF NOT EXISTS ix_devices_status
    ON devices ("Status");
CREATE INDEX CONCURRENTLY IF NOT EXISTS ix_devices_registered_at
    ON devices ("RegisteredAt");

CREATE INDEX CONCURRENTLY IF NOT EXISTS ix_enrolment_tokens_issued_by_user_id
    ON enrolment_tokens ("IssuedByUserId");
CREATE INDEX CONCURRENTLY IF NOT EXISTS ix_enrolment_tokens_owner_user_id
    ON enrolment_tokens ("OwnerUserId");
CREATE INDEX CONCURRENTLY IF NOT EXISTS ix_enrolment_tokens_used_by_device_id
    ON enrolment_tokens ("UsedByDeviceId");
CREATE INDEX CONCURRENTLY IF NOT EXISTS ix_enrolment_tokens_target_device_id
    ON enrolment_tokens ("TargetDeviceId");
CREATE INDEX CONCURRENTLY IF NOT EXISTS ix_enrolment_tokens_created_at
    ON enrolment_tokens ("CreatedAt");
CREATE INDEX CONCURRENTLY IF NOT EXISTS ix_enrolment_tokens_expires_at
    ON enrolment_tokens ("ExpiresAt");

CREATE INDEX CONCURRENTLY IF NOT EXISTS ix_sessions_host_device_state
    ON sessions ("HostDeviceId", "State");
CREATE INDEX CONCURRENTLY IF NOT EXISTS ix_sessions_created_at
    ON sessions ("CreatedAt");

CREATE INDEX CONCURRENTLY IF NOT EXISTS ix_audit_events_target_device_id
    ON audit_events ("TargetDeviceId");
CREATE INDEX CONCURRENTLY IF NOT EXISTS ix_audit_events_actor_user_id
    ON audit_events ("ActorUserId");
CREATE INDEX CONCURRENTLY IF NOT EXISTS ix_audit_events_event_type
    ON audit_events ("EventType");
CREATE INDEX CONCURRENTLY IF NOT EXISTS ix_audit_events_event_type_trgm
    ON audit_events USING gin ("EventType" gin_trgm_ops);
CREATE INDEX CONCURRENTLY IF NOT EXISTS ix_audit_events_actor_email_trgm
    ON audit_events USING gin ("ActorEmail" gin_trgm_ops);
CREATE INDEX CONCURRENTLY IF NOT EXISTS ix_audit_events_summary_trgm
    ON audit_events USING gin ("Summary" gin_trgm_ops);

CREATE INDEX CONCURRENTLY IF NOT EXISTS ix_host_credit_transactions_type_reference
    ON host_credit_transactions ("TransactionType", "Reference");
