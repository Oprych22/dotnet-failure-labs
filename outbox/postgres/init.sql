-- Lab 2 database: one schema and one role per service. Runs once, on a fresh (in-memory) data directory.
-- Role passwords come from the container's environment (outbox/.env), read with psql's \getenv.
-- The services create their own tables at start (CREATE TABLE IF NOT EXISTS).
\getenv api_pw API_DB_PASSWORD
\getenv sender_pw SENDER_DB_PASSWORD
\getenv bank_pw BANK_DB_PASSWORD

CREATE ROLE api LOGIN PASSWORD :'api_pw';
CREATE ROLE sender LOGIN PASSWORD :'sender_pw';
CREATE ROLE bank LOGIN PASSWORD :'bank_pw';

REVOKE ALL ON SCHEMA public FROM PUBLIC;
CREATE SCHEMA api AUTHORIZATION api;
CREATE SCHEMA sender AUTHORIZATION sender;
CREATE SCHEMA bank AUTHORIZATION bank;
