-- Lab 1 database: one schema and one role per service. Runs once, on a fresh (in-memory) data directory.
-- Role passwords come from the container's environment (auth/.env), read with psql's \getenv.
\getenv payments_pw PAYMENTS_DB_PASSWORD
\getenv approvals_pw APPROVALS_DB_PASSWORD
\getenv ledger_pw LEDGER_DB_PASSWORD

CREATE ROLE payments LOGIN PASSWORD :'payments_pw';
CREATE ROLE approvals LOGIN PASSWORD :'approvals_pw';
CREATE ROLE ledger LOGIN PASSWORD :'ledger_pw';

REVOKE ALL ON SCHEMA public FROM PUBLIC;
CREATE SCHEMA payments AUTHORIZATION payments;
CREATE SCHEMA approvals AUTHORIZATION approvals;
CREATE SCHEMA ledger AUTHORIZATION ledger;

-- How much each approver may approve. user_id is the Keycloak sub, fixed in keycloak/realm-lab.json.
CREATE TABLE approvals.limits (
    user_id uuid PRIMARY KEY,
    amount  numeric(12, 2) NOT NULL
);
ALTER TABLE approvals.limits OWNER TO approvals;

INSERT INTO approvals.limits (user_id, amount) VALUES
    ('decc30ae-6eb3-46ae-8d1b-6ab42315fd8a', 10000),    -- priya
    ('d0efe017-d84a-4a59-953c-017cf66dd3db', 1000000),  -- lee
    ('5415fe60-f8c1-4cde-95a1-e406c6073aff', 10000);    -- ana

-- One approval per payment: Approvals takes the row before it writes to the ledger, so a second approve is refused.
-- Only the approvals role owns it; payments and ledger cannot see it.
CREATE TABLE approvals.approvals (
    payment_id   uuid PRIMARY KEY,
    approved_by  text NOT NULL,
    ledger_entry uuid,
    approved_at  timestamptz NOT NULL DEFAULT now()
);
ALTER TABLE approvals.approvals OWNER TO approvals;

-- Chapter 2: the BFF's own role and schema (its session store).
\getenv bff_pw BFF_DB_PASSWORD
CREATE ROLE bff LOGIN PASSWORD :'bff_pw';
CREATE SCHEMA bff AUTHORIZATION bff;
