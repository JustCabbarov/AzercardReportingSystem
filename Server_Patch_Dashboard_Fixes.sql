-- ============================================================================
-- AZERCARD REPORTING SYSTEM - DASHBOARD FIXES PATCH SCRIPT
-- Maddə 1 (WorldMap Target_bank_name vs Source_bank_name)
-- Maddə 3 / 8 (Acquiring Device indeksləri + statistikalar)
-- Maddə 9 (Card Dashboard / Transaction Detailed - Salary / CardType indeksləri)
-- ============================================================================
SET DEFINE OFF;

-- ============================================================================
-- 1. PG_MV_REQ5_WORLD_MAP: TARGET_BANK_NAME və TRIM-lənmiş sütunların əlavə edilməsi
--    Mövcud GRANT-lar yadda saxlanılır və bərpa edilir.
-- ============================================================================
BEGIN
    EXECUTE IMMEDIATE 'DROP TABLE mv_worldmap_grants_bkp PURGE';
EXCEPTION
    WHEN OTHERS THEN
        IF SQLCODE != -942 THEN RAISE; END IF;
END;
/

CREATE TABLE mv_worldmap_grants_bkp AS
SELECT grantee, table_name, privilege, grantable
FROM all_tab_privs
WHERE table_schema = SYS_CONTEXT('USERENV', 'CURRENT_SCHEMA')
  AND table_name = 'PG_MV_REQ5_WORLD_MAP';

BEGIN EXECUTE IMMEDIATE 'DROP MATERIALIZED VIEW pg_mv_req5_world_map'; EXCEPTION WHEN OTHERS THEN IF SQLCODE != -12003 THEN RAISE; END IF; END;
/
BEGIN EXECUTE IMMEDIATE 'DROP VIEW pg_mv_req5_world_map'; EXCEPTION WHEN OTHERS THEN IF SQLCODE != -942 THEN RAISE; END IF; END;
/
BEGIN EXECUTE IMMEDIATE 'DROP TABLE pg_mv_req5_world_map CASCADE CONSTRAINTS PURGE'; EXCEPTION WHEN OTHERS THEN IF SQLCODE != -942 THEN RAISE; END IF; END;
/

CREATE MATERIALIZED VIEW pg_mv_req5_world_map
PCTFREE 0 NOLOGGING
BUILD IMMEDIATE
USING NO INDEX
REFRESH COMPLETE ON DEMAND
AS
SELECT /*+ PARALLEL(8) */
    TRUNC(t.report_date, 'MM')                                                                        AS report_month,
    CAST(SUBSTR(TRIM(t.target_bank_name), 1, 200) AS VARCHAR2(200 CHAR))                              AS bank_name,
    CAST(SUBSTR(TRIM(t.target_bank_name), 1, 200) AS VARCHAR2(200 CHAR))                              AS target_bank_name,
    CAST(SUBSTR(TRIM(t.source_bank_name), 1, 200) AS VARCHAR2(200 CHAR))                              AS source_bank_name,
    CAST(SUBSTR(COALESCE(NULLIF(TRIM(t.source_country), ''), 'OTHER'), 1, 150) AS VARCHAR2(150 CHAR)) AS source_country,
    CAST(SUBSTR(COALESCE(NULLIF(TRIM(t.source_country_category), ''), 'OTHER'), 1, 100) AS VARCHAR2(100 CHAR)) AS source_country_category,
    CAST(SUBSTR(COALESCE(NULLIF(TRIM(t.target_country), ''), 'Azerbaijan'), 1, 150) AS VARCHAR2(150 CHAR)) AS target_country,
    CAST(SUBSTR(COALESCE(NULLIF(TRIM(t.target_country_category), ''), 'OTHER'), 1, 100) AS VARCHAR2(100 CHAR)) AS target_country_category,
    CAST(SUBSTR(COALESCE(NULLIF(TRIM(t.source_country_category), ''), 'OTHER'), 1, 100) AS VARCHAR2(100 CHAR)) AS country_category,
    CAST(SUBSTR(COALESCE(NULLIF(TRIM(t.source_city_clean), ''), NULLIF(TRIM(t.source_city), ''), 'OTHER'), 1, 150) AS VARCHAR2(150 CHAR)) AS city_clean,
    CAST(SUBSTR(TRIM(t.payment_system), 1, 100) AS VARCHAR2(100 CHAR))                                AS payment_system,
    NVL(TRIM(TO_CHAR(t.is_issuing)), '0')                                                             AS is_issuing,
    NVL(TRIM(TO_CHAR(t.is_acquiring)), '0')                                                           AS is_acquiring,
    CAST(SUBSTR(TRIM(t.is_issuing_category), 1, 100) AS VARCHAR2(100 CHAR))                           AS is_issuing_category,
    CAST(SUBSTR(TRIM(t.card_product_type_category), 1, 100) AS VARCHAR2(100 CHAR))                    AS card_product_type_category,
    CAST(SUBSTR(TRIM(t.card_account_currency), 1, 50) AS VARCHAR2(50 CHAR))                           AS card_account_currency,
    CAST(SUBSTR(TRIM(t.acquiring_device_type), 1, 100) AS VARCHAR2(100 CHAR))                         AS acquiring_device_type,
    CAST(SUBSTR(TRIM(t.trans_group), 1, 100) AS VARCHAR2(100 CHAR))                                   AS trans_group,
    CAST(SUBSTR(TRIM(t.operation_type), 1, 100) AS VARCHAR2(100 CHAR))                                AS operation_type,
    CAST(SUBSTR(TRIM(t.token_status), 1, 100) AS VARCHAR2(100 CHAR))                                  AS token_status,
    SUM(NVL(t.local_amount, 0))                                                                       AS total_amount,
    SUM(NVL(t.transaction_count, 0))                                                                  AS total_count,
    COUNT(*)                                                                                          AS cnt
FROM bi_transaction_masked t
WHERE TRIM(TO_CHAR(t.is_issuing)) = '1'
GROUP BY
    TRUNC(t.report_date, 'MM'),
    CAST(SUBSTR(TRIM(t.target_bank_name), 1, 200) AS VARCHAR2(200 CHAR)),
    CAST(SUBSTR(TRIM(t.source_bank_name), 1, 200) AS VARCHAR2(200 CHAR)),
    CAST(SUBSTR(COALESCE(NULLIF(TRIM(t.source_country), ''), 'OTHER'), 1, 150) AS VARCHAR2(150 CHAR)),
    CAST(SUBSTR(COALESCE(NULLIF(TRIM(t.source_country_category), ''), 'OTHER'), 1, 100) AS VARCHAR2(100 CHAR)),
    CAST(SUBSTR(COALESCE(NULLIF(TRIM(t.target_country), ''), 'Azerbaijan'), 1, 150) AS VARCHAR2(150 CHAR)),
    CAST(SUBSTR(COALESCE(NULLIF(TRIM(t.target_country_category), ''), 'OTHER'), 1, 100) AS VARCHAR2(100 CHAR)),
    CAST(SUBSTR(COALESCE(NULLIF(TRIM(t.source_city_clean), ''), NULLIF(TRIM(t.source_city), ''), 'OTHER'), 1, 150) AS VARCHAR2(150 CHAR)),
    CAST(SUBSTR(TRIM(t.payment_system), 1, 100) AS VARCHAR2(100 CHAR)),
    NVL(TRIM(TO_CHAR(t.is_issuing)), '0'),
    NVL(TRIM(TO_CHAR(t.is_acquiring)), '0'),
    CAST(SUBSTR(TRIM(t.is_issuing_category), 1, 100) AS VARCHAR2(100 CHAR)),
    CAST(SUBSTR(TRIM(t.card_product_type_category), 1, 100) AS VARCHAR2(100 CHAR)),
    CAST(SUBSTR(TRIM(t.card_account_currency), 1, 50) AS VARCHAR2(50 CHAR)),
    CAST(SUBSTR(TRIM(t.acquiring_device_type), 1, 100) AS VARCHAR2(100 CHAR)),
    CAST(SUBSTR(TRIM(t.trans_group), 1, 100) AS VARCHAR2(100 CHAR)),
    CAST(SUBSTR(TRIM(t.operation_type), 1, 100) AS VARCHAR2(100 CHAR)),
    CAST(SUBSTR(TRIM(t.token_status), 1, 100) AS VARCHAR2(100 CHAR));

CREATE INDEX idx_mv_worldmap_month       ON pg_mv_req5_world_map (REPORT_MONTH) NOLOGGING;
CREATE INDEX idx_mv_worldmap_src_country ON pg_mv_req5_world_map (SOURCE_COUNTRY) NOLOGGING;
CREATE INDEX idx_mv_worldmap_tgt_country ON pg_mv_req5_world_map (TARGET_COUNTRY) NOLOGGING;
CREATE INDEX idx_mv_worldmap_pay_sys     ON pg_mv_req5_world_map (PAYMENT_SYSTEM) NOLOGGING;
CREATE INDEX idx_mv_worldmap_src_bank    ON pg_mv_req5_world_map (SOURCE_BANK_NAME) NOLOGGING;
CREATE INDEX idx_mv_worldmap_tgt_bank    ON pg_mv_req5_world_map (TARGET_BANK_NAME) NOLOGGING;

BEGIN
    DBMS_STATS.GATHER_TABLE_STATS(SYS_CONTEXT('USERENV', 'CURRENT_SCHEMA'), 'PG_MV_REQ5_WORLD_MAP', cascade => TRUE);
END;
/

DECLARE
    v_sql VARCHAR2(1000);
BEGIN
    FOR r IN (SELECT grantee, table_name, privilege, grantable FROM mv_worldmap_grants_bkp) LOOP
        BEGIN
            v_sql := 'GRANT ' || r.privilege || ' ON ' || r.table_name || ' TO "' || r.grantee || '"'
                     || CASE WHEN r.grantable = 'YES' THEN ' WITH GRANT OPTION' ELSE '' END;
            EXECUTE IMMEDIATE v_sql;
        EXCEPTION
            WHEN OTHERS THEN NULL;
        END;
    END LOOP;

    BEGIN
        EXECUTE IMMEDIATE 'GRANT SELECT ON PG_MV_REQ5_WORLD_MAP TO REPORTAPPUSER';
    EXCEPTION
        WHEN OTHERS THEN NULL;
    END;

    BEGIN
        EXECUTE IMMEDIATE 'DROP TABLE mv_worldmap_grants_bkp PURGE';
    EXCEPTION
        WHEN OTHERS THEN NULL;
    END;
END;
/

-- ============================================================================
-- 2. MV_ACQUIRING_DEVICE_TRANSACTION ÜÇÜN ÇATIŞMAYAN İNDEKSLƏR (Maddə 3, 5, 8)
-- ============================================================================
DECLARE
    PROCEDURE ensure_index(p_sql VARCHAR2) IS
    BEGIN
        EXECUTE IMMEDIATE p_sql;
    EXCEPTION
        WHEN OTHERS THEN
            IF SQLCODE NOT IN (-955, -1408) THEN RAISE; END IF;
    END;
BEGIN
    ensure_index('CREATE INDEX idx_mv_acq_dev_month     ON mv_acquiring_device_transaction (period_month, acquiring_device_type_calc) NOLOGGING');
    ensure_index('CREATE INDEX idx_mv_acq_dev_src_bank  ON mv_acquiring_device_transaction (source_bank_name, report_date) NOLOGGING');
    ensure_index('CREATE INDEX idx_mv_acq_dev_trans_grp ON mv_acquiring_device_transaction (trans_group, report_date) NOLOGGING');
    ensure_index('CREATE INDEX idx_mv_acq_dev_pay_sys   ON mv_acquiring_device_transaction (payment_system, report_date) NOLOGGING');
    ensure_index('CREATE INDEX idx_mv_acq_dev_city      ON mv_acquiring_device_transaction (target_city, report_date) NOLOGGING');
    ensure_index('CREATE INDEX idx_mv_acq_dev_op_type   ON mv_acquiring_device_transaction (operation_type, report_date) NOLOGGING');
    ensure_index('CREATE INDEX idx_mv_acq_dev_acq_cat   ON mv_acquiring_device_transaction (is_acquiring_category, report_date) NOLOGGING');
    ensure_index('CREATE INDEX idx_mv_acq_dev_ctls      ON mv_acquiring_device_transaction (is_contactless, report_date) NOLOGGING');
    ensure_index('CREATE INDEX idx_mv_acq_dev_token     ON mv_acquiring_device_transaction (token_status, report_date) NOLOGGING');
    ensure_index('CREATE INDEX idx_mv_acq_dev_mcc       ON mv_acquiring_device_transaction (TO_CHAR(mcc), report_date) NOLOGGING');
END;
/

BEGIN
    DBMS_STATS.GATHER_TABLE_STATS(SYS_CONTEXT('USERENV', 'CURRENT_SCHEMA'), 'MV_ACQUIRING_DEVICE_TRANSACTION', cascade => TRUE);
END;
/

-- ============================================================================
-- 3. KART TİPİ ("Salary") VƏ KATEQORİYA İNDEKSLƏRİ (Maddə 9)
-- ============================================================================
DECLARE
    PROCEDURE ensure_index(p_sql VARCHAR2) IS
    BEGIN
        EXECUTE IMMEDIATE p_sql;
    EXCEPTION
        WHEN OTHERS THEN
            IF SQLCODE NOT IN (-955, -1408) THEN RAISE; END IF;
    END;
BEGIN
    ensure_index('CREATE INDEX idx_mv_card_dash_ct ON mv_card_dashboard (UPPER(TRIM(card_product_type_category)), report_month) NOLOGGING');
    ensure_index('CREATE INDEX idx_mv_tx_sum_ct    ON mv_transaction_summary (UPPER(TRIM(card_product_type_category)), report_day) NOLOGGING');
    ensure_index('CREATE INDEX idx_mv_sum_tr_ct    ON mv_summary_transaction (UPPER(TRIM(card_product_type_category)), report_day) NOLOGGING');
END;
/

BEGIN
    DBMS_STATS.GATHER_TABLE_STATS(SYS_CONTEXT('USERENV', 'CURRENT_SCHEMA'), 'MV_CARD_DASHBOARD', cascade => TRUE);
    DBMS_STATS.GATHER_TABLE_STATS(SYS_CONTEXT('USERENV', 'CURRENT_SCHEMA'), 'MV_TRANSACTION_SUMMARY', cascade => TRUE);
    DBMS_STATS.GATHER_TABLE_STATS(SYS_CONTEXT('USERENV', 'CURRENT_SCHEMA'), 'MV_SUMMARY_TRANSACTION', cascade => TRUE);
END;
/

-- ============================================================================
-- 4. DİAQNOSTİKA VƏ YOXLAMA SORĞULARI (Deploy sonrası əllə icra üçün)
-- ============================================================================
/*
-- 4.1. WorldMap Bank vs Bank mənbə fərqinin yoxlanılması (Maddə 1)
SELECT COUNT(DISTINCT target_bank_name) AS target_banks,
       COUNT(DISTINCT source_bank_name) AS source_banks
FROM pg_mv_req5_world_map;

-- 4.2. Salary payının yoxlanılması (~23% olmalıdır) (Maddə 9)
SELECT UPPER(TRIM(card_product_type_category)) AS card_type,
       SUM(total_amount)                       AS total_amount,
       ROUND(SUM(total_amount) * 100.0 / NULLIF(SUM(SUM(total_amount)) OVER (), 0), 2) AS pct
FROM mv_card_dashboard
GROUP BY UPPER(TRIM(card_product_type_category))
ORDER BY total_amount DESC;

-- 4.3. Acquiring Device EXPLAIN PLAN (Maddə 8)
EXPLAIN PLAN FOR
SELECT acquiring_device_type_calc, SUM(local_amount), SUM(transaction_count)
FROM mv_acquiring_device_transaction
WHERE acquiring_device_type_calc IN ('UFX', 'ATM')
GROUP BY acquiring_device_type_calc;
SELECT * FROM TABLE(DBMS_XPLAN.DISPLAY);
*/
