-- MES database owner: execute before deploying the application.
-- Target: SCADA_MES."BusbarCompressionData".
-- Historical rows and inserts from existing programs retain NULL.
-- Verify the existing column has a nullable NUMBER type after execution.
-- Queries and reports must use named columns and support NULL.
-- ORA-01430 means the column exists; all other failures are reported.
BEGIN
    EXECUTE IMMEDIATE 'ALTER TABLE SCADA_MES."BusbarCompressionData" ADD (DCW_STABLE_MAX_VOLTAGE NUMBER NULL)';
EXCEPTION
    WHEN OTHERS THEN
        IF SQLCODE != -1430 THEN
            RAISE;
        END IF;
END;
/
