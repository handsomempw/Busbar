-- Oracle / Navicat. Read-only inspection of the MES insert contract (22 columns in CTE).
-- Execution order: run oracle_current_and_limits.sql first (ADD 3 nullable NUMBER columns),
-- then run this script to verify. Before DDL the 3 new columns show MISSING (expected);
-- after DDL all 22 columns should be FOUND. MISSING can also mean missing metadata privileges.
-- The 19 legacy columns are named explicitly by SaveBusBarData / SaveNullableBusBarData /
-- BuildAoiProcessInsertSql; SaveStandardBusBarData additionally names the 3 new columns.
-- Besides presence='FOUND', manually verify DATA_TYPE='NUMBER' and NULLABLE='Y' in the result set
-- (this query does not flag wrong type/nullability as FAIL). Verify the connected schema.
WITH expected AS (
  SELECT column_value AS column_name
  FROM TABLE(sys.odcivarchar2list(
    'STATIONCODE','EQUIPMENTID','PARTNOID','WOCODE','SN','TAKEPHOTO1','RES',
    'TVMAXVOLTAGE','DCW_STABLE_MAX_VOLTAGE','DCW_STABLE_MAX_CURRENT',
    'TV_CURRENT_HIGH_LIMIT','TV_CURRENT_LOW_LIMIT','TVMAXCURRENT','TVMETERID','TVINFO',
    'TVRESULT','PRESSURE_MAX','PRESSURE_AVERAGE','PRESSURE_MIN','PRESSURE_RESULT',
    'TAKEPHOTO2','RESULT'
  ))
)
SELECT e.column_name, CASE WHEN c.column_name IS NULL THEN 'MISSING' ELSE 'FOUND' END AS presence,
       c.data_type, c.data_length AS bytes, c.char_length, c.char_used, c.nullable
FROM expected e LEFT JOIN all_tab_columns c
  ON c.owner = 'SCADA_MES' AND c.table_name = 'BusbarCompressionData'
 AND c.column_name = e.column_name
ORDER BY e.column_name;

-- Match the byte and character lengths to RESULT and TVINFO, including the
-- longest site-specific AOI label. Replace the examples locally as needed.
SELECT LENGTH('NG3|TV_AMP_ERROR|功放板错误') AS result_chars,
       LENGTHB('NG3|TV_AMP_ERROR|功放板错误') AS result_bytes,
       LENGTHB('[DCW]功放板错误') AS tvinfo_bytes
FROM dual;
