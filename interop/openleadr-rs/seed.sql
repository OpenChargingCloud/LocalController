-- The business logic the tests sign in as: client ID and secret "bl-client",
-- both and the hash as in fixtures/users.sql of openleadr-rs. The scope
-- write_users lets the tests make their VENs' logins over HTTP.
INSERT INTO "user" (id, reference, description, scopes, created, modified)
VALUES ('bl-client', 'bl-client-ref', null,
        '{"read_all", "write_vens_bl", "write_programs", "write_events", "write_users", "write_subscriptions_bl", "write_reports_bl"}',
        now(), now())
ON CONFLICT DO NOTHING;

INSERT INTO user_credentials (user_id, client_id, client_secret)
VALUES ('bl-client', 'bl-client', '$argon2id$v=19$m=16,t=2,p=1$MWt1QVNFdHdlZVJhNEZzUA$Rmkguwgaz+A2GWIaDRtv8w')
ON CONFLICT DO NOTHING;
