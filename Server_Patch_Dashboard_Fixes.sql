-- ============================================================================
-- AZERCARD REPORTING SYSTEM - DASHBOARD FIXES PATCH SCRIPT
-- Maddə 1 (WorldMap Target_bank_name vs Source_bank_name)
-- Maddə 3 / 8 (Acquiring Device indeksləri + statistikalar)
-- Maddə 9 (Card Dashboard / Transaction Detailed - Salary / CardType indeksləri)
-- ORA-01450 (maximum key length 6398 exceeded) QORUNMASI:
--   - USING NO INDEX (lazımsız daxili I_SNAP$_* snapshot indekslərinin qarşısı)
--   - Mətn və funksiya indeksləri <= 200 CHAR / <= 40 BYTE (<= 807 byte << 6398)
--   - ensure_index daxilində -1450 üçün CAST(SUBSTR(...)) fallback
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
    CAST(SUBSTR(NVL(TRIM(TO_CHAR(t.is_issuing)), '0'), 1, 10) AS VARCHAR2(10 BYTE))                   AS is_issuing,
    CAST(SUBSTR(NVL(TRIM(TO_CHAR(t.is_acquiring)), '0'), 1, 10) AS VARCHAR2(10 BYTE))                 AS is_acquiring,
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
    CAST(SUBSTR(NVL(TRIM(TO_CHAR(t.is_issuing)), '0'), 1, 10) AS VARCHAR2(10 BYTE)),
    CAST(SUBSTR(NVL(TRIM(TO_CHAR(t.is_acquiring)), '0'), 1, 10) AS VARCHAR2(10 BYTE)),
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
--    ORA-01450 (key > 6398 byte) baş verərsə avtomatik CAST(SUBSTR(..., 1, 200))
--    fallback indeksinə keçir (<= 807 byte).
-- ============================================================================
DECLARE
    PROCEDURE ensure_index(p_sql VARCHAR2, p_fallback_sql VARCHAR2 DEFAULT NULL) IS
    BEGIN
        EXECUTE IMMEDIATE p_sql;
    EXCEPTION
        WHEN OTHERS THEN
            IF SQLCODE IN (-955, -1408) THEN
                NULL;
            ELSIF SQLCODE = -1450 AND p_fallback_sql IS NOT NULL THEN
                BEGIN
                    EXECUTE IMMEDIATE p_fallback_sql;
                EXCEPTION
                    WHEN OTHERS THEN
                        IF SQLCODE NOT IN (-955, -1408, -1450) THEN RAISE; END IF;
                END;
            ELSIF SQLCODE = -1450 THEN
                NULL;
            ELSE
                RAISE;
            END IF;
    END;
BEGIN
    ensure_index(
        'CREATE INDEX idx_mv_acq_dev_month     ON mv_acquiring_device_transaction (period_month, acquiring_device_type_calc) NOLOGGING',
        'CREATE INDEX idx_mv_acq_dev_month     ON mv_acquiring_device_transaction (period_month, CAST(SUBSTR(acquiring_device_type_calc, 1, 50) AS VARCHAR2(50 CHAR))) NOLOGGING'
    );
    ensure_index(
        'CREATE INDEX idx_mv_acq_dev_src_bank  ON mv_acquiring_device_transaction (source_bank_name, report_date) NOLOGGING',
        'CREATE INDEX idx_mv_acq_dev_src_bank  ON mv_acquiring_device_transaction (CAST(SUBSTR(source_bank_name, 1, 200) AS VARCHAR2(200 CHAR)), report_date) NOLOGGING'
    );
    ensure_index(
        'CREATE INDEX idx_mv_acq_dev_trans_grp ON mv_acquiring_device_transaction (trans_group, report_date) NOLOGGING',
        'CREATE INDEX idx_mv_acq_dev_trans_grp ON mv_acquiring_device_transaction (CAST(SUBSTR(trans_group, 1, 200) AS VARCHAR2(200 CHAR)), report_date) NOLOGGING'
    );
    ensure_index(
        'CREATE INDEX idx_mv_acq_dev_pay_sys   ON mv_acquiring_device_transaction (payment_system, report_date) NOLOGGING',
        'CREATE INDEX idx_mv_acq_dev_pay_sys   ON mv_acquiring_device_transaction (CAST(SUBSTR(payment_system, 1, 200) AS VARCHAR2(200 CHAR)), report_date) NOLOGGING'
    );
    ensure_index(
        'CREATE INDEX idx_mv_acq_dev_city      ON mv_acquiring_device_transaction (target_city, report_date) NOLOGGING',
        'CREATE INDEX idx_mv_acq_dev_city      ON mv_acquiring_device_transaction (CAST(SUBSTR(target_city, 1, 200) AS VARCHAR2(200 CHAR)), report_date) NOLOGGING'
    );
    ensure_index(
        'CREATE INDEX idx_mv_acq_dev_op_type   ON mv_acquiring_device_transaction (operation_type, report_date) NOLOGGING',
        'CREATE INDEX idx_mv_acq_dev_op_type   ON mv_acquiring_device_transaction (CAST(SUBSTR(operation_type, 1, 200) AS VARCHAR2(200 CHAR)), report_date) NOLOGGING'
    );
    ensure_index(
        'CREATE INDEX idx_mv_acq_dev_acq_cat   ON mv_acquiring_device_transaction (is_acquiring_category, report_date) NOLOGGING',
        'CREATE INDEX idx_mv_acq_dev_acq_cat   ON mv_acquiring_device_transaction (CAST(SUBSTR(is_acquiring_category, 1, 200) AS VARCHAR2(200 CHAR)), report_date) NOLOGGING'
    );
    ensure_index(
        'CREATE INDEX idx_mv_acq_dev_ctls      ON mv_acquiring_device_transaction (is_contactless, report_date) NOLOGGING',
        'CREATE INDEX idx_mv_acq_dev_ctls      ON mv_acquiring_device_transaction (CAST(SUBSTR(TO_CHAR(is_contactless), 1, 10) AS VARCHAR2(10 BYTE)), report_date) NOLOGGING'
    );
    ensure_index(
        'CREATE INDEX idx_mv_acq_dev_token     ON mv_acquiring_device_transaction (token_status, report_date) NOLOGGING',
        'CREATE INDEX idx_mv_acq_dev_token     ON mv_acquiring_device_transaction (CAST(SUBSTR(token_status, 1, 200) AS VARCHAR2(200 CHAR)), report_date) NOLOGGING'
    );
    ensure_index(
        'CREATE INDEX idx_mv_acq_dev_mcc       ON mv_acquiring_device_transaction (CAST(SUBSTR(TO_CHAR(mcc), 1, 40) AS VARCHAR2(40 BYTE)), report_date) NOLOGGING'
    );
END;
/

BEGIN
    DBMS_STATS.GATHER_TABLE_STATS(SYS_CONTEXT('USERENV', 'CURRENT_SCHEMA'), 'MV_ACQUIRING_DEVICE_TRANSACTION', cascade => TRUE);
END;
/

-- ============================================================================
-- 3. KART TİPİ ("Salary") VƏ KATEQORİYA İNDEKSLƏRİ (Maddə 9)
--    Mənbə sütun VARCHAR2(4000)/NVARCHAR2(2000) olsa belə ORA-01450 verməməsi
--    üçün ifadə 200 CHAR ilə məhdudlaşdırılıb (<= 807 byte << 6398).
-- ============================================================================
DECLARE
    PROCEDURE ensure_index(p_sql VARCHAR2) IS
    BEGIN
        EXECUTE IMMEDIATE p_sql;
    EXCEPTION
        WHEN OTHERS THEN
            IF SQLCODE NOT IN (-955, -1408, -1450) THEN RAISE; END IF;
    END;
BEGIN
    ensure_index('CREATE INDEX idx_mv_card_dash_ct ON mv_card_dashboard (CAST(SUBSTR(UPPER(TRIM(card_product_type_category)), 1, 200) AS VARCHAR2(200 CHAR)), report_month) NOLOGGING');
    ensure_index('CREATE INDEX idx_mv_tx_sum_ct    ON mv_transaction_summary (CAST(SUBSTR(UPPER(TRIM(card_product_type_category)), 1, 200) AS VARCHAR2(200 CHAR)), report_day) NOLOGGING');
    ensure_index('CREATE INDEX idx_mv_sum_tr_ct    ON mv_summary_transaction (CAST(SUBSTR(UPPER(TRIM(card_product_type_category)), 1, 200) AS VARCHAR2(200 CHAR)), report_day) NOLOGGING');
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
SELECT CAST(SUBSTR(UPPER(TRIM(card_product_type_category)), 1, 200) AS VARCHAR2(200 CHAR)) AS card_type,
       SUM(total_amount)                       AS total_amount,
       ROUND(SUM(total_amount) * 100.0 / NULLIF(SUM(SUM(total_amount)) OVER (), 0), 2) AS pct
FROM mv_card_dashboard
GROUP BY CAST(SUBSTR(UPPER(TRIM(card_product_type_category)), 1, 200) AS VARCHAR2(200 CHAR))
ORDER BY total_amount DESC;

-- 4.3. Acquiring Device EXPLAIN PLAN (Maddə 8)
EXPLAIN PLAN FOR
SELECT acquiring_device_type_calc, SUM(local_amount), SUM(transaction_count)
FROM mv_acquiring_device_transaction
WHERE acquiring_device_type_calc IN ('UFX', 'ATM')
GROUP BY acquiring_device_type_calc;
SELECT * FROM TABLE(DBMS_XPLAN.DISPLAY);
*/
