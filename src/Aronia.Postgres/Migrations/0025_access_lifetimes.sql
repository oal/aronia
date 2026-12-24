-- The passkey a session was started with and the one it last stepped up with (credential ids): removing a passkey ends the
-- sessions that go by it. Null where the method isn't a passkey, and for a session from before this column.
ALTER TABLE user_sessions ADD COLUMN passkey bytea;
ALTER TABLE user_sessions ADD COLUMN step_up_passkey bytea;

-- When an identity provider last said the person has the role: at their last sign-in through it. Null for a grant made by hand.
-- For the grants there are, the last sign-in a session still tells of, else when the role was first mapped.
ALTER TABLE grants ADD COLUMN confirmed_at timestamptz;
UPDATE grants g SET confirmed_at = greatest(g.created_at,
    (SELECT max(s.authenticated_at) FROM user_sessions s WHERE s.user_id = g.user_id AND s.method = 'oidc:' || substr(g.source, length('provider:') + 1)))
WHERE g.source LIKE 'provider:%';
