-- Which passkey a session goes by, and when a provider last confirmed a mapped role (Postgres' 0025_access_lifetimes.sql says why).
ALTER TABLE user_sessions ADD COLUMN passkey BLOB;
ALTER TABLE user_sessions ADD COLUMN step_up_passkey BLOB;

ALTER TABLE grants ADD COLUMN confirmed_at TEXT;
UPDATE grants SET confirmed_at = max(created_at, coalesce(
    (SELECT max(s.authenticated_at) FROM user_sessions s WHERE s.user_id = grants.user_id AND s.method = 'oidc:' || substr(grants.source, length('provider:') + 1)), created_at))
WHERE source LIKE 'provider:%';
