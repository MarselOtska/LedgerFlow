-- The accounting rules PostgreSQL enforces itself.
--
-- The application connects as a member of ledgerflow_app. That role can read the ledger and call the
-- functions below, but it cannot write to accounts, account_balances, journal_entries or postings directly.
-- Balances therefore change in exactly one place: ledger.append_posting.

ALTER TABLE ledger.account_balances SET (fillfactor = 70);
ALTER TABLE ledger.outbox_messages SET (fillfactor = 80);

-- ---------------------------------------------------------------------------
-- Write functions
-- ---------------------------------------------------------------------------

CREATE FUNCTION ledger.ensure_ledger(p_tenant_id text, p_currency text, p_minor_unit_digits integer)
RETURNS TABLE (ledger_id uuid, funding_account_id uuid)
LANGUAGE plpgsql SECURITY DEFINER SET search_path = ledger, pg_temp AS $$
DECLARE
    v_ledger_id uuid;
    v_account_id uuid;
BEGIN
    IF NOT EXISTS (SELECT 1 FROM ledgers l WHERE l.tenant_id = p_tenant_id AND l.currency = p_currency) THEN
        -- A concurrent creator makes this wait, then insert nothing. Only the winner opens the funding account.
        INSERT INTO ledgers (id, tenant_id, currency, minor_unit_digits, created_at)
        VALUES (uuidv7(), p_tenant_id, p_currency, p_minor_unit_digits, now())
        ON CONFLICT (tenant_id, currency) DO NOTHING
        RETURNING id INTO v_ledger_id;

        IF v_ledger_id IS NOT NULL THEN
            INSERT INTO accounts (id, ledger_id, tenant_id, name, kind, status, currency, normal_side, created_at)
            VALUES (uuidv7(), v_ledger_id, p_tenant_id, 'System funding ' || p_currency, 'system_funding', 'active', p_currency, 'debit', now())
            RETURNING id INTO v_account_id;

            INSERT INTO account_balances (account_id, posted_debits, posted_credits, normal_side, allow_negative, version, updated_at)
            VALUES (v_account_id, 0, 0, 'debit', true, 0, now());
        END IF;
    END IF;

    RETURN QUERY
        SELECT l.id, a.id
        FROM ledgers l
        JOIN accounts a ON a.ledger_id = l.id AND a.kind = 'system_funding'
        WHERE l.tenant_id = p_tenant_id AND l.currency = p_currency;
END $$;

CREATE FUNCTION ledger.open_account(p_id uuid, p_ledger_id uuid, p_tenant_id text, p_name text, p_created_at timestamptz)
RETURNS void
LANGUAGE plpgsql SECURITY DEFINER SET search_path = ledger, pg_temp AS $$
BEGIN
    INSERT INTO accounts (id, ledger_id, tenant_id, name, kind, status, currency, normal_side, created_at)
    SELECT p_id, l.id, l.tenant_id, p_name, 'customer', 'active', l.currency, 'credit', p_created_at
    FROM ledgers l
    WHERE l.id = p_ledger_id AND l.tenant_id = p_tenant_id;

    IF NOT FOUND THEN
        RAISE EXCEPTION 'ledger % does not belong to this tenant', p_ledger_id USING ERRCODE = 'LF001';
    END IF;

    INSERT INTO account_balances (account_id, posted_debits, posted_credits, normal_side, allow_negative, version, updated_at)
    VALUES (p_id, 0, 0, 'credit', false, 0, p_created_at);
END $$;

CREATE FUNCTION ledger.open_journal(p_id uuid, p_tenant_id text, p_transfer_id uuid, p_kind text, p_description text, p_created_at timestamptz)
RETURNS void
LANGUAGE sql SECURITY DEFINER SET search_path = ledger, pg_temp AS $$
    INSERT INTO journal_entries (id, tenant_id, transfer_id, kind, description, created_at)
    VALUES (p_id, p_tenant_id, p_transfer_id, p_kind, p_description, p_created_at);
$$;

-- Adds one posting and moves the cached balance with it. Both rows change in the same statement sequence of the
-- same transaction, so the projection cannot drift from the history through this path.
CREATE FUNCTION ledger.append_posting(
    p_id uuid, p_journal_id uuid, p_account_id uuid, p_direction text, p_amount_minor bigint, p_currency text, p_created_at timestamptz)
RETURNS void
LANGUAGE plpgsql SECURITY DEFINER SET search_path = ledger, pg_temp AS $$
DECLARE
    v_version bigint;
    v_balance bigint;
BEGIN
    -- posted_xid ties a journal to the transaction that created it. Once that commits, the journal is closed.
    IF NOT EXISTS (
        SELECT 1
        FROM journal_entries j
        JOIN accounts a ON a.id = p_account_id AND a.tenant_id = j.tenant_id AND a.currency = p_currency
        WHERE j.id = p_journal_id AND j.posted_xid = pg_current_xact_id()) THEN
        RAISE EXCEPTION 'journal % is closed, or account % has another tenant or currency', p_journal_id, p_account_id
            USING ERRCODE = 'LF002';
    END IF;

    UPDATE account_balances b
    SET posted_debits  = b.posted_debits  + CASE p_direction WHEN 'debit'  THEN p_amount_minor ELSE 0 END,
        posted_credits = b.posted_credits + CASE p_direction WHEN 'credit' THEN p_amount_minor ELSE 0 END,
        version = b.version + 1,
        updated_at = p_created_at
    WHERE b.account_id = p_account_id
    RETURNING b.version,
              CASE b.normal_side WHEN 'credit' THEN b.posted_credits - b.posted_debits ELSE b.posted_debits - b.posted_credits END
    INTO STRICT v_version, v_balance;

    INSERT INTO postings (id, journal_id, account_id, direction, amount_minor, currency, account_version, balance_after, created_at)
    VALUES (p_id, p_journal_id, p_account_id, p_direction, p_amount_minor, p_currency, v_version, v_balance, p_created_at);
END $$;

-- The recovery action reconciliation suggests for a drifted balance: recompute it from the immutable postings.
-- Granted to no application role. An operator runs it as the schema owner.
CREATE FUNCTION ledger.rebuild_balance(p_account_id uuid)
RETURNS void
LANGUAGE plpgsql SET search_path = ledger, pg_temp AS $$
BEGIN
    PERFORM 1 FROM account_balances WHERE account_id = p_account_id FOR UPDATE;
    UPDATE account_balances b
    SET posted_debits = h.debits, posted_credits = h.credits, version = h.version, updated_at = now()
    FROM (
        SELECT coalesce(sum(amount_minor) FILTER (WHERE direction = 'debit'), 0)::bigint AS debits,
               coalesce(sum(amount_minor) FILTER (WHERE direction = 'credit'), 0)::bigint AS credits,
               coalesce(max(account_version), 0) AS version
        FROM postings WHERE account_id = p_account_id) h
    WHERE b.account_id = p_account_id;
END $$;

-- ---------------------------------------------------------------------------
-- Checks that run at commit, when the whole transaction is visible
-- ---------------------------------------------------------------------------

CREATE FUNCTION ledger.check_journal_balanced() RETURNS trigger
LANGUAGE plpgsql SET search_path = ledger, pg_temp AS $$
DECLARE
    v_postings bigint;
BEGIN
    SELECT count(*) INTO v_postings FROM postings WHERE journal_id = NEW.id;
    IF v_postings < 2 THEN
        RAISE EXCEPTION 'journal % has % posting(s), at least 2 are required', NEW.id, v_postings USING ERRCODE = 'LF003';
    END IF;

    IF EXISTS (
        SELECT 1 FROM postings WHERE journal_id = NEW.id
        GROUP BY currency
        HAVING sum(CASE direction WHEN 'debit' THEN amount_minor ELSE -amount_minor END) <> 0) THEN
        RAISE EXCEPTION 'journal % does not balance', NEW.id USING ERRCODE = 'LF004';
    END IF;

    RETURN NULL;
END $$;

CREATE CONSTRAINT TRIGGER journal_must_balance
    AFTER INSERT ON ledger.journal_entries
    DEFERRABLE INITIALLY DEFERRED
    FOR EACH ROW EXECUTE FUNCTION ledger.check_journal_balanced();

CREATE FUNCTION ledger.check_transfer_effect() RETURNS trigger
LANGUAGE plpgsql SET search_path = ledger, pg_temp AS $$
DECLARE
    v_journal_id uuid;
BEGIN
    SELECT id INTO v_journal_id FROM journal_entries WHERE transfer_id = NEW.id;

    IF NEW.status = 'rejected' THEN
        IF v_journal_id IS NOT NULL THEN
            RAISE EXCEPTION 'rejected transfer % has a journal', NEW.id USING ERRCODE = 'LF005';
        END IF;
        RETURN NULL;
    END IF;

    IF (SELECT count(*) FILTER (WHERE direction = 'debit' AND account_id = NEW.source_account_id AND amount_minor = NEW.amount_minor AND currency = NEW.currency) = 1
           AND count(*) FILTER (WHERE direction = 'credit' AND account_id = NEW.destination_account_id AND amount_minor = NEW.amount_minor AND currency = NEW.currency) = 1
           AND count(*) = 2
        FROM postings WHERE journal_id = v_journal_id) IS NOT TRUE THEN
        RAISE EXCEPTION 'posted transfer % has no journal that moves its amount', NEW.id USING ERRCODE = 'LF005';
    END IF;

    RETURN NULL;
END $$;

CREATE CONSTRAINT TRIGGER transfer_must_match_journal
    AFTER INSERT ON ledger.transfers
    DEFERRABLE INITIALLY DEFERRED
    FOR EACH ROW EXECUTE FUNCTION ledger.check_transfer_effect();

-- ---------------------------------------------------------------------------
-- History is append-only, for the schema owner too
-- ---------------------------------------------------------------------------

CREATE FUNCTION ledger.reject_change() RETURNS trigger
LANGUAGE plpgsql AS $$
BEGIN
    RAISE EXCEPTION '% on %.% is not allowed: history is append-only', TG_OP, TG_TABLE_SCHEMA, TG_TABLE_NAME USING ERRCODE = 'LF006';
END $$;

DO $$
DECLARE
    v_table text;
BEGIN
    FOREACH v_table IN ARRAY ARRAY['transfers', 'journal_entries', 'postings', 'audit_events'] LOOP
        EXECUTE format('CREATE TRIGGER append_only BEFORE UPDATE OR DELETE OR TRUNCATE ON ledger.%I
                        FOR EACH STATEMENT EXECUTE FUNCTION ledger.reject_change()', v_table);
    END LOOP;
END $$;

-- ---------------------------------------------------------------------------
-- Privileges
-- ---------------------------------------------------------------------------

DO $$
BEGIN
    -- Roles belong to the cluster, not the database, so another LedgerFlow database may have created it already.
    CREATE ROLE ledgerflow_app NOLOGIN;
EXCEPTION WHEN duplicate_object OR unique_violation THEN
    NULL;
END $$;

REVOKE ALL ON ALL FUNCTIONS IN SCHEMA ledger FROM PUBLIC;
GRANT USAGE ON SCHEMA ledger TO ledgerflow_app;
GRANT SELECT ON ALL TABLES IN SCHEMA ledger TO ledgerflow_app;
GRANT EXECUTE ON FUNCTION
    ledger.ensure_ledger(text, text, integer),
    ledger.open_account(uuid, uuid, text, text, timestamptz),
    ledger.open_journal(uuid, text, uuid, text, text, timestamptz),
    ledger.append_posting(uuid, uuid, uuid, text, bigint, text, timestamptz)
    TO ledgerflow_app;
GRANT INSERT ON ledger.transfers, ledger.audit_events, ledger.reconciliation_runs, ledger.reconciliation_discrepancies TO ledgerflow_app;
GRANT INSERT, UPDATE, DELETE ON ledger.idempotency_records, ledger.outbox_messages, ledger.inbox_messages,
    ledger.reporting_daily_activity, ledger.worker_heartbeats TO ledgerflow_app;
-- SELECT ... FOR NO KEY UPDATE needs an UPDATE privilege on at least one column. Granting it on updated_at allows the row
-- lock without letting the application change an amount.
GRANT UPDATE (updated_at) ON ledger.account_balances TO ledgerflow_app;
