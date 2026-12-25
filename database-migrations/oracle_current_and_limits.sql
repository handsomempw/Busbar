-- MES database owner / DBA: execute before deploying the application.
-- Target: SCADA_MES."BusbarCompressionData".
-- 本脚本仅新增可空列，不修改、不删除、不重命名任何既有列。
-- 历史行与旧程序插入行在新列中保持 NULL；旧程序 19 列显式 INSERT 不受影响，新列自动为 NULL。
-- 列名需与 MES/DBA 最终确认后执行；ORA-01430 表示列已存在（跳过），其它错误一律抛出。
-- 每个列独立 PL/SQL 块：避免多列合并 ADD 时因首列已存在而跳过后续列。

-- DCW_STABLE_MAX_CURRENT NUMBER NULL  -- DCW 保压满 2 秒后最大采样电流原始值（未换算，单位按仪器报文与现场标注确认）；非 DCW/无采样/历史行 NULL
BEGIN
    EXECUTE IMMEDIATE 'ALTER TABLE SCADA_MES."BusbarCompressionData" ADD (DCW_STABLE_MAX_CURRENT NUMBER NULL)';
EXCEPTION
    WHEN OTHERS THEN
        IF SQLCODE != -1430 THEN
            RAISE;
        END IF;
END;
/

-- TV_CURRENT_HIGH_LIMIT NUMBER NULL  -- 本行测试模式对应的 MES 设定电流上限（mA，取 targetValue）；未下发/IR/历史行 NULL
BEGIN
    EXECUTE IMMEDIATE 'ALTER TABLE SCADA_MES."BusbarCompressionData" ADD (TV_CURRENT_HIGH_LIMIT NUMBER NULL)';
EXCEPTION
    WHEN OTHERS THEN
        IF SQLCODE != -1430 THEN
            RAISE;
        END IF;
END;
/

-- TV_CURRENT_LOW_LIMIT NUMBER NULL  -- 本行测试模式对应的 MES 设定电流下限（mA，取 targetValue）；未下发/IR/历史行 NULL
BEGIN
    EXECUTE IMMEDIATE 'ALTER TABLE SCADA_MES."BusbarCompressionData" ADD (TV_CURRENT_LOW_LIMIT NUMBER NULL)';
EXCEPTION
    WHEN OTHERS THEN
        IF SQLCODE != -1430 THEN
            RAISE;
        END IF;
END;
/
